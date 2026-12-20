using Microsoft.Extensions.Time.Testing;
using Multiplex.Sites.GoogleFlights.Wire;

namespace Multiplex.Sites.GoogleFlights.Tests;

/// <summary>
/// The Date grid and Price graph, read from Google's own search page in a browser (#464). A fake page reader gives the
/// answers capture K recorded for the page's own Date grid (entry 0) and Price graph (entry 1). The client never sends
/// the calendar requests itself.
/// </summary>
public class CalendarPageTests
{
    private static readonly HarFixture K = HarFixture.Load("calendar-grid-and-graph-2026-11-19");
    private static readonly DateOnly Dec15 = new(2026, 12, 15);
    private static readonly DateOnly Dec22 = new(2026, 12, 22);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 20, 18, 0, 0, TimeSpan.Zero));
    private readonly FakeGoogle _google = new();
    private readonly FakePage _page = new();

    private GoogleFlightsClient Client(IGoogleFlightsCalendarPage? page = null) =>
        new(new GoogleFlightsClientOptions { BurstRequests = 100, MaxRetries = 0, CalendarPage = page ?? _page }, _time, _google);

    private static FlightSearchRequest SeaDen => FlightSearchRequest.RoundTrip("SEA", "DEN", Dec15, Dec22);

    /// <summary>K's grid: departures 12-12 to 12-18 by returns 12-19 to 12-25, three days either side of 12-15 and 12-22.</summary>
    private static CalendarRequest WholeGrid => new(SeaDen, Dec15.AddDays(-3), Dec15.AddDays(3))
    {
        ReturnFrom = Dec22.AddDays(-3),
        ReturnTo = Dec22.AddDays(3),
    };

    private static Uri PageOf(FlightSearchRequest search)
    {
        var normalized = search.Normalize("USD", "US");
        return TfsEncoder.PageUrl(normalized, RequestEncoder.Filter(normalized), booking: false);
    }

    [Fact]
    public async Task The_date_grid_is_the_pages_own_answer_and_the_client_sends_nothing_itself()
    {
        _page.Answer(K[0].ResponseText);
        using var client = Client();

        var grid = await client.GetDateGridAsync(WholeGrid);

        var read = Assert.Single(_page.Reads);
        Assert.Equal(CalendarView.DateGrid, read.View);
        Assert.Equal(PageOf(SeaDen), read.Url); // the search page on the fourth day of each range
        Assert.Equal(49, grid.Prices.Count);
        Assert.Equal(read.Url, grid.GoogleFlightsUrl);
        Assert.Equal(grid.Prices.OrderBy(p => p.Departure).ThenBy(p => p.Return), grid.Prices);
        Assert.Empty(_google.Sent);
    }

    [Fact]
    public async Task The_date_grid_lists_only_the_dates_asked_for()
    {
        _page.Answer(K[0].ResponseText);
        using var client = Client();

        var grid = await client.GetDateGridAsync(new CalendarRequest(SeaDen, Dec15.AddDays(-3), Dec15.AddDays(-1))
        {
            ReturnFrom = Dec22.AddDays(-3),
            ReturnTo = Dec22.AddDays(-2),
        });

        Assert.Equal(PageOf(SeaDen), Assert.Single(_page.Reads).Url);
        Assert.Equal(6, grid.Prices.Count); // 3 departures by 2 returns
        Assert.All(grid.Prices, p => Assert.InRange(p.Departure, Dec15.AddDays(-3), Dec15.AddDays(-1)));
        Assert.All(grid.Prices, p => Assert.InRange(p.Return!.Value, Dec22.AddDays(-3), Dec22.AddDays(-2)));
    }

    [Fact]
    public async Task The_price_graph_prices_each_departure_for_the_trip_length()
    {
        _page.Answer(K[1].ResponseText);
        using var client = Client();
        var from = new DateOnly(2026, 12, 10);

        var graph = await client.GetPriceGraphAsync(new CalendarRequest(SeaDen, from, from.AddDays(10)));

        var read = Assert.Single(_page.Reads);
        Assert.Equal(CalendarView.PriceGraph, read.View);
        // The search page on the first departure, keeping the trip's 7 days.
        Assert.Equal(PageOf(FlightSearchRequest.RoundTrip("SEA", "DEN", from, from.AddDays(7))), read.Url);
        Assert.Equal(11, graph.Prices.Count);
        Assert.All(graph.Prices, p => Assert.InRange(p.Departure, from, from.AddDays(10)));
        Assert.All(graph.Prices, p => Assert.Equal(7, p.Return!.Value.DayNumber - p.Departure.DayNumber));
        Assert.NotNull(graph.Cheapest);
    }

    [Fact]
    public async Task A_one_way_price_graph_is_not_available_and_no_browser_opens()
    {
        // #102: the page's own one-way graph request has not been recorded.
        using var client = Client();

        var e = await Assert.ThrowsAsync<GoogleFlightsUnavailableException>(() =>
            client.GetPriceGraphAsync(new CalendarRequest(FlightSearchRequest.OneWay("SEA", "DEN", Dec15), Dec15, Dec22)));

        Assert.StartsWith("https://www.google.com/travel/flights/search?tfs=", e.GoogleFlightsUrl!.AbsoluteUri, StringComparison.Ordinal);
        Assert.Empty(_page.Reads);
        Assert.Empty(_google.Sent);
    }

    [Fact]
    public async Task A_page_that_does_not_show_the_view_is_not_available_never_no_prices()
    {
        _page.Answer(CalendarPageResult.NotShown);
        using var client = Client();

        var e = await Assert.ThrowsAsync<GoogleFlightsUnavailableException>(() => client.GetDateGridAsync(WholeGrid));

        Assert.Equal(PageOf(SeaDen), e.GoogleFlightsUrl);
        Assert.Contains("did not show its Date grid", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_page_that_does_not_answer_in_time_is_not_available()
    {
        using var client = new GoogleFlightsClient(new GoogleFlightsClientOptions
        {
            BurstRequests = 100,
            MaxRetries = 0,
            TotalTimeout = TimeSpan.FromMilliseconds(200),
            CalendarPage = new HangingPage(),
        }, TimeProvider.System, _google);

        await Assert.ThrowsAsync<GoogleFlightsUnavailableException>(() => client.GetPriceGraphAsync(
            new CalendarRequest(FlightSearchRequest.RoundTrip("SEA", "DEN", Soon, Soon.AddDays(7)), Soon, Soon.AddDays(5))));
    }

    private static DateOnly Soon => DateOnly.FromDateTime(DateTime.UtcNow.AddDays(30));

    [Fact]
    public async Task A_bot_check_in_the_browser_stops_every_request_for_a_while()
    {
        _page.Answer(CalendarPageResult.Challenged);
        using var client = Client();

        var e = await Assert.ThrowsAsync<GoogleFlightsThrottledException>(() => client.GetDateGridAsync(WholeGrid));
        Assert.Equal(ThrottleReason.Challenge, e.Reason);

        // The cool-down covers the client's own searches too, and the next view: nothing reaches Google.
        var search = await Assert.ThrowsAsync<GoogleFlightsThrottledException>(() => client.SearchAsync(SeaDen));
        Assert.Equal(ThrottleReason.CoolingDown, search.Reason);
        var again = await Assert.ThrowsAsync<GoogleFlightsThrottledException>(() => client.GetDateGridAsync(WholeGrid, verify: true));
        Assert.Equal(ThrottleReason.CoolingDown, again.Reason);
        Assert.Single(_page.Reads);
        Assert.Empty(_google.Sent);
    }

    [Fact]
    public async Task A_refusal_of_the_pages_own_request_is_a_refusal_with_a_cool_down()
    {
        _page.Answer(")]}'\n\n[[\"wrb.fr\",null,null,null,null,[13]]]\n");
        using var client = Client();

        var e = await Assert.ThrowsAsync<GoogleFlightsThrottledException>(() => client.GetDateGridAsync(WholeGrid));

        Assert.Equal(ThrottleReason.Refused, e.Reason);
        await Assert.ThrowsAsync<GoogleFlightsThrottledException>(() => client.GetPriceGraphAsync(new CalendarRequest(SeaDen, Dec15, Dec22)));
        Assert.Single(_page.Reads);
    }

    [Fact]
    public async Task A_view_read_again_soon_comes_from_the_cache_unless_verified()
    {
        _page.Answer(K[0].ResponseText).Answer(K[0].ResponseText);
        using var client = Client();

        await client.GetDateGridAsync(WholeGrid);
        var cached = await client.GetDateGridAsync(WholeGrid);
        Assert.True(cached.FromCache);
        Assert.Single(_page.Reads);

        var fresh = await client.GetDateGridAsync(WholeGrid, verify: true);
        Assert.False(fresh.FromCache);
        Assert.Equal(2, _page.Reads.Count);
    }

    [Theory]
    [InlineData("https://www.google.com/_/FlightsFrontendUi/data/travel.frontend.flights.FlightsFrontendService/GetCalendarGrid?f.sid=1", CalendarView.DateGrid, true)]
    [InlineData("https://www.google.com/_/FlightsFrontendUi/data/travel.frontend.flights.FlightsFrontendService/GetCalendarGraph?f.sid=1", CalendarView.PriceGraph, true)]
    [InlineData("https://www.google.com/_/FlightsFrontendUi/data/travel.frontend.flights.FlightsFrontendService/GetCalendarGraph", CalendarView.DateGrid, false)]
    [InlineData("https://evil.example/_/FlightsFrontendUi/data/travel.frontend.flights.FlightsFrontendService/GetCalendarGrid", CalendarView.DateGrid, false)]
    [InlineData("http://www.google.com/_/FlightsFrontendUi/data/travel.frontend.flights.FlightsFrontendService/GetCalendarGrid", CalendarView.DateGrid, false)]
    public void Only_Googles_answer_to_the_views_own_request_is_read(string url, CalendarView view, bool expected) =>
        Assert.Equal(expected, CalendarPageSigns.IsAnswer(url, view));

    [Theory]
    [InlineData("https://www.google.com/sorry/index?continue=x", true)]
    [InlineData("https://www.google.com/sgsync?url=x", true)]
    [InlineData("https://www.google.com/travel/flights/search?tfs=x", false)]
    [InlineData("https://notgoogle.com/sorry/index", false)]
    public void Googles_bot_checks_are_recognised(string url, bool expected) =>
        Assert.Equal(expected, CalendarPageSigns.IsBotCheck(url));

    private sealed class FakePage : IGoogleFlightsCalendarPage
    {
        private readonly Queue<CalendarPageResult> _answers = new();

        public List<(Uri Url, CalendarView View)> Reads { get; } = [];

        public FakePage Answer(string body) => Answer(CalendarPageResult.Answered(body));

        public FakePage Answer(CalendarPageResult result)
        {
            _answers.Enqueue(result);
            return this;
        }

        public Task<CalendarPageResult> ReadAsync(Uri searchPage, CalendarView view, CancellationToken ct)
        {
            Reads.Add((searchPage, view));
            return Task.FromResult(_answers.Count > 0 ? _answers.Dequeue() : throw new InvalidOperationException("No answer queued."));
        }
    }

    private sealed class HangingPage : IGoogleFlightsCalendarPage
    {
        public async Task<CalendarPageResult> ReadAsync(Uri searchPage, CalendarView view, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return CalendarPageResult.NotShown;
        }
    }
}
