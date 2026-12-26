using Microsoft.AspNetCore.WebUtilities;
using Multiplex.Agents.ChatGpt;
using Multiplex.Secrets;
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
        // The code is granted from here on, and the pending authorization is gone: nothing below may throw, and nothing
        // may be cancelled by the person's request, or they are left with an error and an unusable code (#360 review).
        if (!string.Equals(back.GetLeftPart(UriPartial.Path), ChatGptAgentClient.CallbackUrl, StringComparison.Ordinal)
            || QueryHelpers.ParseQuery(back.Query).TryGetValue("state", out var states) is false
            || states.ToString() is not { Length: > 0 } state)
        {
            return back;
        }
        string? slug;
        try
        {
            slug = await pending.TakeAsync(owner, state, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cannot tell whether the button started it: return to ChatGPT as before this change.
            logger.LogWarning("The pending ChatGPT sign-ins could not be read ({Error}); returning to ChatGPT.", ex.GetType().Name);
            return back;
        }
        if (slug is null) return back;

        var steps = new List<string>();
        var outcome = await FinishWithChatGptAsync(owner, back, steps);
        logger.LogInformation("Finished the ChatGPT connector sign-in for {Site} from Multiplex: {Steps}; ended {Outcome}.", slug,
            steps.Count == 0 ? "no ChatGPT calls" : string.Join(", ", steps), outcome);
        return new Uri(QueryHelpers.AddQueryString(address.BaseUrl + DonePath,
            new Dictionary<string, string?> { ["service"] = slug, ["outcome"] = outcome }));
    }

    private async Task<string> FinishWithChatGptAsync(string owner, Uri back, List<string> steps)
    {
        try
        {
            if (await sessions.GetAsync(owner, CancellationToken.None) is not { } session) return "no-session";
            var client = new ChatGptAgentClient(http.CreateClient(ChatGptConnectorEndpoints.HttpClientName), session,
                (step, status) => steps.Add($"{step} {status}"));
            return await client.CompleteSignInAsync(back, CancellationToken.None) ? "connected" : "not-active";
        }
        catch (ChatGptException ex) when (ex.Failure == ChatGptFailure.SignedOut)
        {
            // ChatGPT refused the stored sign-in: forget it, as the button does, so the page's advice is true.
            try
            {
                await sessions.RemoveAsync(owner);
            }
            catch (Exception remove) when (remove is IOException or UnauthorizedAccessException or SecretVaultException)
            {
                logger.LogWarning("The refused ChatGPT sign-in could not be removed ({Error}).", remove.GetType().Name);
            }
            return "signed-out";
        }
        catch (ChatGptException ex)
        {
            return ex.Failure switch
            {
                ChatGptFailure.Blocked => "blocked",
                ChatGptFailure.Changed => "changed",
                _ => "failed",
            };
        }
        catch (Exception ex)
        {
            logger.LogWarning("Finishing a ChatGPT connector sign-in failed ({Error}).", ex.GetType().Name);
            return "failed";
        }
    }
}
