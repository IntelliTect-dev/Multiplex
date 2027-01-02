using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using Multiplex.Sites.Trakt;
using Multiplex.Sites.Trakt.Tests;
using Multiplex.Web.Services.Trakt;

namespace Multiplex.Tests.Services.Trakt;

/// <summary>
/// The Trakt service (#426) over a stand-in api.trakt.tv: its device sign-in on the connect page and its
/// tools, including the renewal that must save Trakt's single-use refresh token at once.
/// </summary>
public sealed class TraktServiceTests
{
    private const string Owner = "owner-1";
    private readonly FakeTrakt _site = new();
    private readonly TraktClient _client;

    public TraktServiceTests() => _client = new TraktClient(_site.Client(), FakeTrakt.Options(), FakeTrakt.BaseAddress);

    private TraktSignInDefinition Definition(string page = "pending-1") =>
        new(_client, new TraktDeviceSignIns(TimeProvider.System), Accessor(new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new(SiteClaims.Owner, Owner)], "test")),
            Request = { QueryString = new QueryString($"?p={page}") },
        }), TimeProvider.System);

    [Fact]
    public async Task Sign_in_shows_a_code_then_finishes_once_approved_on_trakt()
    {
        var definition = Definition();

        var asked = Assert.IsType<SiteFormSignInResult.NeedsMore>(await definition.SignInAsync(new Dictionary<string, string>(), CancellationToken.None));
        Assert.Contains(FakeTrakt.UserCode, asked.Message);
        Assert.Contains("https://trakt.tv/activate", asked.Message);
        Assert.DoesNotContain(FakeTrakt.DeviceCode, asked.Message);
        Assert.Empty(asked.Fields);

        var notYet = Assert.IsType<SiteFormSignInResult.NeedsMore>(await definition.SignInAsync(new Dictionary<string, string>(), CancellationToken.None));
        Assert.Contains("not been approved yet", notYet.Message);

        _site.DeviceTokenStatus = HttpStatusCode.OK;
        var signedIn = Assert.IsType<SiteFormSignInResult.SignedIn>(await definition.SignInAsync(new Dictionary<string, string>(), CancellationToken.None));
        Assert.Equal(("trakt", "uuid-mark", "Mark (mark)"), (signedIn.Account.Site, signedIn.Account.AccountId, signedIn.Account.DisplayName));
        Assert.DoesNotContain(FakeTrakt.ClientSecret, signedIn.SnapshotJson);
        // One device code was asked for: the second and third presses reused it.
        Assert.Single(_site.Requests, r => r.PathAndQuery == "/oauth/device/code");
    }

    [Fact]
    public async Task Two_connect_pages_get_their_own_codes()
    {
        await Definition("page-a").SignInAsync(new Dictionary<string, string>(), CancellationToken.None);
        await Definition("page-b").SignInAsync(new Dictionary<string, string>(), CancellationToken.None);
        Assert.Equal(2, _site.Requests.Count(r => r.PathAndQuery == "/oauth/device/code"));
    }

    [Fact]
    public async Task Without_an_api_app_the_connect_page_says_the_server_is_not_set_up()
    {
        var unconfigured = new TraktSignInDefinition(new TraktClient(_site.Client(), new TraktClientOptions(), FakeTrakt.BaseAddress),
            new TraktDeviceSignIns(TimeProvider.System), Accessor(new DefaultHttpContext()), TimeProvider.System);
        var failed = Assert.IsType<SiteFormSignInResult.Failed>(await unconfigured.SignInAsync(new Dictionary<string, string>(), CancellationToken.None));
        Assert.Contains("not set up on this server", failed.Message);
    }

    [Fact]
    public async Task An_expired_access_token_is_renewed_and_the_new_tokens_saved_before_the_call()
    {
        var (http, services, store) = await SignedInAsync(DateTimeOffset.UtcNow.AddMinutes(-5));

        var json = await TraktTools.GetWatched(_client, http, services);

        Assert.Contains("\"Heat\"", json);
        var saved = TraktSession.FromJson(await store.GetAsync(Owner, "trakt", "uuid-mark", CancellationToken.None))!;
        Assert.Equal(FakeTrakt.NewAccessToken, saved.AccessToken);
        Assert.Equal(FakeTrakt.NewRefreshToken, saved.RefreshToken);
    }

    [Fact]
    public async Task Parallel_calls_on_an_expired_session_renew_once_and_both_succeed()
    {
        var (http, services, store) = await SignedInAsync(DateTimeOffset.UtcNow.AddMinutes(-5));

        await Task.WhenAll(TraktTools.GetWatched(_client, http, services), TraktTools.GetWatchlist(_client, http, services));

        Assert.Single(_site.Requests, r => r.PathAndQuery == "/oauth/token");
        Assert.Equal(FakeTrakt.NewRefreshToken, TraktSession.FromJson(await store.GetAsync(Owner, "trakt", "uuid-mark", CancellationToken.None))!.RefreshToken);
    }

    [Fact]
    public async Task A_cancelled_call_still_saves_the_renewed_tokens()
    {
        var (http, services, store) = await SignedInAsync(DateTimeOffset.UtcNow.AddMinutes(-5));
        using var cancelled = new CancellationTokenSource();
        // The caller gives up while Trakt is issuing the new tokens.
        _site.OnRefresh = cancelled.Cancel;

        try { await TraktTools.GetWatched(_client, http, services, ct: cancelled.Token); }
        catch (OperationCanceledException) { } // The call itself may end either way.

        // The renewal ran despite the cancellation, so the only working refresh token is the stored one.
        Assert.Equal(FakeTrakt.NewRefreshToken, TraktSession.FromJson(await store.GetAsync(Owner, "trakt", "uuid-mark", CancellationToken.None))!.RefreshToken);
    }

    [Fact]
    public async Task A_failed_renewal_while_the_token_still_works_does_not_fail_the_call()
    {
        _site.RefreshAccepted = false;
        var (http, services, _) = await SignedInAsync(DateTimeOffset.UtcNow.AddHours(3));

        var json = await TraktTools.GetWatched(_client, http, services);

        Assert.Contains("\"Heat\"", json);
    }

    [Fact]
    public async Task An_expired_access_token_keeps_the_connection_rather_than_signing_out()
    {
        var expired = new TraktSession(FakeTrakt.AccessToken, FakeTrakt.RefreshToken, DateTimeOffset.UtcNow.AddMinutes(-1), "uuid-mark", "mark").ToJson();
        Assert.Null(await Definition().IsSessionValidAsync(expired, CancellationToken.None));
        var current = new TraktSession(FakeTrakt.AccessToken, FakeTrakt.RefreshToken, DateTimeOffset.UtcNow.AddDays(5), "uuid-mark", "mark").ToJson();
        Assert.True(await Definition().IsSessionValidAsync(current, CancellationToken.None));
        // A PC's own app made it: refused or not, this server cannot tell whether it has ended.
        var otherApps = new TraktSession("refused-token", FakeTrakt.RefreshToken, DateTimeOffset.UtcNow.AddDays(5), "uuid-mark", "mark", ClientId: "a-pcs-app").ToJson();
        Assert.Null(await Definition().IsSessionValidAsync(otherApps, CancellationToken.None));
    }

    [Fact]
    public async Task A_refused_renewal_asks_to_reconnect_and_lets_the_host_sign_out()
    {
        _site.RefreshAccepted = false;
        var (http, services, _) = await SignedInAsync(DateTimeOffset.UtcNow.AddMinutes(-5));

        var e = await Assert.ThrowsAsync<McpException>(() => TraktTools.GetRatings(_client, http, services));

        Assert.Contains("Reconnect the Trakt connector", e.Message);
        Assert.Single(services.GetRequiredService<RecordingRefresher>().Calls);
    }

    [Fact]
    public async Task A_session_a_PC_made_with_its_own_app_is_kept_and_the_person_is_asked_to_reconnect()
    {
        var (http, services, store) = await SignedInAsync(DateTimeOffset.UtcNow.AddHours(-1), "a-pcs-app");
        var before = await store.GetAsync(Owner, "trakt", "uuid-mark", CancellationToken.None);

        var e = await Assert.ThrowsAsync<McpException>(() => TraktTools.GetWatchlist(_client, http, services));

        Assert.Contains("Reconnect the Trakt connector", e.Message);
        Assert.Equal(before, await store.GetAsync(Owner, "trakt", "uuid-mark", CancellationToken.None));
        Assert.DoesNotContain(_site.Requests, r => r.PathAndQuery.StartsWith("/oauth/token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Watched_carries_the_persons_own_rating_and_sorts_by_it()
    {
        var (http, services, _) = await SignedInAsync(DateTimeOffset.UtcNow.AddDays(5));

        using var doc = JsonDocument.Parse(await TraktTools.GetWatched(_client, http, services, sort: "my_rating"));

        var first = doc.RootElement.GetProperty("titles")[0];
        Assert.Equal("Heat", first.GetProperty("title").GetString());
        Assert.Equal(10, first.GetProperty("my_rating").GetInt32());
    }

    [Fact]
    public async Task Mixed_watchlist_and_favorites_keep_rank_before_limiting()
    {
        var (http, services, _) = await SignedInAsync(DateTimeOffset.UtcNow.AddDays(5));

        using var watchlist = JsonDocument.Parse(await TraktTools.GetWatchlist(_client, http, services, limit: 1));
        var first = Assert.Single(watchlist.RootElement.GetProperty("titles").EnumerateArray());
        Assert.Equal("Some Show", first.GetProperty("title").GetString());

        using var favorites = JsonDocument.Parse(await TraktTools.GetFavorites(_client, http, services));
        Assert.Equal(new[] { "Some Show", "Some Comedy", "Ronin", "Heat" },
            favorites.RootElement.EnumerateArray().Select(item => item.GetProperty("title").GetString()));
    }

    [Fact]
    public async Task Ratings_show_the_average_per_genre_and_filter_by_minimum()
    {
        var (http, services, _) = await SignedInAsync(DateTimeOffset.UtcNow.AddDays(5));

        using var doc = JsonDocument.Parse(await TraktTools.GetRatings(_client, http, services, min_rating: 8));

        Assert.Equal(1, doc.RootElement.GetProperty("total").GetInt32());
        var top = doc.RootElement.GetProperty("by_genre")[0];
        Assert.Equal(10, top.GetProperty("average").GetDouble());
    }

    [Fact]
    public async Task Next_to_watch_picks_from_the_watchlist_leaving_out_what_was_watched()
    {
        var (http, services, _) = await SignedInAsync(DateTimeOffset.UtcNow.AddDays(5));

        using var doc = JsonDocument.Parse(await TraktTools.NextToWatch(_client, http, services));

        var picks = doc.RootElement.GetProperty("picks").EnumerateArray().Select(p => p.GetProperty("title").GetProperty("title").GetString()).ToList();
        // Heat is on the watchlist but already watched; the person rates action far above comedy.
        Assert.Equal(["Ronin", "Some Comedy"], picks);
    }

    [Fact]
    public async Task Next_to_watch_in_a_genre_from_one_of_the_persons_lists()
    {
        var (http, services, _) = await SignedInAsync(DateTimeOffset.UtcNow.AddDays(5));

        var json = await TraktTools.NextToWatch(_client, http, services, genre: "romance", source: "date-night");

        Assert.Contains("Notting Hill", json);
    }

    [Fact]
    public async Task Discover_hides_what_was_watched_by_default()
    {
        var (http, services, _) = await SignedInAsync(DateTimeOffset.UtcNow.AddDays(5));

        using var doc = JsonDocument.Parse(await TraktTools.Discover(_client, http, services, genre: "action"));

        Assert.Equal(1, doc.RootElement.GetProperty("hidden_as_watched").GetInt32());
        Assert.Equal("Die Hard", Assert.Single(doc.RootElement.GetProperty("titles").EnumerateArray()).GetProperty("title").GetString());
    }

    [Fact]
    public async Task Marking_watched_and_rating_change_the_signed_in_account()
    {
        var (http, services, _) = await SignedInAsync(DateTimeOffset.UtcNow.AddDays(5));

        using var watched = JsonDocument.Parse(await TraktTools.MarkWatched(_client, http, services, "heat-1995", "movies"));
        using var rated = JsonDocument.Parse(await TraktTools.RateTitle(_client, http, services, "heat-1995", "movies", 8));

        Assert.Equal("Heat", watched.RootElement.GetProperty("title").GetString());
        Assert.Equal(DateTimeOffset.UtcNow, watched.RootElement.GetProperty("watched_at").GetDateTimeOffset(), TimeSpan.FromMinutes(1));
        Assert.Equal(8, rated.RootElement.GetProperty("my_rating").GetInt32());
        Assert.All(_site.Requests.Where(r => r.Method == HttpMethod.Post), r => Assert.Equal(FakeTrakt.AccessToken, r.Authorization));
    }

    [Theory]
    [InlineData(nameof(TraktTools.MarkWatched))]
    [InlineData(nameof(TraktTools.RateTitle))]
    [InlineData(nameof(TraktTools.AddToWatchlist))]
    [InlineData(nameof(TraktTools.RemoveFromWatchlist))]
    public void A_change_needs_the_type_since_one_id_number_names_a_movie_and_another_show(string tool) =>
        Assert.False(typeof(TraktTools).GetMethod(tool)!.GetParameters().Single(p => p.Name == "type").HasDefaultValue);

    [Fact]
    public async Task The_watchlist_tools_say_when_nothing_changed()
    {
        var (http, services, _) = await SignedInAsync(DateTimeOffset.UtcNow.AddDays(5));

        using var removed = JsonDocument.Parse(await TraktTools.RemoveFromWatchlist(_client, http, services, "heat-1995", "movies"));
        using var added = JsonDocument.Parse(await TraktTools.AddToWatchlist(_client, http, services, "heat-1995", "movies"));

        Assert.False(removed.RootElement.GetProperty("changed").GetBoolean());
        Assert.True(added.RootElement.GetProperty("changed").GetBoolean());
    }

    [Fact]
    public async Task An_unknown_type_is_refused_in_words()
    {
        var (http, services, _) = await SignedInAsync(DateTimeOffset.UtcNow.AddDays(5));
        var e = await Assert.ThrowsAsync<McpException>(() => TraktTools.GetWatchlist(_client, http, services, type: "books"));
        Assert.Contains("movies, shows or all", e.Message);
    }

    private async Task<(IHttpContextAccessor Http, IServiceProvider Services, MemoryStore Store)> SignedInAsync(DateTimeOffset expires, string? clientId = null)
    {
        var session = new TraktSession(FakeTrakt.AccessToken, FakeTrakt.RefreshToken, expires, "uuid-mark", "mark", "Mark", clientId);
        var store = new MemoryStore();
        await store.SetAsync(Owner, "trakt", session.AccountId, session.ToJson(), CancellationToken.None);
        var refresher = new RecordingRefresher();
        var services = new ServiceCollection()
            .AddSingleton<ISiteSessionStore>(store)
            .AddSingleton(refresher)
            .AddSingleton<ISiteSessionRefresher>(refresher)
            .BuildServiceProvider();
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new(SiteClaims.Owner, Owner), new(SiteClaims.Site, "trakt"), new(SiteClaims.AccountId, session.AccountId)], "test"));
        return (Accessor(new DefaultHttpContext { User = user }), services, store);
    }

    private static FixedAccessor Accessor(HttpContext context) => new() { HttpContext = context };

    /// <summary>The request, held plainly: the real accessor's async-local value does not flow back out of a helper.</summary>
    private sealed class FixedAccessor : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }

    private sealed class MemoryStore : ISiteSessionStore
    {
        private readonly ConcurrentDictionary<string, string> _sessions = new();

        public Task<string?> GetAsync(string owner, string site, string accountId, CancellationToken ct) =>
            Task.FromResult(_sessions.TryGetValue($"{owner}/{site}/{accountId}", out var s) ? s : null);

        public Task SetAsync(string owner, string site, string accountId, string snapshotJson, CancellationToken ct)
        {
            _sessions[$"{owner}/{site}/{accountId}"] = snapshotJson;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string owner, string site, string accountId, CancellationToken ct)
        {
            _sessions.TryRemove($"{owner}/{site}/{accountId}", out _);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingRefresher : ISiteSessionRefresher
    {
        public ConcurrentQueue<string> Calls { get; } = new();

        public Task<string?> RefreshAsync(string owner, string site, string accountId, CancellationToken ct)
        {
            Calls.Enqueue(accountId);
            return Task.FromResult<string?>(null);
        }
    }
}
