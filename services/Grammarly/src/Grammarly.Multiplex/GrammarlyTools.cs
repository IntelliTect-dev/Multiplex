using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Multiplex.Web.Services.Grammarly;

[McpServerToolType]
[McpEndpoint(GrammarlyServiceRegistration.Slug)]
public static class GrammarlyTools
{
    [McpServerTool(Name = "grammarly_check", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("Checks text with Grammarly (as a guest, with Grammarly's free suggestions) and returns its corrections: " +
                 "each with an id, begin and end (character positions in the text), original, replacement and any alternatives, " +
                 "title, a plain-text explanation, category, group, outcome (Correctness, Clarity and so on) and whether it is a " +
                 "whole-sentence rewrite. Also overallScore (out of 100, null for a very short text) and hiddenPremiumCount: " +
                 "suggestions Grammarly shows only to paid accounts. Pass ids to grammarly_apply to apply chosen corrections, " +
                 "or call grammarly_apply with all=true to apply every one. At most 20,000 characters per call. " +
                 "With a paid Grammarly account, the Grammarly Pro connector checks as that account, with its full-sentence and other Pro suggestions.")]
    public static Task<CallToolResult> Check(
        GrammarlyClient grammarly,
        [Description("The text to check, as plain text.")] string text,
        CancellationToken ct = default) =>
        Run(() => grammarly.CheckAsync(text, ct));

    [McpServerTool(Name = "grammarly_apply", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("Applies Grammarly corrections to text and returns the corrected text, what was applied and what was skipped " +
                 "with the reason. Either pass ids from grammarly_check for the same text (an alternative's id applies that " +
                 "alternative instead), which needs no second check, or all=true to check the text and apply every correction " +
                 "that has a replacement. When two corrections overlap, the first one listed is applied and the other skipped. " +
                 "A correction whose text has changed since the check is skipped: check the new text again.")]
    public static Task<CallToolResult> Apply(
        GrammarlyClient grammarly,
        [Description("The same text that was checked.")] string text,
        [Description("Correction ids from grammarly_check, in order of preference. Leave out with all=true.")] string[]? ids = null,
        [Description("true to check the text and apply every correction. Default false.")] bool all = false,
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
