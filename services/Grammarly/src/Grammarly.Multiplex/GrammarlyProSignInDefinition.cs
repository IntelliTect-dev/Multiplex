using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using PuppeteerSharp;

namespace Multiplex.Web.Services.Grammarly;

/// <summary>
/// How Grammarly's sign-in looks to the generic connect machinery, from the signed-in recording of 2026-12-06:
/// <c>app.grammarly.com</c> sends a signed-out browser through <c>auth.grammarly.com</c> to Superhuman's sign-in
/// page (<c>id.superhuman.com/signin</c>), which hands back through the same hosts to the editor. Signed in, the
/// <c>.grammarly.com</c> cookies hold <c>grauth</c> and <c>csrf-token</c>, and <c>auth.grammarly.com/auth/v3/user</c>
/// names the account. Only those two cookies are replayed.
/// </summary>
public sealed class GrammarlyProSignInDefinition(IConfiguration config) : ISiteSignInDefinition
{
    internal const string EditorOrigin = "https://app.grammarly.com";
    internal const string UserUrl = "https://auth.grammarly.com/auth/v3/user";

    /// <summary>
    /// Grammarly's and Superhuman's hosts of the sign-in, plus the identity providers Superhuman's page offers. The hint
    /// warns that a password typed for any of them passes through this server.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultAllowedHosts =
    [
        "app.grammarly.com", "www.grammarly.com", "auth.grammarly.com", "grammarly.com",
        "id.superhuman.com", "go.superhuman.com", "superhuman.com",
        "accounts.google.com", "login.microsoftonline.com", "login.live.com", "appleid.apple.com",
    ];

    // The sign-in form itself: an address or password box. A page that passes through /signin on its way back to the
    // editor (a still-valid Superhuman session) shows neither.
    private const string SignInFormShown =
        """
        () => document.readyState === 'complete'
          && !!document.querySelector('input[type=email], input[type=password], input[name=email], input[autocomplete=email], input[autocomplete=username]')
        """;

    public string Slug => GrammarlyServiceRegistration.ProSlug;

    public string DisplayName => "Grammarly";

    public Uri SignInStartUrl { get; } = new(EditorOrigin + "/");

    public Uri RefreshUrl { get; } = new(EditorOrigin + "/");

    /// <summary><c>Multiplex:Sites:grammarly-pro:AllowedNavigationHosts</c> replaces the defaults when set.</summary>
    public IReadOnlyCollection<string> AllowedNavigationHosts
    {
        get
        {
            var configured = config.GetSection($"Multiplex:Sites:{Slug}:AllowedNavigationHosts")
                .GetChildren().Select(c => c.Value?.Trim()).OfType<string>().Where(h => h.Length > 0).ToArray();
            return configured.Length > 0 ? configured : DefaultAllowedHosts;
        }
    }

    public string? SignInHint =>
        "The password you type here (for Grammarly, or for Google, Apple or Microsoft if you sign in with one) passes "
        + "through this server on its way to them. Checks use only Grammarly's two session cookies, kept encrypted; this "
        + "server also keeps the signed-in browser profile to renew them, until you disconnect.";

    public async Task<SiteAccount?> TryGetSignedInAccountAsync(IPage page, CancellationToken ct)
    {
        if (!IsEditorPage(page.Url)) return null;
        var cookies = await page.GetCookiesAsync(EditorOrigin + "/").ConfigureAwait(false);
        if (SessionOf(cookies, "") is not { } session) return null;
        return Account(await FetchUserAsync(page, session.CsrfToken).ConfigureAwait(false));
    }

    public async Task<string> CaptureSnapshotAsync(IPage page, CancellationToken ct)
    {
        var cookies = await page.GetCookiesAsync(EditorOrigin + "/").ConfigureAwait(false);
        var unnamed = SessionOf(cookies, "")
                      ?? throw new InvalidOperationException("Grammarly's session cookies disappeared before they could be kept.");
        var account = Account(await FetchUserAsync(page, unnamed.CsrfToken).ConfigureAwait(false))
                      ?? throw new InvalidOperationException("Grammarly did not say which account is signed in.");
        return (unnamed with { AccountId = account.AccountId, CapturedAt = DateTimeOffset.UtcNow }).ToSnapshotJson();
    }

    /// <summary>
    /// Signed out only on a sign-in page that has loaded and shows its form. A renewal whose Superhuman session is still
    /// alive may pass through <c>/signin</c> on its way back; the URL alone must not revoke that account.
    /// </summary>
    public async Task<bool> IsSignedOutAsync(IPage page)
    {
        if (!IsSignInPage(page.Url)) return false;
        bool formShown;
        try
        {
            formShown = await page.EvaluateFunctionAsync<bool>(SignInFormShown).ConfigureAwait(false);
        }
        catch (PuppeteerException)
        {
            // The page moved on while being asked: not a signal either way.
            return false;
        }
        return IsSignedOut(page.Url, formShown);
    }

    /// <summary>The signed-out signal: a sign-in page with its form shown.</summary>
    internal static bool IsSignedOut(string url, bool formShown) => formShown && IsSignInPage(url);

    /// <summary>The two cookies from a browser's jar, or null when either is missing.</summary>
    internal static GrammarlyProSession? SessionOf(IEnumerable<CookieParam> cookies, string accountId)
    {
        var jar = cookies.ToList();
        var grauth = jar.FirstOrDefault(c => c.Name == GrammarlyProSession.GrauthCookie)?.Value;
        var csrf = jar.FirstOrDefault(c => c.Name == GrammarlyProSession.CsrfCookie)?.Value;
        return string.IsNullOrEmpty(grauth) || string.IsNullOrEmpty(csrf) ? null : new GrammarlyProSession(grauth, csrf, accountId, null);
    }

    /// <summary>
    /// The account in an <c>/auth/v3/user</c> answer: its <c>id</c> (a string or a number), unless <c>anonymous</c> says
    /// the browser holds only a guest's session.
    /// </summary>
    internal static SiteAccount? Account(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var user = doc.RootElement;
            if (user.ValueKind != JsonValueKind.Object) return null;
            if (!user.TryGetProperty("anonymous", out var anonymous) || anonymous.ValueKind != JsonValueKind.False) return null;
            var id = user.TryGetProperty("id", out var idValue)
                ? idValue.ValueKind switch
                {
                    JsonValueKind.String => idValue.GetString(),
                    JsonValueKind.Number => idValue.GetRawText(),
                    _ => null,
                }
                : null;
            if (string.IsNullOrEmpty(id)) return null;
            var email = Str(user, "email");
            return new SiteAccount(GrammarlyServiceRegistration.ProSlug, id, email is { Length: > 0 } ? [email] : [],
                Str(user, "name") is { Length: > 0 } name ? name : email ?? "");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Grammarly's editor, signed in: <c>app.grammarly.com</c>, not a sign-in page.</summary>
    internal static bool IsEditorPage(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Equals("app.grammarly.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>A sign-in page's address: Superhuman's or Grammarly's <c>/signin</c>.</summary>
    internal static bool IsSignInPage(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath.TrimEnd('/').ToLowerInvariant();
        return host is "id.superhuman.com" or "www.grammarly.com" && path == "/signin";
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>The editor's own request for the signed-in user, made from the page so it carries the page's cookies.</summary>
    private static async Task<string?> FetchUserAsync(IPage page, string csrf)
    {
        var result = await page.EvaluateFunctionAsync<UserFetch>(
            """
            async (url, csrf, client, version) => {
              try {
                const r = await fetch(url, {
                  credentials: 'include',
                  headers: { 'accept': 'application/json', 'x-csrf-token': csrf, 'x-client-type': client, 'x-client-version': version },
                });
                return { status: r.status, body: r.status === 200 ? await r.text() : '' };
              } catch { return { status: 0, body: '' }; }
            }
            """, UserUrl, csrf, GrammarlyProtocol.EditorClient, GrammarlyProtocol.EditorClientVersion).ConfigureAwait(false);
        return result is { Status: 200, Body: { Length: > 0 } body } ? body : null;
    }

    private sealed class UserFetch
    {
        [JsonPropertyName("status")] public int Status { get; set; }
        [JsonPropertyName("body")] public string? Body { get; set; }
    }
}
