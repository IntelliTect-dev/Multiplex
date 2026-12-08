using Microsoft.AspNetCore.WebUtilities;
using Multiplex.Agents.ChatGpt;
using Multiplex.Server.Sites;

namespace Multiplex.Web.Agents;

/// <summary>
/// Finishes, with ChatGPT, a connector sign-in that Add to ChatGPT started (#360).
/// </summary>
/// <remarks>
/// When the person finishes signing in to a service, Multiplex's authorization server sends their browser back to the
/// client's return address with the code. For ChatGPT that is its <c>/connector_platform_oauth_redirect</c> page, and
/// that page finishes only a sign-in that ChatGPT's own UI started: it reads state ChatGPT keeps in the browser, and
/// without it shows "Missing OAuth callback data" and never redeems the code. So for a sign-in this server started
/// (its <c>state</c> is in <see cref="ChatGptPendingSignIns"/> for the same person), this wraps the completer: it posts
/// the return address to ChatGPT's callback API with the person's stored ChatGPT sign-in, as ChatGPT's page would,
/// and sends the browser to Multiplex's own page that says how it went. Every other sign-in is passed through unchanged.
/// </remarks>
public sealed class ChatGptSignInCompleter(
    IAuthorizationCompleter inner,
    ChatGptPendingSignIns pending,
    ChatGptSessions sessions,
    IHttpClientFactory http,
    IMultiplexAddress address,
    ILogger<ChatGptSignInCompleter> logger) : IAuthorizationCompleter
{
    /// <summary>The page the person lands on after a sign-in this server finished with ChatGPT.</summary>
    public const string DonePath = "/agents/chatgpt/connected";

    public Task<PendingAuthorization?> FindAsync(string pendingId, CancellationToken ct) => inner.FindAsync(pendingId, ct);

    public Task<Uri> FailAsync(string pendingId, string error, string description, CancellationToken ct) =>
        inner.FailAsync(pendingId, error, description, ct);

    public async Task<Uri> CompleteAsync(string pendingId, string owner, SiteAccount? account, CancellationToken ct)
    {
        var back = await inner.CompleteAsync(pendingId, owner, account, ct);
        if (!string.Equals(back.GetLeftPart(UriPartial.Path), ChatGptAgentClient.CallbackUrl, StringComparison.Ordinal)
            || QueryHelpers.ParseQuery(back.Query).TryGetValue("state", out var states) is false
            || states.ToString() is not { Length: > 0 } state
            || await pending.TakeAsync(owner, state, ct) is not { } slug)
        {
            return back;
        }

        string outcome;
        if (await sessions.GetAsync(owner, ct) is not { } session)
        {
            outcome = "no-session";
        }
        else
        {
            try
            {
                var client = new ChatGptAgentClient(http.CreateClient(ChatGptConnectorEndpoints.HttpClientName), session);
                outcome = await client.CompleteSignInAsync(back, ct) ? "connected" : "not-active";
            }
            catch (ChatGptException ex)
            {
                outcome = ex.Failure switch
                {
                    ChatGptFailure.SignedOut => "signed-out",
                    ChatGptFailure.Blocked => "blocked",
                    ChatGptFailure.Changed => "changed",
                    _ => "failed",
                };
            }
        }
        logger.LogInformation("Finished the ChatGPT connector sign-in for {Site} from Multiplex: {Outcome}.", slug, outcome);
        return new Uri(QueryHelpers.AddQueryString(address.BaseUrl + DonePath,
            new Dictionary<string, string?> { ["service"] = slug, ["outcome"] = outcome }));
    }
}
