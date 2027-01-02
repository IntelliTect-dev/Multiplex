using Multiplex.Server.Auth.Store;

namespace Multiplex.Server.SignIn;

/// <summary>A person's accounts on one site, and the one to act on (<see cref="PersonSiteAccounts"/>).</summary>
/// <param name="All">Every account the person is signed in to there.</param>
/// <param name="Current">The account to act on; null when there is none, or the person must choose.</param>
/// <param name="Chosen">Whether the person chose an account, also when that one is now signed out.</param>
public sealed record PersonSiteAccount(IReadOnlyList<SiteAccount> All, SiteAccount? Current, bool Chosen)
{
    /// <summary>For a service with no site sign-in.</summary>
    public static readonly PersonSiteAccount None = new([], null, false);
}

/// <summary>
/// The one rule for which of a person's accounts a service acts on when its connection names none (#580): the account they
/// last signed in to or chose on the service's sign-in page (<see cref="DirectSignIn.PathFor"/>), else their only one. A
/// chosen account that is signed out is never replaced by another: a change could then land on the wrong account.
/// </summary>
public sealed class PersonSiteAccounts(IAuthStore store, SiteAccountIndex index)
{
    public async Task<PersonSiteAccount> OfAsync(string owner, string site, CancellationToken ct)
    {
        var key = PersonChoice.KeyOf(owner, site);
        var chosen = await store.ReadAsync(s => s.Choices.GetValueOrDefault(key)?.AccountId, ct);
        var all = await index.ListAsync(owner, site, ct);
        var current = chosen is not null ? all.FirstOrDefault(a => a.AccountId == chosen) : all.Count == 1 ? all[0] : null;
        return new PersonSiteAccount(all, current, chosen is not null);
    }

    /// <summary>Makes <paramref name="account"/> the one its site's service acts on for the person.</summary>
    public Task ChooseAsync(string owner, SiteAccount account, CancellationToken ct) =>
        ChangeAsync(store, owner, account.Site.ToLowerInvariant(), c => c with { AccountId = account.AccountId }, ct);

    internal static Task ChangeAsync(IAuthStore store, string owner, string slug, Func<PersonChoice, PersonChoice> change, CancellationToken ct) =>
        store.WriteAsync(s =>
        {
            var key = PersonChoice.KeyOf(owner, slug);
            var known = s.Choices.GetValueOrDefault(key) ?? new PersonChoice(owner, slug);
            var changed = change(known);
            if (changed == known) return StoreWrite.Unchanged(0);
            s.Choices[key] = changed;
            return StoreWrite.Changed(0);
        }, ct);
}
