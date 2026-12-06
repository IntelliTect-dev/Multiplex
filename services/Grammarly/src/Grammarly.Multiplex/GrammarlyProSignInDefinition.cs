using System.Text.Json;
using System.Text.Json.Serialization;
using PuppeteerSharp;

namespace Multiplex.Web.Services.Grammarly;

/// <summary>
/// How Grammarly's sign-in looks to the generic connect machinery, from the signed-in recording of 2026-12-06:
/// <c>app.grammarly.com</c> sends a signed-out browser through <c>auth.grammarly.com</c> to Superhuman's sign-in
/// page (<c>id.superhuman.com/signin</c>), which hands back through the same hosts to the editor. Signed in, the
/// <c>.grammarly.com</c> cookies hold <c>grauth</c> and <c>csrf-token</c>, and <c>auth.grammarly.com/auth/v3/user</c>
/// names the account. Only those two cookies are kept.
/// </summary>
public sealed class GrammarlyProSignInDefinition : ISiteSignInDefinition
{
    internal const string EditorOrigin = "https://app.grammarly.com";
    internal const string UserUrl = "https://auth.grammarly.com/auth/v3/user";

    /// <summary>
    /// Grammarly's and Superhuman's hosts of the sign-in, plus the identity providers Superhuman's page offers. The hint
    /// warns that a password typed for any of them passes through this server.
    /// </summary>
    public static readonly IReadOnlyList<string> AllowedHosts =
    [
        "app.grammarly.com", "www.grammarly.com", "auth.grammarly.com", "grammarly.com",
        "id.superhuman.com", "go.superhuman.com", "superhuman.com",
        "accounts.google.com", "login.microsoftonline.com", "login.live.com", "appleid.apple.com",
    ];

    public string Slug => GrammarlyServiceRegistration.ProSlug;

    public string DisplayName => "Grammarly";

    public Uri SignInStartUrl { get; } = new(EditorOrigin + "/");

    public Uri RefreshUrl { get; } = new(EditorOrigin + "/");

    public IReadOnlyCollection<string> AllowedNavigationHosts => AllowedHosts;

    public string? SignInHint =>
        "The password you type here (for Grammarly, or for Google, Apple or Microsoft if you sign in with one) passes "
        + "through this server on its way to them. Multiplex keeps only Grammarly's two session cookies, encrypted.";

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

    public Task<bool> IsSignedOutAsync(IPage page) => Task.FromResult(IsSignInPage(page.Url));

    /// <summary>The two cookies from a browser's jar, or null when either is missing.</summary>
    internal static GrammarlyProSession? SessionOf(IEnumerable<CookieParam> cookies, string accountId)
    {
        var jar = cookies.ToList();
        var grauth = jar.FirstOrDefault(c => c.Name == GrammarlyProSession.GrauthCookie)?.Value;
        var csrf = jar.FirstOrDefault(c => c.Name == GrammarlyProSession.CsrfCookie)?.Value;
        return string.IsNullOrEmpty(grauth) || string.IsNullOrEmpty(csrf) ? null : new GrammarlyProSession(grauth, csrf, accountId, null);
    }

    /// <summary>
    /// The account in an <c>/auth/v3/user</c> answer: its <c>id</c>, unless <c>anonymous</c> says the browser holds
    /// only a guest's session.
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
            var id = Str(user, "id");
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

    /// <summary>True only on a sign-in page itself; any other page, an error or a block is not "signed out".</summary>
    internal static bool IsSignInPage(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath.TrimEnd('/').ToLowerInvariant();
        return (host is "id.superhuman.com" or "www.grammarly.com") && path is "/signin" or "/signin/";
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>The editor's own request for the signed-in user, made from the page so it carries the page's cookies.</summary>
    private static async Task<string?> FetchUserAsync(IPage page, string csrf)
    {
        var result = await page.EvaluateFunctionAsync<UserFetch>(
            """
            async (url, csrf) => {
              try {
                const r = await fetch(url, {
                  credentials: 'include',
                  headers: { 'accept': 'application/json', 'x-csrf-token': csrf, 'x-client-type': 'denali_editor', 'x-client-version': '1.5.43-6978+master' },
                });
                return { status: r.status, body: r.status === 200 ? await r.text() : '' };
              } catch { return { status: 0, body: '' }; }
            }
            """, UserUrl, csrf).ConfigureAwait(false);
        return result is { Status: 200, Body: { Length: > 0 } body } ? body : null;
    }

    private sealed class UserFetch
    {
        [JsonPropertyName("status")] public int Status { get; set; }
        [JsonPropertyName("body")] public string? Body { get; set; }
    }
}
