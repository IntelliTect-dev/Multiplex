using System.ComponentModel;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Multiplex.Sites.GoogleTakeout;
using Docs = Multiplex.Sites.GoogleTakeout.GoogleTakeoutDocs;

namespace Multiplex.Web.Services.GoogleTakeout;

/// <summary>Google Takeout, <c>/googletakeout/mcp</c>: what the signed-in person can export, their exports, and canceling one.</summary>
[McpServerToolType]
[McpEndpoint(GoogleTakeoutServiceRegistration.Slug)]
public static class GoogleTakeoutTools
{
    private const string Prefix = GoogleTakeoutServiceRegistration.Slug + "_";
    private const string CancelTool = Prefix + "cancel_export";

    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // The text goes to an assistant, not into a page: keep it readable.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [McpServerTool(Name = Prefix + "list_products", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.ListProducts)]
    public static async Task<CallToolResult> ListProducts(
        GoogleTakeoutClient takeout,
        GoogleTakeoutAccount account,
        [Description(Docs.ProductId)] string? productId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(productId))
            return Answer(new { products = await account.RunAsync(s => takeout.ListProductsAsync(s, ct), ct).ConfigureAwait(false) });
        var parts = await account.RunAsync(s => takeout.ListChoicesAsync(s, productId, ct), ct).ConfigureAwait(false);
        return Answer(new { parts.Product.ProductId, parts.Product.Name, parts.Choices, parts.Complete });
    }

    [McpServerTool(Name = Prefix + "list_exports", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.ListExports)]
    public static async Task<CallToolResult> ListExports(GoogleTakeoutClient takeout, GoogleTakeoutAccount account, CancellationToken ct = default)
    {
        var history = await account.RunAsync(s => takeout.ListExportsAsync(s, ct), ct).ConfigureAwait(false);
        return Answer(new { exports = history.Exports.Select(View), history.Schedules, GoogleTakeoutClient.ManageUrl });
    }

    [McpServerTool(Name = Prefix + "get_export", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.GetExport)]
    public static async Task<CallToolResult> GetExport(
        GoogleTakeoutClient takeout,
        GoogleTakeoutAccount account,
        [Description(Docs.ExportId)] string exportId,
        CancellationToken ct = default) =>
        Answer(new { export = View(await account.RunAsync(s => takeout.GetExportAsync(s, exportId, ct), ct).ConfigureAwait(false)), GoogleTakeoutClient.ManageUrl });

    [McpServerTool(Name = CancelTool, ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true),
     Description(Docs.CancelExport)]
    public static async Task<CallToolResult> CancelExport(
        GoogleTakeoutClient takeout,
        GoogleTakeoutAccount account,
        ConfirmTokens confirmTokens,
        [Description(Docs.ExportId)] string exportId,
        [Description(Docs.ConfirmToken)] string? confirm_token = null,
        CancellationToken ct = default)
    {
        var arguments = new Dictionary<string, string?> { ["exportId"] = exportId.Trim().ToLowerInvariant() };
        if (string.IsNullOrWhiteSpace(confirm_token))
        {
            var export = await account.RunAsync(async s =>
            {
                var current = await takeout.GetExportAsync(s, exportId, ct).ConfigureAwait(false);
                GoogleTakeoutClient.RequireInProgress(current);
                return current;
            }, ct).ConfigureAwait(false);
            return Answer(new
            {
                confirmation_required = true,
                nothing_changed = true,
                export = View(export),
                confirm_token = confirmTokens.Issue(account.ConfirmKey, CancelTool, arguments),
                expires_in_seconds = (int)ConfirmTokens.Lifetime.TotalSeconds,
                next_step = $"Show the export to the person and ask whether to cancel it. Only if they agree, call {CancelTool} again " +
                            "with the same exportId plus this confirm_token.",
            });
        }
        confirmTokens.Redeem(confirm_token, account.ConfirmKey, CancelTool, arguments);
        var after = await account.RunAsync(s => takeout.CancelExportAsync(s, exportId, ct), ct).ConfigureAwait(false);
        return Answer(new
        {
            canceled = after.Status == TakeoutExportStatus.Canceled,
            note = after.Status switch
            {
                TakeoutExportStatus.Canceled => null,
                TakeoutExportStatus.InProgress => "Google accepted the cancellation but still shows the export in progress. Read it again in a minute.",
                _ => "The export ended before Google could cancel it.",
            },
            export = View(after),
        });
    }

    private static object View(TakeoutExport e) => new
    {
        e.ExportId,
        status = JsonNamingPolicy.SnakeCaseLower.ConvertName(e.Status.ToString()),
        e.ProgressPercent,
        created = Utc(e.Created),
        finished = Utc(e.Finished),
        expires = Utc(e.Expires),
        e.LinkByEmail,
        e.TotalBytes,
        e.MaxFileBytes,
        e.Products,
        e.Files,
    };

    private static string? Utc(DateTimeOffset? at) => at?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static CallToolResult Answer(object answer) => new() { Content = [new TextContentBlock { Text = JsonSerializer.Serialize(answer, s_json) }] };
}
