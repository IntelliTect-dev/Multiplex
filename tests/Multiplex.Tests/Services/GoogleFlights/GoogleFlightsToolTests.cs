using System.Text.Json;
using Multiplex.Sites.GoogleFlights;

namespace Multiplex.Tests.Services.GoogleFlights;

/// <summary>The MCP tools at <c>/google-flights/mcp</c>, over the real MCP pipeline, against recorded answers.</summary>
public class GoogleFlightsToolTests : IDisposable
{
    private readonly GoogleFlightsTestApp _app = new();

    private static readonly Dictionary<string, string> Described = new()
    {
        ["search_flights"] = GoogleFlightsDocs.SearchFlights,
        ["get_return_flights"] = GoogleFlightsDocs.GetReturnFlights,
        ["get_booking_options"] = GoogleFlightsDocs.GetBookingOptions,
        ["get_date_grid"] = GoogleFlightsDocs.GetDateGrid,
        ["get_price_graph"] = GoogleFlightsDocs.GetPriceGraph,
        ["lookup_airport"] = GoogleFlightsDocs.LookupAirport,
        ["lookup_airline"] = GoogleFlightsDocs.LookupAirline,
    };

    [Fact]
    public async Task The_endpoint_serves_the_seven_tools_described_once_in_the_client()
    {
        var tools = await _app.Mcp().ListToolsAsync();

        Assert.Equal(Described.Keys.Order(), tools.Select(t => t.GetProperty("name").GetString()!).Order());
        Assert.All(tools, t =>
        {
            var name = t.GetProperty("name").GetString()!;
            Assert.Equal(Described[name], t.GetProperty("description").GetString());
            Assert.True(t.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean(), name);
            var verify = t.GetProperty("inputSchema").GetProperty("properties").GetProperty("verify");
            Assert.Equal(GoogleFlightsDocs.Verify, verify.GetProperty("description").GetString());
        });
    }

    [Fact]
    public async Task A_round_trip_goes_from_search_to_returns_through_selections_and_booking_gives_the_link()
    {
        // The outbound list as F1 recorded it, served the way a search page carries it; the returns are the page
        // fetched live on 2026-11-24 with Delta DL2759 pinned and every flight asked for (H9).
        _app.Google.AnswerPageWith("direct-http-flow-2026-11-20", 0).AnswerPage("return-leg-full-2026-11-24");
        var mcp = _app.Mcp();

        // Basic Economy included, as when H9 was fetched, so the links compare with the recorded one.
        var search = await CallAsync(mcp, "search_flights", new
        {
            origin = "SEA", destination = "DEN", departure_date = "2026-12-15", return_date = "2026-12-22", exclude_basic_economy = false,
        });
        Assert.Equal(1, search.GetProperty("leg").GetInt32());
        Assert.Equal(2, search.GetProperty("of_legs").GetInt32());
        Assert.Contains("get_return_flights", search.GetProperty("next_step").GetString());
        // #466: the person compares nearby dates on Google's own page, through the search's link.
        Assert.Contains("press \"Date grid\"", search.GetProperty("compare_dates").GetString(), StringComparison.Ordinal);
        Assert.StartsWith("https://www.google.com/travel/flights/search?tfs=", search.GetProperty("google_flights_url").GetString(), StringComparison.Ordinal);
        var flights = search.GetProperty("flights").EnumerateArray().ToArray();
        Assert.Equal(13, flights.Length);
        // Every flight fits in the answer, so nothing says there are more.
        Assert.Equal(13, search.GetProperty("total_flights").GetInt32());
        Assert.False(search.TryGetProperty("more_flights", out _));
        Assert.Equal("AS682", flights[0].GetProperty("segments")[0].GetProperty("flight").GetString());
        Assert.Equal("2026-12-15T07:25-08:00", flights[0].GetProperty("segments")[0].GetProperty("departs").GetString());
        var delta = flights.First(f => f.GetProperty("segments")[0].GetProperty("flight").GetString() == "DL2759");

        var returns = await CallAsync(mcp, "get_return_flights", new { selection = delta.GetProperty("selection").GetString() });
        Assert.Equal(21, returns.GetProperty("flights").GetArrayLength());
        Assert.False(returns.TryGetProperty("compare_dates", out _));
        // On the last leg the next step is the person's: booking options are not available here (H3).
        var lastStep = returns.GetProperty("next_step").GetString();
        Assert.Contains("google_flights_url", lastStep, StringComparison.Ordinal);
        Assert.DoesNotContain("Pass a flight's selection to get_booking_options", lastStep, StringComparison.Ordinal);
        var back = returns.GetProperty("flights").EnumerateArray()
            .First(f => f.GetProperty("segments")[0].GetProperty("flight").GetString() == "DL1731");

        // #140: not available is a normal answer, not a tool error, so the AI's display shows no failed step.
        var booking = await CallAsync(mcp, "get_booking_options", new { selection = back.GetProperty("selection").GetString() });
        AssertUnavailable(booking, "https://www.google.com/travel/flights/booking?tfs=");
        Assert.Contains("buys from the seller", booking.GetProperty("next_step").GetString(), StringComparison.Ordinal);

        // Two search pages went to Google, the second with the chosen outbound pinned (the link H9 fetched); booking sent nothing.
        var sent = _app.Google.SentInnerRequests.ToArray();
        Assert.Equal(2, sent.Length);
        Assert.StartsWith("https://www.google.com/travel/flights/search?tfs=", sent[0], StringComparison.Ordinal);
        Assert.Equal(
            "https://www.google.com/travel/flights/search?tfs=CBwQAhpAEgoyMDI2LTEyLTE1IiAKA1NFQRIKMjAyNi0xMi0xNRoDREVOKgJETDIEMjc1OWoHCAESA1NFQXIHCAESA0RFThoeEgoyMDI2LTEyLTIyagcIARIDREVOcgcIARIDU0VBQAFIAXABggELCP___________wGYAQE&tfu=EgYIABABGAA&hl=en-US&gl=US&curr=USD",
            sent[1]);
    }

    [Fact]
    public async Task A_search_with_more_flights_than_an_answer_holds_lists_the_first_30_and_says_how_to_see_the_rest()
    {
        // Owner's decision, 2026-11-24 (#134): every flight is fetched, but an answer holds at most 30, in the order
        // asked for, so a busy route stays inside an AI's limit for one tool answer (98 flights are about 30k tokens).
        _app.Google.AnswerPage("one-way-full-2026-11-24");

        var search = await CallAsync(_app.Mcp(), "search_flights", new
        {
            origin = "SEA", destination = "DEN", departure_date = "2026-12-15", exclude_basic_economy = false,
        });

        var flights = search.GetProperty("flights").EnumerateArray().ToArray();
        Assert.Equal(30, flights.Length);
        Assert.False(search.TryGetProperty("compare_dates", out _));
        Assert.Equal(98, search.GetProperty("total_flights").GetInt32());
        // Google's order: its 4 best flights first.
        Assert.Equal([true, true, true, true, false], flights.Take(5).Select(f => f.GetProperty("best").GetBoolean()));
        var more = search.GetProperty("more_flights").GetString()!;
        Assert.Contains("30 of 98", more, StringComparison.Ordinal);
        Assert.Contains("max_stops", more, StringComparison.Ordinal);
        Assert.Contains("google_flights_url", more, StringComparison.Ordinal);
    }

    [Fact]
    public async Task In_Googles_order_the_flights_kept_are_its_best_then_the_fewest_stops_cheapest_and_earliest()
    {
        // Owner's decision, 2026-11-24 (#134, N3): after its best flights Google lists the rest by price alone, so the
        // first 30 of SEA-DEN held 18 one-stop $168 flights of 5-10 hours and left out the $184 United nonstop (58th).
        _app.Google.AnswerPage("one-way-full-2026-11-24");

        var search = await CallAsync(_app.Mcp(), "search_flights", new
        {
            origin = "SEA", destination = "DEN", departure_date = "2026-12-15", exclude_basic_economy = false,
        });

        var flights = search.GetProperty("flights").EnumerateArray().ToArray();
        Assert.Equal(30, flights.Length);
        Assert.All(flights.Take(4), f => Assert.True(f.GetProperty("best").GetBoolean()));
        var rest = flights.Skip(4).Select(f => (
            Stops: f.GetProperty("stops").GetInt32(),
            Price: f.GetProperty("price").GetDecimal(),
            Departs: f.GetProperty("departs").GetString()!)).ToArray();
        // Every nonstop (the 9 not among the best, the United one included), then the cheapest one-stops; no two-stop.
        Assert.Equal(9, rest.Count(f => f.Stops == 0));
        Assert.Contains(flights, f => f.GetProperty("segments")[0].GetProperty("flight").GetString() == "UA1411");
        Assert.Equal(rest.OrderBy(f => f.Stops).ThenBy(f => f.Price).ThenBy(f => f.Departs, StringComparer.Ordinal), rest);
        Assert.Contains("fewest stops", search.GetProperty("more_flights").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_sort_asked_for_is_kept_in_the_order_the_page_gives()
    {
        // The stops rule is only for Google's own order: for a sort asked for, the page's order stands. H7's page stands
        // in for a sorted one here because on it the $184 United nonstop comes 58th, behind cheaper one-stops, where
        // the stops rule would move it up. (On H8, fetched later, that flight was $158 and already near the top.)
        _app.Google.AnswerPage("one-way-full-2026-11-24");

        var search = await CallAsync(_app.Mcp(), "search_flights", new
        {
            origin = "SEA", destination = "DEN", departure_date = "2026-12-15", exclude_basic_economy = false, sort = "price",
        });

        var flights = search.GetProperty("flights").EnumerateArray().ToArray();
        Assert.Equal(30, flights.Length);
        Assert.DoesNotContain(flights, f => f.GetProperty("segments")[0].GetProperty("flight").GetString() == "UA1411");
        Assert.Contains("in the order asked for", search.GetProperty("more_flights").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_search_leaves_out_Basic_Economy_unless_asked_for()
    {
        // Owner's decision, 2026-11-22: fares such as Delta Main Basic are excluded by default (tfs field 25 = 1).
        _app.Google.AnswerPage("one-way-2026-11-22").AnswerPage("one-way-2026-11-22");
        var mcp = _app.Mcp();

        await CallAsync(mcp, "search_flights", new { origin = "SEA", destination = "DEN", departure_date = "2026-12-15" });
        await CallAsync(mcp, "search_flights", new { origin = "SEA", destination = "DEN", departure_date = "2026-12-15", exclude_basic_economy = false });

        Assert.Equal(
            ["https://www.google.com/travel/flights/search?tfs=CBwQAhoeEgoyMDI2LTEyLTE1agcIARIDU0VBcgcIARIDREVOQAFIAXABggELCP___________wGYAQLIAQE&tfu=EgYIABABGAA&hl=en-US&gl=US&curr=USD",
             "https://www.google.com/travel/flights/search?tfs=CBwQAhoeEgoyMDI2LTEyLTE1agcIARIDU0VBcgcIARIDREVOQAFIAXABggELCP___________wGYAQI&tfu=EgYIABABGAA&hl=en-US&gl=US&curr=USD"],
            _app.Google.SentInnerRequests.ToArray());
    }

    [Fact]
    public async Task A_bad_airport_is_a_tool_error_that_says_what_to_fix_and_nothing_is_sent()
    {
        var (isError, text) = await _app.Mcp().CallAsync("search_flights", new { origin = "Seattle", destination = "DEN", departure_date = "2026-12-15" });

        Assert.True(isError);
        Assert.Contains("three-letter IATA airport code", text);
        Assert.Empty(_app.Google.SentInnerRequests);
    }

    [Fact]
    public async Task A_refusal_tells_the_AI_not_to_retry()
    {
        _app.Google.AnswerRedirect("https://www.google.com/travel/flights/unsupported?tfs=x&ucpp=y");

        var (isError, text) = await _app.Mcp().CallAsync("search_flights", new { origin = "SEA", destination = "DEN", departure_date = "2026-12-15" });

        Assert.True(isError);
        Assert.Contains("Do not retry before", text);
    }

    private static readonly object Grid = new
    {
        origin = "SEA", destination = "DEN",
        departure_date_from = "2026-12-12", departure_date_to = "2026-12-18",
        return_date_from = "2026-12-19", return_date_to = "2026-12-25",
    };

    private static readonly object Graph = new
    {
        origin = "SEA", destination = "DEN", departure_date_from = "2026-12-10", departure_date_to = "2026-12-20", trip_length_days = 7,
    };

    [Fact]
    public async Task The_date_grid_lists_the_prices_Googles_own_page_showed()
    {
        _app.CalendarPage = new RecordedCalendarPage(CalendarPageResult.Answered(RecordedGoogle.RecordedAnswer("calendar-grid-and-graph-2026-11-19", 0)));

        var grid = await CallAsync(_app.Mcp(), "get_date_grid", Grid);

        Assert.True(grid.GetProperty("available").GetBoolean());
        Assert.Equal("USD", grid.GetProperty("currency").GetString());
        Assert.Equal(49, grid.GetProperty("prices").GetArrayLength());
        Assert.False(grid.TryGetProperty("note", out _));
        var cheapest = grid.GetProperty("cheapest");
        Assert.Equal(grid.GetProperty("prices").EnumerateArray().Min(p => p.GetProperty("price").GetDecimal()), cheapest.GetProperty("price").GetDecimal());
        Assert.StartsWith("https://www.google.com/travel/flights/search?tfs=", grid.GetProperty("google_flights_url").GetString(), StringComparison.Ordinal);
        Assert.Empty(_app.Google.SentInnerRequests);
    }

    [Fact]
    public async Task The_price_graph_lists_a_price_per_departure()
    {
        _app.CalendarPage = new RecordedCalendarPage(CalendarPageResult.Answered(RecordedGoogle.RecordedAnswer("calendar-grid-and-graph-2026-11-19", 1)));

        var graph = await CallAsync(_app.Mcp(), "get_price_graph", Graph);

        Assert.True(graph.GetProperty("available").GetBoolean());
        Assert.Equal("USD", graph.GetProperty("currency").GetString());
        Assert.Equal(11, graph.GetProperty("prices").GetArrayLength());
        Assert.All(graph.GetProperty("prices").EnumerateArray(), p => Assert.Equal(
            7, DateOnly.Parse(p.GetProperty("return").GetString()!).DayNumber - DateOnly.Parse(p.GetProperty("departure").GetString()!).DayNumber));
    }

    [Fact]
    public async Task A_graph_that_stopped_before_the_last_date_asked_says_where_and_how_to_get_the_rest()
    {
        _app.CalendarPage = new RecordedCalendarPage(CalendarPageResult.Answered(RecordedGoogle.RecordedAnswer("calendar-grid-and-graph-2026-11-19", 1)));

        var graph = await CallAsync(_app.Mcp(), "get_price_graph", new
        {
            origin = "SEA", destination = "DEN", departure_date_from = "2026-12-10", departure_date_to = "2027-02-08", trip_length_days = 7,
        });

        Assert.Equal("2027-01-31", graph.GetProperty("shown_through").GetString());
        Assert.Contains("Ask again from 2027-02-01", graph.GetProperty("note").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("get_date_grid")]
    [InlineData("get_price_graph")]
    public async Task Without_a_browser_each_view_answers_not_available_with_the_search_link_and_sends_nothing(string tool)
    {
        // #140: a normal answer saying plainly that nothing is available, never a tool error and never an empty price list.
        var calendar = await CallAsync(_app.Mcp(), tool, tool == "get_date_grid" ? Grid : Graph);

        AssertUnavailable(calendar, "https://www.google.com/travel/flights/search?tfs=");
        Assert.Contains("search_flights", calendar.GetProperty("next_step").GetString(), StringComparison.Ordinal);
        Assert.Contains("pressing \"" + (tool == "get_date_grid" ? "Date grid" : "Price graph") + "\"", calendar.GetProperty("next_step").GetString(), StringComparison.Ordinal);
        Assert.Empty(_app.Google.SentInnerRequests);
    }

    [Fact]
    public async Task A_page_that_does_not_show_the_view_is_not_available_never_an_empty_price_list()
    {
        _app.CalendarPage = new RecordedCalendarPage(CalendarPageResult.NotShown);

        var grid = await CallAsync(_app.Mcp(), "get_date_grid", Grid);

        AssertUnavailable(grid, "https://www.google.com/travel/flights/search?tfs=");
        Assert.Contains("did not show its Date grid", grid.GetProperty("reason").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_one_way_price_graph_answers_not_available_even_with_a_browser()
    {
        var page = new RecordedCalendarPage(CalendarPageResult.NotShown);
        _app.CalendarPage = page;

        var graph = await CallAsync(_app.Mcp(), "get_price_graph", new
        {
            origin = "SEA", destination = "DEN", departure_date_from = "2026-12-10", departure_date_to = "2026-12-20",
        });

        AssertUnavailable(graph, "https://www.google.com/travel/flights/search?tfs=");
        Assert.Contains("#102", graph.GetProperty("reason").GetString(), StringComparison.Ordinal);
        Assert.Equal(0, page.Reads);
    }

    [Fact]
    public async Task A_bot_check_in_the_browser_is_not_available_and_leaves_flight_search_working()
    {
        // #466: a browser's bot check is that read's own trouble, never the cool-down flight search shares.
        _app.CalendarPage = new RecordedCalendarPage(CalendarPageResult.Challenged);
        _app.Google.AnswerPage("one-way-full-2026-11-24");

        var grid = await CallAsync(_app.Mcp(), "get_date_grid", Grid);

        AssertUnavailable(grid, "https://www.google.com/travel/flights/search?tfs=");
        Assert.Contains("Flight search is not affected", grid.GetProperty("reason").GetString(), StringComparison.Ordinal);
        var flights = await CallAsync(_app.Mcp(), "search_flights", new { origin = "SEA", destination = "DEN", departure_date = "2026-12-15" });
        Assert.NotEqual(0, flights.GetProperty("flights").GetArrayLength());
        Assert.Single(_app.Google.SentInnerRequests);
    }

    [Fact]
    public async Task A_calendar_request_that_cannot_be_searched_is_still_a_tool_error()
    {
        // Only a valid request answers normally: a range wider than the page's own is the caller's mistake to fix.
        var (isError, text) = await _app.Mcp().CallAsync("get_price_graph", new
        {
            origin = "SEA", destination = "DEN", departure_date_from = "2026-12-10", departure_date_to = "2027-03-10", trip_length_days = 7,
        });

        Assert.True(isError);
        Assert.Contains("at most", text, StringComparison.Ordinal);
        Assert.Empty(_app.Google.SentInnerRequests);
    }

    /// <summary>A browser reader that gives one recorded result.</summary>
    private sealed class RecordedCalendarPage(CalendarPageResult result) : IGoogleFlightsCalendarPage
    {
        public int Reads { get; private set; }

        public Task<CalendarPageResult> ReadAsync(Uri searchPage, CalendarView view, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(result);
        }
    }

    [Fact]
    public async Task A_multi_city_search_is_not_available_says_so_and_sends_nothing()
    {
        var (isError, text) = await _app.Mcp().CallAsync("search_flights", new { legs = new[] { "SEA-DEN-2026-12-15", "DEN-LAX-2026-12-20" } });

        Assert.True(isError);
        Assert.Contains("Multi-city trips are not available", text, StringComparison.Ordinal);
        Assert.Empty(_app.Google.SentInnerRequests);
    }

    [Fact]
    public async Task An_airport_lookup_lists_places_and_codes()
    {
        _app.Google.Answer("airport-autocomplete-2026-11-19", 12);

        var lookup = await CallAsync(_app.Mcp(), "lookup_airport", new { query = "Denv" });

        var denver = lookup.GetProperty("places")[0];
        Assert.Equal("Denver, Colorado", denver.GetProperty("name").GetString());
        Assert.Equal("DEN", denver.GetProperty("airports")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task An_airline_lookup_answers_from_the_data_file_without_reaching_Google()
    {
        var result = await CallAsync(_app.Mcp(), "lookup_airline", new { query = "skyteam" });

        Assert.Equal(GoogleFlightsClient.Airlines.Version, result.GetProperty("data_version").GetString());
        Assert.Contains(result.GetProperty("airlines").EnumerateArray(), a => a.GetProperty("code").GetString() == "DL");
        Assert.All(result.GetProperty("airlines").EnumerateArray(), a => Assert.Equal("skyteam", a.GetProperty("alliance").GetString()));
        Assert.Empty(_app.Google.SentInnerRequests);
    }

    /// <summary>
    /// The not-available answer (#140): available is false, with a reason, the Google Flights link and the next step,
    /// and no options or prices list at all, so it can never be read as "none found".
    /// </summary>
    private static void AssertUnavailable(JsonElement answer, string linkStart)
    {
        Assert.False(answer.GetProperty("available").GetBoolean());
        Assert.Contains("not available", answer.GetProperty("reason").GetString(), StringComparison.Ordinal);
        Assert.StartsWith(linkStart, answer.GetProperty("google_flights_url").GetString(), StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(answer.GetProperty("next_step").GetString()));
        Assert.Equal(["available", "reason", "google_flights_url", "next_step"], answer.EnumerateObject().Select(p => p.Name));
    }

    private static async Task<JsonElement> CallAsync(Multiplex.Tests.Services.TripIt.McpTestClient mcp, string tool, object arguments)
    {
        var (isError, text) = await mcp.CallAsync(tool, arguments);
        Assert.False(isError, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    public void Dispose() => _app.Dispose();
}
