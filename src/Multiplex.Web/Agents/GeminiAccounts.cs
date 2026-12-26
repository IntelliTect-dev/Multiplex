using Multiplex.Agents.Gemini;
using Multiplex.Server.SignIn;

namespace Multiplex.Web.Agents;

/// <summary>Runs Gemini calls as a person, on the Google sign-in they made for it, and renews that sign-in once when Google refuses it.</summary>
public sealed class GeminiAccounts(DirectSignIn signIn, ISiteSessionRefresher refresher, IHttpClientFactory http, GeminiPageTokens pages, TimeProvider time)
{
    public const string HttpClientName = "gemini-agent";

    /// <summary>The Google account the person signed in with for Gemini, or null when they have not.</summary>
    public async Task<string?> AccountAsync(string owner, CancellationToken ct) => (await SessionAsync(owner, ct))?.Email;

    /// <summary>
    /// Runs <paramref name="call"/>. A session Google refuses is renewed from its browser profile, and the call runs once more.
    /// </summary>
    /// <exception cref="GeminiException">The call failed; <see cref="GeminiFailure.SignedOut"/> when the person must sign in again.</exception>
    public async Task<T> RunAsync<T>(string owner, Func<GeminiAgentClient, Task<T>> call, Action<string, int>? onStep, CancellationToken ct)
    {
        var session = await SessionAsync(owner, ct) ?? throw new GeminiException(GeminiFailure.SignedOut, "No Google sign-in is stored for Gemini.");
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
                throw new GeminiException(GeminiFailure.Failed, "The Google sign-in could not be renewed just now.", refresh);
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
