using Multiplex.Sites.Google.Web;
using Multiplex.Sites.GoogleRecorder;
using PuppeteerSharp;

namespace Multiplex.Web.Services.GoogleRecorder;

/// <summary>
/// Google's own sign-in page in the mirrored live browser, and the renewal of its session (approved by the owner for this
/// service on 2026-12-25). The browser signs in and gives its cookies; every recording is read over plain HTTPS.
/// </summary>
public sealed class GoogleRecorderSignInDefinition : ISiteSignInDefinition
{
    /// <summary>The page itself asks its own site who is signed in, without navigating. The answer holds no cookie.</summary>
    private const string ConfigScript = "fetch('/clientconfig', { credentials: 'same-origin' }).then(r => r.text())";

    private static readonly TimeSpan ConfigTimeout = TimeSpan.FromSeconds(10);

    public string Slug => GoogleRecorderServiceRegistration.Slug;

    public string DisplayName => GoogleRecorderServiceRegistration.DisplayName;

    public Uri SignInStartUrl { get; } = GoogleSignIn.ThroughSignIn(GoogleRecorderClient.WebOrigin + "/");

    /// <summary>
    /// Also through Google's sign-in address: opened directly, Google Recorder names no account in a browser that
    /// another Google service signed in ("Continue as", #555).
    /// </summary>
    public Uri RefreshUrl => SignInStartUrl;

    public string? SignInHint =>
        "Sign in to the Google account your phone backs its recordings up to, on Google's own page. Google may refuse a browser it thinks "
        + "is automated. The saved sign-in covers your whole Google account, and Multiplex's other Google services can use it without another sign-in.";

    /// <summary>One Google sign-in for every Google service (#439): the account id is <see cref="GoogleSignIn.AccountId"/>.</summary>
    public string? SignInGroup => GoogleSignIn.Group;

    public IReadOnlyCollection<string> AllowedNavigationHosts { get; } =
        ["accounts.google.com", "recorder.google.com", "www.google.com", "google.com", "accounts.youtube.com"];

    public async Task<SiteAccount?> TryGetSignedInAccountAsync(IPage page, CancellationToken ct) =>
        IsRecorderPage(page.Url) && await SignedInCookieAsync(page).ConfigureAwait(false) is not null
            ? await ReadAccountAsync(page, ct).ConfigureAwait(false)
            : null;

    /// <summary>
    /// Google's sign-in page or Google Recorder, with Google's session cookie gone. With the cookie still there, the browser is on
    /// its way through the sign-in address, or Google asks this account for a check; signing out here would end every Google
    /// service's sign-in.
    /// </summary>
    public async Task<bool> IsSignedOutAsync(IPage page) =>
        (GoogleSignIn.IsSignInPage(page.Url) || IsRecorderPage(page.Url)) && await SignedInCookieAsync(page).ConfigureAwait(false) is null;

    public async Task<string> CaptureSnapshotAsync(IPage page, CancellationToken ct)
    {
        var account = await ReadAccountAsync(page, ct).ConfigureAwait(false)
                      ?? throw new InvalidOperationException("Google Recorder did not say which account is signed in.");
        var cookie = await SignedInCookieAsync(page).ConfigureAwait(false)
                     ?? throw new InvalidOperationException("Google's session cookie disappeared before it could be captured.");
        return new GoogleRecorderSession(account.AccountId, cookie, DateTimeOffset.UtcNow).ToJson();
    }

    internal static bool IsRecorderPage(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.GetLeftPart(UriPartial.Authority) == GoogleRecorderClient.WebOrigin;

    /// <summary>The account in Google Recorder's client configuration, or null when it names none.</summary>
    internal static SiteAccount? ParseAccount(string? config)
    {
        try
        {
            return config is not null && GoogleRecorderResponses.ParseConfig(config).Email is { } email
                ? new SiteAccount(GoogleRecorderServiceRegistration.Slug, email, [email], "")
                : null;
        }
        catch (SiteLayoutChangedException)
        {
            return null;
        }
    }

    private static async Task<SiteAccount?> ReadAccountAsync(IPage page, CancellationToken ct)
    {
        try
        {
            return ParseAccount(await page.EvaluateExpressionAsync<string>(ConfigScript).WaitAsync(ConfigTimeout, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is PuppeteerException or TimeoutException)
        {
            // The page is still loading, moved on, or could not reach its site: not known yet.
            return null;
        }
    }

    /// <summary>The Cookie header the browser sends to Google Recorder, or null while Google's session cookie is not in it.</summary>
    private static async Task<string?> SignedInCookieAsync(IPage page)
    {
        var cookies = await page.GetCookiesAsync(GoogleRecorderClient.WebOrigin + "/").ConfigureAwait(false);
        return cookies.Any(c => c.Name == GoogleRecorderSession.AuthorizationCookie && !string.IsNullOrEmpty(c.Value))
            ? string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"))
            : null;
    }
}
