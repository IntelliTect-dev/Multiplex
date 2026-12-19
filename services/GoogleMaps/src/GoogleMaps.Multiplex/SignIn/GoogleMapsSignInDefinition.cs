using System.Text.Json;
using System.Text.RegularExpressions;
using Multiplex.Sites.Google.Web;
using PuppeteerSharp;

namespace Multiplex.Web.Services.GoogleMaps.SignIn;

/// <summary>
/// How Google's sign-in looks to the generic connect machinery, for the (signed-in) Google Maps connector. The owner
/// approved the mirrored browser for this connector's Google sign-in and session renewal only (2026-12-06, issue #96).
/// The person signs in on Google's own page, shown live; the password never reaches Multiplex. Signed in means: the page
/// is Google Maps (<c>www.google.com/maps</c>), Google's session cookie is set, and the page names the account's email.
/// Unproven until the owner signs in once: Google may refuse a browser it thinks is automated. The capture also reads the
/// person's saved lists in the same browser, through Google's own page (<see cref="GoogleMapsSavedListsPage"/>, #370),
/// at a live sign-in, at "Continue as" and when the service asks (a daily or requested read), never at a plain session
/// renewal, and keeps them in the snapshot. <see cref="MergeSnapshot"/> carries the kept lists over a capture that read none.
/// </summary>
public sealed partial class GoogleMapsSignInDefinition(ILogger<GoogleMapsSignInDefinition>? log = null) : ISiteSignInDefinition
{
    public const string SiteSlug = GoogleMapsServiceRegistration.SignedInSlug;
    internal const string WebOrigin = "https://www.google.com";

    /// <summary>
    /// Google's own sign-in and Google Maps, nothing else. <c>accounts.youtube.com</c> is Google's sign-in setting its
    /// session on its other domain, a hop its sign-in makes at the top level before it returns to Maps.
    /// </summary>
    public static readonly IReadOnlyList<string> AllowedHosts =
        ["accounts.google.com", "www.google.com", "google.com", "accounts.youtube.com"];

    /// <summary>Reads, without navigating, the account email the page shows: Google's page data first, then the account button's label.</summary>
    private const string AccountScript =
        """
        (() => {
          const wiz = window.WIZ_global_data && typeof window.WIZ_global_data.oPEP7c === 'string' ? window.WIZ_global_data.oPEP7c : '';
          const label = [...document.querySelectorAll('a[aria-label], button[aria-label]')]
            .map(e => e.getAttribute('aria-label') || '')
            .find(l => /\([^()\s]+@[^()\s]+\)/.test(l) || /^\s*Google Account:\s*[^\s(),:]+@[^\s(),:]+\.[^\s(),:]+\s*(,|$)/i.test(l)) || '';
          return JSON.stringify({ wiz, label });
        })()
        """;

    public string Slug => SiteSlug;

    public string DisplayName => GoogleMapsServiceRegistration.SignedInDisplayName;

    public Uri SignInStartUrl { get; } =
        new("https://accounts.google.com/ServiceLogin?hl=en&continue=" + Uri.EscapeDataString(WebOrigin + "/maps?hl=en"));

    public Uri RefreshUrl { get; } = new(WebOrigin + "/maps?hl=en");

    public string? SignInHint =>
        "Sign in to your Google account on Google's own page. Google may refuse a browser it thinks is automated. "
        + "The saved sign-in covers your whole Google account, not just Maps, and Multiplex's other Google services can use it without another sign-in.";

    /// <summary>One Google sign-in for every Google service (#439): the account id is <see cref="GoogleSignIn.AccountId"/>.</summary>
    public string? SignInGroup => GoogleSignIn.Group;

    public IReadOnlyCollection<string> AllowedNavigationHosts => AllowedHosts;

    public async Task<SiteAccount?> TryGetSignedInAccountAsync(IPage page, CancellationToken ct)
    {
        if (!IsMapsPage(page.Url)) return null;
        if (!HasSessionCookie(await page.GetCookiesAsync(WebOrigin + "/").ConfigureAwait(false))) return null;
        return await ReadAccountAsync(page).ConfigureAwait(false);
    }

    /// <summary>Google's sign-in page, or Google Maps loaded without Google's session cookie: a positive signed-out signal.</summary>
    public async Task<bool> IsSignedOutAsync(IPage page) =>
        IsSignInPage(page.Url)
        || (IsMapsPage(page.Url) && !HasSessionCookie(await page.GetCookiesAsync(WebOrigin + "/").ConfigureAwait(false)));

    /// <summary>A capture that reads the lists too, as at a sign-in.</summary>
    public Task<string> CaptureSnapshotAsync(IPage page, CancellationToken ct) => CaptureSnapshotAsync(page, SiteCaptureKind.SignIn, ct);

    public async Task<string> CaptureSnapshotAsync(IPage page, SiteCaptureKind kind, CancellationToken ct)
    {
        var cookies = await page.GetCookiesAsync(WebOrigin + "/").ConfigureAwait(false);
        if (!HasSessionCookie(cookies))
            throw new InvalidOperationException("Google's session cookie disappeared before it could be captured.");
        var account = await ReadAccountAsync(page).ConfigureAwait(false)
                      ?? throw new InvalidOperationException("Google Maps did not say which account is signed in.");
        var capturedAt = DateTimeOffset.UtcNow;
        var cookie = string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"));
        // A renewal needs the session only: the lists are read at sign-in, and when the service asks (#370).
        if (kind == SiteCaptureKind.Renewal) return GoogleMapsSession.ToSnapshotJson(account.AccountId, cookie, capturedAt);
        // The session is read first: the lists are a bonus, and pressing Saved moves the page on.
        var lists = await ReadListsAsync(page, ct).ConfigureAwait(false);
        return GoogleMapsSession.ToSnapshotJson(account.AccountId, cookie, capturedAt, lists is null
            ? new GoogleMapsListsCache(null, null, DateTimeOffset.UtcNow)
            : new GoogleMapsListsCache(lists, DateTimeOffset.UtcNow));
    }

    /// <summary>Carries the kept lists over a capture that read none (<see cref="GoogleMapsSession.Merge"/>).</summary>
    public string MergeSnapshot(string? previous, string captured) => GoogleMapsSession.Merge(previous, captured);

    /// <summary>The lists, or null for any fault: reading them must never fail the sign-in or the renewal it rides on.</summary>
    private async Task<IReadOnlyList<GoogleMapsSavedList>?> ReadListsAsync(IPage page, CancellationToken ct)
    {
        try
        {
            return await GoogleMapsSavedListsPage.ReadAsync(page, ListsTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The type only: a message could carry page content.
            log?.LogWarning("Reading the saved Google Maps lists at capture failed ({Error}); storing the session without them.", ex.GetType().Name);
            return null;
        }
    }

    /// <summary>How long the capture waits for Google's page to read the saved lists before storing the session without them.</summary>
    public TimeSpan ListsTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The account from what the page shows: <paramref name="wiz"/> (Google's page data, the email alone) or the account
    /// button's label, <c>Google Account: &lt;name&gt; (&lt;email&gt;)</c>, or <c>Google Account: &lt;email&gt;</c> with
    /// perhaps a notice after a comma for an account with no name (#358). The account id is the email, lower-cased: every
    /// signed-in call names the account by it.
    /// </summary>
    internal static SiteAccount? ParseAccount(string? wiz, string? label)
    {
        var fromLabel = label is null ? null : LabelPattern().Match(label);
        var bare = label is null || fromLabel is { Success: true } ? null : BareLabelPattern().Match(label);
        var email = IsEmail(wiz) ? wiz!.Trim()
            : fromLabel is { Success: true } ? fromLabel.Groups["email"].Value
            : bare is { Success: true } ? bare.Groups["email"].Value
            : null;
        if (email is null) return null;
        var name = fromLabel is { Success: true } ? fromLabel.Groups["name"].Value.Trim() : "";
        email = GoogleSignIn.AccountId(email);
        return new SiteAccount(SiteSlug, email, [email], name);
    }

    /// <summary>Google's own sign-in pages, where a signed-out profile lands.</summary>
    internal static bool IsSignInPage(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Host.Equals("accounts.google.com", StringComparison.OrdinalIgnoreCase)
        && (uri.AbsolutePath.StartsWith("/ServiceLogin", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.StartsWith("/signin", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.StartsWith("/v3/signin", StringComparison.OrdinalIgnoreCase));

    internal static bool IsMapsPage(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Equals("www.google.com", StringComparison.OrdinalIgnoreCase)
        && (uri.AbsolutePath.Equals("/maps", StringComparison.OrdinalIgnoreCase) || uri.AbsolutePath.StartsWith("/maps/", StringComparison.OrdinalIgnoreCase));

    /// <summary>Google's session cookie: set only while an account is signed in.</summary>
    internal static bool HasSessionCookie(IEnumerable<CookieParam> cookies) => cookies.Any(c => c.Name == "SID" && !string.IsNullOrEmpty(c.Value));

    internal static async Task<SiteAccount?> ReadAccountAsync(IPage page)
    {
        var json = await page.EvaluateExpressionAsync<string>(AccountScript).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(json ?? "{}");
            var root = document.RootElement;
            string? Str(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return ParseAccount(Str("wiz"), Str("label"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsEmail(string? s) => s is not null && EmailPattern().IsMatch(s.Trim());

    [GeneratedRegex(@"^[^@\s()]+@[^@\s()]+\.[^@\s()]+$")]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@":\s*(?<name>[^()]*?)\s*\((?<email>[^@\s()]+@[^@\s()]+\.[^@\s()]+)\)")]
    private static partial Regex LabelPattern();

    [GeneratedRegex(@"^\s*Google Account:\s*(?<email>[^@\s(),:]+@[^@\s(),:]+\.[^@\s(),:]+)\s*(,|$)", RegexOptions.IgnoreCase)]
    private static partial Regex BareLabelPattern();
}
