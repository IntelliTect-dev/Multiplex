using System.Net;
using Microsoft.Extensions.Time.Testing;

namespace Multiplex.Sites.GoogleFlights.Tests;

/// <summary>
/// The operations every front end calls (#232): a leg's flights listed in one order, all of them or as many as one AI
/// answer holds, and failures classified once. Against search pages fetched live with the client's User-Agent.
/// </summary>
public class GoogleFlightsOperationsTests
{
    private static readonly DateOnly Dec15 = new(2026, 12, 15);
    private static readonly DateOnly Dec22 = new(2026, 12, 22);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 22, 20, 0, 0, TimeSpan.Zero));
    private readonly FakeGoogle _google = new();

    private GoogleFlightsClient Client() =>
        new(new GoogleFlightsClientOptions { BurstRequests = 100, MaxRetries = 0 }, _time, _google);

    private static FlightSearchRequest OneWay => FlightSearchRequest.OneWay("SEA", "DEN", Dec15);

    private static FlightSearchRequest RoundTrip => FlightSearchRequest.RoundTrip("SEA", "DEN", Dec15, Dec22);

    [Fact]
    public async Task In_Googles_order_its_best_come_first_then_the_rest_by_fewest_stops_price_and_departure()
    {
        // H7 (owner's decision, #134): after its 4 best flights Google lists the other 94 by price alone, so the $184
        // United nonstop came 58th, behind 41 one-stops at $168.
        _google.AnswerPage(SearchPages.Load("one-way-full-2026-11-24"));
        using var client = Client();

        var listing = await new GoogleFlightsOperations(client).SearchFlightsAsync(OneWay);

        Assert.Equal(98, listing.Flights.Count);
        Assert.Equal(98, listing.TotalFlights);
        Assert.False(listing.HasMore);
        Assert.True(listing.InGooglesOrder);
        Assert.Equal(listing.Result.BestFlights, listing.Flights.Take(4).Select(f => f.Flight));
        Assert.All(listing.Flights.Take(4), f => Assert.True(f.Best));
        var rest = listing.Flights.Skip(4).ToArray();
        Assert.All(rest, f => Assert.False(f.Best));
        Assert.Equal(rest.OrderBy(f => f.Flight.Stops).ThenBy(f => f.Flight.Price!.Amount).ThenBy(f => f.Flight.DepartsLocal), rest);
        var united = listing.Flights.Select((f, i) => (f, i)).Single(x => x.f.Flight.Flights.SequenceEqual(["UA1411"])).i;
        Assert.InRange(united, 4, FlightListing.MostInOneAnswer - 1);
    }

    [Fact]
    public async Task A_sort_asked_for_is_listed_in_the_order_the_page_gives()
    {
        // H8: the page sorted by price has no best flights; the stops rule is only for Google's own order.
        _google.AnswerPage(SearchPages.Load("one-way-full-by-price-2026-11-24"));
        using var client = Client();

        var listing = await new GoogleFlightsOperations(client).SearchFlightsAsync(OneWay with { Sort = FlightSort.Price });

        Assert.False(listing.InGooglesOrder);
        Assert.Equal("in the order asked for", listing.Order);
        Assert.Equal(listing.Result.AllFlights, listing.Flights.Select(f => f.Flight));
    }

    [Fact]
    public async Task One_answers_worth_is_the_first_30_in_the_same_order_and_says_how_many_there_are()
    {
        _google.AnswerPage(SearchPages.Load("one-way-full-2026-11-24"));
        using var client = Client();
        var every = await new GoogleFlightsOperations(client).SearchFlightsAsync(OneWay);

        // The same answer, from the client's cache: nothing more is sent.
        var oneAnswer = await new GoogleFlightsOperations(client).SearchFlightsAsync(OneWay, mostFlights: FlightListing.MostInOneAnswer);

        Assert.Single(_google.Sent);
        Assert.Equal(every.Flights.Take(30), oneAnswer.Flights);
        Assert.Equal(98, oneAnswer.TotalFlights);
        Assert.True(oneAnswer.HasMore);
        Assert.Contains("fewest stops", oneAnswer.Order, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_round_trips_outbound_is_not_the_last_leg_and_its_returns_are()
    {
        // H9: the return page with Delta DL2759 pinned, 4 best and 17 others.
        _google.AnswerPage(SearchPages.Load("return-leg-full-2026-11-24"));
        using var client = Client();
        var operations = new GoogleFlightsOperations(client);
        var outbound = new FlightSelection(RoundTrip.Normalize("USD", "US"), [[new("SEA", Dec15, "DEN", "DL", "2759")]], "token");

        var returns = await operations.GetReturnFlightsAsync(outbound);

        Assert.True(returns.IsLastLeg);
        Assert.Equal(21, returns.Flights.Count);
        Assert.Equal(1, returns.Result.Leg);
        // A nonstop return comes before every one-stop return Google ranked ahead of it on price.
        Assert.Equal(returns.Flights.Skip(4).OrderBy(f => f.Flight.Stops).ThenBy(f => f.Flight.Price!.Amount).ThenBy(f => f.Flight.DepartsLocal),
            returns.Flights.Skip(4));
        // Google listed two Frontier one-stops ahead of the Alaska AS317 nonstop on price.
        var order = returns.Flights.Select(f => string.Join(' ', f.Flight.Flights)).ToList();
        Assert.True(order.IndexOf("AS317") < order.IndexOf("F91765 F94203"), string.Join(", ", order));
        Assert.False(FlightListing.Of(returns.Result with { Leg = 0 }).IsLastLeg);
    }

    [Fact]
    public async Task A_listing_of_no_flights_is_refused_before_anything_is_sent()
    {
        // A page is 2-8 MB against a throttled allowance: a bad cap is the caller's mistake, caught before Google is asked.
        using var client = Client();
        var operations = new GoogleFlightsOperations(client);
        var outbound = new FlightSelection(RoundTrip.Normalize("USD", "US"), [[new("SEA", Dec15, "DEN", "DL", "2759")]], "token");

        var search = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => operations.SearchFlightsAsync(OneWay, mostFlights: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => operations.GetReturnFlightsAsync(outbound, mostFlights: -1));

        Assert.Empty(_google.Sent);
        Assert.Equal(GoogleFlightsFailureKind.InvalidRequest, GoogleFlightsFailure.Of(search)!.Kind);
    }

    [Fact]
    public async Task A_flight_without_a_price_comes_last_among_those_with_as_many_stops()
    {
        _google.AnswerPage(SearchPages.Load("one-way-full-2026-11-24"));
        using var client = Client();
        var result = (await new GoogleFlightsOperations(client).SearchFlightsAsync(OneWay)).Result;
        // The first nonstop after Google's best, as if Google had listed it without a price.
        var unpriced = result.OtherFlights.First(f => f.Stops == 0);
        var others = result.OtherFlights.Select(f => ReferenceEquals(f, unpriced) ? f with { Price = null } : f).ToArray();

        var listed = FlightListing.Of(result with { OtherFlights = others }).Flights.Skip(4).Select(f => f.Flight).ToList();

        var at = listed.FindIndex(f => f.Price is null);
        Assert.Equal(unpriced.Flights, listed[at].Flights);
        Assert.All(listed.Take(at), f => Assert.Equal(0, f.Stops));
        Assert.Equal(1, listed[at + 1].Stops);
    }

    [Fact]
    public async Task A_bad_request_is_an_invalid_request_failure_and_nothing_is_sent()
    {
        using var client = Client();

        var e = await Assert.ThrowsAnyAsync<Exception>(() =>
            new GoogleFlightsOperations(client).SearchFlightsAsync(FlightSearchRequest.OneWay("Seattle", "DEN", Dec15)));

        var failure = GoogleFlightsFailure.Of(e)!;
        Assert.Equal(GoogleFlightsFailureKind.InvalidRequest, failure.Kind);
        Assert.Equal("InvalidArgument", failure.Id);
        Assert.Contains("three-letter IATA airport code", failure.Message, StringComparison.Ordinal);
        Assert.Null(failure.RetryAfter);
        Assert.Empty(_google.Sent);
    }

    [Fact]
    public async Task A_refusal_is_a_throttled_failure_that_says_when_to_ask_again()
    {
        _google.Answer(HttpStatusCode.Found, "", r => r.Headers.Location = new Uri("https://www.google.com/travel/flights/unsupported?tfs=x&ucpp=y"));
        using var client = Client();

        var e = await Assert.ThrowsAnyAsync<Exception>(() => new GoogleFlightsOperations(client).SearchFlightsAsync(OneWay));

        var failure = GoogleFlightsFailure.Of(e)!;
        Assert.Equal(GoogleFlightsFailureKind.Throttled, failure.Kind);
        Assert.Equal("GoogleFlightsRefused", failure.Id);
        Assert.Equal(((GoogleFlightsThrottledException)e).RetryAfter, failure.RetryAfter);
        Assert.True(failure.RetryAfter > _time.GetUtcNow());
    }

    [Fact]
    public async Task What_is_not_available_is_a_failed_call_named_for_its_exception()
    {
        using var client = Client();
        var chosen = new FlightSelection(OneWay.Normalize("USD", "US"), [[new("SEA", Dec15, "DEN", "DL", "2759")]], "token");

        var e = await Assert.ThrowsAnyAsync<Exception>(() => client.GetBookingOptionsAsync(chosen));

        var failure = GoogleFlightsFailure.Of(e)!;
        Assert.Equal(GoogleFlightsFailureKind.Failed, failure.Kind);
        Assert.Equal(nameof(GoogleFlightsUnavailableException), failure.Id);
        Assert.Same(e, failure.Exception);
    }

    [Fact]
    public void A_cancellation_or_a_bug_is_not_a_Google_Flights_failure()
    {
        // A front end lets these through instead of reporting them as something the person can act on.
        Assert.Null(GoogleFlightsFailure.Of(new OperationCanceledException()));
        Assert.Null(GoogleFlightsFailure.Of(new InvalidOperationException("a bug")));
    }
}
