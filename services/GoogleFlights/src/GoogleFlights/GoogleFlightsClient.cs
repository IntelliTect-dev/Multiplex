using System.ComponentModel;
using Multiplex.Sites.GoogleFlights.Http;
using Multiplex.Sites.GoogleFlights.Wire;

namespace Multiplex.Sites.GoogleFlights;

/// <summary>
/// Google Flights by direct HTTPS: no browser, no sign-in, no third-party service. Flights come from Google Flights'
/// search pages, which carry their first answer in their HTML; airports from the page's airport-lookup RPC.
/// What Google provides only through its page's own script (booking options, multi-city trips) is not available:
/// those calls send nothing and raise <see cref="GoogleFlightsUnavailableException"/> with the Google Flights link
/// instead (protocol.md section 2). The page's own Date grid and Price graph are read in a browser when one is set up
/// (<see cref="GoogleFlightsClientOptions.CalendarPage"/>, #464; owner's decision 2026-12-20); without one they are
/// not available either.
/// Answers are cached briefly (<see cref="GoogleFlightsClientOptions.CacheDuration"/>) and every call can bypass
/// the cache with <c>verify</c>. Requests are paced, and a refusal from Google stops the client asking for a while:
/// see <see cref="GoogleFlightsThrottledException"/>. One instance should serve a whole process; it is safe to share
/// between threads.
/// </summary>
public sealed class GoogleFlightsClient : IDisposable
{
    private readonly GoogleFlightsClientOptions _options;
    private readonly TimeProvider _time;
    private readonly GoogleFlightsTransport _transport;
    private readonly ResponseCache _cache;
    /// <summary>Date grids and Price graphs, kept at least until the next browser read may be made (#469).</summary>
    private readonly ResponseCache _views;

    public GoogleFlightsClient(GoogleFlightsClientOptions? options = null, TimeProvider? timeProvider = null)
        : this(options, timeProvider, transport: null)
    {
    }

    /// <param name="transport">
    /// The handler that reaches Google, in place of the client's own (tests use a fake). Pacing, retries, timeouts
    /// and the refusal cool-down still wrap it. It must not follow redirects: they are how Google signals a block.
    /// </param>
    public GoogleFlightsClient(GoogleFlightsClientOptions? options, TimeProvider? timeProvider, HttpMessageHandler? transport)
    {
        _options = options ?? new GoogleFlightsClientOptions();
        _time = timeProvider ?? TimeProvider.System;
        // Fail fast on bad defaults rather than on the first search.
        FlightSearchRequest.NormalizeCurrency(_options.Currency);
        FlightSearchRequest.NormalizeRegion(_options.Region);
        _transport = new GoogleFlightsTransport(_options, _time, transport);
        _cache = new ResponseCache(_options.CacheDuration, _options.CacheCapacity, _time);
        _views = new ResponseCache(
            _options.CacheDuration > _options.CalendarPageInterval ? _options.CacheDuration : _options.CalendarPageInterval,
            _options.CacheCapacity, _time);
    }

    /// <summary>The airlines and alliances in the client's versioned data file.</summary>
    public static AirlineDirectory Airlines => AirlineDirectory.Default;

    /// <summary>Flights for a one-way or round-trip search's first leg.</summary>
    /// <param name="verify">Ask Google again even when a recent answer is cached.</param>
    /// <exception cref="GoogleFlightsUnavailableException">A multi-city trip: its search page carries no flights.</exception>
    [Description(GoogleFlightsDocs.SearchFlights)]
    public Task<FlightSearchResult> SearchAsync(FlightSearchRequest request, bool verify = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var normalized = Normalize(request);
        return FlightsAsync(normalized, selection: null, verify, ct);
    }

    /// <summary>
    /// A round trip's return flights after its outbound is chosen: the search page with the chosen flight pinned in
    /// its link. Pass the <see cref="FlightOption.Selection"/> of the option chosen.
    /// </summary>
    /// <exception cref="ArgumentException">Every leg is already chosen: ask for booking options instead.</exception>
    [Description(GoogleFlightsDocs.GetReturnFlights)]
    public Task<FlightSearchResult> GetReturnFlightsAsync(FlightSelection selection, bool verify = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        var request = Normalize(selection.Request);
        if (selection.ChosenLegs.Count >= request.Legs.Count)
        {
            throw new ArgumentException(
                "Every leg of this trip is already chosen; ask for its booking options instead.", nameof(selection));
        }
        selection = selection with { Request = request };
        selection.Validate();
        return FlightsAsync(request, selection, verify, ct);
    }

    /// <summary>
    /// Where the chosen trip can be bought: <b>not available</b>. Google Flights' booking page carries no sellers or
    /// fares; it loads them through its own script, whose request carries a token the client cannot make. Nothing is
    /// sent; the task fails with a <see cref="GoogleFlightsUnavailableException"/> holding the booking page's link for
    /// a person to open.
    /// </summary>
    /// <exception cref="ArgumentException">A leg is not chosen yet: get its flights first.</exception>
    [Description(GoogleFlightsDocs.GetBookingOptions)]
    public Task<BookingOptions> GetBookingOptionsAsync(FlightSelection selection, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        var request = Normalize(selection.Request);
        if (selection.ChosenLegs.Count != request.Legs.Count)
        {
            throw new ArgumentException(
                $"Only {selection.ChosenLegs.Count} of {request.Legs.Count} legs are chosen; choose the next flight first.", nameof(selection));
        }
        selection = selection with { Request = request };
        selection.Validate();

        var url = TfsEncoder.PageUrl(request, RequestEncoder.Filter(request, selection.ChosenLegs), booking: true);
        return Task.FromException<BookingOptions>(new GoogleFlightsUnavailableException(
            "Booking options are not available: Google Flights lists sellers and fares only through its page's own script, " +
            $"which this client does not run. Open the booking page to see them: {url}", url));
    }

    /// <summary>
    /// A round trip's prices for each departure date by each return date: the search page's own Date grid, read in a
    /// browser (<see cref="GoogleFlightsClientOptions.CalendarPage"/>, #464). Each range covers at most
    /// <see cref="MaxGridDays"/> days, as the page's own grid does. Prices outside the ranges asked for are left out;
    /// a pair Google did not price is missing. Without a browser, nothing is sent and the task fails with a
    /// <see cref="GoogleFlightsUnavailableException"/> holding the search page's link.
    /// </summary>
    /// <exception cref="GoogleFlightsUnavailableException">No browser is set up, or the page did not show its Date grid this time.</exception>
    [Description(GoogleFlightsDocs.GetDateGrid)]
    public Task<PriceCalendar> GetDateGridAsync(CalendarRequest request, bool verify = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var search = CalendarSearch(request);
        if (search.TripType != TripType.RoundTrip || request.ReturnFrom is not { } returnFrom || request.ReturnTo is not { } returnTo)
            throw new ArgumentException("The Date grid is for a round trip: give both ends of the return range.", nameof(request));
        CheckCalendarRange(request.DepartureFrom, request.DepartureTo, MaxGridDays, "departure");
        CheckCalendarRange(returnFrom, returnTo, MaxGridDays, "return");
        if (returnTo < request.DepartureFrom)
            throw new ArgumentException("Every return date is before the first departure.", nameof(request));

        // The page's grid shows three days either side of the search's own dates (capture K), so a search on the
        // fourth day of each range covers it. Near the end of what Google sells, an earlier day still covers the range
        // (every range ends on a date Google sells), and the page is never opened on a date it would not search.
        var departure = Min(request.DepartureFrom.AddDays(GridReach), LatestDate);
        var @return = Min(returnFrom.AddDays(GridReach), LatestDate);
        if (@return < departure)
            @return = departure;
        var page = search with { Legs = [search.Legs[0] with { Date = departure }, search.Legs[1] with { Date = @return }] };
        return CalendarAsync(request, page, CalendarView.DateGrid, verify, ct,
            p => p.Departure >= request.DepartureFrom && p.Departure <= request.DepartureTo
                && p.Return is { } r && r >= returnFrom && r <= returnTo);
    }

    /// <summary>
    /// A round trip's price for each departure date, for the trip length of <see cref="CalendarRequest.Search"/>: the
    /// search page's own Price graph, read in a browser (<see cref="GoogleFlightsClientOptions.CalendarPage"/>, #464).
    /// The departure range covers at most <see cref="MaxGraphDays"/> days. The page's graph covers about six or seven
    /// weeks from the first departure (capture K); <see cref="PriceCalendar.ShownThrough"/> says how far it went, dates
    /// outside the range asked for are left out, and a date Google did not price is missing. A one-way graph is not available (#102): the page's own one-way request has not been
    /// recorded. Without a browser, or for one way, nothing is sent and the task fails with a
    /// <see cref="GoogleFlightsUnavailableException"/> holding the search page's link.
    /// </summary>
    /// <exception cref="GoogleFlightsUnavailableException">One way, no browser is set up, or the page did not show its Price graph this time.</exception>
    [Description(GoogleFlightsDocs.GetPriceGraph)]
    public Task<PriceCalendar> GetPriceGraphAsync(CalendarRequest request, bool verify = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var search = CalendarSearch(request);
        if (request.ReturnFrom is not null || request.ReturnTo is not null)
            throw new ArgumentException("The Price graph keeps one trip length; for a range of return dates ask for the Date grid.", nameof(request));
        CheckCalendarRange(request.DepartureFrom, request.DepartureTo, MaxGraphDays, "departure");

        if (search.TripType != TripType.RoundTrip)
        {
            var oneWay = search with { Legs = [search.Legs[0] with { Date = request.DepartureFrom }] };
            var oneWayUrl = TfsEncoder.PageUrl(oneWay, RequestEncoder.Filter(oneWay), booking: false);
            return Task.FromException<PriceCalendar>(new GoogleFlightsUnavailableException(
                "A one-way Price graph is not available yet: how Google's page asks for it has not been recorded (#102). " +
                $"To see it, open this search page and press \"Price graph\" above the results: {oneWayUrl} " +
                "Or search the dates that matter one at a time.", oneWayUrl));
        }

        var tripDays = search.Legs[1].Date.DayNumber - search.Legs[0].Date.DayNumber;
        var page = search with
        {
            Legs = [search.Legs[0] with { Date = request.DepartureFrom }, search.Legs[1] with { Date = request.DepartureFrom.AddDays(tripDays) }],
        };
        CheckDate(page.Legs[1].Date, "The return of the first departure");
        return CalendarAsync(request, page, CalendarView.PriceGraph, verify, ct,
            p => p.Departure >= request.DepartureFrom && p.Departure <= request.DepartureTo);
    }

    /// <summary>Places and their airports matching what a person typed, e.g. <c>Denver</c> or <c>SEA</c>.</summary>
    [Description(GoogleFlightsDocs.LookupAirport)]
    public async Task<AirportLookup> LookupAirportsAsync(string query, bool verify = false, CancellationToken ct = default)
    {
        var text = (query ?? "").Trim();
        if (text.Length is 0 or > 100)
            throw new ArgumentException("Give a place or airport name of 1 to 100 characters.", nameof(query));

        var jspb = RequestEncoder.JspbHeader(FlightSearchRequest.NormalizeCurrency(_options.Currency), FlightSearchRequest.NormalizeRegion(_options.Region));
        var inner = RequestEncoder.Autocomplete(text);
        return await CachedAsync($"H028ib\n{jspb}\n{inner}", verify, ct,
            () => _transport.BatchAsync("H028ib", inner, jspb, CancellationToken.None),
            frames => new AirportLookup(text, ResponseParser.Places(frames), _time.GetUtcNow(), FromCache: false),
            r => r with { FromCache = true }).ConfigureAwait(false);
    }

    /// <summary>A leg's flights, from the search page whose link pins every flight chosen before it.</summary>
    private Task<FlightSearchResult> FlightsAsync(FlightSearchRequest request, FlightSelection? selection, bool verify, CancellationToken ct)
    {
        var url = TfsEncoder.PageUrl(request, RequestEncoder.Filter(request, selection?.ChosenLegs), booking: false);
        if (request.TripType == TripType.MultiCity)
        {
            // H4: the page loads a multi-city trip's flights only through its own script; its HTML carries none.
            return Task.FromException<FlightSearchResult>(new GoogleFlightsUnavailableException(
                "Multi-city trips are not available: Google Flights loads their flights only through its page's own script, " +
                "which this client does not run. Search each leg as one way instead (those are one-way prices, not the " +
                $"multi-city price), or open the search page: {url}", url));
        }

        return CachedAsync(url.AbsoluteUri, verify, ct,
            () => _transport.SearchPageAsync(url, CancellationToken.None),
            frames =>
            {
                var parsed = ResponseParser.Flights(frames, request, selection);
                return new FlightSearchResult(request, selection?.NextLeg ?? 0, parsed.Best, parsed.Other, parsed.Airlines, url,
                    _time.GetUtcNow(), FromCache: false);
            },
            r => r with { FromCache = true });
    }

    private Task<T> CachedAsync<T>(
        string key, bool verify, CancellationToken ct,
        Func<Task<RpcFrames>> fetch, Func<RpcFrames, T> parse, Func<T, T> markCached) where T : class =>
        CachedAsync(_cache, key, verify, ct, fetch, parse, markCached);

    private static async Task<T> CachedAsync<T>(
        ResponseCache cache, string key, bool verify, CancellationToken ct,
        Func<Task<RpcFrames>> fetch, Func<RpcFrames, T> parse, Func<T, T> markCached) where T : class
    {
        if (!verify && cache.TryGet<T>(key, out var cached))
            return markCached(cached);

        ct.ThrowIfCancellationRequested();
        // The shared request takes no caller's token: the pipeline's total timeout bounds it.
        return await cache.SingleFlightAsync(key, async () =>
        {
            var result = parse(await fetch().ConfigureAwait(false));
            cache.Set(key, result);
            return result;
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A view of <paramref name="page"/>'s search page, read in the browser, cached like any answer. Without a browser
    /// nothing is sent and the task fails with the page's link.
    /// </summary>
    private Task<PriceCalendar> CalendarAsync(CalendarRequest request, FlightSearchRequest page, CalendarView view, bool verify,
        CancellationToken ct, Func<CalendarPrice, bool> asked)
    {
        var url = TfsEncoder.PageUrl(page, RequestEncoder.Filter(page), booking: false);
        var name = CalendarPageSigns.ButtonText(view);
        if (_options.CalendarPage is not { } reader)
        {
            return Task.FromException<PriceCalendar>(new GoogleFlightsUnavailableException(
                $"The {name} is not available here: Google Flights shows it only through its page's own script, and " +
                $"no browser is set up here to open that page. " +
                $"To see it, open this search page and press \"{name}\" above the results: {url} " +
                $"Or search the dates that matter one at a time.", url));
        }

        return Filtered();

        // The whole view is cached under the page's link, and each call keeps only its own dates: many ranges open the
        // same page, so a cached answer must never be another call's filtered one.
        async Task<PriceCalendar> Filtered()
        {
            // A verify that no read can answer now gets the kept view, marked as cached with its time, over nothing.
            var shown = await CachedAsync(_views, $"{view}\n{url.AbsoluteUri}", verify && !_transport.PageReadsHeld, ct,
                () => _transport.CalendarPageAsync(reader, url, view, CancellationToken.None),
                frames =>
                {
                    var cells = ResponseParser.Calendar(frames, page);
                    if (cells.Count == 0)
                        throw new GoogleFlightsFormatException($"Google's answer to the page's {name} held no prices; its layout may have changed.");
                    return new ShownCalendar(cells, _time.GetUtcNow(), FromCache: false);
                },
                r => r with { FromCache = true }).ConfigureAwait(false);

            var prices = shown.Cells.Where(asked).OrderBy(p => p.Departure).ThenBy(p => p.Return).ToList();
            if (prices.Count == 0)
            {
                // Google priced dates, just not these: the page showed another window than the one asked for.
                throw new GoogleFlightsUnavailableException(
                    $"The {name} is not available for these dates: Google's page showed departures from " +
                    $"{shown.Cells.Min(p => p.Departure):yyyy-MM-dd} to {shown.Cells.Max(p => p.Departure):yyyy-MM-dd}, none of them asked for. " +
                    $"Open the search page and its {name}: {url}", url);
            }
            return new PriceCalendar(request, prices, shown.RetrievedAt, shown.FromCache)
            {
                GoogleFlightsUrl = url,
                Currency = page.Currency,
                ShownThrough = shown.Cells.Max(p => p.Departure),
            };
        }
    }

    /// <summary>Every price a view showed, before a call keeps its own dates.</summary>
    private sealed record ShownCalendar(IReadOnlyList<CalendarPrice> Cells, DateTimeOffset RetrievedAt, bool FromCache);

    /// <summary>The last date Google sells, as <see cref="CheckDate"/> counts it.</summary>
    private DateOnly LatestDate => DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime).AddDays(366);

    private static DateOnly Min(DateOnly a, DateOnly b) => a < b ? a : b;

    private FlightSearchRequest CalendarSearch(CalendarRequest request)
    {
        var search = Normalize(request.Search ?? throw new ArgumentException("The calendar needs a search.", nameof(request)));
        if (search.TripType == TripType.MultiCity)
            throw new ArgumentException("Google Flights has no price calendar for multi-city trips.", nameof(request));
        return search;
    }

    /// <summary>How many days either side of the search's own dates the page's Date grid shows (capture K).</summary>
    private const int GridReach = 3;

    /// <summary>The longest departure range a price graph asks for: about the two months the page's own graph showed (55 days).</summary>
    public const int MaxGraphDays = 61;

    /// <summary>The widest departure or return range a date grid asks for: the page's own grid is 7 by 7.</summary>
    public const int MaxGridDays = 7;

    private FlightSearchRequest Normalize(FlightSearchRequest request)
    {
        var normalized = request.Normalize(_options.Currency, _options.Region);
        foreach (var (leg, i) in normalized.Legs.Select((l, i) => (l, i)))
            CheckDate(leg.Date, $"Leg {i + 1}'s date");
        return normalized;
    }

    /// <summary>
    /// A date Google sells: not before today anywhere on Earth, and within a year. A date it will not search can
    /// earn a refusal that stops the client for everyone, so it is caught here.
    /// </summary>
    private void CheckDate(DateOnly date, string what)
    {
        var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
        if (date < today.AddDays(-1))
            throw new ArgumentException($"{what} {date:yyyy-MM-dd} is in the past.");
        if (date > today.AddDays(366))
            throw new ArgumentException($"{what} {date:yyyy-MM-dd} is more than a year away; airlines do not sell that far ahead.");
    }

    private void CheckCalendarRange(DateOnly from, DateOnly to, int maxDays, string what)
    {
        if (to < from)
            throw new ArgumentException($"The {what} range ends before it starts.");
        if (to.DayNumber - from.DayNumber + 1 > maxDays)
            throw new ArgumentException($"The {what} range covers {to.DayNumber - from.DayNumber + 1} days; ask for at most {maxDays} at a time.");
        CheckDate(from, $"The {what} range's first date");
        CheckDate(to, $"The {what} range's last date");
    }

    public void Dispose() => _transport.Dispose();
}
