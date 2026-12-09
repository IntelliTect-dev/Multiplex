using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;

namespace Multiplex.Web.Services.GoogleMaps;

/// <summary>Where the signed-in connector's sessions come from: the host's encrypted store, renewed by its refresher.</summary>
public interface IGoogleMapsSessions
{
    /// <summary>The person's stored session for the account, or null when there is none or it is unusable.</summary>
    Task<GoogleMapsSession?> LoadAsync(IServiceProvider services, string owner, string accountId, CancellationToken ct);

    /// <summary>
    /// Called after Google did not show <paramref name="rejected"/> as signed in: a renewed session to try once more, or
    /// null when none can be had just now (renewed less than a minute ago, or the renewal failed): try again shortly.
    /// Throws <see cref="GoogleMapsSignedOutException"/> when the person is signed out and must reconnect.
    /// </summary>
    Task<GoogleMapsSession?> RenewAsync(IServiceProvider services, string owner, string accountId, GoogleMapsSession rejected, CancellationToken ct);

    /// <summary>
    /// The person's saved lists, from the copy kept with their session (#370), read again in the server's browser when it
    /// is older than <see cref="GoogleMapsSessions.ListsMaxAge"/> or <paramref name="refresh"/> asks, within the throttles.
    /// Throws <see cref="GoogleMapsSignedOutException"/> when the person is signed out, and <see cref="SiteException"/>
    /// when there are no lists to give.
    /// </summary>
    Task<GoogleMapsListsAnswer> ListListsAsync(IServiceProvider services, string owner, string accountId, bool refresh, CancellationToken ct);

    /// <summary>Applies a change made through Multiplex (create, rename, delete) to the kept lists, if any are kept.</summary>
    Task UpdateListsAsync(IServiceProvider services, string owner, string accountId,
        Func<IReadOnlyList<GoogleMapsSavedList>, IReadOnlyList<GoogleMapsSavedList>> change, CancellationToken ct);
}

/// <summary>
/// Reads the account's snapshot from <see cref="ISiteSessionStore"/> and renews it through
/// <see cref="ISiteSessionRefresher"/> (the approved browser renewal), one refresh per account at a time, at most once a
/// minute: the same rules as the LinkedIn and TripIt services' sessions.
/// </summary>
public sealed class GoogleMapsSessions(TimeProvider time, ILogger<GoogleMapsSessions> log) : IGoogleMapsSessions
{
    public static readonly TimeSpan RefreshCooldown = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, AccountState> _accounts = new(StringComparer.Ordinal);

    public async Task<GoogleMapsSession?> LoadAsync(IServiceProvider services, string owner, string accountId, CancellationToken ct) =>
        Usable(accountId, await Store(services).GetAsync(owner, GoogleMapsServiceRegistration.SignedInSlug, accountId, ct).ConfigureAwait(false));

    public async Task<GoogleMapsSession?> RenewAsync(IServiceProvider services, string owner, string accountId, GoogleMapsSession rejected,
        CancellationToken ct)
    {
        var state = _accounts.GetOrAdd(owner + "/" + accountId, static _ => new AccountState());
        await state.Lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Another call may have renewed it already.
            if (await LoadAsync(services, owner, accountId, ct).ConfigureAwait(false) is { } stored && stored.Cookie != rejected.Cookie)
                return stored;
            if (services.GetService<ISiteSessionRefresher>() is not { } refresher)
                throw new GoogleMapsSignedOutException(GoogleMapsSignedInContext.ReconnectMessage);
            var now = time.GetUtcNow();
            if (state.LastRefresh is { } last && now - last < RefreshCooldown) return null;
            state.LastRefresh = now;

            log.LogInformation("Renewing the Google Maps session of account {Account}.", AccountTag(accountId));
            string? json;
            try
            {
                json = await refresher.RefreshAsync(owner, GoogleMapsServiceRegistration.SignedInSlug, accountId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError("Renewing the Google Maps session of account {Account} failed ({Error}).", AccountTag(accountId), ex.GetType().Name);
                return null;
            }
            // Null: the refresher found the account signed out and has already revoked its grants.
            if (json is null) throw new GoogleMapsSignedOutException(GoogleMapsSignedInContext.ReconnectMessage);
            // The host stored it, with the kept lists carried over (GoogleMapsSignInDefinition.MergeSnapshot): a renewal reads none.
            if (Usable(accountId, json) is not { } renewed || renewed.Cookie == rejected.Cookie) return null;
            return renewed;
        }
        finally
        {
            state.Lock.Release();
        }
    }

    /// <summary>How long the kept saved lists are served before the next query reads them again in the browser (#370).</summary>
    public static readonly TimeSpan ListsMaxAge = TimeSpan.FromHours(24);

    /// <summary>
    /// How soon a fresh read asked for (googlemaps_refresh_lists) may follow the last read, whether that read worked or not:
    /// at most once an hour (owner, 2026-12-09).
    /// </summary>
    public static readonly TimeSpan ListsRefreshCooldown = TimeSpan.FromHours(1);

    public async Task<GoogleMapsListsAnswer> ListListsAsync(IServiceProvider services, string owner, string accountId, bool refresh,
        CancellationToken ct)
    {
        var state = _accounts.GetOrAdd(owner + "/" + accountId, static _ => new AccountState());
        await state.Lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = await LoadAsync(services, owner, accountId, ct).ConfigureAwait(false)
                          ?? throw new McpException(GoogleMapsSignedInContext.NoSignInMessage);
            var now = time.GetUtcNow();
            var last = session.Lists?.LastAttempt;
            var stale = session.Lists is not { Lists: not null, FetchedAt: { } fetched } || now - fetched >= ListsMaxAge;
            var read = ListsRead.NotAsked;
            DateTimeOffset? notBefore = null;
            if (refresh && last is { } l && now - l < ListsRefreshCooldown)
                throw new SiteException(TooSoonMessage(l + ListsRefreshCooldown, session.Lists));
            if (refresh || (stale && (last is null || now - last >= ListsMaxAge)))
                (session, read) = await ReadListsAsync(services, owner, accountId, session, now, ct).ConfigureAwait(false);
            else if (stale)
                notBefore = last + ListsMaxAge;

            if (session.Lists is not { Lists: { } lists, FetchedAt: { } asOf })
            {
                var refreshAfter = session.Lists?.LastAttempt is { } a && now - a < ListsRefreshCooldown ? a + ListsRefreshCooldown : (DateTimeOffset?)null;
                throw new SiteException(NoListsMessage(read == ListsRead.Failed, refreshAfter));
            }
            return new GoogleMapsListsAnswer(lists) { AsOf = asOf, Note = ListsNote(asOf, read, notBefore) };
        }
        finally
        {
            state.Lock.Release();
        }
    }

    public async Task UpdateListsAsync(IServiceProvider services, string owner, string accountId,
        Func<IReadOnlyList<GoogleMapsSavedList>, IReadOnlyList<GoogleMapsSavedList>> change, CancellationToken ct)
    {
        var state = _accounts.GetOrAdd(owner + "/" + accountId, static _ => new AccountState());
        await state.Lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await PatchListsAsync(services, owner, accountId, cache => cache is { Lists: { } lists } ? cache with { Lists = change(lists) } : null, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            state.Lock.Release();
        }
    }

    /// <summary>How a read of the lists in the browser went.</summary>
    private enum ListsRead
    {
        /// <summary>No read was due or asked for.</summary>
        NotAsked,

        /// <summary>New lists were read and stored.</summary>
        Read,

        /// <summary>A read was tried and gave no lists; the attempt is noted so a failing read waits.</summary>
        Failed,

        /// <summary>
        /// The host had just refreshed this account and gave back the stored session without opening the browser: nothing
        /// was tried, so nothing is noted and the next query may try.
        /// </summary>
        NotTried,
    }

    /// <summary>
    /// Reads the lists again through the host's refresher: it opens the person's own browser profile on Google Maps and
    /// captures the session, and that capture (<see cref="SiteCaptureKind.Requested"/>) lets Google's page read the lists
    /// (<c>SignIn/GoogleMapsSavedListsPage</c>). The host stores the capture merged with the kept lists, attempt noted;
    /// when the refresher fails outright, only the attempt is noted here, on the session stored now.
    /// </summary>
    private async Task<(GoogleMapsSession Session, ListsRead Read)> ReadListsAsync(IServiceProvider services, string owner, string accountId,
        GoogleMapsSession session, DateTimeOffset now, CancellationToken ct)
    {
        log.LogInformation("Reading the saved Google Maps lists of account {Account} in the browser.", AccountTag(accountId));
        GoogleMapsSession? fresh = null;
        if (services.GetService<ISiteSessionRefresher>() is { } refresher)
        {
            try
            {
                var json = await refresher.RefreshAsync(owner, GoogleMapsServiceRegistration.SignedInSlug, accountId, SiteCaptureKind.Requested, ct)
                    .ConfigureAwait(false);
                // Null: the refresher found the account signed out and has already revoked its grants.
                if (json is null) throw new GoogleMapsSignedOutException(GoogleMapsSignedInContext.ReconnectMessage);
                fresh = Usable(accountId, json);
            }
            catch (Exception ex) when (ex is not GoogleMapsSignedOutException && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
            {
                log.LogError("Reading the saved Google Maps lists of account {Account} failed ({Error}).", AccountTag(accountId), ex.GetType().Name);
            }
        }

        var before = session.Lists;
        if (fresh?.Lists is { Lists: not null, FetchedAt: { } at } && (before?.FetchedAt is not { } fetched || at > fetched))
            return (fresh, ListsRead.Read);
        if (fresh?.Lists?.AttemptedAt is { } tried && (before?.LastAttempt is not { } previous || tried > previous))
        {
            log.LogWarning("Google Maps gave no saved lists for account {Account}; keeping the last ones.", AccountTag(accountId));
            return (fresh, ListsRead.Failed);
        }
        if (fresh is not null) return (fresh, ListsRead.NotTried);

        log.LogWarning("Google Maps gave no saved lists for account {Account}; keeping the last ones.", AccountTag(accountId));
        var noted = await PatchListsAsync(services, owner, accountId,
            cache => new GoogleMapsListsCache(cache?.Lists, cache?.FetchedAt, now), ct).ConfigureAwait(false);
        return (noted ?? session with { Lists = new GoogleMapsListsCache(before?.Lists, before?.FetchedAt, now) }, ListsRead.Failed);
    }

    /// <summary>
    /// Changes only the lists of the session stored now, read right before it is written back, so a session the host
    /// stored meanwhile is kept. <paramref name="change"/> returns null to leave it as it is. The host's own lock on the
    /// account is not reachable from a provider; the window is the store's read and write, nothing else.
    /// </summary>
    private async Task<GoogleMapsSession?> PatchListsAsync(IServiceProvider services, string owner, string accountId,
        Func<GoogleMapsListsCache?, GoogleMapsListsCache?> change, CancellationToken ct)
    {
        if (await LoadAsync(services, owner, accountId, ct).ConfigureAwait(false) is not { } stored) return null;
        if (change(stored.Lists) is not { } lists) return stored;
        var patched = stored with { Lists = lists };
        await Store(services).SetAsync(owner, GoogleMapsServiceRegistration.SignedInSlug, accountId, patched.ToSnapshotJson(), ct).ConfigureAwait(false);
        return patched;
    }

    internal static string When(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    private const string KeptSince = "changes made through this connector since then are included";

    private static string RefreshTool => GoogleMapsServiceRegistration.SignedInSlug + "_refresh_lists";

    private static string ListsNote(DateTimeOffset asOf, ListsRead read, DateTimeOffset? notBefore) => (read, notBefore) switch
    {
        (ListsRead.Failed, _) =>
            $"Could not read your saved lists from Google Maps just now, so these are the kept copy as of {When(asOf)}; {KeptSince}. " +
            $"Try {RefreshTool} later, or reconnect the Google Maps connector if this keeps happening.",
        (ListsRead.NotTried, _) =>
            $"Google Maps was checked for this account moments ago, so these are the kept copy as of {When(asOf)}; {KeptSince}. " +
            $"Call {RefreshTool} in a minute to read them now.",
        (_, { } next) =>
            $"These are the kept copy as of {When(asOf)}; {KeptSince}. The last daily read from Google Maps did not work; it is tried " +
            $"again after {When(next)}, or call {RefreshTool} to read them now.",
        _ =>
            $"Your saved lists as of {When(asOf)}, read from Google Maps in the server's browser and kept; {KeptSince}. They are read " +
            $"again once a day, or now with {RefreshTool}.",
    };

    /// <summary>A fresh read asked for within the hour: when the next one is allowed, and whether the last one worked.</summary>
    private static string TooSoonMessage(DateTimeOffset next, GoogleMapsListsCache? cache)
    {
        var lastFailed = cache?.AttemptedAt is { } attempted && (cache.FetchedAt is not { } fetched || attempted > fetched);
        var kept = cache is { Lists: not null, FetchedAt: { } asOf }
            ? $" {GoogleMapsServiceRegistration.SignedInSlug}_list_lists serves the kept copy, as of {When(asOf)}."
            : "";
        return (lastFailed
                   ? "The last read of your saved lists from Google Maps, less than an hour ago, did not work."
                   : "Your saved lists were read from Google Maps less than an hour ago.") +
               $" A fresh read is allowed once an hour: the next one is allowed after {When(next)}." + kept;
    }

    private static string NoListsMessage(bool failed, DateTimeOffset? notBefore) =>
        "Your saved lists have not been read from Google Maps yet: Google Maps gives them only to its own page, so this connector " +
        "reads them in the server's browser when you sign in, then at most once a day." +
        (failed ? " Reading them just now did not work." : "") +
        $" Call {RefreshTool} to try again" +
        (notBefore is { } next ? $" (allowed after {When(next)})" : "") +
        ", or reconnect the Google Maps connector to sign in again, which reads them too.";

    /// <summary>A snapshot is used only for the account it names: a session never acts for another Google account.</summary>
    private GoogleMapsSession? Usable(string accountId, string? json)
    {
        if (json is null) return null;
        var session = GoogleMapsSession.FromSnapshotJson(json);
        if (session is not null && string.Equals(session.Email, accountId, StringComparison.OrdinalIgnoreCase)) return session;
        log.LogWarning("The stored Google Maps session of account {Account} is unusable.", AccountTag(accountId));
        return null;
    }

    /// <summary>
    /// How logs name an account: a short, stable hash, never the email (logs are kept and read more widely than the
    /// person's own data).
    /// </summary>
    public static string AccountTag(string accountId) =>
        "acct-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(accountId.Trim().ToLowerInvariant())))[..10];

    private static ISiteSessionStore Store(IServiceProvider services) =>
        services.GetService<ISiteSessionStore>()
        ?? throw new McpException("Google sign-in is not set up on this server (no session store).");

    private sealed class AccountState
    {
        public SemaphoreSlim Lock { get; } = new(1, 1);
        public DateTimeOffset? LastRefresh { get; set; }
    }
}

/// <summary>
/// Per-request plumbing (scoped) of the signed-in connector: the Google account the validated request acts for, that
/// person's own session for it, one renewal and retry when Google did not show the session signed in before anything
/// was changed, and failures as short tool errors. Changes are never retried (<see cref="GoogleMapsClient"/>).
/// </summary>
public sealed class GoogleMapsSignedInContext(
    IHttpContextAccessor httpContext,
    IServiceProvider requestServices,
    IGoogleMapsSessions sessions,
    ConfirmTokens confirmTokens,
    ILogger<GoogleMapsSignedInContext> log)
{
    public const string RetryShortlyMessage =
        "Could not renew your Google sign-in for Google Maps just now; try again shortly. If this keeps " +
        "happening, reconnect the Google Maps connector.";

    public const string ReconnectMessage =
        "Your Google sign-in for Google Maps has ended. Reconnect the Google Maps connector " +
        "(in Claude or ChatGPT, open the connector and choose Connect) to sign in again, then retry.";

    public const string NoSignInMessage =
        "There is no Google sign-in for this account yet. Reconnect the Google Maps connector to sign in.";

    public (string Owner, string AccountId) Account =>
        SiteClaims.AccountOf(httpContext.HttpContext?.User) is { } a && a.Site == GoogleMapsServiceRegistration.SignedInSlug
            ? (a.Owner, a.AccountId)
            // The access gate authenticates every request to this address before it gets here.
            : throw new McpException("This request is not signed in to a Google account. Reconnect the Google Maps connector.");

    /// <summary>
    /// Runs <paramref name="call"/> with the account's session. When Google did not show it signed in (always before any
    /// change: a change refused that way is reported, not retried), the session is renewed once and the call run again.
    /// </summary>
    public async Task<T> RunAsync<T>(Func<GoogleMapsSession, Task<T>> call, CancellationToken ct)
    {
        var (owner, accountId) = Account;
        try
        {
            var session = await sessions.LoadAsync(requestServices, owner, accountId, ct).ConfigureAwait(false)
                          ?? throw new McpException(NoSignInMessage);
            try
            {
                return await call(session).ConfigureAwait(false);
            }
            catch (GoogleMapsSignedOutException)
            {
                var renewed = await sessions.RenewAsync(requestServices, owner, accountId, session, ct).ConfigureAwait(false)
                              ?? throw new McpException(RetryShortlyMessage);
                return await call(renewed).ConfigureAwait(false);
            }
        }
        catch (GoogleMapsSignedOutException)
        {
            throw new McpException(ReconnectMessage);
        }
        catch (SiteException ex)
        {
            log.LogDebug(ex, "Google Maps call failed for account {Account}.", GoogleMapsSessions.AccountTag(accountId));
            throw new McpException(ex.Message);
        }
    }

    /// <summary>The person's saved lists, from the copy kept with their session (<see cref="IGoogleMapsSessions.ListListsAsync"/>).</summary>
    public async Task<GoogleMapsListsAnswer> ListListsAsync(bool refresh, CancellationToken ct)
    {
        var (owner, accountId) = Account;
        try
        {
            return await sessions.ListListsAsync(requestServices, owner, accountId, refresh, ct).ConfigureAwait(false);
        }
        catch (GoogleMapsSignedOutException)
        {
            throw new McpException(ReconnectMessage);
        }
        catch (SiteException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    /// <summary>
    /// Applies a change that Google has just accepted to the kept lists. Best effort: the change itself stands, so a
    /// failure here is only logged, and the next read from Google Maps puts the kept copy right.
    /// </summary>
    public async Task UpdateListsAsync(Func<IReadOnlyList<GoogleMapsSavedList>, IReadOnlyList<GoogleMapsSavedList>> change, CancellationToken ct)
    {
        var (owner, accountId) = Account;
        try
        {
            await sessions.UpdateListsAsync(requestServices, owner, accountId, change, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Could not update the kept Google Maps lists of account {Account} ({Error}).",
                GoogleMapsSessions.AccountTag(accountId), ex.GetType().Name);
        }
    }

    /// <summary>A confirm token for <paramref name="tool"/> with exactly these arguments, bound to this person and account.</summary>
    public string IssueConfirmToken(string tool, IReadOnlyDictionary<string, string?> arguments) => confirmTokens.Issue(ConfirmKey, tool, arguments);

    /// <summary>Uses up the token; throws when it is not a valid, unused token for exactly this request.</summary>
    public void RedeemConfirmToken(string token, string tool, IReadOnlyDictionary<string, string?> arguments) =>
        confirmTokens.Redeem(token, ConfirmKey, tool, arguments);

    private string ConfirmKey => $"{Account.Owner}/{Account.AccountId}";
}
