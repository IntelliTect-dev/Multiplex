using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Multiplex.Sites.Delta;
using Multiplex.Sites.Delta.Tests;
using Multiplex.Tests.Services.TripIt;

namespace Multiplex.Tests.Services.Delta;

/// <summary>
/// Delta's two front ends given the same request (#235): the MCP tool <c>delta_request_reimbursement</c> and the
/// PowerShell command <c>Request-DeltaReimbursement</c>, run in a real pwsh from the module's build output. Both show
/// the Delta library's preview and report its errors, word for word.
/// </summary>
public sealed class DeltaFrontEndTests : IDisposable
{
    private const string Tool = "delta_request_reimbursement";

    /// <summary>What the MCP SDK puts before a tool error's own message.</summary>
    private const string ToolErrorPrefix = $"An error occurred invoking '{Tool}': ";

    /// <summary>A port nothing listens on: a call there never opens a connection, so nothing is filed.</summary>
    private static readonly Uri Nowhere = new("http://127.0.0.1:9/");

    /// <summary>The request, as (tool argument, PowerShell parameter, value).</summary>
    private static readonly (string Tool, string PowerShell, string Value)[] Fields =
    [
        ("first_name", "FirstName", "Pat"),
        ("middle_name", "MiddleName", "Q"),
        ("last_name", "LastName", "Doe"),
        ("email", "Email", "pat@example.com"),
        ("phone_number", "PhoneNumber", "206-555-0100"),
        ("address_line1", "AddressLine1", "1 Main St"),
        ("address_line2", "AddressLine2", "Apt 4"),
        ("city", "City", "Seattle"),
        ("state", "State", "WA"),
        ("postal_code", "PostalCode", "98101"),
        ("country", "Country", "US"),
        ("skymiles_number", "SkyMilesNumber", "1234567890"),
        ("confirmation_number", "ConfirmationNumber", "abc123"),
        ("ticket_number", "TicketNumber", "0061234567890"),
        ("flight_date", "FlightDate", "2026-05-01"),
        ("origin", "Origin", "lax"),
        ("destination", "Destination", "SEA"),
        ("flight_number", "FlightNumber", "0123"),
    ];

    private static readonly (string Type, decimal Amount, string Currency, string FileName, string Content)[] Expenses =
    [
        ("Hotel", 189m, "USD", "receipt-0.pdf", "%PDF-1.4 receipt 0"),
        ("meal", 23.5m, "cad", "receipt-1.pdf", "%PDF-1.4 receipt 1"),
    ];

    private readonly FakeDelta _delta = new();
    private readonly List<WebApplicationFactory<Program>> _factories = [];
    private readonly string _receipts = Directory.CreateTempSubdirectory("delta-front-ends-").FullName;

    public void Dispose()
    {
        foreach (var factory in _factories) factory.Dispose();
        Directory.Delete(_receipts, recursive: true);
    }

    [Fact]
    public async Task The_tool_and_the_command_show_the_same_preview_for_the_same_request()
    {
        var (isError, text) = await Mcp(new DeltaClient(new HttpClient(_delta))).CallAsync(Tool, ToolArguments());
        Assert.False(isError, text);
        var toolPreview = JsonDocument.Parse(text).RootElement.GetProperty("preview").GetString()!;

        var whatIf = await RunCommandAsync(PowerShellRequest() + " -WhatIf");

        Assert.Contains("Pat Q Doe", toolPreview);
        Assert.Contains("- Total CAD: 23.5", toolPreview);
        Assert.Equal("What if: " + toolPreview.ReplaceLineEndings("\n"), whatIf.Output.ReplaceLineEndings("\n").TrimEnd());
        Assert.Empty(_delta.Requests);
    }

    [Fact]
    public async Task The_tool_and_the_command_refuse_an_invalid_request_with_the_same_error()
    {
        var invalid = new Dictionary<string, string> { ["country"] = "CA", ["state"] = "Washington" };

        var (isError, toolError) = await Mcp(new DeltaClient(new HttpClient(_delta))).CallAsync(Tool, ToolArguments(invalid, secondReceipt: "receipt.heic"));
        var command = await RunCommandAsync(PowerShellRequest(invalid, secondReceipt: "receipt.heic") + " -Confirm:$false");

        Assert.True(isError);
        Assert.Contains("two-letter code", toolError);
        Assert.Contains("receipt.heic", toolError);
        Assert.StartsWith("DeltaInvalidRequest,", command.ErrorId);
        Assert.Equal(toolError, ToolErrorPrefix + command.ErrorMessage);
        Assert.Empty(_delta.Requests);
    }

    [Fact]
    public async Task The_tool_and_the_command_report_a_Delta_they_cannot_reach_with_the_same_error()
    {
        var mcp = Mcp(new DeltaClient(new DeltaClientOptions { BaseAddress = Nowhere, RequestTimeout = TimeSpan.FromSeconds(5) }));
        var (previewFailed, first) = await mcp.CallAsync(Tool, ToolArguments());
        Assert.False(previewFailed, first);
        var token = JsonDocument.Parse(first).RootElement.GetProperty("confirm_token").GetString()!;

        var (isError, toolError) = await mcp.CallAsync(Tool, ToolArguments(confirmToken: token));
        var command = await RunCommandAsync(PowerShellRequest() + " -Confirm:$false");

        Assert.True(isError);
        Assert.Contains("Nothing was filed with Delta", toolError);
        Assert.StartsWith("DeltaPrepareUploadFailed,", command.ErrorId);
        Assert.Equal(toolError, ToolErrorPrefix + command.ErrorMessage);
    }

    private McpTestClient Mcp(DeltaClient client)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<DeltaClient>();
            services.AddSingleton(client);
        }));
        _factories.Add(factory);
        return new McpTestClient(factory.CreateClient(), token: null, path: "/delta/mcp");
    }

    private static JsonObject ToolArguments(Dictionary<string, string>? changes = null, string? secondReceipt = null, string? confirmToken = null)
    {
        var arguments = new JsonObject();
        foreach (var (tool, _, value) in Fields) arguments[tool] = changes?.GetValueOrDefault(tool) ?? value;
        arguments["passengers_affected"] = 2;
        arguments["expenses"] = new JsonArray(Expenses.Select((e, i) => (JsonNode)new JsonObject
        {
            ["type"] = e.Type,
            ["amount"] = e.Amount,
            ["currency"] = e.Currency,
            ["file_name"] = i == 1 && secondReceipt is not null ? secondReceipt : e.FileName,
            ["content_base64"] = Convert.ToBase64String(Encoding.ASCII.GetBytes(e.Content)),
        }).ToArray());
        if (confirmToken is not null) arguments["confirm_token"] = confirmToken;
        return arguments;
    }

    /// <summary>The same request as <see cref="ToolArguments"/>, as a Request-DeltaReimbursement call with its receipts on disk.</summary>
    private string PowerShellRequest(Dictionary<string, string>? changes = null, string? secondReceipt = null)
    {
        var script = new StringBuilder("$expenses = @(\n");
        foreach (var (e, i) in Expenses.Select((e, i) => (e, i)))
        {
            var path = Path.Combine(_receipts, i == 1 && secondReceipt is not null ? secondReceipt : e.FileName);
            File.WriteAllText(path, e.Content);
            script.Append($"    New-DeltaExpense {e.Type} {e.Amount.ToString(System.Globalization.CultureInfo.InvariantCulture)} -Currency {e.Currency} -Path {Quote(path)}\n");
        }
        script.Append(")\nRequest-DeltaReimbursement -Expense $expenses -PassengersAffected 2");
        foreach (var (tool, powerShell, value) in Fields) script.Append($" -{powerShell} {Quote(changes?.GetValueOrDefault(tool) ?? value)}");
        return script.ToString();
    }

    private static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private sealed record CommandResult(string Output, string? ErrorId, string? ErrorMessage);

    /// <summary>
    /// Runs a Request-DeltaReimbursement call in pwsh, with the module's client pointed at <see cref="Nowhere"/>.
    /// Returns what it printed and the first error it wrote, as PowerShell shows it.
    /// </summary>
    private async Task<CommandResult> RunCommandAsync(string call)
    {
        var module = Path.Combine(AppContext.BaseDirectory, "powershell", "Delta", "Delta.psd1");
        Assert.True(File.Exists(module), $"The Delta module was not built into {module}.");
        var script = Path.Combine(_receipts, "run.ps1");
        File.WriteAllText(script, $$"""
            $ErrorActionPreference = 'Stop'
            Import-Module {{Quote(module)}}
            $nowhere = [Multiplex.Sites.Delta.DeltaClient]::new([Multiplex.Sites.Delta.DeltaClientOptions]@{
                BaseAddress = [Uri]{{Quote(Nowhere.ToString())}}; RequestTimeout = [TimeSpan]::FromSeconds(5) })
            [Multiplex.Sites.Delta.PowerShell.DeltaCmdlet].GetProperty('ClientFactory', [Reflection.BindingFlags]'NonPublic,Static').
                SetValue($null, [Func[Multiplex.Sites.Delta.DeltaClient]] { $nowhere }.GetNewClosure())
            {{call}} -ErrorVariable failed -ErrorAction SilentlyContinue
            if ($failed) {
                Write-Output ('##error ' + (@{ id = $failed[0].FullyQualifiedErrorId; message = $failed[0].ErrorDetails.Message } | ConvertTo-Json -Compress))
            }
            """);

        var start = new ProcessStartInfo("pwsh")
        {
            ArgumentList = { "-NoProfile", "-NonInteractive", "-File", script },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        using var pwsh = Process.Start(start) ?? throw new InvalidOperationException("pwsh did not start.");
        var output = pwsh.StandardOutput.ReadToEndAsync();
        var errors = pwsh.StandardError.ReadToEndAsync();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await pwsh.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            pwsh.Kill(entireProcessTree: true);
            await pwsh.WaitForExitAsync();
            Assert.Fail($"pwsh did not finish within a minute: {await errors}{await output}");
        }
        Assert.True(pwsh.ExitCode == 0, $"pwsh exited {pwsh.ExitCode}: {await errors}{await output}");

        var lines = (await output).ReplaceLineEndings("\n");
        var marker = lines.IndexOf("##error ", StringComparison.Ordinal);
        if (marker < 0) return new CommandResult(lines, null, null);
        using var error = JsonDocument.Parse(lines[(marker + "##error ".Length)..].Trim());
        return new CommandResult(lines[..marker], error.RootElement.GetProperty("id").GetString(), error.RootElement.GetProperty("message").GetString());
    }
}
