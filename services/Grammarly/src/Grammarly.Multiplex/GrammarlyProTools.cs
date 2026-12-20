using System.ComponentModel;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Docs = Multiplex.Web.Services.Grammarly.GrammarlyDocs;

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
     Description(Docs.ProCheck)]
    public static Task<CallToolResult> Check(
        GrammarlyClient grammarly,
        GrammarlyProSessions sessions,
        IHttpContextAccessor http,
        IServiceProvider services,
        [Description(Docs.Text)] string text,
        CancellationToken ct = default) =>
        GrammarlyTools.Run(() => CheckAsync(grammarly, sessions, http, services, text, ct));

    [McpServerTool(Name = "grammarly_pro_apply", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.ProApply)]
    public static Task<CallToolResult> Apply(
        GrammarlyClient grammarly,
        GrammarlyProSessions sessions,
        IHttpContextAccessor http,
        IServiceProvider services,
        [Description(Docs.AppliedText)] string text,
        [Description(Docs.ProIds)] string[]? ids = null,
        [Description(Docs.All)] bool all = false,
        CancellationToken ct = default)
    {
        GrammarlyTools.RequireIdsOrAll(ids, all);
        if (all) return GrammarlyTools.Run(() => GrammarlyClient.ApplyAllAsync(text, CheckAsync(grammarly, sessions, http, services, text, ct), GrammarlyEdits.ProCheckTool));
        return GrammarlyTools.Run(() =>
        {
            GrammarlyClient.RequireText(text);
            return Task.FromResult(GrammarlyEdits.Apply(text, ids!, GrammarlyEdits.ProCheckTool));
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
