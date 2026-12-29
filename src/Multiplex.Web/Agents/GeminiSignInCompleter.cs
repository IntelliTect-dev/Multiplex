using Microsoft.AspNetCore.WebUtilities;
using Multiplex.Agents.Gemini;
using Multiplex.Server.Sites;
using Multiplex.Web.Pages;
using Multiplex.Server.Auth;

namespace Multiplex.Web.Agents;

/// <summary>
/// Finishes, with Gemini, a sign-in that Add to Gemini started (#316). When the person allows the service, the authorization
/// server sends them back to Google's redirect address. Gemini's own page would finish only a link its own tab started, so for a
/// link this server started (its <c>state</c> is in <see cref="GeminiPendingLinks"/> for the same person, who agreed to Google's
/// notice) this finishes the link, saves the app, and sends the browser to Multiplex's page that says how it went. Every other
/// sign-in is passed through unchanged.
/// </summary>
public sealed class GeminiSignInCompleter(IAuthorizationCompleter inner, GeminiPendingLinks pending, GeminiAccounts accounts,
    AuthenticatedEndpoints endpoints, IMultiplexAddress address, ILogger<GeminiSignInCompleter> logger) : IAuthorizationCompleter
{
    /// <summary>The page the person lands on after a sign-in this server finished with Gemini.</summary>
    public const string DonePath = "/agents/gemini/connected";

    public Task<PendingAuthorization?> FindAsync(string pendingId, CancellationToken ct) => inner.FindAsync(pendingId, ct);

    public Task<Uri> FailAsync(string pendingId, string error, string description, CancellationToken ct) =>
        inner.FailAsync(pendingId, error, description, ct);

    public async Task<Uri> CompleteAsync(string pendingId, string owner, SiteAccount? account, CancellationToken ct)
    {
        var back = await inner.CompleteAsync(pendingId, owner, account, ct);
        // The code is granted from here on, and the pending authorization is gone: nothing below may throw, and nothing may be
        // cancelled by the person's request, or they are left with an error and an unusable code.
        if (!GeminiAgentClient.IsReturn(back, out _, out var state)) return back;
        GeminiPendingLink? link;
        try
        {
            link = await pending.TakeAsync(owner, state, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("The pending Gemini links could not be read ({Error}); returning to Google.", ex.GetType().Name);
            return back;
        }
        if (link is null) return back;

        var steps = new List<string>();
        var outcome = await FinishAsync(owner, link, back, steps);
        try
        {
            await pending.EndedAsync(owner, link.Id, outcome, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("How a Gemini add ended could not be kept for the home page ({Error}).", ex.GetType().Name);
        }
        logger.LogInformation("Finished adding {Site} to Gemini: {Steps}; ended {Outcome}.", link.Slug, string.Join(", ", steps), outcome);
        return new Uri(QueryHelpers.AddQueryString(address.BaseUrl + DonePath,
            new Dictionary<string, string?> { ["service"] = link.Slug, ["outcome"] = outcome }));
    }

    private async Task<string> FinishAsync(string owner, GeminiPendingLink pendingLink, Uri back, List<string> steps)
    {
        try
        {
            if (endpoints.All.FirstOrDefault(s => string.Equals(s.Slug, pendingLink.Slug, StringComparison.OrdinalIgnoreCase)) is not { } service) return "failed";
            var link = pendingLink.Link;
            var finished = false;
            return await accounts.RunAsync(owner, async client =>
            {
                // The code works once, so a renewed session goes on after it rather than sending it again.
                if (!finished) await client.FinishLinkAsync(link, back, CancellationToken.None);
                finished = true;
                // An app of this address that is already there keeps the new link when it has the same one; else it makes way.
                var there = (await client.ListAppsAsync(CancellationToken.None)).Where(a => GeminiConnectorEndpoints.IsFor(a, service)).ToList();
                if (there.Any(a => a.ServiceId == link.ServiceId)) return GeminiConnectorEndpoints.Connected;
                foreach (var old in there) await client.DeleteAppAsync(old.Id, CancellationToken.None);
                await client.CreateAppAsync(link, IndexModel.ConnectorName(service), CancellationToken.None);
                return GeminiConnectorEndpoints.Connected;
            }, (step, status) => steps.Add($"{step} {status}"), CancellationToken.None, onlyAs: pendingLink.Account);
        }
        catch (GeminiException ex)
        {
            return GeminiConnectorEndpoints.ReasonOf(ex.Failure);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Finishing a Gemini app failed ({Error}).", ex.GetType().Name);
            return "failed";
        }
    }
}
