using System.Text.Json.Serialization;
using PuppeteerSharp;

namespace Multiplex.Server.SignIn;

/// <summary>
/// The text boxes on screen in the mirrored page, as the phone is told them (#224, a port of the
/// web-api-discovery capture's mirror-fields.js, #155).
/// <para>
/// The phone shows a picture of the page: there is no text box in it to type into. So the server
/// tells the phone where the page's own boxes are, and the phone lays a real one over each, with
/// the same type and <c>autocomplete</c>, so tapping it opens the phone's own keyboard there and
/// the phone's password manager can fill it. What is typed is replayed into the box underneath as
/// key presses (<see cref="LiveSignInAttempt"/>).
/// </para>
/// <para>
/// <b>Listed:</b> a box a person could tap and type in right now: an <c>&lt;input&gt;</c> of a text
/// type, not disabled or read-only, drawn, inside the window and not covered by anything but its
/// own label. In every frame of the page, a cross-origin one included, placed where it is on the
/// page and clipped to its frame.
/// </para>
/// <para>
/// <b>Never read:</b> a password's value. Its length is read (whether the box holds something) and
/// nothing more. Any other box's value is what the box shows on screen, which the picture shows anyway.
/// </para>
/// <para>
/// <b>Told apart by element:</b> each box carries an id that stays with its element for as long as the
/// element lives, and that no other element is ever given (#230). The server and the phone match
/// boxes by it, never by place or label: pages move boxes, relabel them, and swap one for another
/// that looks the same.
/// </para>
/// </summary>
public static class MirrorFields
{
    public const int MaxFields = 40;
    public const int MaxLabel = 60;

    /// <summary>The longest box id the page's script makes, and so the longest the phone may name.</summary>
    public const int MaxBoxId = 40;

    /// <summary>How long one child frame may take to answer; one that does not is left out this time.</summary>
    private static readonly TimeSpan s_frameTimeout = TimeSpan.FromMilliseconds(1500);

    private static readonly string[] s_kinds = ["password", "otp", "username", "email", "tel", "number", "text"];

    /// <summary>The types the phone's box may take; a number box becomes a text box with a number pad, since the browser's own mangles what it does not like.</summary>
    private static readonly string[] s_phoneTypes = ["text", "email", "tel", "search", "url"];

    private static readonly string[] s_inputModes = ["text", "numeric", "decimal", "tel", "email", "url", "search"];

    /// <summary>Whole path segments, as in the capture's sign-in.js: <c>/blog-insights</c> is not a sign-in, <c>/signin</c> is.</summary>
    private const string SignInPath = """(^|\/)(log-?in|sign-?in|sso|oauth2?|authorize|auth|identifier)(\/|$|[-_.])""";

    /// <summary>
    /// Runs in the page, once per frame. Returns the boxes in that frame's own viewport, the
    /// viewport's size, the kind of box that has this frame's focus, and whether the focus is in a
    /// child frame.
    /// <para>
    /// What each box is for (<c>kind</c>), so the phone's box gets the type and <c>autocomplete</c> a
    /// password manager looks for: <c>password</c> (type=password, or a password by any other type: one
    /// a "show password" toggle made type=text, whose autocomplete or name still says so, one the page's
    /// style draws as dots, and a PIN; its value is never read either); <c>otp</c>; <c>username</c> (autocomplete=username, or an email,
    /// phone or name box beside a password or on a sign-in address); <c>email</c> (an email box on its
    /// own); <c>tel</c>, <c>number</c>, <c>text</c>.
    /// </para>
    /// <para>
    /// Each box's <c>id</c>: kept for its element in a WeakMap on the frame's window, under a random
    /// token per document, so an element keeps its id from one read to the next, and a box in another
    /// frame, or after a navigation, never has the id of one before it.
    /// </para>
    /// </summary>
    internal const string CollectScript = """
        (args) => {
          const TEXT_TYPES = ['', 'text', 'email', 'password', 'tel', 'number', 'search', 'url'];
          const INPUT_MODES = ['text', 'numeric', 'decimal', 'tel', 'email', 'url', 'search'];
          const signInPath = new RegExp(args.signInPath, 'i').test(location.pathname);
          let ids = window.__boxIds;
          if (!ids) {
            const token = Array.from(crypto.getRandomValues(new Uint32Array(2)), (n) => n.toString(36)).join('');
            ids = { elements: new WeakMap(), token, next: 0 };
            try { Object.defineProperty(window, '__boxIds', { value: ids }); } catch (_) { }
          }
          const idOf = (el) => {
            let id = ids.elements.get(el);
            if (!id) { id = ids.token + '-' + (++ids.next).toString(36); ids.elements.set(el, id); }
            return id;
          };
          const vw = window.innerWidth;
          const vh = window.innerHeight;
          const roots = [document];
          // Open shadow roots: a sign-in widget is often a web component.
          for (let i = 0; i < roots.length; i++) {
            for (const el of roots[i].querySelectorAll('*')) if (el.shadowRoot) roots.push(el.shadowRoot);
          }
          const inputs = [];
          for (const root of roots) for (const el of root.querySelectorAll('input')) inputs.push(el);
          const typeOf = (el) => (el.getAttribute('type') || '').toLowerCase();
          const signIn = signInPath || inputs.some((el) => typeOf(el) === 'password');
          const named = (el, re) => re.test(el.name || '') || re.test(el.id || '');
          const tokens = (el) => (el.getAttribute('autocomplete') || '').toLowerCase().split(/\s+/).filter(Boolean);
          const isTextBox = (el) => el.tagName === 'INPUT' && TEXT_TYPES.includes(typeOf(el)) && !el.disabled && !el.readOnly;
          // Dots drawn by the page's style over a plain box: a password, whatever its type says.
          const masked = (el) => {
            const security = getComputedStyle(el).getPropertyValue('-webkit-text-security');
            return !!security && security !== 'none';
          };
          const kindOf = (el) => {
            const type = typeOf(el);
            const ac = tokens(el);
            // A NAME saying password counts on a plain text box only (what a "show password" toggle
            // leaves), and not one that also says email or user: forgot_password_email is an email box.
            const namedPassword = (type === '' || type === 'text') && !named(el, /email|user/i) &&
              named(el, /passw|pwd|passcode|secret|senha|contrase|kennwort|wachtwoord|mot.?de.?passe|(^|[^a-z])pw([^a-z]|$)/i);
            if (type === 'password' || ac.includes('current-password') || ac.includes('new-password') ||
                masked(el) || namedPassword || named(el, /(^|[^a-z])pin([^a-z]|$)/i)) return 'password';
            if (ac.includes('one-time-code') || named(el, /otp|totp/i)) return 'otp';
            if (ac.includes('username')) return 'username';
            if (type === 'email' || ac.includes('email')) return signIn ? 'username' : 'email';
            if (signIn && named(el, /user|email|login/i)) return 'username';
            if (type === 'tel') return signIn ? 'username' : 'tel';
            if (type === 'number') return 'number';
            return 'text';
          };
          const onTop = (el, x, y) => {
            const root = el.getRootNode();
            const hit = (root.elementFromPoint ? root : document).elementFromPoint(x, y);
            if (!hit) return false;
            if (hit === el || el.contains(hit)) return true;
            // Its own label drawn over it (a "floating label") is still the box.
            const label = hit.closest && hit.closest('label');
            return !!(label && label.control === el);
          };
          const boxes = [];
          for (const el of inputs) {
            if (!isTextBox(el)) continue;
            const r = el.getBoundingClientRect();
            if (r.width < 4 || r.height < 4) continue;
            if (r.right <= 0 || r.bottom <= 0 || r.left >= vw || r.top >= vh) continue;
            const style = getComputedStyle(el);
            if (style.visibility !== 'visible' || Number(style.opacity) < 0.05) continue;
            const cy = Math.min(vh - 1, Math.max(0, r.top + r.height / 2));
            const xs = [r.left + r.width / 2, r.left + Math.min(r.width / 4, 24)].map((x) => Math.min(vw - 1, Math.max(0, x)));
            if (!xs.some((x) => onTop(el, x, cy))) continue;
            const kind = kindOf(el);
            const label = (el.getAttribute('aria-label') || el.getAttribute('placeholder') ||
              (el.labels && el.labels[0] && el.labels[0].textContent) || '').replace(/\s+/g, ' ').trim();
            // A number box holding what is not a number yet ("-", "1e") reports no value, as if it were
            // empty, which it is not: it holds something the page cannot read out.
            const unread = !!(el.validity && el.validity.badInput);
            const box = {
              id: idOf(el),
              x: r.left, y: r.top, w: r.width, h: r.height,
              kind,
              type: typeOf(el) || 'text',
              length: unread ? -1 : el.value.length,
              maxLength: el.maxLength > 0 ? Math.min(el.maxLength, args.maxValue) : args.maxValue,
              label: label.slice(0, args.maxLabel),
            };
            if (INPUT_MODES.includes(el.inputMode)) box.inputmode = el.inputMode;
            if (tokens(el).includes('new-password')) box.newPassword = true;
            // NEVER a password's value: only whether it holds something.
            if (kind !== 'password' && !unread) box.value = el.value.slice(0, args.maxValue);
            boxes.push(box);
          }
          let active = document.activeElement;
          while (active && active.shadowRoot && active.shadowRoot.activeElement) active = active.shadowRoot.activeElement;
          const focus = active && isTextBox(active) ? kindOf(active) : null;
          const inFrame = !!active && (active.tagName === 'IFRAME' || active.tagName === 'FRAME');
          return { vw, vh, boxes, focus, inFrame };
        }
        """;

    /// <summary>Where a child frame's content starts (inside its border and padding), and whether it has its parent's focus.</summary>
    private const string FrameWindowScript = """
        (e) => {
          const s = getComputedStyle(e);
          return {
            l: e.clientLeft + parseFloat(s.paddingLeft || '0'),
            t: e.clientTop + parseFloat(s.paddingTop || '0'),
            active: e.ownerDocument.activeElement === e,
          };
        }
        """;

    /// <summary>
    /// In one frame, at a point in its own viewport: <c>box</c> when the box with this frame's focus
    /// takes text and covers the point, <c>frame</c> when the focus is in a child frame, else null.
    /// </summary>
    private const string FocusAtScript = """
        (x, y) => {
          let el = document.activeElement;
          while (el && el.shadowRoot && el.shadowRoot.activeElement) el = el.shadowRoot.activeElement;
          if (!el) return null;
          if (el.tagName === 'IFRAME' || el.tagName === 'FRAME') return 'frame';
          const type = (el.getAttribute('type') || '').toLowerCase();
          const takesText = el.isContentEditable || el.tagName === 'TEXTAREA' ||
            (el.tagName === 'INPUT' && ['', 'text', 'email', 'password', 'tel', 'number', 'search', 'url'].includes(type));
          if (!takesText) return null;
          const r = el.getBoundingClientRect();
          return x >= r.left - 1 && x <= r.right + 1 && y >= r.top - 1 && y <= r.bottom + 1 ? 'box' : null;
        }
        """;

    /// <summary>
    /// Whether the focus is on a box that takes text and covers the point (<paramref name="x"/>,
    /// <paramref name="y"/>) of the page's viewport, in whatever frame that box is: where a click there
    /// should have put it. Not so when another box kept the focus, or the frame around the box took it.
    /// A frame that does not answer in time counts as not having it.
    /// </summary>
    public static async Task<bool> TextBoxFocusedAtAsync(IPage page, double x, double y)
    {
        var main = page.MainFrame;
        string? top;
        try
        {
            top = await main.EvaluateFunctionAsync<string?>(FocusAtScript, x, y).WaitAsync(s_frameTimeout);
        }
        catch (Exception)
        {
            return false;
        }
        if (top != "frame") return top == "box";
        foreach (var frame in page.Frames)
        {
            if (frame == main || frame.Detached) continue;
            try
            {
                if (await InFrameAsync(frame).WaitAsync(s_frameTimeout)) return true;
            }
            catch (Exception)
            {
                // Navigating or hung: not where the focus is, as far as can be told.
            }
        }
        return false;

        async Task<bool> InFrameAsync(IFrame frame) =>
            await FrameWindowAsync(frame) is { Active: true } window
            && await frame.EvaluateFunctionAsync<string?>(FocusAtScript, x - window.X, y - window.Y) == "box";
    }

    /// <summary>
    /// The text boxes on screen in <paramref name="page"/>, in its main frame's viewport (CSS pixels,
    /// the size the screencast shows), and the kind of box that has the page's focus.
    /// </summary>
    public static async Task<FieldRead> ReadAsync(IPage page)
    {
        var args = new { signInPath = SignInPath, maxValue = MirrorProtocol.MaxTextLength, maxLabel = MaxLabel };
        var main = page.MainFrame;
        var top = await main.EvaluateFunctionAsync<FrameRead>(CollectScript, args);
        var boxes = new List<PageBox>(top.Boxes ?? []);
        var focus = top.Focus;
        foreach (var frame in page.Frames)
        {
            if (frame == main || frame.Detached) continue;
            (FrameWindow Window, FrameRead Inner)? read;
            try
            {
                read = await ReadFrameAsync(frame, args).WaitAsync(s_frameTimeout);
            }
            catch (Exception)
            {
                // A frame that does not answer (navigating, hung) is left out this time; the next read looks again.
                continue;
            }
            if (read is not var (window, inner)) continue;
            if (focus is null && top.InFrame && window.Active && inner.Focus is { } kind) focus = kind;
            var right = Math.Min(window.Right, top.Vw);
            var bottom = Math.Min(window.Bottom, top.Vh);
            foreach (var b in inner.Boxes ?? [])
            {
                var x = window.X + b.X;
                var y = window.Y + b.Y;
                // Clipped to the frame's window on the page: a box scrolled out of its frame is not on
                // screen, whatever its own frame thinks.
                var cx = x + (b.W / 2);
                var cy = y + (b.H / 2);
                if (cx < window.X || cy < window.Y || cx >= right || cy >= bottom) continue;
                boxes.Add(b with { X = x, Y = y });
            }
        }
        return new FieldRead(top.Vw, top.Vh, boxes, focus);
    }

    private static async Task<(FrameWindow, FrameRead)?> ReadFrameAsync(IFrame frame, object args) =>
        await FrameWindowAsync(frame) is { } window ? (window, await frame.EvaluateFunctionAsync<FrameRead>(CollectScript, args)) : null;

    /// <summary>Where a child frame's content is on the page, and whether it has its parent's focus; null when it is not laid out.</summary>
    private static async Task<FrameWindow?> FrameWindowAsync(IFrame frame)
    {
        var element = await frame.FrameElementAsync();
        if (element is null) return null;
        try
        {
            if (await element.BoundingBoxAsync() is not { } box) return null;
            var inset = await element.EvaluateFunctionAsync<FrameInset>(FrameWindowScript);
            return new FrameWindow((double)box.X + inset.L, (double)box.Y + inset.T,
                (double)(box.X + box.Width), (double)(box.Y + box.Height), inset.Active);
        }
        finally
        {
            await element.DisposeAsync();
        }
    }

    /// <summary>
    /// The read as the phone is told it: fractions of the picture, what each box is for, and -- for
    /// anything but a password -- what it shows. A password's value is never passed on, whatever the
    /// read offered.
    /// </summary>
    public static IReadOnlyList<PhoneField> ForPhone(FieldRead read)
    {
        var (vw, vh) = (read.ViewportWidth, read.ViewportHeight);
        if (!(vw > 0) || !(vh > 0)) return [];
        var fields = new List<PhoneField>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in read.Boxes)
        {
            if (fields.Count == MaxFields) break;
            // Without its element's id, or with one another box has (a page that tampered with them), a
            // box could not be told from another: the phone is not shown it.
            if (f.Id is not { Length: > 0 and <= MaxBoxId } || !ids.Add(f.Id)) continue;
            if (!double.IsFinite(f.X) || !double.IsFinite(f.Y) || !double.IsFinite(f.W) || !double.IsFinite(f.H) || !(f.W > 0) || !(f.H > 0))
                continue;
            var kind = s_kinds.Contains(f.Kind) ? f.Kind : "text";
            fields.Add(new PhoneField
            {
                Id = f.Id,
                X = Fraction(f.X / vw),
                Y = Fraction(f.Y / vh),
                W = Fraction(f.W / vw),
                H = Fraction(f.H / vh),
                K = kind,
                T = kind == "password" ? "password" : s_phoneTypes.Contains(f.Type) ? f.Type : "text",
                Ac = AutocompleteFor(kind, f.NewPassword),
                V = kind == "password" || f.Value is null ? null : Truncate(f.Value, MirrorProtocol.MaxTextLength),
                N = f.Length < 0 ? -1 : f.Length,
                Ml = f.MaxLength > 0 ? Math.Min(f.MaxLength, MirrorProtocol.MaxTextLength) : MirrorProtocol.MaxTextLength,
                L = Truncate(f.Label ?? "", MaxLabel),
                Im = f.Inputmode is { } mode && s_inputModes.Contains(mode) ? mode
                    : f.Type == "tel" ? "tel"
                    : f.Type == "number" || kind == "otp" ? "numeric"
                    : null,
            });
        }
        return fields;
    }

    /// <summary>The kind of box that has the page's focus, when it is one the phone knows.</summary>
    public static string? FocusedKind(FieldRead read) => read.FocusedKind is { } kind && s_kinds.Contains(kind) ? kind : null;

    private static double Fraction(double value) => Math.Clamp(Math.Round(value * 1e4, MidpointRounding.AwayFromZero) / 1e4, 0, 1);

    private static string AutocompleteFor(string kind, bool newPassword) => kind switch
    {
        "password" => newPassword ? "new-password" : "current-password",
        "otp" => "one-time-code",
        "username" => "username",
        "email" => "email",
        "tel" => "tel",
        _ => "off",
    };

    /// <summary>At most <paramref name="max"/> UTF-16 units, never splitting a surrogate pair.</summary>
    private static string Truncate(string value, int max)
    {
        if (value.Length <= max) return value;
        var end = char.IsHighSurrogate(value[max - 1]) ? max - 1 : max;
        return value[..end];
    }

    private sealed class FrameRead
    {
        [JsonPropertyName("vw")] public double Vw { get; set; }
        [JsonPropertyName("vh")] public double Vh { get; set; }
        [JsonPropertyName("boxes")] public List<PageBox>? Boxes { get; set; }
        [JsonPropertyName("focus")] public string? Focus { get; set; }
        [JsonPropertyName("inFrame")] public bool InFrame { get; set; }
    }

    private sealed class FrameInset
    {
        [JsonPropertyName("l")] public double L { get; set; }
        [JsonPropertyName("t")] public double T { get; set; }
        [JsonPropertyName("active")] public bool Active { get; set; }
    }

    private sealed record FrameWindow(double X, double Y, double Right, double Bottom, bool Active);
}

/// <summary>What the page reported: its main viewport's size, the boxes on screen in it (CSS pixels), and the kind of box with the focus.</summary>
public sealed record FieldRead(double ViewportWidth, double ViewportHeight, IReadOnlyList<PageBox> Boxes, string? FocusedKind);

/// <summary>One text box on the page, as the page's script reported it.</summary>
public sealed record PageBox
{
    /// <summary>Its element's id: the same for as long as the element lives, and never another's.</summary>
    [JsonPropertyName("id")] public string? Id { get; init; }
    [JsonPropertyName("x")] public double X { get; init; }
    [JsonPropertyName("y")] public double Y { get; init; }
    [JsonPropertyName("w")] public double W { get; init; }
    [JsonPropertyName("h")] public double H { get; init; }
    [JsonPropertyName("kind")] public string Kind { get; init; } = "text";
    [JsonPropertyName("type")] public string Type { get; init; } = "text";

    /// <summary>What the box shows; never set for a password.</summary>
    [JsonPropertyName("value")] public string? Value { get; init; }

    /// <summary>How many characters it holds; -1 when it holds what the page cannot read out (a number box's "-").</summary>
    [JsonPropertyName("length")] public int Length { get; init; }
    [JsonPropertyName("maxLength")] public int MaxLength { get; init; }
    [JsonPropertyName("label")] public string? Label { get; init; } = "";
    [JsonPropertyName("inputmode")] public string? Inputmode { get; init; }
    [JsonPropertyName("newPassword")] public bool NewPassword { get; init; }
}

/// <summary>
/// One of the page's text boxes as the phone is told it. <c>id</c> is its element's, which the phone
/// names it by, and the list is in the page's order. Position and size are fractions of the picture;
/// <c>k</c> is what it is for, <c>t</c> and <c>ac</c> the phone box's type and autocomplete, <c>v</c>
/// what it shows (never for a password), <c>n</c> how many characters it holds (-1: something the page
/// cannot read out), <c>ml</c> its maximum length, <c>l</c> its label, <c>im</c> its input mode.
/// </summary>
public sealed class PhoneField
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("x")] public double X { get; init; }
    [JsonPropertyName("y")] public double Y { get; init; }
    [JsonPropertyName("w")] public double W { get; init; }
    [JsonPropertyName("h")] public double H { get; init; }
    [JsonPropertyName("k")] public string K { get; init; } = "text";
    [JsonPropertyName("t")] public string T { get; init; } = "text";
    [JsonPropertyName("ac")] public string Ac { get; init; } = "off";

    [JsonPropertyName("v"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? V { get; init; }

    [JsonPropertyName("n")] public int N { get; init; }
    [JsonPropertyName("ml")] public int Ml { get; init; }
    [JsonPropertyName("l")] public string L { get; init; } = "";

    [JsonPropertyName("im"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Im { get; init; }
}
