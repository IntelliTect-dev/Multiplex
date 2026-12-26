using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Multiplex.Hosting;
using Multiplex.Sites.Google.Web;

namespace Multiplex.Agents.Gemini;

/// <summary>
/// The custom-app half of gemini.google.com's own web API, as the 2026-12-09 recording showed it (#316): lists the person's
/// custom apps, adds one with a name, links it to its MCP server, and deletes one. It never sends a chat.
/// </summary>
/// <remarks>
/// Adding an app takes the steps Gemini's Developer Mode takes: <see cref="StartLinkAsync"/> has Gemini register with the MCP
/// server and reads Google's notice; once the person agreed to it, <see cref="AgreeAsync"/> tells Google; the person signs in
/// at the link's authorize address; <see cref="FinishLinkAsync"/> completes it from the address the MCP server sends them back
/// to; <see cref="CreateAppAsync"/> saves the app. Every call is plain HTTPS with the person's own Google cookies, and the
/// cookies go only to google.com hosts. A bot check is reported as <see cref="GeminiFailure.Blocked"/>, never retried.
/// </remarks>
public sealed class GeminiAgentClient(HttpClient http, GeminiPageTokens pages, TimeProvider time, GeminiSession session, Action<string, int>? onStep = null)
{
    public const string WebOrigin = "https://gemini.google.com";
    public const string AccountOrigin = "https://myaccount.google.com";

    /// <summary>Where an MCP server sends the person back to, followed by the link's service id.</summary>
    public const string RedirectPrefix = "https://oauth-redirect.googleusercontent.com/r/";

    /// <summary>The start of the service id Google gives a custom app's link.</summary>
    public const string ServiceIdPrefix = "user_bound_custom-mcp-";

    private const string Site = "Gemini";
    private const string LinkingService = "https://accountlinking-pa.clients6.google.com/$rpc/google.internal.identity.accountlinking.v1.AccountLinkingService/";

    // Not a secret: the browser key in Gemini's own public script, which names the calling web app. It grants nothing.
    private const string WebKey = "AIzaSyAJ0m8lgG" + "_uVdUDWn6EOO1rIJ2d0S1uNTY";

    /// <summary>An honest user agent, as Multiplex's other clients send: Chrome's form, then this client's name and link.</summary>
    public static string UserAgent { get; } =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36 "
        + "(compatible; Multiplex-GeminiAgent/1.0; +https://github.com/IntelliTect-dev/Multiplex)";

    private static readonly object?[] Provider = ["user_bound_provider", 2100854645, null, null, 3];

    /// <summary>The Google account the calls act as.</summary>
    public string Email => session.Email;

    /// <summary>The handler every host uses: a redirect is an answer to read, and each request carries its own Cookie header.</summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        UseCookies = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    };

    /// <summary>The person's custom apps (<c>SFvMZb</c>); none when they have none.</summary>
    public async Task<IReadOnlyList<GeminiApp>> ListAppsAsync(CancellationToken ct = default)
    {
        using var answer = await CallAsync("SFvMZb", new object?[] { 100, null, 0, 0 }, ct).ConfigureAwait(false);
        return [.. answer.RootElement.Items(0).Select(App).OfType<GeminiApp>()];
    }

    /// <summary>
    /// Starts linking the MCP server at <paramref name="mcpUrl"/>: Gemini registers with it (<c>DGBTId</c>), Google makes the
    /// sign-in address (<c>StartLinkingSession</c>), and the notice the person must agree to is read. Nothing is added yet.
    /// </summary>
    public async Task<GeminiLink> StartLinkAsync(string mcpUrl, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mcpUrl);
        string serviceId;
        string[] scopes;
        long seconds, nanos;
        using (var initiated = await CallAsync("DGBTId", new object?[] { mcpUrl }, ct).ConfigureAwait(false))
        {
            var root = initiated.RootElement;
            serviceId = root.Raw(1) ?? "";
            scopes = [.. root.Items(2).Select(s => s.ValueKind == JsonValueKind.String ? s.GetString()! : "").Where(s => s.Length > 0)];
            seconds = root.Long(3, 0) ?? 0;
            // The page passes the time on in milliseconds.
            nanos = (root.Long(3, 1) ?? 0) / 1_000_000 * 1_000_000;
            if (!IsServiceId(serviceId) || scopes.Length == 0 || seconds == 0) throw Changed("the start of a custom app's sign-in");
        }

        var returnUrl = $"{WebOrigin}/devmode?custom_mcp_action=auth_complete&mcp_url={Uri.EscapeDataString(mcpUrl)}&gal_service_id={serviceId}";
        string authorizeUrl;
        Uri noticeUrl;
        using (var started = await LinkingAsync("StartLinkingSession", new object?[]
        {
            Provider, serviceId, null, new[] { 1 }, scopes, returnUrl, null, null, 29, null, null, null, null, null, null, null,
            new object?[] { null, new[] { 2 } }, new[] { seconds, nanos }, new[] { mcpUrl },
        }, ct).ConfigureAwait(false))
        {
            var root = started.RootElement;
            authorizeUrl = root.Raw(0, 0) ?? throw Changed("the link's sign-in address");
            noticeUrl = root.Items(6, 0).Select(i => i.Raw(1))
                .Select(u => Uri.TryCreate(u, UriKind.Absolute, out var url) ? url : null)
                .FirstOrDefault(u => u is not null && u.GetLeftPart(UriPartial.Authority) == AccountOrigin
                    && u.AbsolutePath.EndsWith("/accountlinking/usage/notice", StringComparison.Ordinal)) ?? throw Changed("the link's notice");
        }
        var sessionKey = QueryValue(noticeUrl.Query, "session_key") ?? throw Changed("the link's notice");
        if (session.AccountCookie is not { } accountCookie) throw SignedOut();
        var html = await SendAsync("notice", HttpMethod.Get,
            new Uri(noticeUrl.AbsoluteUri + $"&result_channel=5&origin={Uri.EscapeDataString(WebOrigin)}&color_scheme=light"),
            accountCookie, null, WebOrigin, ct).ConfigureAwait(false);
        return new GeminiLink(mcpUrl, serviceId, scopes, seconds, nanos, authorizeUrl, GeminiNoticePage.Read(html, sessionKey));
    }

    /// <summary>
    /// Tells Google that the person agreed to <paramref name="link"/>'s notice (<c>DNLOOe</c>), as the notice's own button does.
    /// Call it only when the person was shown the notice and pressed that button.
    /// </summary>
    public async Task AgreeAsync(GeminiLink link, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        var n = link.Notice;
        if (session.AccountCookie is not { } accountCookie) throw SignedOut();
        var arguments = JsonSerializer.Serialize(new object?[]
        {
            new object?[] { null, n.SessionKey }, n.LinkToken,
            new object?[] { n.ConsentToken, n.ShownTexts, null, n.AppName, new object?[] { n.Permissions }, Array.Empty<object>() },
            1, new object?[] { null, null, null, 2, 1, 3 },
        }, Json);
        var url = $"{AccountOrigin}/u/0/_/AccountLinkingViewWireframeUi/data/batchexecute?rpcids=DNLOOe&source-path=%2Fu%2F0%2Faccountlinking%2Fusage%2Fnotice"
                  + Query(new PageTokens(n.At, n.FSid, n.Bl)) + "&soc-app=1&soc-platform=1&soc-device=1&rt=c";
        var body = await SendAsync("DNLOOe", HttpMethod.Post, new Uri(url), accountCookie, Form(BatchExecute.Body("DNLOOe", arguments, n.At)), AccountOrigin, ct)
            .ConfigureAwait(false);
        using var _ = Payload(body, "DNLOOe");
    }

    /// <summary>
    /// Whether <paramref name="returnedTo"/> is where an MCP server sends a person back to for a Gemini custom app, and which
    /// link and state it is for.
    /// </summary>
    public static bool IsReturn(Uri returnedTo, out string serviceId, out string state)
    {
        (serviceId, state) = ("", "");
        ArgumentNullException.ThrowIfNull(returnedTo);
        if (!returnedTo.IsAbsoluteUri || !returnedTo.GetLeftPart(UriPartial.Path).StartsWith(RedirectPrefix + ServiceIdPrefix, StringComparison.Ordinal)) return false;
        serviceId = returnedTo.GetLeftPart(UriPartial.Path)[RedirectPrefix.Length..];
        state = QueryValue(returnedTo.Query, "state") ?? "";
        return IsServiceId(serviceId) && state.Length > 0;
    }

    /// <summary>
    /// Completes the link from the address the MCP server sent the person back to: Google's redirect page turns the code into
    /// its own state, and <c>FinishOAuth</c> redeems it.
    /// </summary>
    public async Task FinishLinkAsync(GeminiLink link, Uri returnedTo, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (!IsReturn(returnedTo, out var serviceId, out _) || serviceId != link.ServiceId)
            throw new ArgumentException("Not this link's return address.", nameof(returnedTo));
        // No cookies: the browser sends none to this host either.
        var location = await RedirectOfAsync(returnedTo, ct).ConfigureAwait(false);
        var redirectState = location is not null && location.GetLeftPart(UriPartial.Authority) == WebOrigin
            ? QueryValue(location.Fragment.TrimStart('#'), "redirect_state") : null;
        if (redirectState is null) throw Changed("the end of the link's sign-in");
        using var finished = await LinkingAsync("FinishOAuth", new object?[]
        {
            Provider, link.ServiceId, null, redirectState, link.Notice.LinkToken, new[] { link.Seconds, link.Nanos },
        }, ct).ConfigureAwait(false);
        if (finished.RootElement.Raw(0, 0) != link.ServiceId || finished.RootElement.At(0, 1) is null)
            throw new GeminiException(GeminiFailure.Failed, "Google did not link the app.");
    }

    /// <summary>
    /// Saves the linked app under <paramref name="name"/>: Gemini reads the server's tools (<c>zNDWgf</c>), then the app is
    /// created (<c>wZoKRb</c>).
    /// </summary>
    public async Task<GeminiApp> CreateAppAsync(GeminiLink link, string name, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        using (await CallAsync("zNDWgf", new object?[] { link.McpUrl, link.ServiceId }, ct).ConfigureAwait(false))
        {
        }
        using var created = await CallAsync("wZoKRb", new object?[] { new object?[] { null, link.McpUrl, name } }, ct).ConfigureAwait(false);
        return App(created.RootElement.At(0) ?? default) ?? throw Changed("the new app");
    }

    /// <summary>Deletes a custom app and its link (<c>CXdTEd</c>), as Customize, Connectors, Delete does.</summary>
    public async Task DeleteAppAsync(string appId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appId);
        using var _ = await CallAsync("CXdTEd", new object?[] { appId }, ct).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- the calls

    // Google's pages write their JSON without escaping anything a form body can carry.
    private static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static GeminiApp? App(JsonElement app) =>
        app.Raw(0) is { Length: > 0 } id && app.Raw(1) is { Length: > 0 } url ? new(id, url, app.Raw(2) ?? "", app.Raw(10)) : null;

    private async Task<JsonDocument> CallAsync(string rpc, object?[] arguments, CancellationToken ct)
    {
        var tokens = await TokensAsync(ct).ConfigureAwait(false);
        var url = $"{WebOrigin}/_/BardChatUi/data/batchexecute?rpcids={rpc}&source-path=%2Fdevmode{Query(tokens)}&rt=c";
        try
        {
            return Payload(await SendAsync(rpc, HttpMethod.Post, new Uri(url), session.Cookie,
                Form(BatchExecute.Body(rpc, JsonSerializer.Serialize(arguments, Json), tokens.At)), WebOrigin, ct).ConfigureAwait(false), rpc);
        }
        catch (GeminiException)
        {
            // The page's tokens may be what was refused: the next call reads them again.
            pages.Forget(session);
            throw;
        }
    }

    private async Task<PageTokens> TokensAsync(CancellationToken ct)
    {
        if (pages.Find(session, time.GetUtcNow()) is { } kept) return kept;
        var html = await SendAsync("page", HttpMethod.Get, new Uri(WebOrigin + "/app"), session.Cookie, null, null, ct).ConfigureAwait(false);
        var tokens = PageTokens.Read(html);
        // Signed out, Gemini still answers with its page, but without the token its calls need or the account's email.
        if (tokens.At is null || !html.Contains(session.Email, StringComparison.OrdinalIgnoreCase)) throw SignedOut();
        pages.Keep(session, tokens, time.GetUtcNow());
        return tokens;
    }

    private async Task<JsonDocument> LinkingAsync(string method, object?[] arguments, CancellationToken ct)
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(arguments, Json)));
        content.Headers.TryAddWithoutValidation("Content-Type", "application/json+protobuf");
        var body = await SendAsync(method, HttpMethod.Post, new Uri(LinkingService + method), session.Cookie, content, WebOrigin, ct, api: true).ConfigureAwait(false);
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw Changed("the answer to " + method);
        }
    }

    private async Task<Uri?> RedirectOfAsync(Uri url, CancellationToken ct)
    {
        using var response = await RawAsync("redirect", HttpMethod.Get, url, null, null, null, false, ct).ConfigureAwait(false);
        return (int)response.StatusCode is >= 300 and < 400 ? response.Headers.Location : null;
    }

    private async Task<string> SendAsync(string step, HttpMethod method, Uri url, string cookie, HttpContent? content, string? origin,
        CancellationToken ct, bool api = false)
    {
        using var response = await RawAsync(step, method, url, cookie, content, origin, api, ct).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        var location = response.Headers.Location is { } to ? new Uri(url, to) : null;
        if (location?.AbsolutePath.StartsWith("/sorry/", StringComparison.OrdinalIgnoreCase) == true || status == 429)
            throw new GeminiException(GeminiFailure.Blocked, "Google asked for a check that only a person can answer, or had too many requests.");
        if (status == 401 || location?.Host.Equals("accounts.google.com", StringComparison.OrdinalIgnoreCase) == true) throw SignedOut();
        switch (status)
        {
            case >= 200 and < 300:
                break;
            case 400 or 403:
                throw new GeminiException(GeminiFailure.Refused, $"Google refused the request ({status}).");
            case >= 300 and < 400:
                throw Changed("the page for " + step);
            default:
                throw new GeminiException(GeminiFailure.Failed, $"Google could not do it ({status}).");
        }
        try
        {
            return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new GeminiException(GeminiFailure.Failed, "Google's answer stopped before its end.", e);
        }
    }

    private async Task<HttpResponseMessage> RawAsync(string step, HttpMethod method, Uri url, string? cookie, HttpContent? content, string? origin,
        bool api, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation("Accept", method == HttpMethod.Get ? "text/html,*/*" : "*/*");
        request.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
        if (origin is not null)
        {
            request.Headers.TryAddWithoutValidation("Referer", origin + "/");
            if (method == HttpMethod.Post) request.Headers.TryAddWithoutValidation("Origin", origin);
        }
        // The person's cookies go to Google's own hosts and nowhere else.
        if (cookie is not null && url.Scheme == Uri.UriSchemeHttps && url.Host.EndsWith(".google.com", StringComparison.OrdinalIgnoreCase))
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        if (api)
        {
            request.Headers.TryAddWithoutValidation("Authorization", GoogleCookies.Authorization(session.Cookie, WebOrigin, time.GetUtcNow()) ?? throw SignedOut());
            request.Headers.TryAddWithoutValidation("x-goog-api-key", WebKey);
            request.Headers.TryAddWithoutValidation("x-goog-authuser", "0");
            request.Headers.TryAddWithoutValidation("x-user-agent", "grpc-web-javascript/0.1");
        }
        else if (method == HttpMethod.Post)
        {
            request.Headers.TryAddWithoutValidation("x-same-domain", "1");
        }
        try
        {
            var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            // Each call's name and status for the caller's log. No address, id or value.
            onStep?.Invoke(step, (int)response.StatusCode);
            return response;
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            onStep?.Invoke(step, 0);
            throw new GeminiException(GeminiFailure.Failed, "Google could not be reached, or did not answer in time.", e);
        }
    }

    private static JsonDocument Payload(string body, string rpc)
    {
        try
        {
            return BatchExecute.Payload(body, rpc, Site);
        }
        catch (SiteRpcException e)
        {
            throw new GeminiException(GeminiFailure.Refused, $"Gemini refused the {rpc} call{(e.ErrorCode is { } code ? $" (error {code})" : "")}.", e);
        }
        catch (SiteLayoutChangedException e)
        {
            throw new GeminiException(GeminiFailure.Changed, "Gemini's answer was not the expected one.", e);
        }
    }

    private static StringContent Form(string body) => new(body, Encoding.UTF8, "application/x-www-form-urlencoded");

    private static string Query(PageTokens tokens) =>
        (tokens.Bl is null ? "" : "&bl=" + Uri.EscapeDataString(tokens.Bl)) + (tokens.FSid is null ? "" : "&f.sid=" + Uri.EscapeDataString(tokens.FSid)) + "&hl=en";

    private static bool IsServiceId(string value) =>
        value.StartsWith(ServiceIdPrefix, StringComparison.Ordinal) && value.Length is > 22 and <= 200 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>One value of a query or fragment, decoded; null when it is not there.</summary>
    private static string? QueryValue(string query, string name) =>
        query.TrimStart('?').Split('&').Where(p => p.StartsWith(name + "=", StringComparison.Ordinal) && p.Length > name.Length + 1)
            .Select(p => Uri.UnescapeDataString(p[(name.Length + 1)..])).FirstOrDefault();

    private static GeminiException SignedOut() => new(GeminiFailure.SignedOut, "Google does not show the saved sign-in as signed in.");

    private static GeminiException Changed(string what) => new(GeminiFailure.Changed, $"Google's site did not return {what} as expected.");
}

/// <summary>
/// The tokens of Gemini's page, kept 10 minutes per session, so a run of calls reads the page (almost 1 MB) once. A cache
/// only: another instance reads the page itself.
/// </summary>
public sealed class GeminiPageTokens
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, (string Cookie, PageTokens Tokens, DateTimeOffset Until)> _kept = new(StringComparer.Ordinal);

    internal PageTokens? Find(GeminiSession session, DateTimeOffset now) =>
        _kept.TryGetValue(session.Email, out var kept) && kept.Cookie == session.Cookie && kept.Until > now ? kept.Tokens : null;

    internal void Keep(GeminiSession session, PageTokens tokens, DateTimeOffset now) => _kept[session.Email] = (session.Cookie, tokens, now + Lifetime);

    internal void Forget(GeminiSession session) => _kept.TryRemove(session.Email, out _);
}
