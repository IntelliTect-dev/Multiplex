using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Docs = Multiplex.Web.Services.Grammarly.GrammarlyDocs;

namespace Multiplex.Web.Services.Grammarly;

[McpServerToolType]
[McpEndpoint(GrammarlyServiceRegistration.Slug)]
public static class GrammarlyTools
{
    [McpServerTool(Name = "grammarly_check", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.Check)]
    public static Task<CallToolResult> Check(
        GrammarlyClient grammarly,
        [Description(Docs.Text)] string text,
        CancellationToken ct = default) =>
        Run(() => grammarly.CheckAsync(text, ct));

    [McpServerTool(Name = "grammarly_apply", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.Apply)]
    public static Task<CallToolResult> Apply(
        GrammarlyClient grammarly,
        [Description(Docs.AppliedText)] string text,
        [Description(Docs.Ids)] string[]? ids = null,
        [Description(Docs.All)] bool all = false,
        CancellationToken ct = default)
    {
        RequireIdsOrAll(ids, all);
        if (all) return Run(() => grammarly.ApplyAllAsync(text, ct));
        return Run(() =>
        {
            GrammarlyClient.RequireText(text);
            return Task.FromResult(GrammarlyEdits.Apply(text, ids!));
        });
    }

    /// <summary>More ids than any check of the longest text Grammarly is given would return.</summary>
    public const int MaxIds = 2_000;

    internal static void RequireIdsOrAll(string[]? ids, bool all)
    {
        if (all == (ids is { Length: > 0 }))
            throw new McpException("Pass either ids (from the check) or all=true, not both and not neither.");
        if (ids is { Length: > MaxIds })
            throw new McpException($"Pass at most {MaxIds:N0} ids at a time.");
    }

    internal static async Task<CallToolResult> Run<T>(Func<Task<T>> call)
    {
        try
        {
            var answer = await call().ConfigureAwait(false);
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = JsonSerializer.Serialize(answer, GrammarlyJson.Options) }],
            };
        }
        catch (SiteException ex)
        {
            throw new McpException(ex.Message);
        }
    }
}
