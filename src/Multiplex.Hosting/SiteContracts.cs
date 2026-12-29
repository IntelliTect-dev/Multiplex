using System.Security.Claims;

namespace Multiplex.Hosting;

// The contracts between Multiplex and a provider's site service: the account a person signed in to, the
// encrypted session the host keeps for it, the refresh the host runs when the site rejects that session,
// and the claims on a validated MCP request. The host implements the interfaces; a provider uses them.

/// <summary>A signed-in account on a site, e.g. one TripIt account.</summary>
/// <param name="Site">The endpoint slug, e.g. <c>tripit</c>.</param>
/// <param name="AccountId">Stable, site-issued account identifier (for TripIt, the profile ref).</param>
/// <param name="Emails">The account's confirmed email addresses, as the site reports them; display only.</param>
/// <param name="DisplayName">A human-readable name for logs and consent text; may be empty.</param>
public sealed record SiteAccount(string Site, string AccountId, IReadOnlyList<string> Emails, string DisplayName);

/// <summary>
/// Implemented by the host. Encrypted storage of one opaque session snapshot per person and site account
/// (for TripIt: the JSON shape <c>tools/extract-session.js</c> writes:
/// <c>{ cookie, csrf_token, spa_headers, captured_at }</c>). One person's sessions are never read for
/// another, even for the same site account.
/// </summary>
public interface ISiteSessionStore
{
    Task<string?> GetAsync(string owner, string site, string accountId, CancellationToken ct);
    Task SetAsync(string owner, string site, string accountId, string snapshotJson, CancellationToken ct);
    Task RemoveAsync(string owner, string site, string accountId, CancellationToken ct);
}

/// <summary>
/// Implemented by the host. Re-reads the person's session for the account from its server-owned
/// browser profile after the site rejected it. Returns the new snapshot, or <c>null</c> when they
/// are signed out of the site (in which case the implementation has already revoked their grants
/// for the account through the host).
/// </summary>
public interface ISiteSessionRefresher
{
    /// <summary>A refresh because the site rejected the session: <see cref="SiteCaptureKind.Renewal"/>.</summary>
    Task<string?> RefreshAsync(string owner, string site, string accountId, CancellationToken ct);

    /// <summary>
    /// A refresh for <paramref name="kind"/>, which the host passes to
    /// <see cref="ISiteSignInDefinition.CaptureSnapshotAsync(PuppeteerSharp.IPage, SiteCaptureKind, CancellationToken)"/>.
    /// The stored snapshot is merged with the capture (<see cref="ISiteSignInDefinition.MergeSnapshot"/>) before it is kept.
    /// </summary>
    Task<string?> RefreshAsync(string owner, string site, string accountId, SiteCaptureKind kind, CancellationToken ct) =>
        RefreshAsync(owner, site, accountId, ct);
}

/// <summary>
/// Implemented by the host. What a service that uses other services' sign-ins (<see cref="MultiplexService.UsesSites"/>,
/// #367) may see of them: the accounts and sessions of the person a call is for, on the sites the service declares, and
/// nothing else. It never stores a session: only a sign-in or a refresh on the site does. Since 1.5.
/// </summary>
/// <remarks>
/// The person and the service both come from <c>user</c>, the validated principal of the MCP request
/// (<see cref="SiteClaims.Owner"/> and <see cref="SiteClaims.Site"/>), never from a tool's arguments. A background job
/// started by a call keeps that call's principal. An account the person signed out of, or whose sign-in was removed, is
/// gone from here at once.
/// </remarks>
public interface IUsedSiteSessions
{
    /// <summary>The person's accounts on <paramref name="site"/> with a stored session; none when they have not signed in to it.</summary>
    /// <exception cref="InvalidOperationException">The service does not declare <paramref name="site"/>.</exception>
    Task<IReadOnlyList<SiteAccount>> ListAccountsAsync(ClaimsPrincipal user, string site, CancellationToken ct);

    /// <summary>The stored session snapshot of one of the person's accounts, in the site's own shape; null when they have none.</summary>
    /// <exception cref="InvalidOperationException">The service does not declare <paramref name="site"/>.</exception>
    Task<string?> GetSessionAsync(ClaimsPrincipal user, string site, string accountId, CancellationToken ct);

    /// <summary>
    /// Renews a session the site rejected (<see cref="ISiteSessionRefresher"/>). Returns the new snapshot; null when the
    /// person has no such account or is signed out of the site.
    /// </summary>
    /// <exception cref="InvalidOperationException">The service does not declare <paramref name="site"/>.</exception>
    Task<string?> RefreshSessionAsync(ClaimsPrincipal user, string site, string accountId, CancellationToken ct);
}

/// <summary>Why the host captures a session, so a site may read more on some captures than on others.</summary>
public enum SiteCaptureKind
{
    /// <summary>The session was rejected and is being renewed in the background: capture only what the session needs.</summary>
    Renewal,

    /// <summary>The person has just signed in on the live page.</summary>
    SignIn,

    /// <summary>The person chose "Continue as" one of their saved accounts.</summary>
    ContinueAs,

    /// <summary>The site's own service asked for a fresh capture of everything the page gives (e.g. data read only in the browser).</summary>
    Requested,
}

/// <summary>Claim names on a validated request's principal.</summary>
public static class SiteClaims
{
    /// <summary>The person (Multiplex user) the request is for; on MCP tokens and on the web sign-in cookie.</summary>
    public const string Owner = "multiplex:user";
    public const string Site = "multiplex:site";
    public const string AccountId = "multiplex:account";
    public const string ClientId = "client_id";

    /// <summary>
    /// The person and site account a validated MCP request acts for, or null when it has none
    /// (unauthenticated, or a grant for a service that uses no site account).
    /// </summary>
    public static (string Owner, string Site, string AccountId)? AccountOf(ClaimsPrincipal? user) =>
        user?.FindFirst(Owner)?.Value is { } owner && user.FindFirst(Site)?.Value is { } site
            && user.FindFirst(AccountId)?.Value is { } account
            ? (owner, site, account)
            : null;
}
