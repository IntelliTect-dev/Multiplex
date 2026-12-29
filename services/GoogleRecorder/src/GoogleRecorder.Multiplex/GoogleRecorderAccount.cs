using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;
using Multiplex.Sites.GoogleRecorder;

namespace Multiplex.Web.Services.GoogleRecorder;

/// <summary>When each account's session was last renewed, so one account is renewed by one call at a time and at most once a minute.</summary>
public sealed class GoogleRecorderRenewals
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
public sealed class GoogleRecorderAccount(
    IHttpContextAccessor httpContext,
    IServiceProvider services,
    GoogleRecorderRenewals renewals,
    TimeProvider time,
    ILogger<GoogleRecorderAccount> log)
{
    private const string Slug = GoogleRecorderServiceRegistration.Slug;

    public const string NoSignInMessage =
        "There is no Google sign-in for this account yet. Reconnect the Google Recorder connector to sign in.";

    public const string ReconnectMessage =
        "Your Google sign-in for Google Recorder has ended. Reconnect the Google Recorder connector " +
        "(in Claude or ChatGPT, open the connector and choose Connect) to sign in again, then retry.";

    public const string RetryShortlyMessage =
        "Could not renew your Google sign-in for Google Recorder just now; try again shortly. If this keeps " +
        "happening, reconnect the Google Recorder connector.";

    /// <summary>Runs <paramref name="call"/> with the account's session, and once more with a renewed one when Google refused the first.</summary>
    public async Task<T> RunAsync<T>(Func<GoogleRecorderSession, Task<T>> call, CancellationToken ct)
    {
        var (owner, accountId) = SiteClaims.AccountOf(httpContext.HttpContext?.User) is { } a && a.Site == Slug
            ? (a.Owner, a.AccountId)
            // The access gate authenticates every request to this address before it gets here.
            : throw new McpException("This request is not signed in to a Google account. Reconnect the Google Recorder connector.");
        try
        {
            var session = await LoadAsync(owner, accountId, ct).ConfigureAwait(false) ?? throw new McpException(NoSignInMessage);
            try
            {
                return await call(session).ConfigureAwait(false);
            }
            catch (GoogleRecorderSignedOutException)
            {
                return await call(await RenewAsync(owner, accountId, session, ct).ConfigureAwait(false)).ConfigureAwait(false);
            }
        }
        catch (GoogleRecorderSignedOutException)
        {
            throw new McpException(ReconnectMessage);
        }
        catch (SiteException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    private async Task<GoogleRecorderSession> RenewAsync(string owner, string accountId, GoogleRecorderSession refused, CancellationToken ct)
    {
        var state = renewals.For(owner, accountId);
        await state.Lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Another call may have renewed it already.
            if (await LoadAsync(owner, accountId, ct).ConfigureAwait(false) is { } stored && stored.Cookie != refused.Cookie) return stored;
            var refresher = services.GetService<ISiteSessionRefresher>() ?? throw new McpException(ReconnectMessage);
            var now = time.GetUtcNow();
            if (state.Last is { } last && now - last < GoogleRecorderRenewals.Cooldown) throw new McpException(RetryShortlyMessage);
            state.Last = now;

            log.LogInformation("Renewing the Google Recorder session of account {Account}.", Tag(accountId));
            string? json;
            try
            {
                json = await refresher.RefreshAsync(owner, Slug, accountId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // The type only: a message could carry page content.
                log.LogError("Renewing the Google Recorder session of account {Account} failed ({Error}).", Tag(accountId), ex.GetType().Name);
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

    private async Task<GoogleRecorderSession?> LoadAsync(string owner, string accountId, CancellationToken ct) =>
        Usable(accountId, await (services.GetService<ISiteSessionStore>()
                                 ?? throw new McpException("Google sign-in is not set up on this server (no session store)."))
            .GetAsync(owner, Slug, accountId, ct).ConfigureAwait(false));

    /// <summary>The stored session, when it is readable and is this account's own.</summary>
    private static GoogleRecorderSession? Usable(string accountId, string? json) =>
        GoogleRecorderSession.FromJson(json) is { } session && string.Equals(session.Email, accountId, StringComparison.OrdinalIgnoreCase) ? session : null;

    /// <summary>The account in a log line: a hash, never the email.</summary>
    private static string Tag(string accountId) =>
        "acct-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(accountId.Trim().ToLowerInvariant())))[..10];
}
