using Microsoft.Extensions.Time.Testing;
using Multiplex.Sites.GoogleFlights.Wire;

namespace Multiplex.Sites.GoogleFlights.Tests;

/// <summary>
/// The Date grid and Price graph, read from Google's own search page in a browser (#464). A fake page reader gives the
/// answers capture K recorded for the page's own Date grid (entry 0) and Price graph (entry 1). The client never sends
/// the calendar requests itself.
/// </summary>
public sealed class CalendarPageTests : IDisposable
{
    private readonly string _limitsFile = Path.Combine(Path.GetTempPath(), $"multiplex-limits-{Guid.NewGuid():N}.json");

    public void Dispose() => File.Delete(_limitsFile);

    private static readonly HarFixture K = HarFixture.Load("calendar-grid-and-graph-2026-11-19");
    private static readonly HarFixture Flow = HarFixture.Load("direct-http-flow-2026-11-20");
    private static readonly DateOnly Dec15 = new(2026, 12, 15);
    private static readonly DateOnly Dec22 = new(2026, 12, 22);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 20, 18, 0, 0, TimeSpan.Zero));
    private readonly FakeGoogle _google = new();
    private readonly FakePage _page = new();

    private GoogleFlightsClient Client(IGoogleFlightsCalendarPage? page = null, TimeSpan? interval = null) =>
        new(new GoogleFlightsClientOptions { BurstRequests = 100, MaxRetries = 0, CalendarPage = page ?? _page, CalendarPageInterval = interval ?? TimeSpan.Zero, CalendarLimitsFile = _limitsFile }, _time, _google);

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

    [Fact]
    public async Task A_wider_range_on_the_same_page_gets_its_own_dates_from_the_cached_view()
    {
        // Many ranges open one page: the view is cached whole, and each call keeps its own dates.
        _page.Answer(K[1].ResponseText);
        using var client = Client();
        var from = new DateOnly(2026, 12, 10);

        var narrow = await client.GetPriceGraphAsync(new CalendarRequest(SeaDen, from, from.AddDays(2)));
        var wide = await client.GetPriceGraphAsync(new CalendarRequest(SeaDen, from, from.AddDays(10)));

        Assert.Equal(3, narrow.Prices.Count);
        Assert.Equal(11, wide.Prices.Count);
        Assert.True(wide.FromCache);
        Assert.Equal(from.AddDays(10), wide.Request.DepartureTo);
        Assert.Single(_page.Reads);
    }

    [Fact]
    public async Task The_answer_says_how_far_the_pages_view_went_and_its_currency()
    {
        _page.Answer(K[1].ResponseText);
        using var client = Client();
        var from = new DateOnly(2026, 12, 10);

        var graph = await client.GetPriceGraphAsync(new CalendarRequest(SeaDen, from, from.AddDays(60)));

        Assert.Equal(new DateOnly(2027, 1, 31), graph.ShownThrough); // K's graph ended on 2027-01-31
        Assert.Equal("USD", graph.Currency);
        Assert.All(graph.Prices, p => Assert.True(p.Departure <= graph.ShownThrough));
    }

    [Fact]
    public async Task An_answer_with_no_prices_is_a_format_error_never_no_prices()
    {
        _page.Answer(")]}'\n\n[[\"wrb.fr\",null,\"[null,[]]\"]]\n");
        using var client = Client();

        await Assert.ThrowsAsync<GoogleFlightsFormatException>(() => client.GetDateGridAsync(WholeGrid));
    }

    [Fact]
    public async Task An_answer_for_other_dates_than_asked_is_not_available_never_no_prices()
    {
        _page.Answer(K[1].ResponseText); // K's graph, 2026-12-08 to 2027-01-31, given for a later window
        using var client = Client();
        var from = new DateOnly(2027, 2, 10);

        var e = await Assert.ThrowsAsync<GoogleFlightsUnavailableException>(() =>
            client.GetPriceGraphAsync(new CalendarRequest(FlightSearchRequest.RoundTrip("SEA", "DEN", from, from.AddDays(7)), from, from.AddDays(5))));

        Assert.Contains("none of them asked for", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Near_the_end_of_what_Google_sells_the_grid_page_is_opened_on_a_date_it_sells()
    {
        // Today is 2026-11-20 here; Google sells through 2027-11-21 (366 days on).
        _page.Answer(K[0].ResponseText);
        using var client = Client();
        var last = new DateOnly(2027, 11, 21);

        await Assert.ThrowsAnyAsync<GoogleFlightsException>(() => client.GetDateGridAsync(
            new CalendarRequest(FlightSearchRequest.RoundTrip("SEA", "DEN", last.AddDays(-1), last), last.AddDays(-1), last.AddDays(-1))
            {
                ReturnFrom = last,
                ReturnTo = last,
            }));

        Assert.Equal(PageOf(FlightSearchRequest.RoundTrip("SEA", "DEN", last, last)), Assert.Single(_page.Reads).Url);
    }

    /// <summary>
    /// #466: on 2026-12-20 one Price graph bot check on xr12 stopped every flight search for an hour. Whatever the
    /// browser meets, it is reported for that read alone: flight search still goes to Google straight after.
    /// </summary>
    [Theory]
    [MemberData(nameof(BrowserTroubles))]
    public async Task Trouble_in_the_browser_is_not_available_and_never_stops_flight_search(string trouble)
    {
        _page.Answer(Trouble(trouble));
        _google.AnswerPage(Flow[0]);
        using var client = Client();

        var e = await Assert.ThrowsAsync<GoogleFlightsUnavailableException>(() => client.GetDateGridAsync(WholeGrid));

        Assert.Contains("did not pause flight search", e.Message, StringComparison.Ordinal);
        Assert.Equal(PageOf(SeaDen), e.GoogleFlightsUrl);
        await client.SearchAsync(SeaDen);
        Assert.Single(_google.Sent);
    }

    public static TheoryData<string> BrowserTroubles() => ["bot check", "refused", "gRPC 13", "gRPC 7"];

    private static CalendarPageResult Trouble(string trouble) => trouble switch
    {
        "bot check" => CalendarPageResult.Challenged,
        "refused" => CalendarPageResult.Refused,
        "gRPC 13" => CalendarPageResult.Answered(")]}'\n\n[[\"wrb.fr\",null,null,null,null,[13]]]\n"),
        _ => CalendarPageResult.Answered(")]}'\n\n[[\"wrb.fr\",null,null,null,null,[7]]]\n"),
    };

    /// <summary>
    /// #469: on 2026-12-23 the first browser read on xr12 was answered, the next one 30 s later was refused, the third met
    /// the bot check, and then Google checked the network's plain searches too. So trouble in the browser stops browser
    /// reads for hours, and only them.
    /// </summary>
    [Theory]
    [MemberData(nameof(BrowserTroubles))]
    public async Task Trouble_in_the_browser_stops_browser_reads_for_six_hours(string trouble)
    {
        _page.Answer(Trouble(trouble)).Answer(K[0].ResponseText);
        using var client = Client();
        await Assert.ThrowsAsync<GoogleFlightsUnavailableException>(() => client.GetDateGridAsync(WholeGrid));

        _time.Advance(TimeSpan.FromHours(6) - TimeSpan.FromSeconds(1));
        var paused = await Assert.ThrowsAsync<GoogleFlightsUnavailableException>(() => client.GetDateGridAsync(WholeGrid));

        Assert.Single(_page.Reads);
        Assert.Equal(PageOf(SeaDen), paused.GoogleFlightsUrl);
        Assert.Contains("2026-11-21 00:00", paused.Message, StringComparison.Ordinal);
        Assert.Contains("did not pause flight search", paused.Message, StringComparison.Ordinal);

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.NotEmpty((await client.GetDateGridAsync(WholeGrid)).Prices);
    }

    [Fact]
    public async Task A_second_refusal_in_a_row_doubles_the_browser_pause()
    {
        _page.Answer(CalendarPageResult.Challenged).Answer(CalendarPageResult.Refused);
        using var client = Client();
        await Assert.ThrowsAsync<GoogleFlightsUnavailableException>(() => client.GetDateGridAsync(WholeGrid));
        _time.Advance(TimeSpan.FromHours(6));
        await Assert.ThrowsAsync<GoogleFlightsUnavailableException>(() => client.GetDateGridAsync(WholeGrid));

        _time.Advance(TimeSpan.FromHours(11));
        await Assert.ThrowsAsync<GoogleFlightsUnavailableException>(() => client.GetDateGridAsync(WholeGrid));

        Assert.Equal(2, _page.Reads.Count);
    }

    [Fact]
    public async Task The_browser_opens_Googles_page_once_per_interval_and_says_when_it_may_again()
    {
        _page.Answer(K[0].ResponseText).Answer(K[1].ResponseText);
        using var client = Client(interval: TimeSpan.FromMinutes(15));
        var graph = new CalendarRequest(SeaDen, Dec15.AddDays(-5), Dec15);
        await client.GetDateGridAsync(WholeGrid);

        _time.Advance(TimeSpan.FromMinutes(14));
        var early = await Assert.ThrowsAsync<GoogleFlightsUnavailableException>(() => client.GetPriceGraphAsync(graph));

        Assert.Single(_page.Reads);
        Assert.Contains("2026-11-20 18:15", early.Message, StringComparison.Ordinal);
        Assert.NotNull(early.GoogleFlightsUrl);

        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.NotEmpty((await client.GetPriceGraphAsync(graph)).Prices);
    }

    [Fact]
    public async Task Two_reads_asked_for_at_once_open_the_page_once()
    {
        var page = new WaitingPage(K[0].ResponseText);
        using var client = Client(page, TimeSpan.FromMinutes(15));

        var first = client.GetDateGridAsync(WholeGrid);
        await Assert.ThrowsAsync<GoogleFlightsUnavailableException>(() =>
            client.GetPriceGraphAsync(new CalendarRequest(SeaDen, Dec15, Dec22)));
        page.Go();

        Assert.NotEmpty((await first).Prices);
        Assert.Equal(1, page.Reads);
    }

    [Fact]
    public async Task A_restart_keeps_the_pause_and_its_doubling()
    {
        _page.Answer(CalendarPageResult.Challenged).Answer(CalendarPageResult.Challenged);
        using (var client = Client())
            await Assert.ThrowsAsync<GoogleFlightsUnavailableException>(() => client.GetDateGridAsync(WholeGrid));

        using (var restarted = Client())
        {
            await Assert.ThrowsAsync<GoogleFlightsUnavailableException>(() => restarted.GetDateGridAsync(WholeGrid));
            Assert.Single(_page.Reads);
            _time.Advance(TimeSpan.FromHours(6));
            await Assert.ThrowsAsync<GoogleFlightsUnavailableException>(() => restarted.GetDateGridAsync(WholeGrid));
        }

        using var again = Client();
        _time.Advance(TimeSpan.FromHours(11));
        await Assert.ThrowsAsync<GoogleFlightsUnavailableException>(() => again.GetDateGridAsync(WholeGrid));
        Assert.Equal(2, _page.Reads.Count);
    }

    [Fact]
    public async Task A_restart_keeps_the_interval()
    {
        _page.Answer(K[0].ResponseText);
        using (var client = Client(interval: TimeSpan.FromMinutes(15)))
            await client.GetDateGridAsync(WholeGrid);

        using var restarted = Client(interval: TimeSpan.FromMinutes(15));
        await Assert.ThrowsAsync<GoogleFlightsUnavailableException>(() => restarted.GetDateGridAsync(WholeGrid));

        Assert.Single(_page.Reads);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"PausedUntil":"9000-01-01T00:00:00+00:00","RefusalsInARow":1,"NextReadAt":"9000-01-01T00:00:00+00:00"}""")]
    public async Task A_damaged_limits_file_never_stops_the_views_for_good(string text)
    {
        await File.WriteAllTextAsync(_limitsFile, text);
        _page.Answer(K[0].ResponseText);
        using var client = Client();

        _time.Advance(TimeSpan.FromHours(24));

        Assert.NotEmpty((await client.GetDateGridAsync(WholeGrid)).Prices);
    }

    [Fact]
    public async Task An_unreadable_limits_file_holds_the_views_for_one_interval()
    {
        await File.WriteAllTextAsync(_limitsFile, "not json");
        _page.Answer(K[0].ResponseText);
        using var client = Client(interval: TimeSpan.FromMinutes(15));

        await Assert.ThrowsAsync<GoogleFlightsUnavailableException>(() => client.GetDateGridAsync(WholeGrid));
        Assert.Empty(_page.Reads);
        _time.Advance(TimeSpan.FromMinutes(15));

        Assert.NotEmpty((await client.GetDateGridAsync(WholeGrid)).Prices);
    }

    [Fact]
    public async Task While_no_read_can_be_made_a_view_already_read_is_given_even_to_verify()
    {
        _page.Answer(K[0].ResponseText);
        using var client = Client(interval: TimeSpan.FromMinutes(15));
        var first = await client.GetDateGridAsync(WholeGrid);

        _time.Advance(TimeSpan.FromMinutes(14)); // past the 12-minute cache of searches
        var kept = await client.GetDateGridAsync(WholeGrid);
        var verified = await client.GetDateGridAsync(WholeGrid, verify: true);

        Assert.All([kept, verified], v => Assert.True(v.FromCache));
        Assert.Equal(first.RetrievedAt, verified.RetrievedAt);
        Assert.Single(_page.Reads);
    }

    [Fact]
    public async Task A_page_that_showed_nothing_starts_no_pause()
    {
        _page.Answer(CalendarPageResult.NotShown).Answer(K[0].ResponseText);
        using var client = Client();
        await Assert.ThrowsAsync<GoogleFlightsUnavailableException>(() => client.GetDateGridAsync(WholeGrid));

        Assert.NotEmpty((await client.GetDateGridAsync(WholeGrid)).Prices);
    }

    [Fact]
    public void By_default_the_browser_waits_between_reads() =>
        Assert.True(new GoogleFlightsClientOptions().CalendarPageInterval >= TimeSpan.FromMinutes(15));

    [Fact]
    public async Task A_browser_that_fails_is_not_available_never_no_prices()
    {
        using var client = Client(new ThrowingPage());

        var e = await Assert.ThrowsAsync<GoogleFlightsUnavailableException>(() => client.GetDateGridAsync(WholeGrid));

        Assert.Contains("could not read Google's page", e.Message, StringComparison.Ordinal);
        Assert.Equal(PageOf(SeaDen), e.GoogleFlightsUrl);
    }

    [Fact]
    public async Task Browser_reads_take_their_turn_under_the_clients_pacing()
    {
        _page.Answer(K[0].ResponseText).Answer(K[0].ResponseText);
        using var client = new GoogleFlightsClient(new GoogleFlightsClientOptions
        {
            BurstRequests = 1,
            MaxWaitingRequests = 0,
            RequestInterval = TimeSpan.FromHours(1),
            MaxRetries = 0,
            CalendarPage = _page,
            CalendarPageInterval = TimeSpan.Zero,
        }, _time, _google);

        await client.GetDateGridAsync(WholeGrid);
        var e = await Assert.ThrowsAsync<GoogleFlightsThrottledException>(() => client.GetDateGridAsync(WholeGrid, verify: true));

        Assert.Equal(ThrottleReason.Paced, e.Reason);
        Assert.Single(_page.Reads);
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

    private sealed class WaitingPage(string body) : IGoogleFlightsCalendarPage
    {
        private readonly TaskCompletionSource _go = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Reads { get; private set; }

        public void Go() => _go.SetResult();

        public async Task<CalendarPageResult> ReadAsync(Uri searchPage, CalendarView view, CancellationToken ct)
        {
            Reads++;
            await _go.Task.WaitAsync(ct);
            return CalendarPageResult.Answered(body);
        }
    }

    private sealed class ThrowingPage : IGoogleFlightsCalendarPage
    {
        public Task<CalendarPageResult> ReadAsync(Uri searchPage, CalendarView view, CancellationToken ct) =>
            throw new InvalidOperationException("Chrome would not start");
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
