using System.Text.Json;

namespace Multiplex.Server.SignIn;

/// <summary>Input the phone page sends over the live WebSocket. Coordinates are 0..1 of the mirrored frame.</summary>
public abstract record MirrorInput;

public sealed record TapInput(double X, double Y) : MirrorInput;

public sealed record ScrollInput(double X, double Y, double DeltaX, double DeltaY) : MirrorInput;

public sealed record TextInput(string Text) : MirrorInput;

public sealed record KeyInput(string Key) : MirrorInput;

public sealed record BackInput : MirrorInput;

public sealed record ReloadInput : MirrorInput;

/// <summary>The size, in CSS pixels, of the area the phone shows the mirror in.</summary>
public sealed record ViewportInput(int Width, int Height) : MirrorInput;

/// <summary>
/// The phone focused its box over one of the page's text boxes, the one whose element has the id
/// <paramref name="BoxId"/>: the page's box is tapped and cleared. <paramref name="EmptiedHeard"/>
/// is how many <c>emptied</c> messages the phone had heard: a box the page emptied after that is one
/// its phone box still holds the old text for (#230).
/// </summary>
public sealed record FocusInput(string BoxId, int EmptiedHeard) : MirrorInput;

/// <summary>The whole text of the phone's focused box; only the difference is typed into the page's box.</summary>
public sealed record ValueInput(string Value) : MirrorInput;

/// <summary>The phone left its box: a value after this types nowhere until the next focus.</summary>
public sealed record BlurInput : MirrorInput;

/// <summary>The phone checks its connection is still heard; the server answers with a pong.</summary>
public sealed record PingInput : MirrorInput;

/// <summary>
/// The live WebSocket protocol. Client → server: small JSON text messages (parsed here,
/// everything else ignored). Server → client: binary messages are JPEG frames; text messages
/// are JSON <c>{t:"status"|"url"|"blocked"|"viewport"|"fields"|"lost"|"emptied"|"pong", …}</c>. Payloads are
/// never logged: they carry what the person types, including passwords.
/// </summary>
public static class MirrorProtocol
{
    public const int MaxMessageBytes = 8 * 1024;

    /// <summary>Close code for a page whose place was taken by a newer connection (another tab); it must not reconnect.</summary>
    public const System.Net.WebSockets.WebSocketCloseStatus ReplacedCloseStatus = (System.Net.WebSockets.WebSocketCloseStatus)4000;
    public const int MaxTextLength = 512;

    /// <summary>The only keys the phone may press; names as Puppeteer's keyboard knows them.</summary>
    public static readonly IReadOnlySet<string> AllowedKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "Enter", "Backspace", "Tab", "Escape", "Delete", "ArrowUp", "ArrowDown", "ArrowLeft", "ArrowRight",
    };

    public static MirrorInput? Parse(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length == 0 || utf8.Length > MaxMessageBytes) return null;
        try
        {
            using var doc = JsonDocument.Parse(utf8.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("t", out var type)
                || type.ValueKind != JsonValueKind.String)
                return null;

            return type.GetString() switch
            {
                "tap" when Fraction(root, "x") is { } x && Fraction(root, "y") is { } y => new TapInput(x, y),
                "scroll" when Fraction(root, "x") is { } x && Fraction(root, "y") is { } y =>
                    new ScrollInput(x, y, Delta(root, "dx"), Delta(root, "dy")),
                "text" when root.TryGetProperty("v", out var v) && v.ValueKind == JsonValueKind.String
                            && v.GetString() is { Length: > 0 and <= MaxTextLength } raw
                            && WithoutControlCharacters(raw) is { Length: > 0 } text => new TextInput(text),
                "key" when root.TryGetProperty("k", out var k) && k.ValueKind == JsonValueKind.String
                           && AllowedKeys.Contains(k.GetString()!) => new KeyInput(k.GetString()!),
                "back" => new BackInput(),
                "reload" => new ReloadInput(),
                "viewport" when Int(root, "w") is { } w && Int(root, "h") is { } h => new ViewportInput(w, h),
                "focus" when root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                             && id.GetString() is { Length: > 0 and <= MirrorFields.MaxBoxId } boxId
                             && (root.TryGetProperty("e", out _) ? Int(root, "e") : 0) is { } heard && heard >= 0 => new FocusInput(boxId, heard),
                // Empty is a value too: everything in the phone's box was deleted.
                "value" when root.TryGetProperty("v", out var v) && v.ValueKind == JsonValueKind.String
                             && v.GetString() is { Length: <= MaxTextLength } whole => new ValueInput(WithoutControlCharacters(whole)),
                "blur" => new BlurInput(),
                "ping" => new PingInput(),
                _ => null,
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // InvalidOperationException: a string holding half a surrogate pair, which is not text.
            return null;
        }
    }

    /// <summary>
    /// Text is replayed as key presses, so a line break or a tab in it would press Enter or Tab
    /// part-way through. Those keys have their own buttons on the phone page.
    /// </summary>
    private static string WithoutControlCharacters(string text) =>
        text.Any(char.IsControl) ? string.Concat(text.Where(c => !char.IsControl(c))) : text;

    private static double? Fraction(JsonElement root, string name) =>
        root.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out var d)
        && double.IsFinite(d) && d is >= 0 and <= 1
            ? d
            : null;

    /// <summary>A scroll distance in fractions of the frame, clamped to two screens.</summary>
    private static double Delta(JsonElement root, string name) =>
        root.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out var d) && double.IsFinite(d)
            ? Math.Clamp(d, -2, 2)
            : 0;

    private static int? Int(JsonElement root, string name) =>
        root.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var i) ? i : null;

    public static string Status(string state, string message, string? next = null) =>
        JsonSerializer.Serialize(new { t = "status", s = state, msg = message, next });

    public static string Url(string host, bool secure) => JsonSerializer.Serialize(new { t = "url", host, secure });

    public static string Blocked(string host) => JsonSerializer.Serialize(new { t = "blocked", host });

    public static string Viewport(int width, int height) => JsonSerializer.Serialize(new { t = "viewport", w = width, h = height });

    /// <summary>
    /// The page's text boxes, for the phone to lay its own over (<see cref="MirrorFields"/>), and the
    /// kind of box that has the page's focus. A focus names a box by its element's id.
    /// </summary>
    public static string Fields(IReadOnlyList<PhoneField> fields, string? focusedKind) =>
        JsonSerializer.Serialize(new { t = "fields", f = fields, fk = focusedKind });

    /// <summary>The box the phone focused is gone from the page's list.</summary>
    public static string Lost() =>
        JsonSerializer.Serialize(new { t = "lost", msg = "That box changed on the page. Tap it again." });

    /// <summary>
    /// The page emptied the box the phone was typing into, as a failed sign-in does to its password
    /// box: the phone's box for the element <paramref name="boxId"/> empties too, and a tap starts it
    /// again (#226). <paramref name="count"/> numbers it among those sent, for the phone's focus to say
    /// which it had heard (#230).
    /// </summary>
    public static string Emptied(string boxId, int count) =>
        JsonSerializer.Serialize(new { t = "emptied", id = boxId, n = count, msg = "The page emptied that box. Tap it to type again." });

    public static string Pong() => JsonSerializer.Serialize(new { t = "pong" });
}
