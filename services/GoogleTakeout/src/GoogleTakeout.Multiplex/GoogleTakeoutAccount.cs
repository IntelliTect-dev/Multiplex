using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;
using Multiplex.Sites.GoogleTakeout;

namespace Multiplex.Web.Services.GoogleTakeout;

/// <summary>When each account's session was last renewed, so one account is renewed by one call at a time and at most once a minute.</summary>
public sealed class GoogleTakeoutRenewals
{
    internal static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(1);

    internal sealed class State
    {
        public SemaphoreSlim Lock { get; } = new(1, 1);
        public DateTimeOffset? Last { get; set; }
    }

    private readonly ConcurrentDictionary<(string Owner, string AccountId), State> _states = new();

    internal State For(string owner, string accountId) => _states.GetOrAdd((owner, accountId), static _ => new State());
}

/// <summary>
/// The Google account one request acts for (scoped): that person's own stored session, one renewal in the server's browser
/// when Google no longer shows it signed in, and failures as short tool errors.
/// </summary>
public sealed class GoogleTakeoutAccount(
    IHttpContextAccessor httpContext,
    IServiceProvider services,
    GoogleTakeoutRenewals renewals,
    TimeProvider time,
    ILogger<GoogleTakeoutAccount> log)
{
    private const string Slug = GoogleTakeoutServiceRegistration.Slug;

    public const string NoSignInMessage =
        "There is no Google sign-in for this account yet. Reconnect the Google Takeout connector to sign in.";

    public const string ReconnectMessage =
        "Your Google sign-in for Google Takeout has ended. Reconnect the Google Takeout connector " +
        "(in Claude or ChatGPT, open the connector and choose Connect) to sign in again, then retry.";

    public const string RetryShortlyMessage =
        "Could not renew your Google sign-in for Google Takeout just now; try again shortly. If this keeps " +
        "happening, reconnect the Google Takeout connector.";

    /// <summary>What a confirm token is bound to: this person's use of this Google account.</summary>
    public string ConfirmKey => $"{Current.Owner}/{Current.AccountId}";

    /// <summary>The person and the Google account this request acts for.</summary>
    public (string Owner, string AccountId) Person => Current;

    private (string Owner, string AccountId) Current => SiteClaims.AccountOf(httpContext.HttpContext?.User) is { } a && a.Site == Slug
        ? (a.Owner, a.AccountId)
        // The access gate authenticates every request to this address before it gets here.
        : throw new McpException("This request is not signed in to a Google account. Reconnect the Google Takeout connector.");

    /// <summary>Runs <paramref name="call"/> with the account's session, and once more with a renewed one when Google refused the first.</summary>
    public async Task<T> RunAsync<T>(Func<GoogleTakeoutSession, Task<T>> call, CancellationToken ct)
    {
        var (owner, accountId) = Current;
        try
        {
            var session = await LoadAsync(owner, accountId, ct).ConfigureAwait(false) ?? throw new McpException(NoSignInMessage);
            try
            {
                return await call(session).ConfigureAwait(false);
            }
            catch (GoogleTakeoutSignedOutException)
            {
                return await call(await RenewAsync(owner, accountId, session, ct).ConfigureAwait(false)).ConfigureAwait(false);
            }
        }
        catch (GoogleTakeoutSignedOutException)
        {
            throw new McpException(ReconnectMessage);
        }
        catch (SiteException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    private async Task<GoogleTakeoutSession> RenewAsync(string owner, string accountId, GoogleTakeoutSession refused, CancellationToken ct)
    {
        var state = renewals.For(owner, accountId);
        await state.Lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Another call may have renewed it already.
            if (await LoadAsync(owner, accountId, ct).ConfigureAwait(false) is { } stored && stored.Cookie != refused.Cookie) return stored;
            var refresher = services.GetService<ISiteSessionRefresher>() ?? throw new McpException(ReconnectMessage);
            var now = time.GetUtcNow();
            if (state.Last is { } last && now - last < GoogleTakeoutRenewals.Cooldown) throw new McpException(RetryShortlyMessage);
            state.Last = now;

            log.LogInformation("Renewing the Google Takeout session of account {Account}.", Tag(accountId));
            string? json;
            try
            {
                json = await refresher.RefreshAsync(owner, Slug, accountId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // The type only: a message could carry page content.
                log.LogError("Renewing the Google Takeout session of account {Account} failed ({Error}).", Tag(accountId), ex.GetType().Name);
                throw new McpException(RetryShortlyMessage);
            }
            // Null: the refresher found the account signed out and has already revoked its grants.
            if (json is null) throw new McpException(ReconnectMessage);
            return Usable(accountId, json) is { } renewed && renewed.Cookie != refused.Cookie ? renewed : throw new McpException(RetryShortlyMessage);
        }
        finally
        {
            state.Lock.Release();
        }
    }

    private async Task<GoogleTakeoutSession?> LoadAsync(string owner, string accountId, CancellationToken ct) =>
        Usable(accountId, await (services.GetService<ISiteSessionStore>()
                                 ?? throw new McpException("Google sign-in is not set up on this server (no session store)."))
            .GetAsync(owner, Slug, accountId, ct).ConfigureAwait(false));

    /// <summary>The stored session, when it is readable and is this account's own.</summary>
    private static GoogleTakeoutSession? Usable(string accountId, string? json) =>
        GoogleTakeoutSession.FromJson(json) is { } session && string.Equals(session.Email, accountId, StringComparison.OrdinalIgnoreCase) ? session : null;

    /// <summary>The account in a log line: a hash, never the email.</summary>
    private static string Tag(string accountId) =>
        "acct-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(accountId.Trim().ToLowerInvariant())))[..10];
}
