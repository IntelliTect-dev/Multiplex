using System.Management.Automation;
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Multiplex.Hosting;
using Multiplex.PowerShell;
using Multiplex.Sites.Grammarly.PowerShell;
using Multiplex.Tests.Services.Grammarly;
using Multiplex.Web.Services.Grammarly;
using PS = System.Management.Automation.PowerShell;

namespace Multiplex.Sites.Grammarly.Tests;

/// <summary>The commands share one process-wide client, so they run one at a time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CmdletCollection
{
    public const string Name = "Grammarly cmdlets";
}

/// <summary>
/// The PowerShell commands (#473), run in-process against the stand-in Grammarly the client's own tests use: the same
/// guest client the MCP tools use.
/// </summary>
[Collection(CmdletCollection.Name)]
public sealed class GrammarlyCmdletTests : IDisposable
{
    private const string Text = "She dont like rain.";

    private readonly FakeGrammarly _grammarly = new();

    public GrammarlyCmdletTests()
    {
        _grammarly.Check = text => [FakeGrammarly.Alert(1, text, "dont", ["doesn't"]), FakeGrammarly.Finished()];
        var gate = new GrammarlyGate(new SiteGate(
            new SiteGateOptions { Site = "Grammarly", PageSpacing = TimeSpan.Zero, PageJitter = TimeSpan.Zero }, TimeProvider.System));
        GrammarlyCmdlet.ClientFactory = () => new GrammarlyClient(new Clients(_grammarly), _grammarly, gate, TimeProvider.System,
            NullLogger<GrammarlyClient>.Instance);
        GrammarlyCmdlet.ResetClient();
    }

    public void Dispose() => GrammarlyCmdlet.ResetClient();

    private static (List<PSObject> Output, List<ErrorRecord> Errors) Run(string script)
    {
        using var ps = PS.Create();
        ps.AddScript($"Import-Module '{typeof(GrammarlyCmdlet).Assembly.Location}'\n" + script);
        var output = ps.Invoke().ToList();
        return (output, ps.Streams.Error.ToList());
    }

    private static void NoErrors(List<ErrorRecord> errors) =>
        Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => $"{e.FullyQualifiedErrorId}: {e.ErrorDetails?.Message ?? e.Exception.Message}")));

    [Fact]
    public void A_check_writes_the_corrections_with_their_ids()
    {
        var (output, errors) = Run($"Get-GrammarlySuggestion '{Text}'");

        NoErrors(errors);
        var answer = Assert.IsType<GrammarlyCheckAnswer>(Assert.Single(output).BaseObject);
        var correction = Assert.Single(answer.Corrections);
        Assert.Equal("dont", correction.Original);
        Assert.Equal("doesn't", correction.Replacement);
        Assert.NotNull(correction.Id);
    }

    [Fact]
    public void Each_piped_text_is_checked_once()
    {
        var (output, errors) = Run($"'{Text}', 'He dont know.' | Get-GrammarlySuggestion");

        NoErrors(errors);
        Assert.Equal(2, output.Count);
        Assert.Equal(2, _grammarly.Connections.Count);
    }

    [Fact]
    public void Repair_without_ids_checks_and_applies_every_correction()
    {
        var (output, errors) = Run($"Repair-GrammarlyText '{Text}'");

        NoErrors(errors);
        var answer = Assert.IsType<GrammarlyApplyAnswer>(Assert.Single(output).BaseObject);
        Assert.Equal("She doesn't like rain.", answer.Text);
        Assert.Single(_grammarly.Connections);
    }

    [Fact]
    public void Repair_with_ids_from_a_check_asks_Grammarly_nothing_more()
    {
        var (output, errors) = Run($"$ids = (Get-GrammarlySuggestion '{Text}').Corrections.Id; Repair-GrammarlyText '{Text}' -Id $ids");

        NoErrors(errors);
        var answer = Assert.IsType<GrammarlyApplyAnswer>(Assert.Single(output).BaseObject);
        Assert.Equal("She doesn't like rain.", answer.Text);
        Assert.Single(_grammarly.Connections);
    }

    [Fact]
    public void A_skip_names_the_module_command_not_the_tool()
    {
        var (output, errors) = Run($"Repair-GrammarlyText '{Text}' -Id not-an-id");

        NoErrors(errors);
        var answer = Assert.IsType<GrammarlyApplyAnswer>(Assert.Single(output).BaseObject);
        var skipped = Assert.Single(answer.Skipped);
        Assert.Contains("Get-GrammarlySuggestion", skipped.Reason);
        Assert.DoesNotContain("grammarly_check", skipped.Reason);
    }

    [Theory]
    [InlineData("@()")]
    [InlineData("$null")]
    [InlineData("(1..2001 | ForEach-Object { \"id$_\" })")]
    public void Ids_must_be_1_to_2000_and_never_mean_apply_all(string ids)
    {
        var (output, errors) = Run($"Repair-GrammarlyText '{Text}' -Id {ids}");

        Assert.Empty(output);
        Assert.Contains("ParameterArgumentValidationError", Assert.Single(errors).FullyQualifiedErrorId);
        Assert.Empty(_grammarly.Connections);
    }

    [Fact]
    public void Blank_text_is_refused_before_Grammarly_is_asked()
    {
        var (output, errors) = Run("Get-GrammarlySuggestion '  '");

        Assert.Empty(output);
        var error = Assert.Single(errors);
        Assert.Equal(ErrorCategory.InvalidArgument, error.CategoryInfo.Category);
        Assert.Equal("Give the text to check.", error.Exception.Message);
        Assert.Empty(_grammarly.Connections);
        Assert.Empty(_grammarly.TokenRequests);
    }

    [Fact]
    public void A_refusal_pauses_checks_and_says_until_when()
    {
        _grammarly.TokenAnswers.Enqueue(HttpStatusCode.Forbidden);

        var (_, first) = Run($"Get-GrammarlySuggestion '{Text}'");
        var (_, second) = Run($"Get-GrammarlySuggestion '{Text}'");

        Assert.Equal(ErrorCategory.LimitsExceeded, Assert.Single(first).CategoryInfo.Category);
        var paused = Assert.Single(second);
        Assert.Equal(ErrorCategory.LimitsExceeded, paused.CategoryInfo.Category);
        Assert.StartsWith("Grammarly.Paused", paused.FullyQualifiedErrorId);
        Assert.Contains("until", paused.Exception.Message);
        Assert.Single(_grammarly.TokenRequests);
    }

    [Fact]
    public void Committed_help_is_what_the_module_generates()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Grammarly.PowerShell", "en-US", GrammarlyHelp.FileName);
        Assert.True(File.Exists(path), $"Generate the help first: {path}");
        Assert.Equal(GrammarlyHelp.Generate(), File.ReadAllText(path));
    }

    [Fact]
    public void Every_command_has_a_description_and_the_manifest_exports_them_all()
    {
        var commands = MamlHelp.Commands(typeof(GrammarlyCmdlet).Assembly).ToList();
        var manifestPath = Path.Combine(Path.GetDirectoryName(typeof(GrammarlyCmdlet).Assembly.Location)!, "Grammarly.psd1");
        var state = System.Management.Automation.Runspaces.InitialSessionState.CreateDefault2();
        // Windows runs the format file only under a policy that allows it; elsewhere there is no policy to set.
        if (OperatingSystem.IsWindows()) state.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;
        using var ps = PS.Create(state);
        ps.AddScript($"Import-Module '{manifestPath}' -PassThru | Out-Null; (Get-Command -Module Grammarly).Name");
        var output = ps.Invoke().ToList();
        NoErrors(ps.Streams.Error.ToList());

        Assert.Equal(commands.Count, output.Count);
        Assert.All(commands, c => Assert.False(string.IsNullOrWhiteSpace(
            ((System.ComponentModel.DescriptionAttribute?)Attribute.GetCustomAttribute(c, typeof(System.ComponentModel.DescriptionAttribute)))?.Description)));
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
