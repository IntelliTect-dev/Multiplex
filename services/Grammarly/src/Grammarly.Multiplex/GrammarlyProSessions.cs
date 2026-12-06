using System.Collections.Concurrent;

namespace Multiplex.Web.Services.Grammarly;

/// <summary>
/// Signed-in Grammarly sessions, per person and account: reads the account's snapshot from the host's
/// <see cref="ISiteSessionStore"/>, and renews it through <see cref="ISiteSessionRefresher"/> when Grammarly refuses
/// it: one renewal per account at a time, then a cool-down. The same rules as the LinkedIn and TripIt sessions. Both
/// host services are resolved per request, so the service works without the sign-in part (and then says so).
/// </summary>
public sealed class GrammarlyProSessions(TimeProvider time, ILogger<GrammarlyProSessions> log)
{
    public const string Site = GrammarlyServiceRegistration.ProSlug;

    /// <summary>After a renewal, how long before the same account is renewed again.</summary>
    public static readonly TimeSpan RefreshCooldown = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<string, AccountState> _accounts = new(StringComparer.Ordinal);

    /// <summary>The account's stored session; throws <see cref="GrammarlySignInNeededException"/> when there is none.</summary>
    public async Task<GrammarlyProSession> LoadAsync(IServiceProvider services, string owner, string accountId, CancellationToken ct)
    {
        var json = await Store(services).GetAsync(owner, Site, accountId, ct).ConfigureAwait(false);
        return Parse(accountId, json, "stored") ?? throw new GrammarlySignInNeededException();
    }

    /// <summary>
    /// Called after Grammarly refused <paramref name="rejected"/>: a session with other cookies to try, or null only when
    /// the refresher found the person signed out of Grammarly. Anything that leaves the answer open (no refresher, a
    /// renewal moments ago, a refresh that failed, a snapshot that cannot be used) throws
    /// <see cref="SiteUnavailableException"/> instead: the person is not told to sign in again for it. Never a guest.
    /// </summary>
    public async Task<GrammarlyProSession?> RenewAsync(IServiceProvider services, string owner, string accountId,
        GrammarlyProSession rejected, CancellationToken ct)
    {
        var state = _accounts.GetOrAdd(owner + "/" + accountId, static _ => new AccountState());
        await state.Lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var store = Store(services);
            // Another request may have renewed it already.
            var stored = Parse(accountId, await store.GetAsync(owner, Site, accountId, ct).ConfigureAwait(false), "stored");
            if (stored is not null && stored.CookieHeader != rejected.CookieHeader) return stored;

            if (services.GetService<ISiteSessionRefresher>() is not { } refresher)
            {
                log.LogWarning("Grammarly refused the session of account {Account}, and no session refresher is registered.", accountId);
                throw new SiteUnavailableException("Grammarly refused the saved session, and this server cannot renew Grammarly sessions; reconnect the Grammarly Pro connector.");
            }
            var now = time.GetUtcNow();
            if (state.LastRefresh is { } last && now - last < RefreshCooldown)
            {
                log.LogWarning("Grammarly refused the session of account {Account} again within {Cooldown}; not renewing yet.", accountId, RefreshCooldown);
                throw new SiteUnavailableException("Grammarly refused the session again moments after it was renewed; try again in a minute.");
            }
            state.LastRefresh = now;

            log.LogInformation("Renewing the Grammarly session of account {Account}.", accountId);
            string? json;
            try
            {
                json = await refresher.RefreshAsync(owner, Site, accountId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError("Renewing the Grammarly session of account {Account} failed ({Error}).", accountId, ex.GetType().Name);
                throw new SiteUnavailableException("Grammarly refused the saved session and it could not be renewed just now; try again in a few minutes.");
            }
            if (json is null)
            {
                // The refresher has already revoked the account's grants: the person is signed out of Grammarly.
                log.LogWarning("Grammarly account {Account} is signed out; the connector must reconnect.", accountId);
                return null;
            }
            var renewed = Parse(accountId, json, "renewed")
                          ?? throw new SiteUnavailableException("Grammarly's session could not be renewed just now; try again in a few minutes.");
            await store.SetAsync(owner, Site, accountId, json, ct).ConfigureAwait(false);
            if (renewed.CookieHeader == rejected.CookieHeader)
            {
                log.LogWarning("Renewing the Grammarly session of account {Account} gave back the refused cookies.", accountId);
                throw new SiteUnavailableException("Grammarly refused the session, and renewing it gave back the same one; try again in a few minutes, or reconnect the Grammarly Pro connector if it keeps happening.");
            }
            return renewed;
        }
        finally
        {
            state.Lock.Release();
        }
    }

    private GrammarlyProSession? Parse(string accountId, string? json, string what)
    {
        if (json is null) return null;
        var session = GrammarlyProSession.TryFromSnapshotJson(json, out var error);
        if (session is null)
        {
            log.LogWarning("The {What} Grammarly session of account {Account} is unusable: {Reason}.", what, accountId, error);
            return null;
        }
        if (session.AccountId != accountId)
        {
            log.LogWarning("The {What} Grammarly session of account {Account} belongs to another account; not using it.", what, accountId);
            return null;
        }
        return session;
    }

    private static ISiteSessionStore Store(IServiceProvider services) =>
        services.GetService<ISiteSessionStore>()
        ?? throw new SiteUnavailableException("Grammarly sign-in is not set up on this server (no session store).");

    private sealed class AccountState
    {
        public SemaphoreSlim Lock { get; } = new(1, 1);
        public DateTimeOffset? LastRefresh { get; set; }
    }
}
