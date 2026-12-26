using Multiplex.Agents.Gemini;
using Multiplex.Sites.Google.Web;
using PuppeteerSharp;

namespace Multiplex.Web.Agents;

/// <summary>
/// Google's own sign-in page in the mirrored live browser, and the renewal of its session, for the home page's Add to Gemini
/// (approved by the owner for this use on 2026-12-26, N144). The browser only signs in and gives its cookies; every call to
/// Gemini is plain HTTPS. It serves no MCP service: <see cref="Multiplex.Server.SignIn.DirectSignIn"/> starts it.
/// </summary>
public sealed class GeminiSignInDefinition(ILogger<GeminiSignInDefinition> logger) : ISiteSignInDefinition
{
    public const string SiteSlug = "gemini";

    /// <summary>The signed-in account's email in the page's own data; empty when the page has none.</summary>
    private const string EmailScript = "(window.WIZ_global_data && window.WIZ_global_data.oPEP7c) || ''";

    public string Slug => SiteSlug;

    public string DisplayName => "Google (for Gemini)";

    public Uri SignInStartUrl { get; } = ThroughSignIn(GeminiAgentClient.WebOrigin + "/app");

    /// <summary>
    /// Also through Google's sign-in address, which sends a signed-in browser straight on. Gemini opened directly shows its
    /// signed-out page, not a sign-in, to a browser that is signed in to Google but has not used Gemini yet, as one that
    /// another Google service here signed in ("Continue as").
    /// </summary>
    public Uri RefreshUrl => SignInStartUrl;

    public string? SignInHint =>
        "Sign in to the personal Google account you use Gemini with, on Google's own page. Google may refuse a browser it thinks is automated. "
        + "The saved sign-in covers your whole Google account, and Multiplex's Google services can use it without another sign-in.";

    /// <summary>One Google sign-in for every Google service (#439): the account id is <see cref="GoogleSignIn.AccountId"/>.</summary>
    public string? SignInGroup => GoogleSignIn.Group;

    public IReadOnlyCollection<string> AllowedNavigationHosts { get; } =
        ["accounts.google.com", "gemini.google.com", "myaccount.google.com", "www.google.com", "google.com", "accounts.youtube.com"];

    public async Task<SiteAccount?> TryGetSignedInAccountAsync(IPage page, CancellationToken ct) =>
        IsGeminiPage(page.Url) && await CookiesAsync(page, GeminiAgentClient.WebOrigin) is not null
            ? AccountOf(await page.EvaluateExpressionAsync<string>(EmailScript).WaitAsync(ct))
            : null;

    /// <summary>
    /// Google's sign-in page or Gemini, with Google's session cookie gone. With the cookie still there Google may only want
    /// something of this account for Gemini (a work account, say), and signing out here would end every Google service's sign-in.
    /// </summary>
    public async Task<bool> IsSignedOutAsync(IPage page) =>
        (GoogleSignIn.IsSignInPage(page.Url) || IsGeminiPage(page.Url)) && await CookiesAsync(page, GeminiAgentClient.WebOrigin) is null;

    public async Task<string> CaptureSnapshotAsync(IPage page, CancellationToken ct)
    {
        var account = await TryGetSignedInAccountAsync(page, ct)
            ?? throw new InvalidOperationException("Gemini did not say which account is signed in.");
        var cookie = await CookiesAsync(page, GeminiAgentClient.WebOrigin)
            ?? throw new InvalidOperationException("Google's session cookie disappeared before it could be captured.");
        // Google keeps the notice about a link on its account site, which gives a browser its own cookie on the first visit.
        string? accountCookie = null;
        try
        {
            await page.GoToAsync(ThroughSignIn(GeminiAgentClient.AccountOrigin + "/").AbsoluteUri, new NavigationOptions { Timeout = 30_000, WaitUntil = [WaitUntilNavigation.DOMContentLoaded] });
            // The sign-in address may send the browser on by script, over other Google pages.
            bool Arrived() => page.Url.StartsWith(GeminiAgentClient.AccountOrigin + "/", StringComparison.OrdinalIgnoreCase);
            for (var i = 0; i < 20 && !Arrived(); i++) await Task.Delay(500, ct);
            if (Arrived()) accountCookie = await CookiesAsync(page, GeminiAgentClient.AccountOrigin);
            else logger.LogWarning("Google's account page did not open while capturing a Gemini sign-in.");
        }
        catch (Exception ex) when (ex is PuppeteerException or TimeoutException)
        {
            // Without it the person's apps can be listed but not linked; the next renewal tries again.
            logger.LogWarning("Google's account page did not open while capturing a Gemini sign-in ({Error}).", ex.GetType().Name);
        }
        return new GeminiSession(account.AccountId, cookie, accountCookie, DateTimeOffset.UtcNow).ToJson();
    }

    private static Uri ThroughSignIn(string page) => new("https://accounts.google.com/ServiceLogin?hl=en&continue=" + Uri.EscapeDataString(page));

    internal static bool IsGeminiPage(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.GetLeftPart(UriPartial.Authority) == GeminiAgentClient.WebOrigin;

    internal static SiteAccount? AccountOf(string? email) =>
        email is not null && email.Contains('@') ? new SiteAccount(SiteSlug, GoogleSignIn.AccountId(email), [GoogleSignIn.AccountId(email)], "") : null;

    /// <summary>The Cookie header the browser sends to <paramref name="origin"/>, or null while Google's session cookie is not in it.</summary>
    private static async Task<string?> CookiesAsync(IPage page, string origin)
    {
        var header = string.Join("; ", (await page.GetCookiesAsync(origin + "/")).Select(c => $"{c.Name}={c.Value}"));
        return GoogleCookies.Value(header, GoogleCookies.Sapisid) is null ? null : header;
    }
}
