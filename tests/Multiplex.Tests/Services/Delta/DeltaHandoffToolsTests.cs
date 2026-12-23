using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol;
using Multiplex.Sites.Delta.Booking;
using Multiplex.Sites.Delta.Tests;
using Multiplex.Web.Services.Delta;

namespace Multiplex.Tests.Services.Delta;

/// <summary>
/// The Google Flights hand-off (#516): the tool's answer, the page's call classifier and its place in the one Delta page
/// turn, with a stand-in for Delta's page. Every flight and fare here is invented.
/// </summary>
public sealed class DeltaHandoffToolsTests
{
    private static readonly DeltaPageProfile Profile = new("owner-1", "member-1");

    [Fact]
    public async Task The_answer_lists_the_flights_the_total_and_the_link_to_finish_with()
    {
        var page = new FakeBookingPage();

        using var answer = JsonDocument.Parse(await DeltaHandoffAnswers.PrepareAsync(page, HandoffFixtures.Link, Profile, CancellationToken.None));
        var root = answer.RootElement;

        Assert.True(root.GetProperty("prepared").GetBoolean());
        Assert.Equal("DL9102", root.GetProperty("trips")[1].GetProperty("flights")[0].GetProperty("flight").GetString());
        Assert.Equal("Example Air", root.GetProperty("trips")[1].GetProperty("flights")[0].GetProperty("operated_by").GetString());
        var price = root.GetProperty("price");
        Assert.Equal((412.30m, 355.00m, 57.30m), (price.GetProperty("total").GetDecimal(), price.GetProperty("base_fare").GetDecimal(),
            price.GetProperty("taxes_and_fees").GetDecimal()));
        Assert.False(root.TryGetProperty("price_changed", out _));
        Assert.StartsWith("https://www.delta.com/flight-search/search?", root.GetProperty("link").GetString());
        Assert.Contains("Nothing was booked", root.GetProperty("note").GetString());
        Assert.Equal(Profile, Assert.Single(page.Calls).Profile);
    }

    [Fact]
    public async Task A_new_price_from_delta_is_called_out()
    {
        var page = new FakeBookingPage { Total = HandoffFixtures.Total.Replace("412.3", "455.1") };

        using var answer = JsonDocument.Parse(await DeltaHandoffAnswers.PrepareAsync(page, HandoffFixtures.Link, Profile, CancellationToken.None));

        Assert.Equal("Google Flights showed 412.30 USD; Delta now asks 455.10 USD.", answer.RootElement.GetProperty("price_changed").GetString());
    }

    [Fact]
    public async Task Googles_price_is_not_compared_for_several_passengers()
    {
        var page = new FakeBookingPage { Total = HandoffFixtures.Total.Replace("412.3", "824.6") };

        using var answer = JsonDocument.Parse(await DeltaHandoffAnswers.PrepareAsync(page, HandoffFixtures.Link.Replace("paxCount=1", "paxCount=2"), Profile,
            CancellationToken.None));

        Assert.False(answer.RootElement.TryGetProperty("price_changed", out _));
    }

    [Fact]
    public async Task The_page_returns_the_offer_and_trip_total_it_saw()
    {
        var answer = await DeltaBookingPage.CollectAsync(_ => Task.CompletedTask, Answers(("deeplink", Ok("{}")), ("total", Ok("{\"t\":1}"))),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);

        Assert.Equal("{\"t\":1}", answer.Total?.Json);
    }

    [Fact]
    public async Task A_failed_trip_total_leaves_the_offers_own_price()
    {
        var answer = await DeltaBookingPage.CollectAsync(_ => Task.CompletedTask,
            Answers(("deeplink", Ok("{}")), ("total", new DeltaPageAnswer("", true, HttpStatusCode.InternalServerError))),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);

        Assert.NotNull(answer.Offer);
        Assert.Null(answer.Total);
    }

    [Fact]
    public async Task A_trip_total_that_never_comes_leaves_the_offers_own_price()
    {
        var answer = await DeltaBookingPage.CollectAsync(_ => Task.CompletedTask, Answers(("deeplink", Ok("{}"))),
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(100), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);

        Assert.Null(answer.Total);
    }

    [Fact]
    public async Task An_offer_that_never_comes_says_delta_did_not_price_the_link()
    {
        var failed = await Assert.ThrowsAsync<DeltaPageException>(() => DeltaBookingPage.CollectAsync(_ => Task.CompletedTask, Never(),
            TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None));

        Assert.Contains("did not price the link", failed.Message);
    }

    [Fact]
    public async Task An_offer_late_in_the_deadline_still_gets_its_trip_total_wait()
    {
        // The offer comes just before the deadline; the total comes after it. Both count.
        var answer = await DeltaBookingPage.CollectAsync(_ => Task.CompletedTask,
            Paced(("deeplink", Ok("{}"), TimeSpan.FromMilliseconds(1000)), ("total", Ok("{\"t\":1}"), TimeSpan.FromMilliseconds(1500))),
            TimeSpan.FromMilliseconds(2000), TimeSpan.FromSeconds(5), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);

        Assert.NotNull(answer.Total);
    }

    private static DeltaPageAnswer Ok(string json) => new(json, true);

    private static Func<string, CancellationToken, Task<DeltaPageAnswer>> Answers(params (string Route, DeltaPageAnswer Answer)[] answers) =>
        Paced(answers.Select(a => (a.Route, a.Answer, TimeSpan.Zero)).ToArray());

    private static Func<string, CancellationToken, Task<DeltaPageAnswer>> Never() => Paced();

    private static Func<string, CancellationToken, Task<DeltaPageAnswer>> Paced(params (string Route, DeltaPageAnswer Answer, TimeSpan After)[] answers) =>
        async (route, ct) =>
        {
            if (answers.FirstOrDefault(a => a.Route == route) is not { Answer: not null } found)
            {
                await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException();
            }
            await Task.Delay(found.After, ct);
            return found.Answer;
        };

    [Fact]
    public async Task A_bad_link_is_refused_before_any_page_opens()
    {
        var page = new FakeBookingPage();

        var refused = await Assert.ThrowsAsync<McpException>(() =>
            DeltaHandoffAnswers.PrepareAsync(page, "https://www.google.com/travel/flights/booking?tfs=abc", Profile, CancellationToken.None));

        Assert.Contains("Book with Delta", refused.Message);
        Assert.Empty(page.Calls);
    }

    [Fact]
    public async Task Deltas_failure_reaches_the_person()
    {
        var page = new FakeBookingPage { Fail = new DeltaPageException("Delta's booking service failed (HTTP 500).") };

        var failed = await Assert.ThrowsAsync<McpException>(() => DeltaHandoffAnswers.PrepareAsync(page, HandoffFixtures.Link, Profile, CancellationToken.None));

        Assert.Contains("HTTP 500", failed.Message);
    }

    [Fact]
    public void A_failed_offer_says_deltas_booking_service_failed()
    {
        var failed = Assert.Throws<DeltaPageException>(() => DeltaBookingPage.Checked(new DeltaPageAnswer("", true, HttpStatusCode.BadGateway)));

        Assert.Contains("HTTP 502", failed.Message);
        Assert.Contains("nothing was booked", failed.Message);
    }

    [Theory]
    [InlineData("https://www.delta.com/shop/deeplink", "POST", 200, "deeplink", false)]
    [InlineData("https://www.delta.com/checkout/tripTotalForAllPax", "POST", 200, "total", false)]
    [InlineData("https://www.delta.com/shop/deeplink", "POST", 444, "deeplink", true)]
    [InlineData("https://www.delta.com/checkout/retrievecart", "POST", 200, null, false)]
    [InlineData("https://www.delta.com/shop/deeplink", "GET", 200, null, false)]
    [InlineData("https://evil.example/shop/deeplink", "POST", 200, null, false)]
    public void The_page_waits_only_for_deltas_offer_and_trip_total(string url, string method, int status, string? route, bool refused)
    {
        var seen = DeltaBookingPage.Read(url, method, (HttpStatusCode)status, null);

        Assert.Equal(route, seen?.Route);
        if (route is not null) Assert.Equal(refused, seen!.Value.Refused);
    }

    [Fact]
    public async Task A_hand_off_waits_its_turn_behind_a_trip_page()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 23, 20, 0, 0, TimeSpan.Zero));
        var turn = new DeltaPageTurn(new DeltaShieldPause(clock), clock);
        var trips = new ShieldGuardedTripPage(new DeltaTripToolsTests.FakeTripPage(), turn);
        var booking = new FakeBookingPage();
        await trips.ReadTripAsync("ABC123", "Alex", "Sample", null, CancellationToken.None);

        var handoff = new ShieldGuardedBookingPage(booking, turn).PrepareAsync(DeltaHandoff.Link(HandoffFixtures.Link), Profile, CancellationToken.None);
        await Task.Delay(50);
        Assert.Empty(booking.Calls);
        clock.Advance(DeltaPageTurn.MinimumGap);
        await handoff.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Single(booking.Calls);
    }

    [Fact]
    public async Task A_refused_hand_off_pauses_every_delta_page()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 23, 20, 0, 0, TimeSpan.Zero));
        var pause = new DeltaShieldPause(clock);
        var booking = new FakeBookingPage { Fail = new DeltaPageException("refused") { ShieldRefused = true } };

        await Assert.ThrowsAsync<DeltaPageException>(() =>
            new ShieldGuardedBookingPage(booking, new DeltaPageTurn(pause, clock)).PrepareAsync(DeltaHandoff.Link(HandoffFixtures.Link), Profile, CancellationToken.None));

        Assert.NotNull(pause.Until);
    }

    /// <summary>Stands in for Delta's page: answers with the invented offer and trip total.</summary>
    public sealed class FakeBookingPage : IDeltaBookingPage
    {
        public List<(HandoffLink Link, DeltaPageProfile Profile)> Calls { get; } = [];
        public string Offer { get; set; } = HandoffFixtures.Deeplink;
        public string? Total { get; set; } = HandoffFixtures.Total;
        public Exception? Fail { get; set; }

        public Task<DeltaHandoffAnswer> PrepareAsync(HandoffLink link, DeltaPageProfile profile, CancellationToken ct)
        {
            Calls.Add((link, profile));
            if (Fail is not null) return Task.FromException<DeltaHandoffAnswer>(Fail);
            return Task.FromResult(new DeltaHandoffAnswer(new DeltaPageAnswer(Offer, true), Total is null ? null : new DeltaPageAnswer(Total, true)));
        }
    }
}
