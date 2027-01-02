using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Multiplex.Sites.Delta.Shop;
using Multiplex.Tests.Services.TripIt;
using Multiplex.Web.Services.Delta;

namespace Multiplex.Tests.Services.Delta;

/// <summary>
/// Delta trip details with no sign-in (#512): the Delta connector's trip tool, through its MCP address on the real host,
/// with a stand-in for Delta's My Trips page in the server's browser. Every booking here is invented.
/// </summary>
public sealed class DeltaTripToolsTests : IDisposable
{
    private readonly FakeTripPage _page = new();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly McpTestClient _mcp;

    public DeltaTripToolsTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDeltaTripPage>();
            services.AddSingleton<IDeltaTripPage>(_page);
        }));
        _mcp = new McpTestClient(_factory.CreateClient(), token: null, path: "/delta/mcp");
    }

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task A_trip_is_shown_with_its_flights_seats_and_tickets_without_a_sign_in()
    {
        var (isError, answer) = await _mcp.CallAsync("delta_get_trip", new { confirmation_number = "abc123", first_name = " Alex ", last_name = "Sample" });

        Assert.False(isError, answer);
        var result = JsonDocument.Parse(answer).RootElement;
        Assert.True(result.GetProperty("found").GetBoolean());
        Assert.False(result.GetProperty("signed_in").GetBoolean());
        var booking = result.GetProperty("bookings")[0];
        Assert.Equal("ABC123", booking.GetProperty("confirmation").GetString());
        var flight = booking.GetProperty("trips")[0].GetProperty("flights")[0];
        Assert.Equal(("DL9001", "Z", "Delta Premium Select"),
            (flight.GetProperty("flight").GetString(), flight.GetProperty("booking_class").GetString(), flight.GetProperty("cabin").GetString()));
        var passenger = booking.GetProperty("passengers")[0];
        Assert.Equal("21C", passenger.GetProperty("seats")[0].GetProperty("seat").GetString());
        Assert.Equal("0062100000001", passenger.GetProperty("tickets")[0].GetString());
        Assert.Equal(("ABC123", "Alex", "Sample", (DeltaPageProfile?)null), Assert.Single(_page.Trips));
    }

    [Fact]
    public async Task A_booking_Delta_does_not_find_says_so_without_an_error()
    {
        _page.Answer = new DeltaPageAnswer("""{"travelReservationRequest":{"using":"CONF"},"travelReservations":[]}""", AsMember: false);

        var (isError, answer) = await _mcp.CallAsync("delta_get_trip", new { confirmation_number = "ABC123", first_name = "Alex", last_name = "Sample" });

        Assert.False(isError, answer);
        var result = JsonDocument.Parse(answer).RootElement;
        Assert.False(result.GetProperty("found").GetBoolean());
        Assert.Equal(DeltaTripAnswers.NotFound, result.GetProperty("note").GetString());
    }

    [Theory]
    [InlineData("ABC12", "Alex", "six letters or digits")]
    [InlineData("ABC123", " ", "first and last name")]
    public async Task A_lookup_Delta_cannot_take_is_refused_before_any_page_opens(string code, string first, string expected)
    {
        var (isError, answer) = await _mcp.CallAsync("delta_get_trip", new { confirmation_number = code, first_name = first, last_name = "Sample" });

        Assert.True(isError);
        Assert.Contains(expected, answer);
        Assert.Empty(_page.Trips);
    }

    [Fact]
    public async Task Deltas_own_error_is_passed_on()
    {
        _page.Answer = new DeltaPageAnswer("""{"errors":[{"code":"NGTMYTR404","message":"Reservation not found"}]}""", AsMember: false);

        var (isError, answer) = await _mcp.CallAsync("delta_get_trip", new { confirmation_number = "ABC123", first_name = "Alex", last_name = "Sample" });

        Assert.True(isError);
        Assert.Contains("Reservation not found", answer);
    }

    [Fact]
    public async Task A_shield_refusal_pauses_every_Delta_page_and_names_when_it_ends()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 23, 20, 0, 0, TimeSpan.Zero));
        var pause = new DeltaShieldPause(clock);
        var inner = new FakeTripPage { Fail = new DeltaPageException("refused") { ShieldRefused = true } };
        var trips = new ShieldGuardedTripPage(inner, pause, clock);
        var search = new DeltaBrowserSearchTests.FakeSearchPage();
        var searches = new PacedDeltaSearchPage(search, clock, pause);

        var refused = await Assert.ThrowsAsync<DeltaPageException>(() => trips.ReadTripAsync("ABC123", "Alex", "Sample", null, CancellationToken.None));
        inner.Fail = null;
        var pending = trips.ReadTripAsync("ABC123", "Alex", "Sample", null, CancellationToken.None);
        clock.Advance(ShieldGuardedTripPage.MinimumGap);
        var tripWhilePaused = await Assert.ThrowsAsync<DeltaPageException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        var searchWhilePaused = await Assert.ThrowsAsync<DeltaPageException>(() => searches.ReadAsync(
            new FlightSearch([new SearchLeg("SEA", "JFK", new DateOnly(2027, 2, 17))]), DeltaPageView.Search, null, CancellationToken.None));
        clock.Advance(DeltaShieldPause.CoolDown);
        await trips.ReadTripAsync("ABC123", "Alex", "Sample", null, CancellationToken.None);

        Assert.Contains("20:30 UTC", refused.Message);
        Assert.Contains("Nothing was sent to Delta", tripWhilePaused.Message);
        Assert.Contains("20:30 UTC", searchWhilePaused.Message);
        Assert.Contains("20:30 UTC", tripWhilePaused.Message);
        Assert.Empty(search.Calls);
        Assert.Equal(2, inner.Trips.Count);
    }

    [Fact]
    public async Task A_refused_search_pauses_trip_pages_too()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 23, 20, 0, 0, TimeSpan.Zero));
        var pause = new DeltaShieldPause(clock);
        var search = new DeltaBrowserSearchTests.FakeSearchPage { Fail = new DeltaPageException("refused") { ShieldRefused = true } };
        var inner = new FakeTripPage();

        await Assert.ThrowsAsync<DeltaPageException>(() => new PacedDeltaSearchPage(search, clock, pause).ReadAsync(
            new FlightSearch([new SearchLeg("SEA", "JFK", new DateOnly(2027, 2, 17))]), DeltaPageView.Search, null, CancellationToken.None));
        await Assert.ThrowsAsync<DeltaPageException>(() => new ShieldGuardedTripPage(inner, pause, clock).ListTripsAsync(new DeltaPageProfile("o", "a"), CancellationToken.None));

        Assert.Empty(inner.Trips);
        Assert.Equal(0, inner.Lists);
    }

    [Fact]
    public async Task Trip_pages_open_one_at_a_time_with_a_gap_between_them()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 23, 20, 0, 0, TimeSpan.Zero));
        var inner = new FakeTripPage();
        var trips = new ShieldGuardedTripPage(inner, new DeltaShieldPause(clock), clock);
        await trips.ReadTripAsync("ABC123", "Alex", "Sample", null, CancellationToken.None);

        var second = trips.ReadTripAsync("ABC123", "Alex", "Sample", null, CancellationToken.None);
        await Task.Delay(50);
        Assert.False(second.IsCompleted);
        clock.Advance(ShieldGuardedTripPage.MinimumGap);
        await second.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, inner.Trips.Count);
    }

    [Fact]
    public async Task The_server_keeps_searches_and_trip_pages_in_one_shield_pause()
    {
        using var host = new WebApplicationFactory<Program>();
        host.Services.GetRequiredService<DeltaShieldPause>().Start();

        var trip = await Assert.ThrowsAsync<DeltaPageException>(() => host.Services.GetRequiredService<IDeltaTripPage>()
            .ReadTripAsync("ABC123", "Alex", "Sample", null, CancellationToken.None));
        var search = await Assert.ThrowsAsync<DeltaPageException>(() => host.Services.GetRequiredService<IDeltaSearchPage>()
            .ReadAsync(new FlightSearch([new SearchLeg("SEA", "JFK", new DateOnly(2027, 2, 17))]), DeltaPageView.Search, null, CancellationToken.None));

        Assert.Contains("Nothing was sent to Delta", trip.Message);
        Assert.Contains("Nothing was sent to Delta", search.Message);
    }

    [Theory]
    [InlineData(500, "Internal Server Error")]
    [InlineData(400, "<html>bad request</html>")]
    [InlineData(502, """{"message":"Bad gateway"}""")]
    [InlineData(500, "")]
    public void A_failed_trip_service_answer_ends_the_wait_with_its_status(int status, string body)
    {
        var failed = Assert.Throws<DeltaPageException>(() =>
            DeltaTripPage.IsWanted(new DeltaPageAnswer(body, false, (System.Net.HttpStatusCode)status), list: false));
        Assert.Contains($"HTTP {status}", failed.Message);
        Assert.DoesNotContain("confirmation number", failed.Message);
        Assert.False(failed.ShieldRefused);
    }

    [Fact]
    public void A_signed_out_list_says_to_reconnect_and_a_failed_list_does_not_speak_of_one_trip()
    {
        var signedOut = Assert.Throws<DeltaPageException>(() =>
            DeltaTripPage.IsWanted(new DeltaPageAnswer("""{"message":"Unauthorized"}""", true, System.Net.HttpStatusCode.Unauthorized), list: true));
        var failed = Assert.Throws<DeltaPageException>(() =>
            DeltaTripPage.IsWanted(new DeltaPageAnswer("", true, System.Net.HttpStatusCode.InternalServerError), list: true));

        Assert.Contains("Reconnect the Delta SkyMiles connector", signedOut.Message);
        Assert.Contains("your trips could not be listed", failed.Message);
    }

    [Fact]
    public void Deltas_error_list_on_a_failed_status_still_reaches_the_person() =>
        Assert.True(DeltaTripPage.IsWanted(
            new DeltaPageAnswer("""{"errors":[{"code":"NGTMYTR404","message":"not found"}]}""", false, System.Net.HttpStatusCode.NotFound), list: false));

    [Fact]
    public void Deltas_error_answer_ends_the_wait_in_either_page() =>
        Assert.True(DeltaTripPage.IsWanted(new DeltaPageAnswer("""{"errors":[{"code":"NGTMYTR400","message":"bad"}]}""", false), list: true));

    [Theory]
    [InlineData("https://mytrips-api.delta.com/v1/mytrips/travelreservations", "POST", 201, false)]
    [InlineData("https://mytrips-api.delta.com/v1/mytrips/travelreservations", "POST", 444, true)]
    public void Deltas_trip_service_answer_in_the_page_is_read_and_a_refusal_recognised(string url, string method, int status, bool refused)
    {
        var seen = DeltaTripPage.Read(url, method, (HttpStatusCode)status, [new("authorization", "Bearer x")]);

        Assert.Equal(("trips", refused, true), seen);
    }

    [Theory]
    [InlineData("https://mytrips-api.delta.com/v1/encrypt/r-1", "POST")]
    [InlineData("https://mytrips-api.delta.com/v1/mytrips/travelreservations", "OPTIONS")]
    [InlineData("https://example.com/v1/mytrips/travelreservations", "POST")]
    public void Other_calls_in_the_page_are_ignored(string url, string method) =>
        Assert.Null(DeltaTripPage.Read(url, method, HttpStatusCode.OK, null));

    [Fact]
    public void The_trip_page_waits_for_the_answer_it_was_opened_for()
    {
        const string list = """{"travelReservationRequest":{"using":"LOYALTYNUM"},"travelReservations":[]}""";

        Assert.True(DeltaTripPage.IsWanted(new DeltaPageAnswer(list, true), list: true));
        Assert.False(DeltaTripPage.IsWanted(new DeltaPageAnswer(list, true), list: false));
        Assert.True(DeltaTripPage.IsWanted(new DeltaPageAnswer(FakeTripPage.Booking, false), list: false));
        Assert.False(DeltaTripPage.IsWanted(new DeltaPageAnswer("not json", false), list: false));
    }

    [Theory]
    [InlineData("https://www.delta.com/my-trips/search?errorCodes=NGTMYTR404", true)]
    [InlineData("https://www.delta.com/my-trips/search", true)]
    [InlineData("https://www.delta.com/my-trips/trip-details", false)]
    [InlineData("about:blank", false)]
    public void Deltas_Find_Trip_page_is_recognised(string url, bool findTrip) => Assert.Equal(findTrip, DeltaTripPage.IsFindTrip(url));

    [Theory]
    [InlineData("https://www.delta.com/my-trips/search?errorCodes=MYT0503", "MYT0503")]
    [InlineData("https://www.delta.com/my-trips/search?x=1&errorCodes=A1,B_2", "A1,B_2")]
    [InlineData("https://www.delta.com/my-trips/search?errorCodes=0", null)]
    [InlineData("https://www.delta.com/my-trips/search?errorCodes=%3Cb%3Eread%20this", null)]
    [InlineData("https://www.delta.com/my-trips/search", null)]
    public void Deltas_code_is_read_from_its_Find_Trip_address_and_nothing_else_is(string url, string? code) =>
        Assert.Equal(code, DeltaTripPage.ErrorCode(url));

    [Fact]
    public void A_trip_page_answers_before_the_client_gives_up_at_60_seconds()
    {
        Assert.True(DeltaTripPage.Timeout < TimeSpan.FromSeconds(55));
        Assert.True(DeltaCancelPage.Timeout < TimeSpan.FromSeconds(55));
    }

    /// <summary>A stand-in for Delta's My Trips page in the server's browser.</summary>
    public sealed class FakeTripPage : IDeltaTripPage
    {
        public const string Booking = Multiplex.Sites.Delta.Tests.TripFixtures.Booking;

        public const string List = """
            {"travelReservationRequest":{"using":"LOYALTYNUM"},"travelReservations":[{"reservation":{"bookingReferences":[{"id":"ABC123"}]},
              "trips":[{"transportOrigin":{"station":{"code":"SEA"},"scheduledDepartureLocalDateTime":"2027-02-17T08:00:00"}}]}]}
            """;

        public List<(string Confirmation, string First, string Last, DeltaPageProfile? Profile)> Trips { get; } = [];
        public List<DeltaPageProfile> ListProfiles { get; } = [];
        public int Lists => ListProfiles.Count;
        public DeltaPageAnswer Answer { get; set; } = new(Booking, AsMember: false);
        public DeltaPageAnswer ListAnswer { get; set; } = new(List, AsMember: true);
        public Exception? Fail { get; set; }

        public Task<DeltaPageAnswer> ReadTripAsync(string confirmation, string firstName, string lastName, DeltaPageProfile? profile, CancellationToken ct)
        {
            Trips.Add((confirmation, firstName, lastName, profile));
            return Fail is not null ? Task.FromException<DeltaPageAnswer>(Fail) : Task.FromResult(Answer);
        }

        public Task<DeltaPageAnswer> ListTripsAsync(DeltaPageProfile profile, CancellationToken ct)
        {
            ListProfiles.Add(profile);
            return Fail is not null ? Task.FromException<DeltaPageAnswer>(Fail) : Task.FromResult(ListAnswer);
        }
    }
}
