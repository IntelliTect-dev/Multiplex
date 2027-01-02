using System.Security.Claims;
using Multiplex.Server.Auth;

namespace Multiplex.Server.SignIn;

/// <summary>
/// The account a call acts as on a service whose site sign-in is optional (#579), when its connection names none: the
/// person's (<see cref="PersonSiteAccounts"/>). A sign-in is made once, for every agent of that person, so an agent
/// connected before it needs no new connection. Only the list of accounts is read, never a stored session, which may be
/// in the person's Bitwarden.
/// </summary>
public sealed class OptionalSiteAccount(PersonSiteAccounts people)
{
    public async Task<SiteAccount?> ForAsync(string owner, AuthenticatedEndpoint service, CancellationToken ct) =>
        service.SiteAccountOptional ? (await people.OfAsync(owner, service.Slug, ct)).Current : null;

    /// <summary>Adds that account to a validated call's <paramref name="user"/>, unless its connection names one.</summary>
    public async Task AddToAsync(ClaimsPrincipal user, AuthenticatedEndpoint service, CancellationToken ct)
    {
        if (!service.SiteAccountOptional || user.HasClaim(c => c.Type == SiteClaims.AccountId)
            || user.FindFirst(SiteClaims.Owner)?.Value is not { } owner
            || user.Identity is not ClaimsIdentity identity
            || await ForAsync(owner, service, ct) is not { } account) return;
        identity.AddClaim(new Claim(SiteClaims.AccountId, account.AccountId));
    }
}
