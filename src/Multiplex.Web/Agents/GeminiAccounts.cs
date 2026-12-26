using Multiplex.Agents.Gemini;
using Multiplex.Server.SignIn;

namespace Multiplex.Web.Agents;

/// <summary>Runs Gemini calls as a person, on the Google sign-in they made for it, and renews that sign-in once when Google refuses it.</summary>
public sealed class GeminiAccounts(DirectSignIn signIn, ISiteSessionRefresher refresher, IHttpClientFactory http, GeminiPageTokens pages, TimeProvider time)
{
    public const string HttpClientName = "gemini-agent";

    /// <summary>How long no call goes to Google after it asked for a check or said there were too many requests.</summary>
    internal static readonly TimeSpan Pause = TimeSpan.FromMinutes(15);

    private long _pausedUntil;

    /// <summary>The Google account the person signed in with for Gemini, or null when they have not.</summary>
    public async Task<string?> AccountAsync(string owner, CancellationToken ct) => (await SessionAsync(owner, ct))?.Email;

    /// <summary>
    /// Runs <paramref name="call"/>. A session Google refuses is renewed from its browser profile, and the call runs once more.
    /// </summary>
    /// <param name="onlyAs">When given, the Google account the call must run as; another one in use now fails the call.</param>
    /// <exception cref="GeminiException">The call failed; <see cref="GeminiFailure.SignedOut"/> when the person must sign in again.</exception>
    public async Task<T> RunAsync<T>(string owner, Func<GeminiAgentClient, Task<T>> call, Action<string, int>? onStep, CancellationToken ct,
        string? onlyAs = null)
    {
        if (time.GetUtcNow().Ticks < Interlocked.Read(ref _pausedUntil))
            throw new GeminiException(GeminiFailure.Blocked, "Google asked for a check a short time ago; no call was made.");
        try
        {
            return await RunNowAsync(owner, call, onStep, onlyAs, ct);
        }
        catch (GeminiException ex) when (ex.Failure == GeminiFailure.Blocked)
        {
            Interlocked.Exchange(ref _pausedUntil, (time.GetUtcNow() + Pause).Ticks);
            throw;
        }
    }

    private async Task<T> RunNowAsync<T>(string owner, Func<GeminiAgentClient, Task<T>> call, Action<string, int>? onStep, string? onlyAs, CancellationToken ct)
    {
        var session = await SessionAsync(owner, ct) ?? throw new GeminiException(GeminiFailure.SignedOut, "No Google sign-in is stored for Gemini.");
        if (onlyAs is not null && session.Email != onlyAs)
            throw new GeminiException(GeminiFailure.Failed, "Another Google account is in use for Gemini now.");
        try
        {
            return await call(ClientFor(session, onStep));
        }
        catch (GeminiException ex) when (ex.Failure == GeminiFailure.SignedOut)
        {
            GeminiSession? renewed;
            try
            {
                renewed = GeminiSession.FromJson(await refresher.RefreshAsync(owner, GeminiSignInDefinition.SiteSlug, session.Email, ct));
            }
            catch (SiteRefreshException refresh)
            {
                // Google refused the session and its browser profile did not renew it: a new sign-in is what helps.
                throw new GeminiException(GeminiFailure.SignedOut, "The Google sign-in could not be renewed.", refresh);
            }
            if (renewed is null || renewed == session) throw;
            return await call(ClientFor(renewed, onStep));
        }
    }

    private GeminiAgentClient ClientFor(GeminiSession session, Action<string, int>? onStep) =>
        new(http.CreateClient(HttpClientName), pages, time, session, onStep);

    private async Task<GeminiSession?> SessionAsync(string owner, CancellationToken ct) =>
        await signIn.CurrentAsync(owner, GeminiSignInDefinition.SiteSlug, ct) is { } current ? GeminiSession.FromJson(current.Session) : null;
}
