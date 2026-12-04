using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Text.Json;
using Multiplex.Sites.GoogleFlights;
using Multiplex.Sites.GoogleFlights.PowerShell;
using Multiplex.Tests.Services.TripIt;

namespace Multiplex.Tests.Services.GoogleFlights;

/// <summary>
/// The MCP tools and the PowerShell commands are two front ends over one library (#232): given the same answer from
/// Google, they list the same flights in the same order. The tools run over the real MCP pipeline; the commands run in
/// a real PowerShell runspace, each against its own client replaying the same recorded page.
/// </summary>
public sealed class GoogleFlightsFrontEndTests : IDisposable
{
    private readonly GoogleFlightsTestApp _app = new();
    private readonly RecordedGoogle _commandsGoogle = new();
    private readonly GoogleFlightsClient _commandsClient;
    private readonly Func<GoogleFlightsClient> _sessionClient = GoogleFlightsCmdlet.ClientFactory;

    /// <summary>A hosted PowerShell sends Microsoft usage telemetry unless told not to; the tests send nothing anywhere.</summary>
    static GoogleFlightsFrontEndTests() => Environment.SetEnvironmentVariable("POWERSHELL_TELEMETRY_OPTOUT", "1");

    public GoogleFlightsFrontEndTests()
    {
        _commandsClient = new GoogleFlightsClient(
            new GoogleFlightsClientOptions { BurstRequests = 100, MaxRetries = 0 }, new RecordedDay(), _commandsGoogle);
        GoogleFlightsCmdlet.ClientFactory = () => _commandsClient;
    }

    [Fact]
    public async Task A_search_lists_the_same_flights_in_the_same_order_from_the_tool_and_from_Find_Flight()
    {
        // H7: Google's 4 best, then 94 others that Google ranks by price alone; the stops rule (#134) moves the $184
        // United nonstop up from 58th. The tool lists the first 30 and the command returns all 98 (#134), in one order.
        _app.Google.AnswerPage("one-way-full-2026-11-24");
        _commandsGoogle.AnswerPage("one-way-full-2026-11-24");

        var tool = await CallAsync(_app.Mcp(), "search_flights", new { origin = "SEA", destination = "DEN", departure_date = "2026-12-15" });
        var command = Invoke("Find-Flight", new() { ["Origin"] = "SEA", ["Destination"] = "DEN", ["DepartureDate"] = new DateTime(2026, 12, 15) });

        var listed = Listed(tool);
        Assert.Equal(30, listed.Length);
        Assert.Contains(listed, f => f.Flights == "UA1411");
        Assert.Equal(98, tool.GetProperty("total_flights").GetInt32());
        Assert.Equal(98, command.Length);
        Assert.Equal(listed, command.Take(listed.Length).Select(Returned));
    }

    [Fact]
    public async Task A_round_trips_returns_are_the_same_flights_in_the_same_order_from_the_tool_and_from_Get_FlightReturn()
    {
        // H9: the return page with Delta DL2759 pinned, 4 best and 17 others: every one fits in one answer.
        _app.Google.AnswerPageWith("direct-http-flow-2026-11-20", 0).AnswerPage("return-leg-full-2026-11-24");
        _commandsGoogle.AnswerPage("return-leg-full-2026-11-24");
        var mcp = _app.Mcp();
        var outbound = await CallAsync(mcp, "search_flights", new
        {
            origin = "SEA", destination = "DEN", departure_date = "2026-12-15", return_date = "2026-12-22", exclude_basic_economy = false,
        });
        var delta = outbound.GetProperty("flights").EnumerateArray()
            .First(f => f.GetProperty("segments")[0].GetProperty("flight").GetString() == "DL2759").GetProperty("selection").GetString()!;

        var tool = await CallAsync(mcp, "get_return_flights", new { selection = delta });
        var command = Invoke("Get-FlightReturn", new() { ["Selection"] = FlightSelection.FromHandle(delta) });

        var listed = Listed(tool);
        Assert.Equal(21, listed.Length);
        Assert.Equal(listed, command.Select(Returned));
    }

    [Fact]
    public async Task A_refusal_is_reported_as_throttled_by_the_tool_and_by_Find_Flight()
    {
        // The library classifies the failure once (#232); each front end only words it: the AI is told not to retry
        // before a time, the PowerShell session gets a ResourceBusy error that says when to try again.
        const string unsupported = "https://www.google.com/travel/flights/unsupported?tfs=x&ucpp=y";
        _app.Google.AnswerRedirect(unsupported);
        _commandsGoogle.AnswerRedirect(unsupported);

        var (isError, text) = await _app.Mcp().CallAsync("search_flights", new { origin = "SEA", destination = "DEN", departure_date = "2026-12-15" });
        var (output, errors) = Run("Find-Flight", new() { ["Origin"] = "SEA", ["Destination"] = "DEN", ["DepartureDate"] = new DateTime(2026, 12, 15) });

        Assert.True(isError);
        Assert.Matches(@"Do not retry before \d{4}-\d\d-\d\d \d\d:\d\d:\d\dZ; tell the user instead\.", text);
        Assert.Empty(output);
        var error = Assert.Single(errors);
        Assert.Equal(ErrorCategory.ResourceBusy, error.CategoryInfo.Category);
        Assert.StartsWith("GoogleFlightsRefused", error.FullyQualifiedErrorId, StringComparison.Ordinal);
        Assert.Contains("Try again after", error.ErrorDetails.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_bad_request_and_an_unavailable_trip_are_reported_alike_by_the_tool_and_by_Find_Flight()
    {
        // A request to fix and a trip that is not available: tool errors with the library's message, and PowerShell
        // errors whose category and id scripts can match on. Neither front end sends anything to Google.
        var mcp = _app.Mcp();
        var (badIsError, badText) = await mcp.CallAsync("search_flights", new { origin = "Seattle", destination = "DEN", departure_date = "2026-12-15" });
        var (multiIsError, multiText) = await mcp.CallAsync("search_flights", new { legs = new[] { "SEA-DEN-2026-12-15", "DEN-LAX-2026-12-20" } });
        var (badOutput, badErrors) = Run("Find-Flight", new() { ["Origin"] = "Seattle", ["Destination"] = "DEN", ["DepartureDate"] = new DateTime(2026, 12, 15) });
        var (multiOutput, multiErrors) = Run("Find-Flight", new() { ["Leg"] = new[] { "SEA-DEN-2026-12-15", "DEN-LAX-2026-12-20" } });

        Assert.True(badIsError);
        Assert.Contains("three-letter IATA airport code", badText, StringComparison.Ordinal);
        Assert.Empty(badOutput);
        var bad = Assert.Single(badErrors);
        Assert.Equal(ErrorCategory.InvalidArgument, bad.CategoryInfo.Category);
        Assert.StartsWith("InvalidArgument", bad.FullyQualifiedErrorId, StringComparison.Ordinal);
        Assert.Contains("three-letter IATA airport code", bad.Exception.Message, StringComparison.Ordinal);
        Assert.Null(bad.ErrorDetails);

        Assert.True(multiIsError);
        Assert.Contains("Multi-city trips are not available", multiText, StringComparison.Ordinal);
        Assert.Empty(multiOutput);
        var multi = Assert.Single(multiErrors);
        Assert.Equal(ErrorCategory.ReadError, multi.CategoryInfo.Category);
        Assert.StartsWith(nameof(GoogleFlightsUnavailableException), multi.FullyQualifiedErrorId, StringComparison.Ordinal);
        Assert.IsType<GoogleFlightsUnavailableException>(multi.Exception);
        Assert.Null(multi.ErrorDetails);

        Assert.Empty(_app.Google.SentInnerRequests);
        Assert.Empty(_commandsGoogle.SentInnerRequests);
    }

    /// <summary>The tool's flights as (selection, best, flight numbers), in the order listed.</summary>
    private static (string Selection, bool Best, string Flights)[] Listed(JsonElement answer) =>
        [.. answer.GetProperty("flights").EnumerateArray().Select(f => (
            f.GetProperty("selection").GetString()!,
            f.GetProperty("best").GetBoolean(),
            string.Join(' ', f.GetProperty("segments").EnumerateArray().Select(s => s.GetProperty("flight").GetString()))))];

    /// <summary>A command's flight as (selection, best, flight numbers).</summary>
    private static (string Selection, bool Best, string Flights) Returned(PSObject output)
    {
        var flight = Assert.IsType<FlightOption>(output.BaseObject);
        return (flight.Selection.ToHandle(), (bool)output.Properties["Best"].Value, string.Join(' ', flight.Flights));
    }

    /// <summary>Runs one Google Flights command and fails on any error.</summary>
    private static PSObject[] Invoke(string command, Dictionary<string, object> parameters)
    {
        var (output, errors) = Run(command, parameters);
        Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(e => e.ToString())));
        return output;
    }

    /// <summary>Runs one Google Flights command in a fresh runspace, as a PowerShell session would.</summary>
    private static (PSObject[] Output, ErrorRecord[] Errors) Run(string command, Dictionary<string, object> parameters)
    {
        var state = InitialSessionState.CreateDefault2();
        state.Commands.Add(new SessionStateCmdletEntry("Find-Flight", typeof(FindFlightCommand), helpFileName: null));
        state.Commands.Add(new SessionStateCmdletEntry("Get-FlightReturn", typeof(GetFlightReturnCommand), helpFileName: null));
        using var shell = PowerShell.Create(state);
        var output = shell.AddCommand(command).AddParameters(parameters).Invoke();
        return ([.. output], [.. shell.Streams.Error]);
    }

    private static async Task<JsonElement> CallAsync(McpTestClient mcp, string tool, object arguments)
    {
        var (isError, text) = await mcp.CallAsync(tool, arguments);
        Assert.False(isError, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    public void Dispose()
    {
        GoogleFlightsCmdlet.ClientFactory = _sessionClient;
        _commandsClient.Dispose();
        _app.Dispose();
    }
}
