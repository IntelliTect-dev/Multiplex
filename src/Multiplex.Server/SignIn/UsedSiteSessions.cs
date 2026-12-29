using System.Security.Claims;

namespace Multiplex.Server.SignIn;

/// <summary>
/// <see cref="IUsedSiteSessions"/> (#367): the calling person's accounts and sessions on the sites the calling service
/// declares (<see cref="MultiplexService.UsesSites"/>). An account counts only while it is both listed for the person and
/// has a stored session, so signing out of the site ends its use here too.
/// </summary>
public sealed class UsedSiteSessions(ServedServices served, SiteSessionStore store, SiteAccountIndex index, ISiteSessionRefresher refresher)
    : IUsedSiteSessions
{
    public async Task<IReadOnlyList<SiteAccount>> ListAccountsAsync(ClaimsPrincipal user, string site, CancellationToken ct) =>
        OwnerFor(user, site) is { } owner ? await WithSessionAsync(store, index, owner, site, ct) : [];

    public async Task<string?> GetSessionAsync(ClaimsPrincipal user, string site, string accountId, CancellationToken ct) =>
        OwnerFor(user, site) is { } owner && await index.FindAsync(owner, site, accountId, ct) is not null
            ? await store.GetAsync(owner, site, accountId, ct)
            : null;

    public async Task<string?> RefreshSessionAsync(ClaimsPrincipal user, string site, string accountId, CancellationToken ct) =>
        OwnerFor(user, site) is { } owner && await index.FindAsync(owner, site, accountId, ct) is not null
            ? await refresher.RefreshAsync(owner, site, accountId, ct)
            : null;

    /// <summary>The person's accounts on <paramref name="site"/> that have a stored session.</summary>
    internal static async Task<IReadOnlyList<SiteAccount>> WithSessionAsync(SiteSessionStore store, SiteAccountIndex index, string owner, string site,
        CancellationToken ct)
    {
        var accounts = new List<SiteAccount>();
        foreach (var account in await index.ListAsync(owner, site, ct))
            if (await store.ExistsAsync(owner, site, account.AccountId, ct)) accounts.Add(account);
        return accounts;
    }

    /// <summary>
    /// The person the call is for; null when the principal names none. Throws when the service the call is on, which the
    /// principal names too, does not declare <paramref name="site"/>.
    /// </summary>
    private string? OwnerFor(ClaimsPrincipal user, string site)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (user.FindFirst(SiteClaims.Owner)?.Value is not { } owner || user.FindFirst(SiteClaims.Site)?.Value is not { } slug) return null;
        return served.Find(slug)?.UsesSites.Contains(site, StringComparer.Ordinal) == true
            ? owner
            : throw new InvalidOperationException($"The service '{slug}' does not declare that it uses the site '{site}' (MultiplexService.UsesSites).");
    }
}
