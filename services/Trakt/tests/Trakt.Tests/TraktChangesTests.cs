using System.Net;
using Microsoft.Extensions.Time.Testing;

namespace Multiplex.Sites.Trakt.Tests;

/// <summary>The changes to the person's own account (#520), over a stand-in api.trakt.tv.</summary>
public sealed class TraktChangesTests
{
    private readonly FakeTrakt _site = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 24, 6, 16, 0, TimeSpan.Zero));
    private readonly TraktClient _client;

    public TraktChangesTests() => _client = new TraktClient(_site.Client(), FakeTrakt.Options(), FakeTrakt.BaseAddress, _time);

    private TraktSession Session => new(FakeTrakt.AccessToken, FakeTrakt.RefreshToken, _time.GetUtcNow().AddDays(6), "uuid-mark", "mark", "Mark");

    private Task<TraktChange> Watch(TraktMediaType type, string id, string? at = null, int? season = null, int? episode = null) =>
        _client.MarkWatchedAsync(Session, type, id, at, season, episode, CancellationToken.None);

    private (string Path, string Body) Sent()
    {
        var post = Assert.Single(_site.Requests, r => r.Method == HttpMethod.Post);
        Assert.Equal(FakeTrakt.AccessToken, post.Authorization);
        return (post.PathAndQuery, post.Body);
    }

    [Theory]
    [InlineData(null, "2026-12-24T06:16:00.000Z")]
    [InlineData("now", "2026-12-24T06:16:00.000Z")]
    [InlineData("2026-12-23T20:30-08:00", "2026-12-24T04:30:00.000Z")]
    [InlineData("2026-12-24T04:30:05Z", "2026-12-24T04:30:05.000Z")]
    [InlineData("2026-12-24T06:18:00Z", "2026-12-24T06:16:00.000Z")] // A caller's clock two minutes ahead.
    public async Task A_movie_is_marked_watched_at_the_time_given(string? at, string sent)
    {
        var change = await Watch(TraktMediaType.Movies, "heat-1995", at);

        Assert.Equal(("/sync/history", $$"""{"movies":[{"ids":{"trakt":1},"watched_at":"{{sent}}"}]}"""), Sent());
        Assert.Equal(("marked_watched", true, "Heat", (int?)1995), (change.Action, change.Changed, change.Title, change.Year));
        Assert.Equal(DateTimeOffset.Parse(sent, System.Globalization.CultureInfo.InvariantCulture), change.WatchedAt);
        Assert.Null(change.EpisodesMarked);
    }

    [Theory]
    [InlineData("2026-12-23T20:30:00")] // No zone.
    [InlineData("2026-12-23")]
    [InlineData("12/23/2026 20:30Z")]
    [InlineData("last night")]
    [InlineData("2026-12-25T00:00:00Z")] // Tomorrow.
    public async Task An_unclear_or_future_time_is_refused_before_anything_is_sent(string at)
    {
        var e = await Assert.ThrowsAsync<TraktException>(() => Watch(TraktMediaType.Movies, "heat-1995", at));
        Assert.Equal(TraktFailureKind.InvalidArgument, e.Kind);
        Assert.Empty(_site.Requests);
    }

    [Fact]
    public async Task One_episode_of_a_show_is_marked_not_the_whole_show()
    {
        var change = await Watch(TraktMediaType.Shows, "some-show", season: 1, episode: 2);

        Assert.Equal("""{"shows":[{"ids":{"trakt":10},"seasons":[{"number":1,"episodes":[{"number":2,"watched_at":"2026-12-24T06:16:00.000Z"}]}]}]}""", Sent().Body);
        Assert.Equal((1, 2, 1), (change.Season, change.Episode, change.EpisodesMarked));
    }

    [Fact]
    public async Task A_season_without_an_episode_marks_the_season_and_says_how_many()
    {
        _site.HistoryAdded = 9;
        var change = await Watch(TraktMediaType.Shows, "some-show", season: 1);

        Assert.Equal("""{"shows":[{"ids":{"trakt":10},"seasons":[{"number":1,"watched_at":"2026-12-24T06:16:00.000Z"}]}]}""", Sent().Body);
        Assert.Equal(9, change.EpisodesMarked);
    }

    [Theory]
    [InlineData(TraktMediaType.Shows, null, null)] // Would mark every episode of the show.
    [InlineData(TraktMediaType.Shows, null, 2)]
    [InlineData(TraktMediaType.Shows, 1, 0)]
    [InlineData(TraktMediaType.Shows, -1, null)]
    [InlineData(TraktMediaType.Movies, 1, null)]
    [InlineData(TraktMediaType.Movies, null, 2)]
    public async Task A_season_and_episode_that_do_not_fit_are_refused_before_anything_is_sent(TraktMediaType type, int? season, int? episode)
    {
        var e = await Assert.ThrowsAsync<TraktException>(() => Watch(type, "some-show", null, season, episode));
        Assert.Equal(TraktFailureKind.InvalidArgument, e.Kind);
        Assert.Empty(_site.Requests);
    }

    [Fact]
    public async Task An_episode_trakt_does_not_have_is_not_reported_as_watched()
    {
        _site.HistoryAdded = 0;
        var e = await Assert.ThrowsAsync<TraktException>(() => Watch(TraktMediaType.Shows, "some-show", season: 1, episode: 99));
        Assert.Equal(TraktFailureKind.NotFound, e.Kind);
    }

    [Fact]
    public async Task An_unknown_title_changes_nothing()
    {
        var e = await Assert.ThrowsAsync<TraktException>(() => Watch(TraktMediaType.Movies, "no-such-film"));
        Assert.Equal(TraktFailureKind.NotFound, e.Kind);
        Assert.DoesNotContain(_site.Requests, r => r.Method == HttpMethod.Post);
    }

    [Theory]
    [InlineData("502")]
    [InlineData("timeout")]
    [InlineData("connection")]
    public async Task An_unclear_answer_is_sent_once_and_says_to_look_before_trying_again(string failure)
    {
        if (failure == "502") _site.ChangeStatus = HttpStatusCode.BadGateway;
        else _site.ChangeFailure = failure == "timeout" ? new TaskCanceledException() : new HttpRequestException();

        var e = await Assert.ThrowsAsync<TraktException>(() => Watch(TraktMediaType.Movies, "heat-1995"));

        Assert.Contains("may or may not", e.Message);
        Assert.DoesNotContain("Try again", e.Message);
        Sent();
    }

    [Fact]
    public async Task A_rating_trakt_did_not_find_a_title_for_is_not_reported_as_saved()
    {
        _site.RatingNotFound = true;
        await Assert.ThrowsAsync<TraktException>(() => _client.RateAsync(Session, TraktMediaType.Movies, "heat-1995", 8, CancellationToken.None));
    }

    [Fact]
    public async Task A_rating_is_saved_as_given()
    {
        var change = await _client.RateAsync(Session, TraktMediaType.Movies, "heat-1995", 8, CancellationToken.None);

        Assert.Equal(("/sync/ratings", """{"movies":[{"ids":{"trakt":1},"rating":8}]}"""), Sent());
        Assert.Equal(("rated", (int?)8), (change.Action, change.MyRating));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(11)]
    public async Task A_rating_outside_1_to_10_is_refused_before_anything_is_sent(int rating)
    {
        await Assert.ThrowsAsync<TraktException>(() => _client.RateAsync(Session, TraktMediaType.Movies, "heat-1995", rating, CancellationToken.None));
        Assert.Empty(_site.Requests);
    }

    [Theory]
    [InlineData(TraktMediaType.Movies, "heat-1995", false)]
    [InlineData(TraktMediaType.Movies, "heat-1995", true)]
    [InlineData(TraktMediaType.Shows, "some-show", false)]
    [InlineData(TraktMediaType.Shows, "some-show", true)]
    public async Task The_watchlist_changes_say_whether_anything_changed(TraktMediaType type, string id, bool already)
    {
        _site.OnWatchlist = already;
        var added = await _client.AddToWatchlistAsync(Session, type, id, CancellationToken.None);
        var removed = await _client.RemoveFromWatchlistAsync(Session, type, id, CancellationToken.None);

        Assert.Equal((!already, already), (added.Changed, removed.Changed));
        Assert.Equal(["/sync/watchlist", "/sync/watchlist/remove"], _site.Requests.Where(r => r.Method == HttpMethod.Post).Select(r => r.PathAndQuery));
    }

    [Fact]
    public async Task A_full_watchlist_says_the_account_is_at_its_limit()
    {
        _site.ChangeStatus = (HttpStatusCode)420;
        var e = await Assert.ThrowsAsync<TraktException>(() => _client.AddToWatchlistAsync(Session, TraktMediaType.Movies, "heat-1995", CancellationToken.None));
        Assert.Contains("limit", e.Message);
    }
}
