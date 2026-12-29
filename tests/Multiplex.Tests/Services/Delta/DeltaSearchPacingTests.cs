using Microsoft.Extensions.Time.Testing;
using Multiplex.Sites.Delta.Shop;
using Multiplex.Web.Services.Delta;

namespace Multiplex.Tests.Services.Delta;

/// <summary>
/// Delta stops answering after about ten rapid searches (error SFAF052_444, #509). The server paces its searches, and
/// after a refusal it stops searching Delta until a cool-down ends. Nothing here retries.
/// </summary>
public sealed class DeltaSearchPacingTests
{
    private static readonly FlightSearch SeaJfk = new([new SearchLeg("SEA", "JFK", new DateOnly(2027, 2, 17))]);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 23, 20, 0, 0, TimeSpan.Zero));
    private readonly DeltaBrowserSearchTests.FakeSearchPage _inner = new();
    private readonly PacedDeltaSearchPage _paced;

    public DeltaSearchPacingTests() => _paced = new PacedDeltaSearchPage(_inner, _clock);

    private Task<DeltaPageAnswer> SearchAsync(DeltaPageView view = DeltaPageView.Search) =>
        _paced.ReadAsync(SeaJfk, view, profile: null, CancellationToken.None);

    [Fact]
    public async Task A_second_search_waits_until_the_gap_has_passed()
    {
        await SearchAsync();

        var second = SearchAsync(DeltaPageView.PriceCalendar);
        _clock.Advance(PacedDeltaSearchPage.MinimumGap - TimeSpan.FromSeconds(1));
        await Task.Delay(50);
        Assert.False(second.IsCompleted);
        Assert.Single(_inner.Calls);

        _clock.Advance(TimeSpan.FromSeconds(1));
        await second.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, _inner.Calls.Count);
    }

    [Fact]
    public async Task The_gap_runs_from_the_end_of_the_last_search()
    {
        var slow = new PacedDeltaSearchPage(new SlowPage(_inner, _clock, TimeSpan.FromSeconds(50)), _clock);
        await slow.ReadAsync(SeaJfk, DeltaPageView.Search, null, CancellationToken.None);

        var second = slow.ReadAsync(SeaJfk, DeltaPageView.Search, null, CancellationToken.None);
        await Task.Delay(50);
        Assert.False(second.IsCompleted);

        _clock.Advance(PacedDeltaSearchPage.MinimumGap);
        await second.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, _inner.Calls.Count);
    }

    /// <summary>A page whose search takes <paramref name="takes"/> on the fake clock.</summary>
    private sealed class SlowPage(IDeltaSearchPage inner, FakeTimeProvider clock, TimeSpan takes) : IDeltaSearchPage
    {
        public Task<DeltaPageAnswer> ReadAsync(FlightSearch search, DeltaPageView view, DeltaPageProfile? profile, CancellationToken ct)
        {
            clock.Advance(takes);
            return inner.ReadAsync(search, view, profile, ct);
        }
    }

    [Fact]
    public async Task Searches_past_the_cap_in_the_window_are_refused_with_the_time_the_next_one_may_run()
    {
        for (var i = 0; i < PacedDeltaSearchPage.MaxPerWindow; i++)
        {
            await SearchAsync();
            _clock.Advance(PacedDeltaSearchPage.MinimumGap);
        }

        var refused = await Assert.ThrowsAsync<DeltaPageException>(() => SearchAsync(DeltaPageView.FlexibleDates));

        Assert.Equal(PacedDeltaSearchPage.MaxPerWindow, _inner.Calls.Count);
        var next = _clock.GetUtcNow() - PacedDeltaSearchPage.MinimumGap * PacedDeltaSearchPage.MaxPerWindow + PacedDeltaSearchPage.Window;
        Assert.Contains(next.ToString("HH:mm") + " UTC", refused.Message);
        Assert.Contains("Nothing was sent to Delta", refused.Message);

        _clock.Advance(next - _clock.GetUtcNow());
        await SearchAsync();
        Assert.Equal(PacedDeltaSearchPage.MaxPerWindow + 1, _inner.Calls.Count);
    }

    [Fact]
    public async Task A_refusal_by_Delta_stops_every_search_until_the_cool_down_ends()
    {
        _inner.Fail = new DeltaPageException("Delta's bot shield refused the search.") { ShieldRefused = true };

        var first = await Assert.ThrowsAsync<DeltaPageException>(() => SearchAsync());
        var coolsAt = _clock.GetUtcNow() + PacedDeltaSearchPage.CoolDown;
        Assert.Contains(coolsAt.ToString("HH:mm") + " UTC", first.Message);
        Assert.Contains("SFAF052_444", first.Message);

        _inner.Fail = null;
        _clock.Advance(PacedDeltaSearchPage.CoolDown - TimeSpan.FromMinutes(1));
        var during = await Assert.ThrowsAsync<DeltaPageException>(() => SearchAsync(DeltaPageView.PriceCalendar));
        Assert.Contains(coolsAt.ToString("HH:mm") + " UTC", during.Message);
        Assert.Single(_inner.Calls);

        _clock.Advance(TimeSpan.FromMinutes(1));
        await SearchAsync();
        Assert.Equal(2, _inner.Calls.Count);
    }

    [Fact]
    public async Task Another_failure_starts_no_cool_down()
    {
        _inner.Fail = new DeltaPageException("Delta's page does not know the airport XYZ.");
        await Assert.ThrowsAsync<DeltaPageException>(() => SearchAsync());

        _inner.Fail = null;
        _clock.Advance(PacedDeltaSearchPage.MinimumGap);
        await SearchAsync();

        Assert.Equal(2, _inner.Calls.Count);
    }

    [Fact]
    public async Task A_search_Deltas_form_cannot_take_is_refused_without_using_up_a_search()
    {
        var multiCity = new FlightSearch([new SearchLeg("SEA", "JFK", new DateOnly(2027, 2, 17)), new SearchLeg("JFK", "ATL", new DateOnly(2027, 2, 20))]);

        await Assert.ThrowsAsync<DeltaPageException>(() => _paced.ReadAsync(multiCity, DeltaPageView.Search, null, CancellationToken.None));
        var next = SearchAsync();

        await next.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(_inner.Calls);
    }

    [Theory]
    [InlineData("We're sorry, something went wrong. #SFAF052_444", true)]
    [InlineData("Find Flights", false)]
    [InlineData(null, false)]
    public void Deltas_rapid_search_error_on_its_page_is_recognised(string? text, bool refused) =>
        Assert.Equal(refused, DeltaSearchPage.ShowsRapidSearchError(text));

    [Fact]
    public void The_server_sends_every_Delta_search_through_the_pacer()
    {
        using var host = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>();

        Assert.IsType<PacedDeltaSearchPage>(Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<IDeltaSearchPage>(host.Services));
    }

    [Fact]
    public void The_pace_is_conservative()
    {
        Assert.True(PacedDeltaSearchPage.MinimumGap >= TimeSpan.FromSeconds(20));
        Assert.True(PacedDeltaSearchPage.MaxPerWindow <= 8);
        Assert.Equal(TimeSpan.FromMinutes(10), PacedDeltaSearchPage.Window);
    }
}
