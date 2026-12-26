using System.Net;
using System.Text;
using System.Text.Json;

namespace Multiplex.Sites.Trakt.Tests;

/// <summary>
/// A stand-in api.trakt.tv: the answers the Trakt API v2 gives, in the shapes its documentation and the 2026-12-17
/// capture show. It records every request so a test can check the headers and paths that were sent.
/// </summary>
public sealed class FakeTrakt : HttpMessageHandler
{
    public const string ClientId = "test-client-id";
    public const string ClientSecret = "test-client-secret";
    public const string AccessToken = "access-1";
    public const string RefreshToken = "refresh-1";
    public const string NewAccessToken = "access-2";
    public const string NewRefreshToken = "refresh-2";
    public const string DeviceCode = "device-secret";
    public const string UserCode = "ABCD1234";

    public static readonly Uri BaseAddress = new("https://trakt.test/");

    public List<(HttpMethod Method, string PathAndQuery, string? Authorization, string? ApiKey, string Body)> Requests { get; } = [];

    /// <summary>What <c>oauth/device/token</c> answers next: 400 (pending) until approved.</summary>
    public HttpStatusCode DeviceTokenStatus { get; set; } = HttpStatusCode.BadRequest;

    /// <summary>Whether <c>oauth/token</c> accepts the refresh token. Like Trakt, a refresh token works once.</summary>
    public bool RefreshAccepted { get; set; } = true;

    /// <summary>What <c>oauth/token</c> answers when it refuses: Trakt's OAuth error code.</summary>
    public string RefreshError { get; set; } = "invalid_grant";

    /// <summary>The status <c>oauth/token</c> refuses with.</summary>
    public HttpStatusCode RefreshStatus { get; set; } = HttpStatusCode.BadRequest;

    /// <summary>What every change (a POST to sync/) answers instead of making it.</summary>
    public HttpStatusCode? ChangeStatus { get; set; }

    /// <summary>What a change ends with instead of an answer, e.g. a timeout after Trakt got it.</summary>
    public Exception? ChangeFailure { get; set; }

    /// <summary>Whether <c>sync/ratings</c> lists the title as not found.</summary>
    public bool RatingNotFound { get; set; }

    /// <summary>How many plays <c>sync/history</c> says it added.</summary>
    public int HistoryAdded { get; set; } = 1;

    /// <summary>Whether the title a watchlist change names is on the watchlist already.</summary>
    public bool OnWatchlist { get; set; }

    /// <summary>What answers a path (with no leading slash or query) in place of this stand-in's own answer; null leaves its own.</summary>
    public Func<string, HttpResponseMessage?>? Answer { get; set; }

    /// <summary>The headers of the newest request.</summary>
    public System.Net.Http.Headers.HttpRequestHeaders? LastHeaders { get; private set; }

    private int _refreshUsed;

    /// <summary>Runs when <c>oauth/token</c> is called, e.g. to cancel the caller mid-renewal.</summary>
    public Action? OnRefresh { get; set; }

    public HttpClient Client() => new(this) { BaseAddress = BaseAddress };

    public static TraktClientOptions Options() => new() { ClientId = ClientId, ClientSecret = ClientSecret };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var auth = request.Headers.Authorization?.Parameter;
        request.Headers.TryGetValues("trakt-api-key", out var keys);
        var path = request.RequestUri!.PathAndQuery;
        Requests.Add((request.Method, path, auth, keys?.FirstOrDefault(), body));
        LastHeaders = request.Headers;
        var bare = request.RequestUri.AbsolutePath.TrimStart('/');
        if (Answer?.Invoke(bare) is { } instead) return instead;

        if (bare == "oauth/device/code")
            return Ok(new { device_code = DeviceCode, user_code = UserCode, verification_url = "https://trakt.tv/activate", expires_in = 600, interval = 5 });
        if (bare == "oauth/device/token")
            return DeviceTokenStatus == HttpStatusCode.OK
                ? Ok(new { access_token = AccessToken, refresh_token = RefreshToken, expires_in = 604800, created_at = 1_800_000_000, token_type = "bearer", scope = "public" })
                : Status(DeviceTokenStatus);
        if (bare == "oauth/token") OnRefresh?.Invoke();
        if (bare == "oauth/token")
            return RefreshAccepted && body.Contains(RefreshToken, StringComparison.Ordinal) && Interlocked.Exchange(ref _refreshUsed, 1) == 0
                ? Ok(new { access_token = NewAccessToken, refresh_token = NewRefreshToken, expires_in = 604800, created_at = 1_900_000_000 })
                : Status(RefreshStatus, new { error = RefreshError });

        // Everything else needs a token the fake still accepts; catalogue reads need only the API key.
        var userData = bare.StartsWith("sync/", StringComparison.Ordinal) || bare.StartsWith("users/", StringComparison.Ordinal)
                       || bare.StartsWith("recommendations/", StringComparison.Ordinal);
        if (userData && auth is not (AccessToken or NewAccessToken)) return Status(HttpStatusCode.Unauthorized);

        if (request.Method == HttpMethod.Post && ChangeFailure is { } failure) throw failure;
        if (request.Method == HttpMethod.Post && ChangeStatus is { } refused) return Status(refused);

        return bare switch
        {
            "users/settings" => Ok(new
            {
                user = new { username = "mark", name = "Mark", vip = false, ids = new { slug = "mark", uuid = "uuid-mark" } },
                limits = new { watchlist = new { item_count = 100 }, list = new { count = 2 } },
            }),
            "genres/movies" => Ok(new[] { new { name = "Action", slug = "action" }, new { name = "Comedy", slug = "comedy" }, new { name = "Drama", slug = "drama" } }),
            // Trakt pages this list too (#523): 100 titles unless more are asked for, and the page count in a header.
            "sync/watched/movies" when LongWatched => Paged(WatchedPage(request.RequestUri.Query), 2),
            "sync/watched/movies" => Ok(new object[]
            {
                new { plays = 3, last_watched_at = "2026-11-01T00:00:00.000Z", movie = Movie(1, "Heat", 1995, 8.3, "action", "crime", "drama") },
                new { plays = 1, last_watched_at = "2026-12-01T00:00:00.000Z", movie = Movie(2, "Airplane!", 1980, 7.7, "comedy") },
            }),
            // Two pages, as Trakt pages a long list: page 2 only when it is asked for.
            "sync/ratings/movies" => request.RequestUri.Query.Contains("page=2", StringComparison.Ordinal)
                ? Paged(new object[] { new { rated_at = "2026-12-02T00:00:00.000Z", rating = 4, type = "movie", movie = Movie(2, "Airplane!", 1980, 7.7, "comedy") } }, 2)
                : Paged(new object[] { new { rated_at = "2026-11-02T00:00:00.000Z", rating = 10, type = "movie", movie = Movie(1, "Heat", 1995, 8.3, "action", "crime", "drama") } }, 2),
            "sync/watchlist/movies/rank/asc" or "sync/favorites/movies/rank/asc" => Ok(new object[]
            {
                new { rank = 2, listed_at = "2026-10-01T00:00:00.000Z", type = "movie", movie = Movie(3, "Some Comedy", 2020, 7.9, "comedy") },
                new { rank = 3, listed_at = "2026-10-02T00:00:00.000Z", type = "movie", movie = Movie(4, "Ronin", 1998, 7.2, "action", "crime") },
                new { rank = 4, listed_at = "2026-10-03T00:00:00.000Z", type = "movie", movie = Movie(1, "Heat", 1995, 8.3, "action", "crime", "drama") },
            }),
            "sync/watchlist/shows/rank/asc" or "sync/favorites/shows/rank/asc" => Ok(new object[]
            {
                new { rank = 1, listed_at = "2026-10-04T00:00:00.000Z", type = "show", show = Show(10, "Some Show", 2019, 8.8, "drama") },
            }),
            "users/me/lists" when LongLists => Paged(new[] { PageOf(request.RequestUri.Query) == 2
                ? new { name = "Date night", description = "", privacy = "private", item_count = 1, ids = new { trakt = 55, slug = "date-night" } }
                : new { name = "Heists", description = "", privacy = "private", item_count = 1, ids = new { trakt = 56, slug = "heists" } } }, 2),
            "users/me/lists" => Ok(new[] { new { name = "Date night", description = "Light ones", privacy = "private", item_count = 1, ids = new { trakt = 55, slug = "date-night" } } }),
            "users/me/lists/date-night/items/movie" => Ok(new object[] { new { rank = 1, listed_at = "2026-09-01T00:00:00.000Z", type = "movie", movie = Movie(5, "Notting Hill", 1999, 7.1, "romance", "comedy") } }),
            "movies/popular" => Ok(new object[] { Movie(1, "Heat", 1995, 8.3, "action", "crime", "drama"), Movie(6, "Die Hard", 1988, 8.0, "action") }),
            "recommendations/movies" => Ok(new object[] { Movie(7, "Thief", 1981, 7.3, "crime", "drama"), Movie(8, "Speed", 1994, 7.0, "action") }),
            "search/movie,show" => Ok(new object[] { new { type = "movie", score = 100.0, movie = Movie(1, "Heat", 1995, 8.3, "action") } }),
            "movies/heat-1995" => Ok(Movie(1, "Heat", 1995, 8.3, "action", "crime", "drama")),
            "shows/some-show" => Ok(Show(10, "Some Show", 2019, 8.8, "drama")),
            "movies/heat-1995/related" => Ok(new object[] { Movie(4, "Ronin", 1998, 7.2, "action", "crime") }),
            "sync/history" => Ok(new
            {
                added = body.Contains("\"shows\"", StringComparison.Ordinal) ? new { movies = 0, episodes = HistoryAdded } : new { movies = HistoryAdded, episodes = 0 },
                updated = new { movies = 0, episodes = 0 },
                not_found = new { movies = Array.Empty<object>() },
            }),
            // Like a rating saved again unchanged, nothing is counted as added; only not_found says it was refused.
            "sync/ratings" => Created(new { added = new { movies = 0, shows = 0 }, not_found = new { movies = RatingNotFound ? new object[] { new { } } : [] } }),
            "sync/watchlist" => Created(new { added = Counts(body, !OnWatchlist), existing = Counts(body, OnWatchlist) }),
            "sync/watchlist/remove" => Ok(new { deleted = Counts(body, OnWatchlist) }),
            _ => Status(HttpStatusCode.NotFound),
        };
    }

    /// <summary>Whether the watched movies are a list Trakt cuts into two pages.</summary>
    public bool LongWatched { get; set; }

    /// <summary>Whether the person's lists are more than one page.</summary>
    public bool LongLists { get; set; }

    private static int PageOf(string query) => query.Contains("page=2", StringComparison.Ordinal) ? 2 : 1;

    private static object[] WatchedPage(string query) =>
        PageOf(query) == 2
            ? [new { plays = 1, last_watched_at = "2020-12-01T00:00:00.000Z", movie = Movie(2, "Airplane!", 1980, 7.7, "comedy") }]
            : [new { plays = 3, last_watched_at = "2026-11-01T00:00:00.000Z", movie = Movie(1, "Heat", 1995, 8.3, "action", "crime", "drama") }];

    public static object Movie(long id, string title, int year, double rating, params string[] genres) => new
    {
        title, year, ids = new { trakt = id, slug = $"{title.ToLowerInvariant().Replace(" ", "-").Replace("!", "")}-{year}", imdb = $"tt{id:0000000}", tmdb = id * 10 },
        overview = new string('x', 400), rating, votes = 1000 + id, runtime = 120, certification = "R", released = $"{year}-01-01", genres,
    };

    public static object Show(long id, string title, int year, double rating, params string[] genres) => new
    {
        title, year, ids = new { trakt = id, slug = title.ToLowerInvariant().Replace(" ", "-"), imdb = $"tt{id:0000000}", tmdb = id * 10 },
        overview = "A show.", rating, votes = 500, runtime = 45, first_aired = $"{year}-05-01T00:00:00.000Z", genres,
    };

    public static HttpResponseMessage Paged(object value, int pageCount)
    {
        var response = Ok(value);
        response.Headers.Add("X-Pagination-Page-Count", pageCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return response;
    }

    public static HttpResponseMessage Ok(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };

    /// <summary>One for the kind of title the change names, when <paramref name="counted"/>.</summary>
    private static object Counts(string body, bool counted)
    {
        var show = body.Contains("\"shows\"", StringComparison.Ordinal);
        return new { movies = counted && !show ? 1 : 0, shows = counted && show ? 1 : 0 };
    }

    private static HttpResponseMessage Created(object value)
    {
        var response = Ok(value);
        response.StatusCode = HttpStatusCode.Created;
        return response;
    }

    private static HttpResponseMessage Status(HttpStatusCode status, object? value = null) =>
        new(status) { Content = new StringContent(value is null ? "" : JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
}
