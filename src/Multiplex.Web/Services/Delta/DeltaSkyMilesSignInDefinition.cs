using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Multiplex.Sites.Delta;
using Multiplex.Sites.Delta.SkyMiles;
using PuppeteerSharp;

namespace Multiplex.Web.Services.Delta;

/// <summary>
/// How Delta's sign-in looks to the generic connect machinery, for the signed-in Delta SkyMiles connector (#343), from
/// the recordings of 2026-12-20. The person signs in on Delta's own page, shown live (PingFederate at
/// <c>signin.delta.com</c>, with Delta's own PingOne Protect page script); the password goes to Delta through this
/// server. Signed in means: a <c>www.delta.com</c> page holds Delta's signed-in cookie, and Delta's own account call,
/// made from the page, names a SkyMiles number. The capture keeps the cookies each Delta host gets and the bearer tokens
/// Delta's pages obtained or sent while this browser watched. Delta's session lasts about 30 minutes; there is no
/// keep-alive in this version, so after that the person signs in again.
/// </summary>
public sealed class DeltaSkyMilesSignInDefinition(ILogger<DeltaSkyMilesSignInDefinition>? log = null) : ISiteSignInDefinition
{
    internal const string Origin = "https://www.delta.com";
    internal const string ShopHost = "offer-api-prd.delta.com";

    /// <summary>Delta's site and its sign-in host, nothing else.</summary>
    public static readonly IReadOnlyList<string> AllowedHosts = ["www.delta.com", "delta.com", "signin.delta.com"];

    /// <summary>Cookies Delta sets only once someone is signed in (recorded 2026-12-20).</summary>
    internal static readonly IReadOnlyList<string> SignedInCookies = ["isin", "xssidsec"];

    /// <summary>Which Delta host each sign-in client's token is for (the client ids Delta's own pages use).</summary>
    internal static readonly IReadOnlyDictionary<string, string> ClientHosts = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["deltacom"] = "www.delta.com",
        ["xz3hnwb67dvpC42ysjma8ulR"] = ShopHost,
    };

    /// <summary>How often, at most, the sign-in poll asks Delta's account call while the person is still signing in.</summary>
    internal static readonly TimeSpan AccountPollInterval = TimeSpan.FromSeconds(10);

    private static readonly ConditionalWeakTable<IPage, PageWatch> s_watches = new();

    public string Slug => DeltaServiceRegistration.SkyMilesSlug;

    public string DisplayName => DeltaServiceRegistration.SkyMilesDisplayName;

    public Uri SignInStartUrl { get; } = new(Origin + "/flightsearch/book-a-flight");

    public Uri RefreshUrl { get; } = new(Origin + "/flightsearch/book-a-flight");

    public IReadOnlyCollection<string> AllowedNavigationHosts => AllowedHosts;

    public string? SignInHint =>
        "Choose Log In on Delta's page and sign in with your SkyMiles number or username. The password you type passes "
        + "through this server on its way to Delta. Delta ends the session after about 30 minutes; after that, reconnect to sign in again.";

    public async Task<SiteAccount?> TryGetSignedInAccountAsync(IPage page, CancellationToken ct)
    {
        var watch = Watch(page);
        if (!IsDeltaPage(page.Url)) return null;
        if (!HasSignedInCookie(await page.GetCookiesAsync(Origin + "/").ConfigureAwait(false))) return null;
        var now = DateTimeOffset.UtcNow;
        if (watch.LastAccountCheck is { } last && now - last < AccountPollInterval) return null;
        watch.LastAccountCheck = now;
        var signedIn = Account(await FetchDashboardAsync(page).ConfigureAwait(false));
        if (signedIn is not null && watch.Account is { } seen && seen != signedIn.AccountId) watch.Tokens.Clear();
        if (signedIn is not null) watch.Account = signedIn.AccountId;
        return signedIn;
    }

    /// <summary>
    /// A positive signed-out signal: Delta's sign-in form, loaded and showing its password box; or a loaded
    /// www.delta.com page whose own account call Delta answers as not signed in (401, or <c>loggedIn: false</c>), which
    /// is what an expired session looks like on the public page the renewal loads.
    /// </summary>
    public async Task<bool> IsSignedOutAsync(IPage page)
    {
        if (IsDeltaPage(page.Url) && !IsSignInPage(page.Url))
        {
            try
            {
                if (!await page.EvaluateFunctionAsync<bool>("() => document.readyState === 'complete'").ConfigureAwait(false)) return false;
            }
            catch (PuppeteerException)
            {
                return false;
            }
            var watch = Watch(page);
            var now = DateTimeOffset.UtcNow;
            if (watch.LastSignedOutCheck is { } last && now - last < AccountPollInterval) return false;
            watch.LastSignedOutCheck = now;
            var says = DashboardSaysSignedOut(await FetchDashboardRawAsync(page).ConfigureAwait(false));
            (var confirmed, watch.FirstSignedOut) = ConfirmSignedOut(watch.FirstSignedOut, now, says);
            return confirmed;
        }
        if (!IsSignInPage(page.Url)) return false;
        try
        {
            return await page.EvaluateFunctionAsync<bool>(
                "() => document.readyState === 'complete' && !!document.querySelector('input[type=password]')").ConfigureAwait(false);
        }
        catch (PuppeteerException)
        {
            return false;
        }
    }

    public async Task<string> CaptureSnapshotAsync(IPage page, CancellationToken ct)
    {
        var watch = Watch(page);
        var account = Account(await FetchDashboardAsync(page).ConfigureAwait(false))
                      ?? throw new InvalidOperationException("Delta did not say which SkyMiles account is signed in.");
        // Tokens seen while another account was signed in on this page are not this account's.
        if (watch.Account is { } seen && seen != account.AccountId) watch.Tokens.Clear();
        watch.Account = account.AccountId;
        if (watch.Tokens.IsEmpty)
        {
            // The page got its tokens before this browser watched (a renewal): load it once more while watching.
            try
            {
                await page.ReloadAsync(30_000, [WaitUntilNavigation.Networkidle2])
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log?.LogWarning("Reloading Delta's page to see its sign-in token failed ({Error}); keeping the cookies only.", ex.GetType().Name);
            }
        }
        var cookies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in new[] { "www.delta.com", ShopHost })
        {
            var jar = await page.GetCookiesAsync($"https://{host}/").ConfigureAwait(false);
            var kept = jar.Where(c => !IsBotManagerCookie(c.Name)).ToList();
            if (kept.Count > 0) cookies[host] = string.Join("; ", kept.Select(c => $"{c.Name}={c.Value}"));
        }
        if (!HasSignedInCookie(await page.GetCookiesAsync(Origin + "/").ConfigureAwait(false)))
            throw new InvalidOperationException("Delta's signed-in cookie disappeared before it could be kept.");
        return new DeltaSession(account.AccountId, cookies, new Dictionary<string, string>(watch.Tokens, StringComparer.OrdinalIgnoreCase),
            DateTimeOffset.UtcNow).ToJson();
    }

    /// <summary>The account in an account-dashboard answer, or null when it is not a signed-in one.</summary>
    internal static SiteAccount? Account(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var account = DeltaSkyMilesClient.ParseAccount(doc.RootElement);
            var name = string.Join(" ", new[] { account.FirstName, account.LastName }.Where(n => !string.IsNullOrWhiteSpace(n)));
            return new SiteAccount(DeltaServiceRegistration.SkyMilesSlug, account.Number, [], name.Length > 0 ? name : "SkyMiles " + account.Number);
        }
        catch (Exception ex) when (ex is JsonException or DeltaException)
        {
            return null;
        }
    }

    /// <summary>
    /// A "not signed in" answer counts only when it is seen again at least <see cref="AccountPollInterval"/> after the
    /// first: on a freshly loaded page, Delta's page worker may not yet add the sign-in to the account call, and a
    /// signed-out verdict revokes the account. A signed-in answer in between starts over.
    /// </summary>
    internal static (bool SignedOut, DateTimeOffset? FirstSeen) ConfirmSignedOut(DateTimeOffset? firstSeen, DateTimeOffset now, bool saysSignedOut) =>
        !saysSignedOut ? (false, null)
        : firstSeen is { } first && now - first >= AccountPollInterval ? (true, first)
        : (false, firstSeen ?? now);

    /// <summary>Delta's own account call says nobody is signed in: 401, or an answer with <c>loggedIn: false</c>.</summary>
    internal static bool DashboardSaysSignedOut((int Status, string? Body) answer)
    {
        if (answer.Status == 401) return true;
        if (answer.Status != 200 || string.IsNullOrEmpty(answer.Body)) return false;
        try
        {
            using var doc = JsonDocument.Parse(answer.Body);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("loggedIn", out var v)
                   && (v.ValueKind == JsonValueKind.False || (v.ValueKind == JsonValueKind.String && v.GetString() == "false"));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool IsDeltaPage(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Equals("www.delta.com", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSignInPage(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Host.Equals("signin.delta.com", StringComparison.OrdinalIgnoreCase)
            || (uri.Host.Equals("www.delta.com", StringComparison.OrdinalIgnoreCase)
                && uri.AbsolutePath.StartsWith("/login", StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Akamai Bot Manager's own cookies (<c>_abck</c>, <c>bm_*</c>, <c>ak_bmsc</c>). They are proof the browser passed
    /// Delta's bot shield; replaying them from the server would carry the browser's pass to a call it never made, so
    /// they are never kept. Calls go out as this server, and the shield decides about them on their own.
    /// </summary>
    internal static bool IsBotManagerCookie(string name) =>
        name == "_abck" || name == "ak_bmsc" || name.StartsWith("bm_", StringComparison.Ordinal);

    internal static bool HasSignedInCookie(IEnumerable<CookieParam> cookies) =>
        cookies.Any(c => SignedInCookies.Contains(c.Name) && !string.IsNullOrEmpty(c.Value));

    /// <summary>
    /// The Delta host a token is for: by the sign-in client that minted it, or by the host it was sent to. Null for a
    /// host this connector does not call.
    /// </summary>
    internal static string? TokenHost(string? clientId, string? sentTo) =>
        clientId is not null && ClientHosts.TryGetValue(clientId, out var host) ? host
        : sentTo is "www.delta.com" or ShopHost ? sentTo
        : null;

    /// <summary>The client id in a token request's form body.</summary>
    internal static string? ClientIdOf(string? formBody)
    {
        if (string.IsNullOrEmpty(formBody)) return null;
        foreach (var pair in formBody.Split('&'))
        {
            var eq = pair.IndexOf('=');
            if (eq > 0 && pair[..eq] == "client_id") return Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
        }
        return null;
    }

    /// <summary>Starts watching the page's sign-in tokens, once per page.</summary>
    private PageWatch Watch(IPage page)
    {
        var watch = s_watches.GetValue(page, _ => new PageWatch());
        if (Interlocked.Exchange(ref watch.Attached, 1) == 1) return watch;
        page.Request += (_, e) =>
        {
            try
            {
                if (!Uri.TryCreate(e.Request.Url, UriKind.Absolute, out var uri)) return;
                if (e.Request.Headers.FirstOrDefault(h => h.Key.Equals("authorization", StringComparison.OrdinalIgnoreCase)).Value is { } auth
                    && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && auth.Length > 7
                    && TokenHost(null, uri.Host.ToLowerInvariant()) is { } host)
                    watch.Tokens[host] = auth[7..].Trim();
            }
            catch (Exception ex)
            {
                log?.LogDebug("Reading a Delta request's sign-in failed ({Error}).", ex.GetType().Name);
            }
        };
        page.Response += async (_, e) =>
        {
            try
            {
                if (!Uri.TryCreate(e.Response.Url, UriKind.Absolute, out var uri)
                    || !uri.Host.Equals("signin.delta.com", StringComparison.OrdinalIgnoreCase)
                    || !uri.AbsolutePath.Equals("/as/token.oauth2", StringComparison.OrdinalIgnoreCase)
                    || !e.Response.Ok) return;
                if (TokenHost(ClientIdOf(e.Response.Request.PostData?.ToString()), null) is not { } host) return;
                var answer = await e.Response.JsonAsync<TokenAnswer>().ConfigureAwait(false);
                if (answer?.AccessToken is { Length: > 0 } token) watch.Tokens[host] = token;
            }
            catch (Exception ex)
            {
                log?.LogDebug("Reading Delta's token answer failed ({Error}).", ex.GetType().Name);
            }
        };
        return watch;
    }

    /// <summary>Delta's own account call, made from the page: Delta's page worker adds the sign-in to it.</summary>
    private static async Task<string?> FetchDashboardAsync(IPage page)
    {
        var (status, body) = await FetchDashboardRawAsync(page).ConfigureAwait(false);
        return status == 200 && body is { Length: > 0 } ? body : null;
    }

    private static async Task<(int Status, string? Body)> FetchDashboardRawAsync(IPage page)
    {
        try
        {
            var result = await page.EvaluateFunctionAsync<FetchResult>(
                """
                async () => {
                  try {
                    const r = await fetch('/login/login/getDashBrdData', {
                      method: 'POST', credentials: 'include',
                      headers: { 'accept': 'application/json, text/plain, */*', 'content-type': 'application/json' },
                      body: '{}',
                    });
                    return { status: r.status, body: r.status === 200 ? await r.text() : '' };
                  } catch { return { status: 0, body: '' }; }
                }
                """).ConfigureAwait(false);
            return result is null ? (0, null) : (result.Status, result.Body);
        }
        catch (PuppeteerException)
        {
            return (0, null);
        }
    }

    private sealed class PageWatch
    {
        public int Attached;
        public DateTimeOffset? LastSignedOutCheck { get; set; }
        public DateTimeOffset? FirstSignedOut { get; set; }
        public string? Account { get; set; }
        public DateTimeOffset? LastAccountCheck { get; set; }
        public System.Collections.Concurrent.ConcurrentDictionary<string, string> Tokens { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class FetchResult
    {
        [JsonPropertyName("status")] public int Status { get; set; }
        [JsonPropertyName("body")] public string? Body { get; set; }
    }

    private sealed class TokenAnswer
    {
        [JsonPropertyName("access_token")] public string? AccessToken { get; set; }
    }
}
