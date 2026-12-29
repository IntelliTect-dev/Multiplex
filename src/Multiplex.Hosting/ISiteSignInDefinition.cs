using PuppeteerSharp;

namespace Multiplex.Hosting;

/// <summary>
/// Everything the generic sign-in machinery needs to know about one site: where its sign-in
/// starts, where the browser may go, and how to tell that a person is signed in.
/// Register with <c>AddSiteSignIn(...).AddSite&lt;T&gt;()</c>.
/// </summary>
public interface ISiteSignInDefinition
{
    /// <summary>The endpoint slug, e.g. <c>tripit</c>; the slug of the service it signs in to.</summary>
    string Slug { get; }

    /// <summary>The site's name as people know it, e.g. "TripIt".</summary>
    string DisplayName { get; }

    /// <summary>The page the live sign-in opens on.</summary>
    Uri SignInStartUrl { get; }

    /// <summary>
    /// Hosts the mirrored browser may navigate its top-level page to: the site itself plus the
    /// identity providers its own sign-in page links to. Sub-resources (scripts, images,
    /// iframes) may come from anywhere.
    /// </summary>
    IReadOnlyCollection<string> AllowedNavigationHosts { get; }

    /// <summary>A page that, loaded in a signed-in profile, renews the session's cookies.</summary>
    Uri RefreshUrl { get; }

    /// <summary>Optional one-line hint shown under the live page, e.g. "Tick Keep me signed in".</summary>
    string? SignInHint => null;

    /// <summary>
    /// Optional: the sign-in this site shares with other sites, e.g. <c>google</c> for every Google service (#439). Sites
    /// that name the same group share the person's browser profile for each account, as one browser would: a person
    /// signed in on one of them is offered "Continue as" that account on the others, with no second sign-in. Every
    /// site in a group must give an account the same <see cref="SiteAccount.AccountId"/>. Null (the default): the site
    /// keeps its own sign-in. Lower-case letters, digits and dashes.
    /// </summary>
    string? SignInGroup => null;

    /// <summary>
    /// The account the page's browser is signed in to, or <c>null</c> when it is not (yet).
    /// Called every couple of seconds during a live sign-in, so it must be cheap and must not
    /// navigate the page.
    /// </summary>
    Task<SiteAccount?> TryGetSignedInAccountAsync(IPage page, CancellationToken ct);

    /// <summary>
    /// Reads the signed-in session into the opaque snapshot JSON that the site's server replays
    /// (stored by <see cref="ISiteSessionStore"/>). May reload the page to observe its requests.
    /// </summary>
    Task<string> CaptureSnapshotAsync(IPage page, CancellationToken ct);

    /// <summary>
    /// <see cref="CaptureSnapshotAsync(IPage, CancellationToken)"/> for a capture of <paramref name="kind"/>; the host calls
    /// this one. A site that reads more on some captures than on others (data only its page can read) overrides it.
    /// </summary>
    Task<string> CaptureSnapshotAsync(IPage page, SiteCaptureKind kind, CancellationToken ct) => CaptureSnapshotAsync(page, ct);

    /// <summary>
    /// The snapshot to store, given the one stored before (<paramref name="previous"/>, null when none) and the one just
    /// captured. The host calls it right before every store of a capture, so a site can carry over what this capture did
    /// not read. Must not throw; the host stores <paramref name="captured"/> unchanged if it does.
    /// </summary>
    string MergeSnapshot(string? previous, string captured) => captured;

    /// <summary>
    /// True only on a positive signed-out signal (the site's login page). A block page, an
    /// error or a timeout is <em>not</em> signed out: that would revoke the account's grants.
    /// </summary>
    Task<bool> IsSignedOutAsync(IPage page);
}
