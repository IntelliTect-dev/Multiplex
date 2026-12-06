using System.Collections.Concurrent;
using System.Reflection;
using Multiplex.Web.Services.TripIt;

namespace Multiplex.Tests.Services.TripIt;

/// <summary>
/// #325: the hosted trip tools default to the signed-in person's own trips. Driven over real MCP JSON-RPC against a
/// fake TripIt, so the SDK's default binding, the tool, the operations and the client are all in the path.
/// </summary>
public sealed class TripItTravelerDefaultTests : IDisposable
{
    private const string OneTrip =
        """{"Trip":{"uuid":"11111111-aaaa-4000-8000-000000000001","display_name":"Trip","start_date":"2027-01-18","end_date":"2027-01-21"},"page_num":"1","max_page":"1"}""";

    private readonly TripItTestHost _host = new();
    private readonly ConcurrentQueue<string> _listQueries = new();

    public TripItTravelerDefaultTests()
    {
        _host.SignIn("acct-a", "cookie-a");
        _host.TripIt.On("/api/v2/list/trip", (_, request) =>
        {
            _listQueries.Enqueue(request.RequestUri!.Query);
            return FakeTripIt.Json(OneTrip);
        });
    }

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task The_trip_tools_called_without_traveler_read_only_the_persons_own_trips()
    {
        var mcp = _host.McpFor("acct-a");

        await AssertOkAsync(mcp.CallAsync("tripit_list_trips"));
        await AssertOkAsync(mcp.CallAsync("tripit_search_trips", new { text = "nothing matches this", includePast = false }));
        await AssertOkAsync(mcp.CallAsync("tripit_get_upcoming_itinerary"));

        Assert.Equal(3, _listQueries.Count);
        Assert.All(_listQueries, q => Assert.Contains("traveler=true", q, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_trip_tools_still_read_everyones_trips_when_asked()
    {
        var mcp = _host.McpFor("acct-a");

        await AssertOkAsync(mcp.CallAsync("tripit_list_trips", new { traveler = "all" }));
        await AssertOkAsync(mcp.CallAsync("tripit_search_trips", new { text = "nothing matches this", includePast = false, traveler = "all" }));
        await AssertOkAsync(mcp.CallAsync("tripit_get_upcoming_itinerary", new { traveler = "all" }));

        Assert.Equal(3, _listQueries.Count);
        Assert.All(_listQueries, q => Assert.Contains("traveler=all", q, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(nameof(TripItReadTools.ListTrips))]
    [InlineData(nameof(TripItReadTools.SearchTrips))]
    [InlineData(nameof(TripItReadTools.GetUpcomingItinerary))]
    public void A_hosted_trip_tool_publishes_mine_as_the_traveler_default(string tool)
    {
        var traveler = typeof(TripItReadTools).GetMethod(tool, BindingFlags.Public | BindingFlags.Instance)!
            .GetParameters().Single(p => p.Name == "traveler");

        Assert.True(traveler.HasDefaultValue);
        Assert.Equal("mine", traveler.DefaultValue);
    }

    private static async Task AssertOkAsync(Task<(bool IsError, string Text)> call)
    {
        var (isError, text) = await call;
        Assert.False(isError, text);
    }
}
