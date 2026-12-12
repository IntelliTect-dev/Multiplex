using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using ModelContextProtocol.Protocol;
using Multiplex.Server.Auth;
using Multiplex.Server.Mcp;
using Multiplex.Server.Sites;
using Multiplex.Web.Tools;

namespace Multiplex.Web.Pages.Tools;

/// <summary>
/// The tools page (#410): runs any served service's tools from a form built from each tool's own input schema, as the
/// person signed in to Multiplex, with that person's own site account for the service. It holds no code for any one
/// service, so a tool a service adds or changes shows here as it is.
/// </summary>
public class IndexModel(WebToolRunner runner) : PageModel
{
    /// <summary>The slug of the chosen service, from the path.</summary>
    [FromRoute]
    public string? Slug { get; set; }

    /// <summary>The name of the chosen tool, from the query.</summary>
    [FromQuery(Name = "tool")]
    public string? ToolName { get; set; }

    public IReadOnlyList<AuthenticatedEndpoint> Services => runner.Services;

    public AuthenticatedEndpoint? Service { get; private set; }

    public IReadOnlyList<Tool> Tools { get; private set; } = [];

    public Tool? Selected { get; private set; }

    public IReadOnlyList<ToolField> Fields { get; private set; } = [];

    /// <summary>The site account a run uses; null when the service uses none, or the person has none yet.</summary>
    public SiteAccount? Account { get; private set; }

    /// <summary>The service acts on a site account and the person has none for it.</summary>
    public bool NeedsSiteSignIn { get; private set; }

    /// <summary>What was wrong with the posted form; nothing ran.</summary>
    public IReadOnlyList<string> Errors { get; private set; } = [];

    /// <summary>The result of the run, when one ran.</summary>
    public ToolResultView? Result { get; private set; }

    /// <summary>The arguments the run used, as JSON: sent back by Confirm, with the result's confirm token.</summary>
    public string? RunArguments { get; private set; }

    /// <summary>Whether this run was a Confirm.</summary>
    public bool Confirmed { get; private set; }

    /// <summary>The value a field shows: what was posted, else the schema's default.</summary>
    public IReadOnlyList<string> ValuesOf(ToolField field)
    {
        // After a Confirm: the values that ran.
        if (_confirmedValues is not null)
        {
            if (!_confirmedValues.TryGetValue(field.Name, out var ran)) return [];
            return ran.ValueKind != JsonValueKind.Array ? [Shown(ran)]
                : field.Kind == ToolFieldKind.Lines ? [string.Join('\n', ran.EnumerateArray().Select(Shown))]
                : field.Kind == ToolFieldKind.Choices ? [.. ran.EnumerateArray().Select(Shown)]
                : [Shown(ran)];
        }
        // After a Run: what was posted. A box left unticked posts nothing, and stays unticked.
        var posted = Request.HasFormContentType && HttpMethods.IsPost(Request.Method);
        if (posted && (Request.Form.ContainsKey(field.FormName) || field.Kind is ToolFieldKind.Check or ToolFieldKind.Choices))
            return [.. Request.Form[field.FormName].Select(v => v ?? "")];
        return field.Default is { } d
            ? field.Kind == ToolFieldKind.Choices && TryArray(d) is { } items ? items : [d]
            : [];
    }

    private Dictionary<string, JsonElement>? _confirmedValues;

    private static string Shown(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await LoadAsync(ct)) return NotFound();
        return Page();
    }

    /// <summary>Runs the chosen tool with the form's values.</summary>
    public async Task<IActionResult> OnPostRunAsync(CancellationToken ct)
    {
        if (!await LoadAsync(ct) || Selected is null) return NotFound();
        var (arguments, errors) = ToolForm.Read(Fields, name => Request.Form[name]);
        if (errors.Count > 0)
        {
            Errors = errors;
            return Page();
        }
        return await RunAsync(arguments, ct);
    }

    /// <summary>Runs the chosen tool again with the arguments of its preview, plus the preview's confirm token.</summary>
    public async Task<IActionResult> OnPostConfirmAsync([FromForm(Name = "arguments")] string? arguments,
        [FromForm(Name = ToolForm.ConfirmTokenArgument)] string? confirmToken, CancellationToken ct)
    {
        if (!await LoadAsync(ct) || Selected is null) return NotFound();
        Dictionary<string, JsonElement>? values = null;
        try
        {
            values = arguments is null ? null : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments);
        }
        catch (JsonException)
        {
        }
        if (values is null || string.IsNullOrEmpty(confirmToken) || !ToolForm.TakesConfirmToken(Selected.InputSchema))
        {
            Errors = ["The confirmation was incomplete. Run the tool again to get a fresh preview."];
            return Page();
        }
        values.Remove(ToolForm.ConfirmTokenArgument);
        _confirmedValues = new Dictionary<string, JsonElement>(values);
        values[ToolForm.ConfirmTokenArgument] = JsonSerializer.SerializeToElement(confirmToken);
        Confirmed = true;
        return await RunAsync(values, ct);
    }

    private async Task<IActionResult> RunAsync(Dictionary<string, JsonElement> arguments, CancellationToken ct)
    {
        WebToolRun run;
        try
        {
            run = await runner.RunAsync(User, Service!.Slug, Selected!.Name, arguments, ct);
        }
        catch (ModelContextProtocol.McpException e)
        {
            // A failure of the call itself, not an error the tool reported: say it, as the form's errors are said.
            Errors = [$"The tool could not be run: {e.Message}"];
            return Page();
        }
        switch (run)
        {
            case WebToolRun.Ran ran:
                Account = ran.Account;
                Result = ToolResultView.Of(ran.Result, ToolForm.TakesConfirmToken(Selected.InputSchema));
                arguments.Remove(ToolForm.ConfirmTokenArgument);
                RunArguments = JsonSerializer.Serialize(arguments);
                return Page();
            case WebToolRun.NeedsSiteSignIn:
                NeedsSiteSignIn = true;
                return Page();
            case WebToolRun.NotSignedIn:
                return Challenge();
            default:
                return NotFound();
        }
    }

    /// <summary>Finds the chosen service and tool; false when the path or query names one that is not served.</summary>
    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        if (Slug is null) return ToolName is null;
        Service = runner.Service(Slug);
        if (Service is null) return false;
        Tools = runner.ToolsOf(Service.Slug);
        Account = await runner.AccountForAsync(User, Service, ct);
        NeedsSiteSignIn = Service.NeedsSiteAccount && Account is null;
        if (ToolName is null) return true;
        Selected = Tools.FirstOrDefault(t => t.Name == ToolName);
        if (Selected is null) return false;
        Fields = ToolForm.FieldsOf(Selected.InputSchema);
        return true;
    }

    private static IReadOnlyList<string>? TryArray(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Array
                ? [.. doc.RootElement.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.GetRawText())]
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
