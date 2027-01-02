using Multiplex.Server.Sites;

namespace Multiplex.Server.SignIn;

/// <summary>
/// A person's sign-in to a site that a page of the host needs for itself, with no client being connected (#316): the home
/// page's Add to Gemini signs in to Google this way. It uses the same live sign-in, sign-in groups, session store and
/// renewal as a service's sign-in; only the way in and the way back differ. Register the site's
/// <see cref="ISiteSignInDefinition"/> as a singleton.
/// </summary>
public sealed class DirectSignIn(LiveSignInRegistry registry, SiteSessionStore store, SiteAccountIndex index, SignInPaths paths,
    SiteBrowserManager manager, ISiteSessionRefresher refresher, IEnumerable<ISiteSignInDefinition> definitions)
{
    private const string PendingPrefix = "direct:";

    /// <summary>In a link to a served service's sign-in page (<see cref="PathFor"/>): a sign-in for whoever opens it.</summary>
    internal const string Anyone = "direct";

    internal static string PendingId(string owner, string site) => $"{PendingPrefix}{site}:{owner}";

    /// <summary>Whether a live sign-in's pending id is one of these, not a client's authorization.</summary>
    internal static bool IsDirect(string? pendingId) =>
        pendingId == Anyone || pendingId?.StartsWith(PendingPrefix, StringComparison.Ordinal) == true;

    /// <summary>
    /// The page of this server where a person signs in to a served service's site with no client being connected (#580): the
    /// connect page, with their saved accounts, which then returns to <see cref="ReturnPathFor"/>.
    /// </summary>
    public static string PathFor(string slug) => $"/connect/{slug}?p={Anyone}";

    /// <summary>The service's row on the app's home page.</summary>
    public static string ReturnPathFor(string slug) => $"/#service-{slug}";

    /// <summary>The account the person last signed in to on <paramref name="site"/>, with its stored session; null when there is none.</summary>
    public async Task<(SiteAccount Account, string Session)?> CurrentAsync(string owner, string site, CancellationToken ct)
    {
        // The index keeps the account signed in or renewed last at its end.
        foreach (var account in (await index.ListAsync(owner, site, ct)).Reverse())
            if (await store.GetAsync(owner, site, account.AccountId, ct) is { } session) return (account, session);
        return null;
    }

    /// <summary>The person's saved accounts that can be used on <paramref name="site"/> with no new sign-in, those of its sign-in group included.</summary>
    public Task<IReadOnlyList<SiteAccount>> SavedAccountsAsync(string owner, string site, CancellationToken ct) =>
        SavedAccountsAsync(store, index, paths, owner, site, ct);

    /// <summary>
    /// Opens the live sign-in; the person goes back to <paramref name="returnTo"/>, a page of this server, when it ends.
    /// Returns the live page's address, or null when every live browser is in use.
    /// </summary>
    public string? Start(string owner, string site, string returnTo)
    {
        var definition = DefinitionOf(site);
        return registry.StartOrResume(definition, PendingId(owner, definition.Slug), owner, returnTo) is { } attempt
            ? $"/connect/{definition.Slug}/live?a={Uri.EscapeDataString(attempt.Id)}"
            : null;
    }

    /// <summary>
    /// Uses one of <see cref="SavedAccountsAsync(string, string, CancellationToken)"/>: captures the site's session from the
    /// account's kept browser profile. False when the account is not one of them, or is signed out now.
    /// </summary>
    /// <exception cref="SiteRefreshException">The site could not be asked; nothing changed.</exception>
    public async Task<bool> ContinueAsync(string owner, string site, string accountId, CancellationToken ct) =>
        (await SavedAccountsAsync(owner, site, ct)).Any(a => a.AccountId == accountId)
        && await refresher.RefreshAsync(owner, site, accountId, SiteCaptureKind.ContinueAs, ct) is not null;

    /// <summary>
    /// Forgets the person's sessions on <paramref name="site"/>. The browser profile goes too, unless another site of the
    /// sign-in group still uses the account.
    /// </summary>
    public async Task ForgetAsync(string owner, string site, CancellationToken ct)
    {
        foreach (var account in await index.ListAsync(owner, site, ct))
        {
            using (await manager.LockAccountAsync(owner, site, account.AccountId, ct))
            {
                await store.RemoveAsync(owner, site, account.AccountId, ct);
                await index.RemoveAsync(owner, site, account.AccountId, ct);
                var used = false;
                foreach (var member in paths.SitesSharingSignIn(site))
                    used |= (await index.ListAsync(owner, member, ct)).Any(a => a.AccountId == account.AccountId);
                var profile = paths.AccountProfile(owner, site, account.AccountId);
                if (!used && Directory.Exists(profile)) await manager.DiscardProfileAsync(profile);
            }
        }
    }

    private ISiteSignInDefinition DefinitionOf(string site) =>
        definitions.FirstOrDefault(d => string.Equals(d.Slug, site, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException($"No sign-in definition for site '{site}'.");

    /// <summary>
    /// The person's own accounts on the site with a usable saved session: a stored snapshot and a kept browser profile.
    /// A site in a sign-in group (#439) also offers the accounts the person signed in to on any other site of the group:
    /// they share the kept profile, so "Continue as" captures this site's session from it with no second sign-in.
    /// </summary>
    internal static async Task<IReadOnlyList<SiteAccount>> SavedAccountsAsync(SiteSessionStore store, SiteAccountIndex index, SignInPaths paths,
        string owner, string site, CancellationToken ct)
    {
        var saved = new List<SiteAccount>();
        foreach (var member in paths.SitesSharingSignIn(site))
        {
            foreach (var account in await index.ListAsync(owner, member, ct))
            {
                if (saved.Any(a => a.AccountId == account.AccountId)) continue;
                // The profile first: it is on disk, while the session may be in the person's Bitwarden project (#472).
                if (Directory.Exists(paths.AccountProfile(owner, site, account.AccountId))
                    && await store.ExistsAsync(owner, member, account.AccountId, ct))
                    saved.Add(account with { Site = site });
            }
        }
        return saved;
    }
}
