using System.ComponentModel;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Multiplex.Web.Services.Grammarly;

/// <summary>
/// Grammarly Pro: the guest service's tools with the same shapes, named grammarly_pro_* (a person adds one of the two connectors,
/// so this one offers everything the guest one does), run by the same client, as the person's own signed-in Grammarly account, so
/// their plan's suggestions come back. A session Grammarly refuses is renewed once; failing that, the person is asked
/// to sign in again. It never checks as a guest.
/// </summary>
[McpServerToolType]
[McpEndpoint(GrammarlyServiceRegistration.ProSlug)]
public static class GrammarlyProTools
{
    [McpServerTool(Name = "grammarly_pro_check", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("Checks text with Grammarly as the person's own signed-in Grammarly account, with every suggestion their " +
                 "plan includes, and returns its corrections: each with an id, begin and end (character positions in the text), " +
                 "original, replacement and any alternatives, title, a plain-text explanation, category, group, outcome " +
                 "(Correctness, Clarity and so on), whether it is a whole-sentence rewrite and whether it is a paid suggestion. " +
                 "Also overallScore (out of 100, null for a very short text) and hiddenPremiumCount: suggestions the account's " +
                 "plan does not include. Pass ids to grammarly_pro_apply to apply chosen corrections, or call it with all=true " +
                 "to apply every one. At most 20,000 characters per call.")]
    public static Task<CallToolResult> Check(
        GrammarlyClient grammarly,
        GrammarlyProSessions sessions,
        IHttpContextAccessor http,
        IServiceProvider services,
        [Description("The text to check, as plain text.")] string text,
        CancellationToken ct = default) =>
        GrammarlyTools.Run(() => CheckAsync(grammarly, sessions, http, services, text, ct));

    [McpServerTool(Name = "grammarly_pro_apply", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("Applies Grammarly corrections to text and returns the corrected text, what was applied and what was skipped " +
                 "with the reason. Either pass ids from grammarly_pro_check for the same text (an alternative's id applies that " +
                 "alternative instead), which needs no second check, or all=true to check the text as the signed-in account " +
                 "and apply every correction that has a replacement. When two corrections overlap, the first one listed is " +
                 "applied and the other skipped. A correction whose text has changed since the check is skipped: check again.")]
    public static Task<CallToolResult> Apply(
        GrammarlyClient grammarly,
        GrammarlyProSessions sessions,
        IHttpContextAccessor http,
        IServiceProvider services,
        [Description("The same text that was checked.")] string text,
        [Description("Correction ids from grammarly_pro_check, in order of preference. Leave out with all=true.")] string[]? ids = null,
        [Description("true to check the text and apply every correction. Default false.")] bool all = false,
        CancellationToken ct = default)
    {
        GrammarlyTools.RequireIdsOrAll(ids, all);
        if (all) return GrammarlyTools.Run(() => GrammarlyClient.ApplyAllAsync(text, CheckAsync(grammarly, sessions, http, services, text, ct)));
        return GrammarlyTools.Run(() =>
        {
            GrammarlyClient.RequireText(text);
            return Task.FromResult(GrammarlyEdits.Apply(text, ids!));
        });
    }

    private static async Task<GrammarlyCheckAnswer> CheckAsync(GrammarlyClient grammarly, GrammarlyProSessions sessions,
        IHttpContextAccessor http, IServiceProvider services, string text, CancellationToken ct)
    {
        GrammarlyClient.RequireText(text);
        var account = SiteClaims.AccountOf(http.HttpContext?.User);
        if (account is not { } a || a.Site != GrammarlyServiceRegistration.ProSlug)
        {
            // The access gate authenticates every /grammarly-pro/mcp request before it gets here.
            throw new McpException("This request is not signed in to a Grammarly account. Reconnect the Grammarly Pro connector.");
        }
        var session = await sessions.LoadAsync(services, a.Owner, a.AccountId, ct).ConfigureAwait(false);
        return await grammarly.CheckSignedInAsync(text, session,
            (rejected, token) => sessions.RenewAsync(services, a.Owner, a.AccountId, rejected, token), ct).ConfigureAwait(false);
    }
}
