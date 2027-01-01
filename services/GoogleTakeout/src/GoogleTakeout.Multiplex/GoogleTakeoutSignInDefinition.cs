using Multiplex.Sites.Google.Web;
using Multiplex.Sites.GoogleTakeout;
using PuppeteerSharp;

namespace Multiplex.Web.Services.GoogleTakeout;

/// <summary>
/// Google's own sign-in page in the mirrored live browser, and the renewal of its session (approved by the owner for this
/// service on 2026-12-27). The browser signs in and gives its cookies; the exports are read over plain HTTPS.
/// </summary>
public sealed class GoogleTakeoutSignInDefinition : ISiteSignInDefinition
{
    private static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(10);

    public string Slug => GoogleTakeoutServiceRegistration.Slug;

    public string DisplayName => GoogleTakeoutServiceRegistration.DisplayName;

    public Uri SignInStartUrl { get; } = GoogleSignIn.ThroughSignIn(GoogleTakeoutClient.WebOrigin + "/");

    /// <summary>
    /// Also through Google's sign-in address: opened directly, Google Takeout may have no sign-in of its own yet in a browser that
    /// another Google service signed in ("Continue as", #555).
    /// </summary>
    public Uri RefreshUrl => SignInStartUrl;

    public string? SignInHint =>
        "Sign in to the Google account whose data you export, on Google's own page. Google may refuse a browser it thinks "
        + "is automated. The saved sign-in covers your whole Google account, and Multiplex's other Google services can use it without another sign-in.";

    /// <summary>One Google sign-in for every Google service (#439): the account id is <see cref="GoogleSignIn.AccountId"/>.</summary>
    public string? SignInGroup => GoogleSignIn.Group;

    public IReadOnlyCollection<string> AllowedNavigationHosts { get; } =
        ["accounts.google.com", "takeout.google.com", "www.google.com", "google.com", "accounts.youtube.com"];

    public async Task<SiteAccount?> TryGetSignedInAccountAsync(IPage page, CancellationToken ct) =>
        IsTakeoutPage(page.Url) && await SignedInCookieAsync(page).ConfigureAwait(false) is not null
            ? await ReadAccountAsync(page, ct).ConfigureAwait(false)
            : null;

    /// <summary>
    /// Google's sign-in page or Google Takeout, with Google's session cookie gone. With the cookie still there, the browser is on
    /// its way through the sign-in address, or Google asks this account for a check; signing out here would end every Google
    /// service's sign-in.
    /// </summary>
    public async Task<bool> IsSignedOutAsync(IPage page) =>
        (GoogleSignIn.IsSignInPage(page.Url) || IsTakeoutPage(page.Url)) && await SignedInCookieAsync(page).ConfigureAwait(false) is null;

    public async Task<string> CaptureSnapshotAsync(IPage page, CancellationToken ct)
    {
        var account = await ReadAccountAsync(page, ct).ConfigureAwait(false)
                      ?? throw new InvalidOperationException("Google Takeout did not say which account is signed in.");
        var cookie = await SignedInCookieAsync(page).ConfigureAwait(false)
                     ?? throw new InvalidOperationException("Google's session cookie disappeared before it could be captured.");
        return new GoogleTakeoutSession(account.AccountId, cookie, DateTimeOffset.UtcNow).ToJson();
    }

    public static bool IsTakeoutPage(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.GetLeftPart(UriPartial.Authority) == GoogleTakeoutClient.WebOrigin;

    /// <summary>The account Takeout's own page names, or null while it names none.</summary>
    private static async Task<SiteAccount?> ReadAccountAsync(IPage page, CancellationToken ct)
    {
        try
        {
            var html = await page.GetContentAsync().WaitAsync(PageTimeout, ct).ConfigureAwait(false);
            return GoogleTakeoutResponses.AccountEmail(html) is { } email
                ? new SiteAccount(GoogleTakeoutServiceRegistration.Slug, email, [email], "")
                : null;
        }
        catch (Exception ex) when (ex is PuppeteerException or TimeoutException)
        {
            // The page is still loading or moved on: not known yet.
            return null;
        }
    }

    /// <summary>The Cookie header the browser sends to Google Takeout, or null while Google's session cookie is not in it.</summary>
    private static async Task<string?> SignedInCookieAsync(IPage page)
    {
        var cookies = await page.GetCookiesAsync(GoogleTakeoutClient.WebOrigin + "/").ConfigureAwait(false);
        return cookies.Any(c => c.Name == GoogleTakeoutSession.SignedInCookie && !string.IsNullOrEmpty(c.Value))
            ? string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"))
            : null;
    }
}
