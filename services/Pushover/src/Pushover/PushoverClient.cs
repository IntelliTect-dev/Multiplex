using System.ComponentModel;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;

namespace Multiplex.Sites.Pushover;

/// <summary>
/// Pushover account setup over pushover.net's own web forms, as the signed-in recording of 2026-12-11 shows them
/// (#406): plain HTTPS, no browser. Each form is read first for its Rails <c>authenticity_token</c>, then posted with the
/// session's cookies. Pushover has no API for creating applications; this is the page a person uses.
/// </summary>
/// <remarks>
/// Nothing here logs or returns a password. The only secrets it returns are the ones a call exists for: a new
/// application's token (<see cref="PushoverApplication.Token"/>) and a new device's one-time sign-in link.
/// </remarks>
public sealed partial class PushoverClient : IDisposable
{
    /// <summary>pushover.net, unless a test points the client elsewhere.</summary>
    public static readonly Uri DefaultBaseAddress = new("https://pushover.net/");

    private static readonly string s_userAgent =
        $"Multiplex-Pushover/{typeof(PushoverClient).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0"} (+https://github.com/IntelliTect-dev/Multiplex)";

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Uri _base;
    private Func<Func<CancellationToken, Task>, CancellationToken, Task>? _gate;

    /// <summary>
    /// Runs every request through <paramref name="gate"/> (the host's <c>SiteGate</c>): it waits its turn, keeps the
    /// spacing and stops at the volume caps. Without one, requests go out at once.
    /// </summary>
    public PushoverClient WithGate(Func<Func<CancellationToken, Task>, CancellationToken, Task> gate)
    {
        _gate = gate;
        return this;
    }

    /// <summary>A client with its own connection to pushover.net.</summary>
    public PushoverClient() : this(new HttpClient(CreateHandler()) { Timeout = TimeSpan.FromSeconds(30) }, DefaultBaseAddress, ownsHttp: true)
    {
    }

    /// <summary>A client over <paramref name="http"/>, whose handler must keep no cookies and follow no redirects (<see cref="CreateHandler"/>).</summary>
    public PushoverClient(HttpClient http, Uri? baseAddress = null) : this(http, baseAddress ?? DefaultBaseAddress, ownsHttp: false)
    {
    }

    private PushoverClient(HttpClient http, Uri baseAddress, bool ownsHttp)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _base = baseAddress;
        _ownsHttp = ownsHttp;
    }

    /// <summary>
    /// No cookie container (the session's cookies are sent by hand, so a session is a value that can be stored) and no
    /// redirects (a form's answer is its redirect: where it goes says whether it worked).
    /// </summary>
    public static SocketsHttpHandler CreateHandler() =>
        new() { UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All };

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }

    // ---------------------------------------------------------------- sign-in

    /// <summary>
    /// Signs in with the account's e-mail and password, and its two-factor code when Pushover asks for one. A wrong
    /// password, or a missing code, is a result, not an exception.
    /// </summary>
    public async Task<PushoverSignInResult> SignInAsync(string email, string password, string? twoFactorCode, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
            return new PushoverSignInResult.Failed("Enter the e-mail address and password of the Pushover account.");

        var jar = new Dictionary<string, string>(StringComparer.Ordinal);
        var login = await SendAsync(HttpMethod.Get, "login", jar, null, ct).ConfigureAwait(false);
        if (login.Status != HttpStatusCode.OK || Form(login.Html, "/login/login") is not { } loginForm)
            throw Unexpected("Pushover's sign-in page did not show its sign-in form.");

        var fields = FieldsOf(loginForm);
        fields["user[email]"] = email.Trim();
        fields["user[password]"] = password;
        var answer = await PostFormAsync(loginForm, fields, jar, ct).ConfigureAwait(false);

        if (answer.Status == HttpStatusCode.OK && CodeFormOf(answer.Html) is { } codeForm)
        {
            if (string.IsNullOrWhiteSpace(twoFactorCode))
                return new PushoverSignInResult.NeedsTwoFactorCode("Pushover asks for the account's two-factor code. Enter it and sign in again.");
            var codeFields = FieldsOf(codeForm.Form);
            codeFields[codeForm.CodeField] = twoFactorCode.Trim();
            answer = await PostFormAsync(codeForm.Form, codeFields, jar, ct).ConfigureAwait(false);
            if (!IsRedirect(answer.Status) || IsLoginPage(answer.Location))
                return new PushoverSignInResult.NeedsTwoFactorCode(
                    (Flash(answer.Html) ?? "Pushover did not accept that two-factor code.") + " Enter a new code and sign in again.");
        }

        if (!IsRedirect(answer.Status) || IsLoginPage(answer.Location))
            return new PushoverSignInResult.Failed(Flash(answer.Html) ?? "Pushover did not accept that e-mail address and password.");

        var dashboard = await SendAsync(HttpMethod.Get, "", jar, null, ct).ConfigureAwait(false);
        if (dashboard.Status != HttpStatusCode.OK || UserKeyOf(dashboard.Html) is not { } userKey)
            return new PushoverSignInResult.Failed("Pushover accepted the sign-in but did not show the account. Try again.");
        return new PushoverSignInResult.SignedIn(new PushoverSession(jar, email.Trim(), PushoverSession.AccountIdOf(userKey)));
    }

    /// <summary>True when the session still works, false when Pushover sends it to sign in, null when it cannot tell.</summary>
    public async Task<bool?> IsSessionValidAsync(PushoverSession session, CancellationToken ct)
    {
        var page = await SendAsync(HttpMethod.Get, "", Jar(session), null, ct).ConfigureAwait(false);
        if (IsRedirect(page.Status)) return IsLoginPage(page.Location) ? false : null;
        if (page.Status != HttpStatusCode.OK) return null;
        // Two signs together, since this one revokes: a sign-in offered, and no user key on the page.
        if (IsSignedOutPage(page.Html) && UserKeyOf(page.Html) is null) return false;
        // Another key, or none, is not a positive sign-out: the page may have changed. Only "signed out" revokes.
        return UserKeyOf(page.Html) is { } key && PushoverSession.AccountIdOf(key) == session.AccountId ? true : null;
    }

    // ---------------------------------------------------------------- reading the account

    /// <summary>The account's devices and applications, from its dashboard.</summary>
    [Description(PushoverDocs.GetAccount)]
    public async Task<PushoverAccount> GetAccountAsync(PushoverSession session, CancellationToken ct)
    {
        var page = await SignedInPageAsync("", Jar(session), ct).ConfigureAwait(false);
        var doc = Parse(page.Html);
        var devices = doc.QuerySelectorAll("tr")
            .Select(row => row.QuerySelectorAll("td").ToList())
            .Where(cells => cells.Any(c => c.QuerySelector("a[href*='/devices/edit/']") is not null))
            .Select(cells =>
            {
                var texts = cells.Select(c => Squash(c.TextContent)).Where(t => t.Length > 0).ToList();
                var name = Squash(cells.Select(c => c.QuerySelector("a[href*='/devices/edit/']")).First(a => a is not null)!.TextContent);
                var rest = texts.SkipWhile(t => t != name).Skip(1).ToList();
                return new PushoverDevice(name, Strip(rest.ElementAtOrDefault(0)), rest.ElementAtOrDefault(1) ?? "", rest.ElementAtOrDefault(2) ?? "");
            })
            .ToList();
        var apps = doc.QuerySelectorAll("a[href]")
            .Select(a => (Text: Squash(a.TextContent), Href: a.GetAttribute("href")!))
            .Where(a => a.Text.Length > 0 && AppPagePath().IsMatch(PathOf(a.Href)))
            .DistinctBy(a => PathOf(a.Href))
            .Select(a => new PushoverApplicationSummary(a.Text, new Uri(_base, PathOf(a.Href))))
            .ToList();
        return new PushoverAccount(session.Email, devices, apps);
    }

    // ---------------------------------------------------------------- changing the account

    /// <summary>
    /// Registers a desktop (web browser) device named <paramref name="name"/>, as pushover.net/clients/desktop does, and
    /// returns its one-time sign-in link: open it in the browser that should become the device. Desktop devices are
    /// free for 30 days, then need a one-time license.
    /// </summary>
    [Description(PushoverDocs.RegisterDevice)]
    public async Task<PushoverDeviceRegistration> RegisterDesktopDeviceAsync(PushoverSession session, string name, CancellationToken ct)
    {
        name = (name ?? "").Trim();
        if (!DeviceName().IsMatch(name))
            throw new PushoverException(PushoverFailureKind.InvalidArgument,
                "A device name is 1 to 25 letters, digits, '-' or '_', for example \"Globetrotter\".");

        var jar = Jar(session);
        var page = await SignedInPageAsync("clients/desktop", jar, ct).ConfigureAwait(false);
        if (Form(page.Html, "/devices/register_browser") is not { } form)
            throw Unexpected("Pushover's desktop page did not show its device form.");
        var fields = FieldsOf(form);
        fields["device[name]"] = name;
        var answer = await PostFormAsync(form, fields, jar, ct, Unclear($"registered the device \"{name}\"")).ConfigureAwait(false);
        if (IsRedirect(answer.Status) && answer.Location is { } to && PathOf(to.OriginalString).StartsWith("/desktop_login/", StringComparison.Ordinal))
            return new PushoverDeviceRegistration(name, new Uri(_base, to));
        if (IsRedirect(answer.Status) && IsLoginPage(answer.Location)) throw SignedOut();
        throw new PushoverException(PushoverFailureKind.Refused,
            Flash(answer.Html) ?? $"Pushover did not register the device \"{name}\" (the name may be taken).");
    }

    /// <summary>
    /// Creates an application, as pushover.net/apps/build does, and returns its API token. Pushover requires its Terms of
    /// Service to be accepted for each application: <paramref name="acceptTerms"/> must be true, and is the caller's
    /// statement that the account's owner accepts them.
    /// </summary>
    [Description(PushoverDocs.CreateApplicationWithToken)]
    public async Task<PushoverApplication> CreateApplicationAsync(PushoverSession session, string name, string? description, string? url,
        bool acceptTerms, CancellationToken ct)
    {
        if (!acceptTerms)
            throw new PushoverException(PushoverFailureKind.InvalidArgument,
                "Creating a Pushover application accepts Pushover's Terms of Service (https://pushover.net/terms). The account's owner must accept them for this application.");
        name = (name ?? "").Trim();
        if (name.Length is 0 or > 50)
            throw new PushoverException(PushoverFailureKind.InvalidArgument, "An application name is 1 to 50 characters.");
        // The scheme too: on Linux "/path" is an absolute (file) address.
        if (!string.IsNullOrWhiteSpace(url) && !(Uri.TryCreate(url.Trim(), UriKind.Absolute, out var site) && site.Scheme is "http" or "https"))
            throw new PushoverException(PushoverFailureKind.InvalidArgument, "The application's URL must be a web address that starts with http:// or https://, such as https://example.com.");

        var jar = Jar(session);
        var page = await SignedInPageAsync("apps/build", jar, ct).ConfigureAwait(false);
        if (Form(page.Html, "/apps/create") is not { } form)
        {
            if (page.Html.Contains("confirm your e-mail", StringComparison.OrdinalIgnoreCase))
                throw new PushoverException(PushoverFailureKind.EmailNotVerified,
                    "Pushover creates applications only once the account's e-mail address is verified. Open the link in Pushover's verification e-mail (it may be in Spam), then try again.");
            throw Unexpected("Pushover's new-application page did not show its form.");
        }

        using var content = new MultipartFormDataContent();
        foreach (var (key, value) in FieldsOf(form).Where(f => !f.Key.StartsWith("application[", StringComparison.Ordinal)))
            content.Add(Part(key, value));
        content.Add(Part("application[name]", name));
        content.Add(Part("application[description]", description?.Trim() ?? ""));
        content.Add(Part("application[url]", url?.Trim() ?? ""));
        // No icon: an empty file part, as a browser sends one.
        var icon = new ByteArrayContent([]);
        icon.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        icon.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "\"application[icon]\"", FileName = "\"\"" };
        content.Add(icon);
        // The form's hidden 0 and its ticked box, as a browser sends them.
        content.Add(Part("application[terms_of_service]", "0"));
        content.Add(Part("application[terms_of_service]", "1"));
        var answer = await SendAsync(HttpMethod.Post, ActionOf(form), jar, content, ct, Unclear($"created the application \"{name}\"")).ConfigureAwait(false);

        if (IsRedirect(answer.Status) && IsLoginPage(answer.Location)) throw SignedOut();
        if (!IsRedirect(answer.Status) || answer.Location is not { } to || !AppPagePath().IsMatch(PathOf(to.OriginalString)))
            throw new PushoverException(PushoverFailureKind.Refused,
                Flash(answer.Html) ?? $"Pushover did not create the application \"{name}\".");

        var appUrl = new Uri(_base, PathOf(to.OriginalString));
        Answer appPage;
        try
        {
            appPage = await SendAsync(HttpMethod.Get, appUrl.AbsolutePath.TrimStart('/'), jar, null, ct).ConfigureAwait(false);
        }
        catch (PushoverException e)
        {
            throw new PushoverException(e.Kind, $"Pushover created the application \"{name}\", but its page could not be read. Do not create it again: open it from the Pushover dashboard, https://pushover.net/, to read its token.", e);
        }
        var tokens = Parse(appPage.Html).QuerySelectorAll("input")
            .Select(i => i.GetAttribute("value") ?? "").Where(v => ApiToken().IsMatch(v)).Distinct().ToList();
        if (tokens.Count != 1)
            throw Unexpected($"Pushover created the application \"{name}\" but its page did not show one token. Open it from the Pushover dashboard, https://pushover.net/, to read the token.");
        return new PushoverApplication(name, appUrl, tokens[0]);
    }

    // ---------------------------------------------------------------- HTTP

    private sealed record Answer(HttpStatusCode Status, Uri? Location, string Html);

    private static Dictionary<string, string> Jar(PushoverSession session) => new(session.Cookies, StringComparer.Ordinal);

    private async Task<Answer> SignedInPageAsync(string path, Dictionary<string, string> jar, CancellationToken ct)
    {
        var page = await SendAsync(HttpMethod.Get, path, jar, null, ct).ConfigureAwait(false);
        if (IsRedirect(page.Status) && IsLoginPage(page.Location)) throw SignedOut();
        if (page.Status != HttpStatusCode.OK) throw Unexpected($"Pushover answered {(int)page.Status} for /{path}.");
        // Signed out, pushover.net shows / and /clients/desktop as public pages (200), not a redirect.
        if (IsSignedOutPage(page.Html)) throw SignedOut();
        return page;
    }

    /// <summary>What a failed change adds to its message: Pushover may have made it, so a second try could make it twice.</summary>
    private static string Unclear(string change) => $" It may have {change}: look on https://pushover.net/ before you try again.";

    private Task<Answer> PostFormAsync(IHtmlFormElement form, Dictionary<string, string> fields, Dictionary<string, string> jar, CancellationToken ct, string? whenLost = null) =>
        SendAsync(HttpMethod.Post, ActionOf(form), jar, new FormUrlEncodedContent(fields), ct, whenLost);

    /// <param name="whenLost">For a change: what to add to the message when no usable answer comes back, because it may have been made.</param>
    private async Task<Answer> SendAsync(HttpMethod method, string path, Dictionary<string, string> jar, HttpContent? content, CancellationToken ct, string? whenLost = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(_base, path)) { Content = content };
        request.Headers.TryAddWithoutValidation("User-Agent", s_userAgent);
        request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml");
        if (jar.Count > 0) request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", jar.Select(c => $"{c.Key}={c.Value}")));
        if (method == HttpMethod.Post) request.Headers.Referrer = new Uri(_base, path);

        HttpResponseMessage response = null!;
        try
        {
            if (_gate is null) response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            else await _gate(async token => response = await _http.SendAsync(request, token).ConfigureAwait(false), ct).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new PushoverException(PushoverFailureKind.Unexpected, "Pushover could not be reached." + whenLost, e);
        }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new PushoverException(PushoverFailureKind.Unexpected, "Pushover did not answer in time." + whenLost, e);
        }
        using (response)
        {
            // A gateway's or the site's own failure can come after the change was made.
            if (whenLost is not null && (int)response.StatusCode >= 500)
                throw new PushoverException(PushoverFailureKind.Unexpected, $"Pushover answered {(int)response.StatusCode}.{whenLost}");
            // A refusal or a rate limit: stop here, and never retry, so the server's address is not blocked.
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                throw new PushoverException(PushoverFailureKind.Blocked,
                    $"Pushover refused the request ({(int)response.StatusCode}). Nothing was retried; try again later.");
            if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
            {
                foreach (var cookie in cookies)
                {
                    var pair = cookie.Split(';', 2)[0];
                    var eq = pair.IndexOf('=');
                    if (eq <= 0) continue;
                    var cookieName = pair[..eq].Trim();
                    var cookieValue = pair[(eq + 1)..].Trim();
                    if (cookieValue.Length == 0 || cookie.Contains("max-age=0", StringComparison.OrdinalIgnoreCase) || Expired(cookie)) jar.Remove(cookieName);
                    else jar[cookieName] = cookieValue;
                }
            }
            var html = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return new Answer(response.StatusCode, response.Headers.Location, html);
        }
    }

    // ---------------------------------------------------------------- the pages

    private static readonly HtmlParser s_parser = new();

    private static IHtmlDocument Parse(string html) => s_parser.ParseDocument(html);

    /// <summary>The form on <paramref name="html"/> that posts to <paramref name="action"/>.</summary>
    private static IHtmlFormElement? Form(string html, string action) =>
        Parse(html).Forms.FirstOrDefault(f => PathOf(f.GetAttribute("action") ?? "") == action);

    /// <summary>A form that asks for a one-time code: one text field whose name says it is a code.</summary>
    private static (IHtmlFormElement Form, string CodeField)? CodeFormOf(string html)
    {
        foreach (var form in Parse(html).Forms)
        {
            var code = form.QuerySelectorAll("input")
                .Where(i => (i.GetAttribute("type") ?? "text").ToLowerInvariant() is "text" or "number" or "tel")
                .Select(i => i.GetAttribute("name") ?? "")
                .FirstOrDefault(n => CodeFieldName().IsMatch(n));
            if (code is not null) return (form, code);
        }
        return null;
    }

    /// <summary>The values the form sends as it stands: its hidden fields and its submit button.</summary>
    private static Dictionary<string, string> FieldsOf(IHtmlFormElement form)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var input in form.QuerySelectorAll("input"))
        {
            var name = input.GetAttribute("name");
            var type = (input.GetAttribute("type") ?? "text").ToLowerInvariant();
            if (string.IsNullOrEmpty(name) || type is not ("hidden" or "submit")) continue;
            fields.TryAdd(name, input.GetAttribute("value") ?? "");
        }
        return fields;
    }

    /// <summary>One text field of a multipart form, its name quoted as a browser quotes it.</summary>
    private static StringContent Part(string name, string value)
    {
        var part = new StringContent(value);
        part.Headers.ContentType = null;
        part.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = $"\"{name}\"" };
        return part;
    }

    private static string ActionOf(IHtmlFormElement form) => PathOf(form.GetAttribute("action") ?? "").TrimStart('/');

    /// <summary>The account's user key, shown on its dashboard: the one 30-character key in a text box.</summary>
    internal static string? UserKeyOf(string html)
    {
        var keys = Parse(html).QuerySelectorAll("input").Select(i => i.GetAttribute("value") ?? "")
            .Where(v => ApiToken().IsMatch(v)).Distinct().ToList();
        return keys.Count == 1 ? keys[0] : null;
    }

    /// <summary>
    /// A page shown to someone signed out: it offers a sign-in and no sign-out. Every signed-in page in the recording links
    /// to /logout; the sign-in page links to /login and holds its form.
    /// </summary>
    internal static bool IsSignedOutPage(string html)
    {
        var doc = Parse(html);
        var hrefs = doc.QuerySelectorAll("a[href]").Select(a => PathOf(a.GetAttribute("href")!)).ToList();
        var forms = doc.Forms.Select(f => PathOf(f.GetAttribute("action") ?? "")).ToList();
        var signOut = hrefs.Any(h => h.StartsWith("/logout", StringComparison.Ordinal)) || forms.Any(f => f.StartsWith("/logout", StringComparison.Ordinal));
        var signIn = hrefs.Any(h => h == "/login" || h.StartsWith("/login/", StringComparison.Ordinal)) || forms.Contains("/login/login");
        return signIn && !signOut;
    }

    /// <summary>The page's own message to the person (Rails' flash), if it shows one.</summary>
    private static string? Flash(string html)
    {
        var doc = Parse(html);
        var text = doc.QuerySelectorAll(".alert, .flash, .error, #error_explanation, .field_with_errors")
            .Select(e => Squash(e.TextContent)).Where(t => t.Length > 0).Select(t => t.TrimStart('×', ' ')).FirstOrDefault();
        return text is { Length: > 0 } ? (text.Length > 300 ? text[..300] : text) : null;
    }

    /// <summary>A Set-Cookie whose expires date has passed: a deletion.</summary>
    private static bool Expired(string setCookie)
    {
        var m = Regex.Match(setCookie, @";\s*expires=([^;]+)", RegexOptions.IgnoreCase);
        return m.Success && DateTimeOffset.TryParse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var at) && at <= DateTimeOffset.UtcNow;
    }

    private static bool IsRedirect(HttpStatusCode status) => (int)status is >= 300 and < 400;

    private static bool IsLoginPage(Uri? location) => location is not null && PathOf(location.OriginalString).StartsWith("/login", StringComparison.Ordinal);

    /// <summary>The path of an absolute or relative address, without its query.</summary>
    private static string PathOf(string href)
    {
        if (Uri.TryCreate(href, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https") return absolute.AbsolutePath;
        var path = href.Split('?', '#')[0];
        return path.StartsWith('/') ? path : "/" + path;
    }

    private static string Squash(string s) => Regex.Replace(s, @"\s+", " ").Trim();

    /// <summary>A status without the dashboard's link text, e.g. "Trial Period (Upgrade Now)" → "Trial Period".</summary>
    private static string Strip(string? status) => status is null ? "" : Regex.Replace(status, @"\s*\((Upgrade Now|Buy[^)]*)\)\s*$", "");

    private static PushoverException SignedOut() =>
        new(PushoverFailureKind.SignedOut, "The Pushover session has ended. Sign in to Pushover again.");

    private static PushoverException Unexpected(string message) => new(PushoverFailureKind.Unexpected, message);

    [GeneratedRegex("^[A-Za-z0-9]{30}$")]
    private static partial Regex ApiToken();

    [GeneratedRegex("^/apps/[a-z0-9]+-[A-Za-z0-9_-]+$")]
    private static partial Regex AppPagePath();

    [GeneratedRegex("^[A-Za-z0-9_-]{1,25}$")]
    private static partial Regex DeviceName();

    [GeneratedRegex("(two_?factor|twofa|2fa|otp|\\bcode\\]?$)", RegexOptions.IgnoreCase)]
    private static partial Regex CodeFieldName();
}
