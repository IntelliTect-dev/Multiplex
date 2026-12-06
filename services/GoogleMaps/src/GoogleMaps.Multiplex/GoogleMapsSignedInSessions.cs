using System.Collections.Concurrent;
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

            log.LogInformation("Renewing the Google Maps - Signed In session of account {Account}.", AccountTag(accountId));
            string? json;
            try
            {
                json = await refresher.RefreshAsync(owner, GoogleMapsServiceRegistration.SignedInSlug, accountId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError("Renewing the Google Maps - Signed In session of account {Account} failed ({Error}).", AccountTag(accountId), ex.GetType().Name);
                return null;
            }
            // Null: the refresher found the account signed out and has already revoked its grants.
            if (json is null) throw new GoogleMapsSignedOutException(GoogleMapsSignedInContext.ReconnectMessage);
            return Usable(accountId, json) is { } renewed && renewed.Cookie != rejected.Cookie ? renewed : null;
        }
        finally
        {
            state.Lock.Release();
        }
    }

    /// <summary>A snapshot is used only for the account it names: a session never acts for another Google account.</summary>
    private GoogleMapsSession? Usable(string accountId, string? json)
    {
        if (json is null) return null;
        var session = GoogleMapsSession.FromSnapshotJson(json);
        if (session is not null && string.Equals(session.Email, accountId, StringComparison.OrdinalIgnoreCase)) return session;
        log.LogWarning("The stored Google Maps - Signed In session of account {Account} is unusable.", AccountTag(accountId));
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
        "Could not renew your Google sign-in for Google Maps - Signed In just now; try again shortly. If this keeps " +
        "happening, reconnect the Google Maps - Signed In connector.";

    public const string ReconnectMessage =
        "Your Google sign-in for Google Maps - Signed In has ended. Reconnect the Google Maps - Signed In connector " +
        "(in Claude or ChatGPT, open the connector and choose Connect) to sign in again, then retry.";

    public (string Owner, string AccountId) Account =>
        SiteClaims.AccountOf(httpContext.HttpContext?.User) is { } a && a.Site == GoogleMapsServiceRegistration.SignedInSlug
            ? (a.Owner, a.AccountId)
            // The access gate authenticates every request to this address before it gets here.
            : throw new McpException("This request is not signed in to a Google account. Reconnect the Google Maps - Signed In connector.");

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
                          ?? throw new McpException("There is no Google sign-in for this account yet. Reconnect the Google Maps - Signed In connector to sign in.");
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
            log.LogDebug(ex, "Google Maps - Signed In call failed for account {Account}.", GoogleMapsSessions.AccountTag(accountId));
            throw new McpException(ex.Message);
        }
    }

    /// <summary>A confirm token for <paramref name="tool"/> with exactly these arguments, bound to this person and account.</summary>
    public string IssueConfirmToken(string tool, IReadOnlyDictionary<string, string?> arguments) => confirmTokens.Issue(ConfirmKey, tool, arguments);

    /// <summary>Uses up the token; throws when it is not a valid, unused token for exactly this request.</summary>
    public void RedeemConfirmToken(string token, string tool, IReadOnlyDictionary<string, string?> arguments) =>
        confirmTokens.Redeem(token, ConfirmKey, tool, arguments);

    private string ConfirmKey => $"{Account.Owner}/{Account.AccountId}";
}
