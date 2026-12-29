using System.Net;
using System.Text;

namespace Multiplex.Sites.Pushover.Tests;

/// <summary>
/// A stand-in for pushover.net with the recorded shapes of its pages (#406) and invented values only: its sign-in, its
/// dashboard, the desktop device form and the new-application form. It checks each form's authenticity token and the
/// session cookie, as Rails does.
/// </summary>
public sealed class FakePushover : HttpMessageHandler
{
    public const string Email = "person@example.com";
    public const string Password = "correct horse";
    // Mixed case, as older accounts' keys and many tokens are.
    public const string UserKey = "uQwErTyuiopasdfghjklzxcvbnm123";
    public const string NewToken = "aZxcvbnmlkjhgfdsapoiuytrewq456";
    public const string TwoFactorCode = "123456";
    private const string Session = "signed-in-session";

    public bool TwoFactor { get; set; }
    public bool EmailVerified { get; set; } = true;
    public bool SessionEnded { get; set; }

    /// <summary>When set, the dashboard shows this key in place of the account's own.</summary>
    public string? ShownUserKey { get; set; }

    /// <summary>When set, the dashboard offers a sign-in link and no sign-out (a changed page), but still shows the key.</summary>
    public bool DashboardWithoutLogout { get; set; }

    /// <summary>When set, every request is answered with this status (a block or a rate limit).</summary>
    public HttpStatusCode? Block { get; set; }

    /// <summary>What a request to a path that starts so ends with instead of an answer, e.g. a lost connection.</summary>
    public (string Path, Exception Error)? Failure { get; set; }

    /// <summary>The status that a request to a path that starts so is answered with.</summary>
    public (string Path, HttpStatusCode Status)? Refusal { get; set; }

    public List<string> TakenDeviceNames { get; } = [];
    public List<(HttpMethod Method, string Path, string Body)> Requests { get; } = [];
    public List<string> Devices { get; } = ["Pixel11"];
    public List<(string Name, string Slug)> Apps { get; } = [];

    private int _formToken;
    private string _expectedToken = "";

    public HttpClient Client() => new(this) { BaseAddress = new Uri("https://pushover.test/") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        var path = request.RequestUri!.AbsolutePath;
        Requests.Add((request.Method, path, body));
        if (Failure is { } failure && path.StartsWith(failure.Path, StringComparison.Ordinal)) throw failure.Error;
        if (Refusal is { } refusal && path.StartsWith(refusal.Path, StringComparison.Ordinal)) return Page("<p>refused</p>", status: refusal.Status);
        if (Block is { } blocked) return Page("<p>blocked</p>", status: blocked);
        var cookie = request.Headers.TryGetValues("Cookie", out var c) ? string.Join(";", c) : "";
        var signedIn = cookie.Contains("ps7=" + Session) && !SessionEnded;

        if (request.Method == HttpMethod.Get && path == "/login") return Page(LoginPage(), "ps7=anonymous");
        if (request.Method == HttpMethod.Post && path == "/login/login")
        {
            if (!HasToken(body)) return Page("<p>bad token</p>", status: HttpStatusCode.UnprocessableEntity);
            if (!body.Contains("user%5Bemail%5D=person%40example.com") || !body.Contains("user%5Bpassword%5D=correct+horse"))
                return Page(LoginPage("<div class=\"alert alert-error\">Invalid e-mail address or password</div>"));
            if (TwoFactor) return Page(CodePage(), "ps7=half-signed-in");
            return SignedInRedirect();
        }
        if (request.Method == HttpMethod.Post && path == "/login/twofa")
        {
            if (!cookie.Contains("ps7=half-signed-in") || !HasToken(body)) return Page("<p>no</p>", status: HttpStatusCode.Forbidden);
            return body.Contains("user%5Btwofa%5D=" + TwoFactorCode) ? SignedInRedirect() : Page(CodePage("<div class=\"alert\">Invalid code</div>"));
        }

        // Signed out, the real site shows / and /clients/desktop as public pages; the rest redirect to sign in.
        if (!signedIn && path is "/" or "/clients/desktop") return Page(PublicPage());
        if (!signedIn) return Redirect("https://pushover.test/login");

        if (request.Method == HttpMethod.Get && path == "/") return Page(Dashboard());
        if (request.Method == HttpMethod.Get && path == "/clients/desktop") return Page(DesktopPage());
        if (request.Method == HttpMethod.Post && path == "/devices/register_browser")
        {
            var name = WebUtility.UrlDecode(body.Split('&').First(p => p.StartsWith("device%5Bname%5D=")).Split('=')[1]);
            if (!HasToken(body) || TakenDeviceNames.Contains(name))
                return Page(DesktopPage("<div class=\"alert alert-error\">Name has already been taken</div>"));
            Devices.Add(name);
            return Redirect("https://pushover.test/desktop_login/onetimelinkforthedevice0000000000000000");
        }
        if (request.Method == HttpMethod.Get && path == "/apps/build") return Page(EmailVerified ? BuildPage() : Dashboard("Please confirm your e-mail address before creating an application, in case we need to contact you about it. Thanks."));
        if (request.Method == HttpMethod.Post && path == "/apps/create")
        {
            if (!HasToken(body) || !body.Contains("name=\"application[terms_of_service]\"\r\n\r\n1")) return Page(BuildPage("<div id=\"error_explanation\">You must agree to the Terms of Service</div>"));
            var name = Between(body, "name=\"application[name]\"\r\n\r\n", "\r\n");
            var slug = "abc123-" + name.ToLowerInvariant();
            Apps.Add((name, slug));
            return Redirect($"https://pushover.test/apps/{slug}");
        }
        if (request.Method == HttpMethod.Get && path.StartsWith("/apps/", StringComparison.Ordinal) && Apps.Any(a => "/apps/" + a.Slug == path))
            return Page($"""<div class="alert alert-success">Your application has been created</div><h3>API Token</h3><input type="text" value="{NewToken}" readonly>""");
        return Page("<p>not found</p>", status: HttpStatusCode.NotFound);
    }

    private bool HasToken(string body) => body.Contains(_expectedToken) || body.Contains(Uri.EscapeDataString(_expectedToken));

    private string NewFormToken() => _expectedToken = $"tok{++_formToken}+/=";

    private string Hidden() => $"""<input name="utf8" type="hidden" value="&#x2713;" /><input type="hidden" name="authenticity_token" value="{NewFormToken()}" />""";

    private const string SignedInNav = """<a href="/settings">Settings</a><a href="/logout">Logout</a>""";

    private static string PublicPage() => """<a href="/signup">Signup</a><a href="/login">Login</a><h1>Simple Notifications</h1>""";

    private string LoginPage(string flash = "") => $"""
        {flash}<form class="form-horizontal" id="new_user" action="/login/login" accept-charset="UTF-8" method="post">{Hidden()}
        <input type="email" name="user[email]" id="user_email" /><input type="password" name="user[password]" id="user_password" />
        <input type="submit" name="commit" value="Login" /></form>
        """;

    private string CodePage(string flash = "") => $"""
        {flash}<form action="/login/twofa" method="post">{Hidden()}<input type="text" name="user[twofa]" /><input type="submit" name="commit" value="Verify" /></form>
        """;

    private string DesktopPage(string flash = "") => $"""
        {SignedInNav}{flash}<form class="form-horizontal" id="new_device" action="/devices/register_browser" accept-charset="UTF-8" method="post">{Hidden()}
        <input type="text" name="device[name]" id="device_name" /><input type="submit" name="commit" value="Register Web Browser" /></form>
        """;

    private string BuildPage(string flash = "") => $"""
        {SignedInNav}{flash}<form class="form-horizontal" id="new_application" enctype="multipart/form-data" action="/apps/create" accept-charset="UTF-8" method="post">{Hidden()}
        <input type="text" name="application[name]" /><input type="text" name="application[description]" /><input type="text" name="application[url]" />
        <input type="file" name="application[icon]" /><input type="hidden" name="application[terms_of_service]" value="0" />
        <input type="checkbox" name="application[terms_of_service]" value="1" /><input type="submit" name="commit" value="Create Application" /></form>
        """;

    private string Dashboard(string flash = "") => $"""
        {(DashboardWithoutLogout ? "<a href=\"/login\">Switch account</a>" : SignedInNav)}<div class="alert">{flash}</div>
        <h3>Your User Key</h3><input type="text" value="{ShownUserKey ?? UserKey}" readonly><input type="text" value="alias12345@pomail.net" readonly>
        <table><tr><th></th><th>Name</th><th>Status</th><th>Client</th><th>Last Seen</th></tr>
        {string.Concat(Devices.Select(d => $"<tr><td></td><td><a href=\"/devices/edit/{d}\">{d}</a></td><td>Trial Period <a href=\"/licensing\">(Upgrade Now)</a></td><td>Pushover for Android 5.0.12</td><td>6 days ago</td></tr>"))}
        </table>
        <a href="/apps">Integrations</a><a href="/apps/build">Create an Application/API Token</a>
        {string.Concat(Apps.Select(a => $"<a href=\"/apps/{a.Slug}\">{a.Name}</a>"))}
        """;

    private static HttpResponseMessage SignedInRedirect()
    {
        var r = Redirect("https://pushover.test/");
        r.Headers.Add("Set-Cookie", $"ps7={Session}; path=/; secure; HttpOnly");
        r.Headers.Add("Set-Cookie", "logged_in=1; path=/");
        return r;
    }

    private static HttpResponseMessage Redirect(string to) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(to) }, Content = new StringContent("") };

    private static HttpResponseMessage Page(string html, string? setCookie = null, HttpStatusCode status = HttpStatusCode.OK)
    {
        var r = new HttpResponseMessage(status) { Content = new StringContent($"<html><body>{html}</body></html>", Encoding.UTF8, "text/html") };
        if (setCookie is not null) r.Headers.Add("Set-Cookie", setCookie + "; path=/");
        return r;
    }

    private static string Between(string s, string start, string end)
    {
        var i = s.IndexOf(start, StringComparison.Ordinal) + start.Length;
        return s[i..s.IndexOf(end, i, StringComparison.Ordinal)];
    }
}
