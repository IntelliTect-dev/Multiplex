using System.Net;
using Microsoft.Extensions.Time.Testing;

namespace Multiplex.Sites.Trakt.Tests;

/// <summary>What the client and the shared questions make of Trakt's answers: failures, missing fields, order and limits (#533).</summary>
public sealed class TraktAnswerTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private readonly FakeTrakt _site = new();
    private readonly TraktClient _client;
    private readonly TraktSession _session = new(FakeTrakt.AccessToken, FakeTrakt.RefreshToken, Now.AddDays(6), "uuid-mark", "mark", "Mark");
    private readonly CancellationToken _ct = CancellationToken.None;

    public TraktAnswerTests() => _client = new TraktClient(_site.Client(), FakeTrakt.Options(), FakeTrakt.BaseAddress, new FakeTimeProvider(Now));

    private static HttpResponseMessage Text(HttpStatusCode status, string text) => new(status) { Content = new StringContent(text) };

    private static object Watched(object movie, int plays, string at) => new { plays, last_watched_at = at, movie };

    private static object Rated(object movie, int rating) => new { rating, rated_at = "2026-12-02T00:00:00.000Z", movie };

    // ---------------------------------------------------------------- failures

    [Theory]
    [InlineData(401, TraktFailureKind.SignedOut, "Sign in to Trakt again")]
    [InlineData(403, TraktFailureKind.Blocked, "403")]
    [InlineData(404, TraktFailureKind.NotFound, "check the id")]
    [InlineData(420, TraktFailureKind.Blocked, "limit")]
    [InlineData(429, TraktFailureKind.Blocked, "slow down")]
    [InlineData(500, TraktFailureKind.Blocked, "having trouble (500)")]
    [InlineData(503, TraktFailureKind.Blocked, "having trouble (503)")]
    [InlineData(409, TraktFailureKind.Unexpected, "409")]
    public async Task A_failed_read_says_what_happened(int status, TraktFailureKind kind, string words)
    {
        _site.Answer = _ => Text((HttpStatusCode)status, "");
        var e = await Assert.ThrowsAsync<TraktException>(() => _client.GetGenresAsync(TraktMediaType.Movies, _ct));
        Assert.Equal(kind, e.Kind);
        Assert.Contains(words, e.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, TraktFailureKind.Blocked)]
    [InlineData(HttpStatusCode.NotFound, TraktFailureKind.NotFound)]
    public async Task An_error_page_is_never_read_as_an_empty_list(HttpStatusCode status, TraktFailureKind kind)
    {
        _site.Answer = _ => Text(status, "<html>Down for maintenance</html>");
        var e = await Assert.ThrowsAsync<TraktException>(() => _client.GetWatchlistAsync(_session, TraktMediaType.Movies, _ct));
        Assert.Equal(kind, e.Kind);
    }

    [Fact]
    public async Task A_lost_connection_and_a_timeout_say_to_try_again()
    {
        _site.Answer = _ => throw new HttpRequestException("no route");
        var lost = await Assert.ThrowsAsync<TraktException>(() => _client.GetGenresAsync(TraktMediaType.Movies, _ct));
        Assert.Equal(TraktFailureKind.Blocked, lost.Kind);
        Assert.Contains("could not be reached", lost.Message);

        _site.Answer = _ => throw new TaskCanceledException("timeout");
        var slow = await Assert.ThrowsAsync<TraktException>(() => _client.GetGenresAsync(TraktMediaType.Movies, _ct));
        Assert.Equal(TraktFailureKind.Blocked, slow.Kind);
        Assert.Contains("did not answer in time", slow.Message);
    }

    [Fact]
    public async Task A_caller_who_stops_waiting_is_not_told_that_Trakt_is_slow()
    {
        using var stop = new CancellationTokenSource();
        _site.Answer = _ => { stop.Cancel(); throw new TaskCanceledException("stopped"); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _client.GetGenresAsync(TraktMediaType.Movies, stop.Token));
    }

    [Fact]
    public async Task A_failed_renewal_that_is_Trakts_own_trouble_is_not_a_sign_out()
    {
        _site.Answer = path => path == "oauth/token" ? Text(HttpStatusCode.BadGateway, "") : null;
        var e = await Assert.ThrowsAsync<TraktException>(() => _client.RefreshAsync(_session, _ct));
        Assert.Equal(TraktFailureKind.Blocked, e.Kind);
        Assert.Contains("502", e.Message);
    }

    // ---------------------------------------------------------------- what is sent

    [Fact]
    public async Task Every_request_names_the_api_version_and_this_client()
    {
        await _client.GetGenresAsync(TraktMediaType.Movies, _ct);
        Assert.Equal("2", Assert.Single(_site.LastHeaders!.GetValues("trakt-api-version")));
        Assert.StartsWith("Multiplex-Trakt/", string.Concat(_site.LastHeaders.GetValues("User-Agent")));
        Assert.Contains("application/json", _site.LastHeaders.Accept.ToString());
    }

    [Fact]
    public async Task A_renewal_sends_the_refresh_token_the_redirect_and_the_grant()
    {
        await _client.RefreshAsync(_session, _ct);
        var body = Assert.Single(_site.Requests).Body;
        Assert.Contains($"\"refresh_token\":\"{FakeTrakt.RefreshToken}\"", body);
        Assert.Contains("\"grant_type\":\"refresh_token\"", body);
        Assert.Contains("\"redirect_uri\":", body);
    }

    [Theory]
    [InlineData("trending", "/movies/trending?")]
    [InlineData("anticipated", "/movies/anticipated?")]
    [InlineData("watched", "/movies/watched/all?")]
    [InlineData("played", "/movies/played/all?")]
    [InlineData("collected", "/movies/collected/all?")]
    [InlineData("favorited", "/movies/favorited/all?")]
    public async Task Each_discovery_list_has_its_own_address(string list, string path)
    {
        _site.Answer = _ => FakeTrakt.Ok(Array.Empty<object>());
        Assert.Empty(await _client.DiscoverAsync(TraktMediaType.Movies, list, null, null, null, 0, 1000, null, _ct));
        // A page below 1 and a limit above Trakt's own are brought into range.
        Assert.Equal(path + "extended=full&page=1&limit=100", Assert.Single(_site.Requests).PathAndQuery);
    }

    [Theory]
    [InlineData(TraktMediaType.Movies, "movie")]
    [InlineData(TraktMediaType.Shows, "show")]
    [InlineData(TraktMediaType.All, "movie,show")]
    public async Task A_search_asks_for_the_kind_of_title_wanted(TraktMediaType type, string kinds)
    {
        _site.Answer = _ => FakeTrakt.Ok(Array.Empty<object>());
        await _client.SearchAsync(" the heat ", type, 500, _ct);
        Assert.Equal($"/search/{kinds}?query=the%20heat&extended=full&limit=50", Assert.Single(_site.Requests).PathAndQuery);
    }

    [Fact]
    public async Task Recommendations_leave_out_what_the_person_collected()
    {
        var titles = await _client.GetRecommendationsAsync(_session, TraktMediaType.Movies, 5, _ct);
        Assert.Equal(["Thief", "Speed"], titles.Select(t => t.Title));
        Assert.Equal("/recommendations/movies?extended=full&limit=5&ignore_collected=true", Assert.Single(_site.Requests).PathAndQuery);
    }

    [Fact]
    public async Task A_blank_search_title_or_list_is_refused_before_anything_is_sent()
    {
        foreach (var call in new Func<Task>[]
                 {
                     () => _client.SearchAsync(" ", TraktMediaType.All, 5, _ct),
                     () => _client.GetTitleAsync(TraktMediaType.Movies, " ", 0, _ct),
                     () => _client.GetTitleAsync(TraktMediaType.All, "heat-1995", 0, _ct),
                     () => _client.GetListItemsAsync(_session, " ", TraktMediaType.Movies, _ct),
                 })
        {
            Assert.Equal(TraktFailureKind.InvalidArgument, (await Assert.ThrowsAsync<TraktException>(call)).Kind);
        }
        Assert.Empty(_site.Requests);
    }

    // ---------------------------------------------------------------- what is read

    [Fact]
    public async Task The_account_carries_its_name_and_limits()
    {
        var account = await _client.GetAccountAsync(_session, _ct);
        Assert.Equal(new TraktAccount("mark", "Mark", "uuid-mark", false, 100, 2), account);
    }

    [Fact]
    public async Task An_account_with_no_ids_or_limits_goes_by_its_username()
    {
        _site.Answer = _ => FakeTrakt.Ok(new { user = new { username = "mark", vip = true } });
        Assert.Equal(new TraktAccount("mark", null, "mark", true, null, null), await _client.GetAccountAsync(_session, _ct));
    }

    [Fact]
    public async Task A_renewal_without_an_expiry_counts_seven_days_from_now_and_keeps_the_refresh_token()
    {
        _site.Answer = _ => FakeTrakt.Ok(new { access_token = "next" });
        var renewed = await _client.RefreshAsync(_session, _ct);
        Assert.Equal(("next", FakeTrakt.RefreshToken, Now.AddDays(7)), (renewed.AccessToken, renewed.RefreshToken, renewed.ExpiresAt));
    }

    [Fact]
    public async Task A_title_carries_every_field_Trakt_gives()
    {
        var movie = Assert.Single(await _client.GetWatchlistAsync(_session, TraktMediaType.Movies, _ct), t => t.Title == "Ronin");
        Assert.Equal((1998, "ronin-1998", 4L, "tt0000004", 40L), (movie.Year, movie.Slug, movie.TraktId, movie.Imdb, movie.Tmdb));
        Assert.Equal((1004L, 120, "R", "1998-01-01"), (movie.Votes, movie.Runtime, movie.Certification, movie.Released));
        Assert.Equal((2, "2026-10-02T00:00:00.000Z"), (movie.Rank, movie.ListedAt));

        var show = Assert.Single(await _client.GetWatchlistAsync(_session, TraktMediaType.Shows, _ct));
        Assert.Equal("https://app.trakt.tv/shows/some-show", show.Url);
    }

    // ---------------------------------------------------------------- the shared questions

    [Theory]
    [InlineData(null, TraktMediaType.Movies)]
    [InlineData(" Movie ", TraktMediaType.Movies)]
    [InlineData("shows", TraktMediaType.Shows)]
    [InlineData("show", TraktMediaType.Shows)]
    [InlineData("TV", TraktMediaType.Shows)]
    [InlineData("all", TraktMediaType.All)]
    [InlineData("both", TraktMediaType.All)]
    public void A_type_is_read_from_its_usual_names(string? name, TraktMediaType type) => Assert.Equal(type, TraktQueries.TypeOf(name));

    [Fact]
    public void An_unknown_type_is_refused_and_names_the_ones_that_fit()
    {
        Assert.Contains("movies, shows or all", Assert.Throws<TraktException>(() => TraktQueries.TypeOf("books")).Message);
        Assert.Contains("movies or shows", Assert.Throws<TraktException>(() => TraktQueries.TypeOf("all", allowAll: false)).Message);
    }

    [Theory]
    [InlineData("plays", "B,C,A")]
    [InlineData("my_rating", "C,A,B")]
    [InlineData("community_rating", "A,B,C")]
    [InlineData(null, "C,B,A")]
    public async Task Watched_titles_come_in_the_order_asked_for(string? sort, string order)
    {
        object a = FakeTrakt.Movie(1, "A", 2000, 9.0, "drama"), b = FakeTrakt.Movie(2, "B", 2000, 8.0, "drama"), c = FakeTrakt.Movie(3, "C", 2000, 7.0, "drama");
        _site.Answer = path => path switch
        {
            "sync/watched/movies" => FakeTrakt.Ok(new[] { Watched(a, 1, "2026-01-01"), Watched(b, 9, "2026-02-01"), Watched(c, 5, "2026-03-01") }),
            "sync/ratings/movies" => FakeTrakt.Ok(new[] { Rated(a, 6), Rated(c, 10) }),
            _ => null,
        };
        var page = await TraktQueries.GetWatchedAsync(_client, _session, TraktMediaType.Movies, null, sort, 2, _ct);
        Assert.Equal(3, page.Total);
        Assert.Equal(order.Split(',').Take(2), page.Titles.Select(t => t.Title));
    }

    [Fact]
    public async Task A_rating_that_Trakt_lists_on_two_pages_does_not_fail_the_watched_list()
    {
        // A rating made between the two reads moves every title down by one, so the last of page 1 comes again on page 2.
        _site.Answer = path => path == "sync/ratings/movies" ? FakeTrakt.Paged(new[] { Rated(FakeTrakt.Movie(1, "Heat", 1995, 8.3), 10) }, 2) : null;
        var page = await TraktQueries.GetWatchedAsync(_client, _session, TraktMediaType.Movies, null, null, 10, _ct);
        Assert.Equal(10, Assert.Single(page.Titles, t => t.Title == "Heat").MyRating);
        Assert.Equal(1, (await TraktQueries.GetRatingsAsync(_client, _session, TraktMediaType.Movies, null, null, 10, _ct)).Total);
    }

    [Fact]
    public async Task Ratings_come_with_the_overall_and_the_genre_averages()
    {
        var report = await TraktQueries.GetRatingsAsync(_client, _session, TraktMediaType.Movies, 5, null, 10, _ct);
        Assert.Equal((1, 7.0), (report.Total, report.OverallAverage));
        Assert.Equal("Heat", Assert.Single(report.Titles).Title);
        Assert.Equal(new TraktGenreRating("comedy", 1, 4), report.ByGenre[^1]);
        Assert.Equal(4, report.ByGenre.Count);
    }

    [Fact]
    public async Task Next_to_watch_reads_the_list_it_is_given()
    {
        var next = await TraktQueries.NextToWatchAsync(_client, _session, TraktMediaType.Movies, null, "date-night", 5, _ct);
        Assert.Equal(("date-night", 1, "Notting Hill"), (next.Source, next.Candidates, Assert.Single(next.Picks).Title.Title));
        Assert.Equal("watchlist", (await TraktQueries.NextToWatchAsync(_client, _session, TraktMediaType.Movies, null, " Watchlist ", 5, _ct)).Source);
    }

    [Fact]
    public async Task Recommendations_in_a_genre_are_picked_from_a_full_page()
    {
        var picks = await TraktQueries.GetRecommendationsAsync(_client, _session, TraktMediaType.Movies, "crime", 1, _ct);
        Assert.Equal("Thief", Assert.Single(picks).Title);
        Assert.Contains("limit=100", Assert.Single(_site.Requests).PathAndQuery);
    }
}
