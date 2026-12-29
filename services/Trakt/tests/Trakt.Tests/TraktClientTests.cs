using System.Net;
using Microsoft.Extensions.Time.Testing;

namespace Multiplex.Sites.Trakt.Tests;

/// <summary>The Trakt client over a stand-in api.trakt.tv: device sign-in, renewal, the person's lists and the catalogue.</summary>
public sealed class TraktClientTests
{
    private readonly FakeTrakt _site = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
    private readonly TraktClient _client;

    public TraktClientTests() => _client = new TraktClient(_site.Client(), FakeTrakt.Options(), FakeTrakt.BaseAddress, _time);

    private static TraktSession Session(DateTimeOffset expires, string access = FakeTrakt.AccessToken) =>
        new(access, FakeTrakt.RefreshToken, expires, "uuid-mark", "mark", "Mark");

    private TraktSession Fresh => Session(_time.GetUtcNow().AddDays(6));

    [Fact]
    public async Task Device_sign_in_shows_a_code_then_signs_in_once_approved()
    {
        var code = await _client.RequestDeviceCodeAsync(CancellationToken.None);
        Assert.Equal(FakeTrakt.UserCode, code.UserCode);
        Assert.Equal("https://trakt.tv/activate", code.VerificationUrl);

        Assert.IsType<TraktDevicePoll.Pending>(await _client.PollDeviceAsync(code.DeviceCode, CancellationToken.None));

        _site.DeviceTokenStatus = HttpStatusCode.OK;
        var approved = Assert.IsType<TraktDevicePoll.Approved>(await _client.PollDeviceAsync(code.DeviceCode, CancellationToken.None));
        Assert.Equal("uuid-mark", approved.Session.AccountId);
        Assert.Equal("mark", approved.Session.Username);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000 + 604800), approved.Session.ExpiresAt);
        // Every request names this server's API app; the secret goes only in the token exchange body.
        Assert.All(_site.Requests, r => Assert.Equal(FakeTrakt.ClientId, r.ApiKey));
        Assert.DoesNotContain(FakeTrakt.AccessToken, approved.Session.ToString());
    }

    [Fact]
    public async Task An_app_with_no_secret_signs_in_and_renews_with_its_client_id_alone()
    {
        // Trakt issues no secret to a newer PKCE app (#504): the device sign-in and the renewal send only the client ID.
        var client = new TraktClient(_site.Client(), new TraktClientOptions { ClientId = FakeTrakt.ClientId }, FakeTrakt.BaseAddress, _time);
        Assert.True(client.IsConfigured);

        var code = await client.RequestDeviceCodeAsync(CancellationToken.None);
        _site.DeviceTokenStatus = HttpStatusCode.OK;
        Assert.IsType<TraktDevicePoll.Approved>(await client.PollDeviceAsync(code.DeviceCode, CancellationToken.None));
        var renewed = await client.RefreshAsync(Fresh, CancellationToken.None);

        Assert.Equal(FakeTrakt.NewAccessToken, renewed.AccessToken);
        var tokenBodies = _site.Requests.Where(r => r.PathAndQuery is "/oauth/device/token" or "/oauth/token").Select(r => r.Body).ToList();
        Assert.Equal(2, tokenBodies.Count);
        Assert.All(tokenBodies, b => Assert.Contains("\"client_id\":\"test-client-id\"", b));
        Assert.All(tokenBodies, b => Assert.DoesNotContain("client_secret", b));
    }

    [Fact]
    public async Task An_app_with_a_secret_sends_it_in_the_token_requests()
    {
        var code = await _client.RequestDeviceCodeAsync(CancellationToken.None);
        _site.DeviceTokenStatus = HttpStatusCode.OK;
        await _client.PollDeviceAsync(code.DeviceCode, CancellationToken.None);
        await _client.RefreshAsync(Fresh, CancellationToken.None);

        var tokenBodies = _site.Requests.Where(r => r.PathAndQuery is "/oauth/device/token" or "/oauth/token").Select(r => r.Body).ToList();
        Assert.Equal(2, tokenBodies.Count);
        Assert.All(tokenBodies, b => Assert.Contains("\"client_secret\":\"test-client-secret\"", b));
    }

    [Theory]
    [InlineData(HttpStatusCode.Gone, "expired")]
    [InlineData((HttpStatusCode)418, "denied")]
    [InlineData(HttpStatusCode.Conflict, "used already")]
    public async Task A_dead_device_code_ends_the_sign_in_in_words(HttpStatusCode status, string words)
    {
        _site.DeviceTokenStatus = status;
        var ended = Assert.IsType<TraktDevicePoll.Ended>(await _client.PollDeviceAsync(FakeTrakt.DeviceCode, CancellationToken.None));
        Assert.Contains(words, ended.Message);
    }

    [Fact]
    public async Task Without_an_api_app_every_call_says_the_server_is_not_set_up()
    {
        var client = new TraktClient(_site.Client(), new TraktClientOptions(), FakeTrakt.BaseAddress, _time);
        var e = await Assert.ThrowsAsync<TraktException>(() => client.RequestDeviceCodeAsync(CancellationToken.None));
        Assert.Equal(TraktFailureKind.NotConfigured, e.Kind);
        Assert.Empty(_site.Requests);
    }

    [Fact]
    public async Task A_session_near_expiry_is_renewed_with_new_single_use_tokens()
    {
        var (session, renewed) = await _client.EnsureFreshAsync(Session(_time.GetUtcNow().AddHours(2)), CancellationToken.None);
        Assert.True(renewed);
        Assert.Equal(FakeTrakt.NewAccessToken, session.AccessToken);
        Assert.Equal(FakeTrakt.NewRefreshToken, session.RefreshToken);
        Assert.Equal("uuid-mark", session.AccountId);

        var (same, again) = await _client.EnsureFreshAsync(Fresh, CancellationToken.None);
        Assert.False(again);
        Assert.Equal(FakeTrakt.AccessToken, same.AccessToken);
    }

    [Fact]
    public async Task A_refused_renewal_for_a_bad_app_setting_is_not_reported_as_signed_out()
    {
        _site.RefreshError = "invalid_client";
        _site.RefreshAccepted = false;
        var e = await Assert.ThrowsAsync<TraktException>(() => _client.RefreshAsync(Fresh, CancellationToken.None));
        Assert.Equal(TraktFailureKind.Unexpected, e.Kind);
        Assert.Contains("client ID", e.Message);
    }

    [Fact]
    public async Task A_paged_list_is_read_to_its_last_page()
    {
        var ratings = await _client.GetRatingsAsync(Fresh, TraktMediaType.Movies, CancellationToken.None);
        Assert.Equal(2, ratings.Count);
        Assert.Contains(_site.Requests, r => r.PathAndQuery.Contains("page=2&limit=250", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Everything_watched_is_read_not_only_Trakts_first_page()
    {
        _site.LongWatched = true;
        var watched = await _client.GetWatchedAsync(Fresh, TraktMediaType.Movies, CancellationToken.None);
        Assert.Equal(["Heat", "Airplane!"], watched.Select(w => w.Title));
    }

    [Fact]
    public async Task Every_list_is_read_not_only_Trakts_first_page()
    {
        _site.LongLists = true;
        var lists = await _client.GetListsAsync(Fresh, CancellationToken.None);
        Assert.Equal(["heists", "date-night"], lists.Select(l => l.Id));
    }

    [Fact]
    public async Task A_dot_segment_is_refused_before_anything_is_sent()
    {
        var e = await Assert.ThrowsAsync<TraktException>(() => _client.GetListItemsAsync(Fresh, "..", TraktMediaType.Movies, CancellationToken.None));
        Assert.Equal(TraktFailureKind.InvalidArgument, e.Kind);
        Assert.Empty(_site.Requests);
    }

    [Fact]
    public async Task A_refused_renewal_is_signed_out()
    {
        _site.RefreshAccepted = false;
        var e = await Assert.ThrowsAsync<TraktException>(() => _client.RefreshAsync(Fresh, CancellationToken.None));
        Assert.Equal(TraktFailureKind.SignedOut, e.Kind);
    }

    [Fact]
    public async Task A_rejected_access_token_is_signed_out()
    {
        var e = await Assert.ThrowsAsync<TraktException>(() => _client.GetWatchedAsync(Session(_time.GetUtcNow().AddDays(6), "stale"), TraktMediaType.Movies, CancellationToken.None));
        Assert.Equal(TraktFailureKind.SignedOut, e.Kind);
    }

    [Fact]
    public async Task Watched_titles_carry_plays_genres_and_community_rating()
    {
        var watched = await _client.GetWatchedAsync(Fresh, TraktMediaType.Movies, CancellationToken.None);
        var heat = Assert.Single(watched, w => w.Title == "Heat");
        Assert.Equal(3, heat.Plays);
        Assert.Equal(["action", "crime", "drama"], heat.Genres);
        Assert.Equal(8.3, heat.CommunityRating);
        Assert.Equal("https://app.trakt.tv/movies/heat-1995", heat.Url);
        Assert.EndsWith("...", heat.Overview);
        Assert.Contains(_site.Requests, r => r.PathAndQuery == "/sync/watched/movies?extended=full&page=1&limit=250" && r.Authorization == FakeTrakt.AccessToken);
    }

    [Fact]
    public async Task Ratings_come_highest_first_with_the_persons_own_rating()
    {
        var ratings = await _client.GetRatingsAsync(Fresh, TraktMediaType.Movies, CancellationToken.None);
        Assert.Equal(["Heat", "Airplane!"], ratings.Select(r => r.Title));
        Assert.Equal(10, ratings[0].MyRating);
    }

    [Fact]
    public async Task All_reads_the_watchlist_for_movies_and_shows()
    {
        var all = await _client.GetWatchlistAsync(Fresh, TraktMediaType.All, CancellationToken.None);
        Assert.Equal(4, all.Count);
        Assert.Contains(all, t => t is { Type: "show", Title: "Some Show", Released: "2019-05-01" });
        Assert.Equal(1, all[0].Rank);
    }

    [Fact]
    public async Task Lists_and_their_items_are_read_by_slug()
    {
        var list = Assert.Single(await _client.GetListsAsync(Fresh, CancellationToken.None));
        Assert.Equal(("Date night", "date-night", 1), (list.Name, list.Id, list.ItemCount));
        var items = await _client.GetListItemsAsync(Fresh, list.Id, TraktMediaType.Movies, CancellationToken.None);
        Assert.Equal("Notting Hill", Assert.Single(items).Title);
    }

    [Fact]
    public async Task Discover_sends_trakts_own_filters_and_refuses_an_unknown_list()
    {
        await _client.DiscoverAsync(TraktMediaType.Movies, "Popular", "Action", "1990-1999", 75, 2, 10, null, CancellationToken.None);
        Assert.Contains(_site.Requests, r => r.PathAndQuery == "/movies/popular?extended=full&page=2&limit=10&genres=action&years=1990-1999&ratings=75-100");

        var e = await Assert.ThrowsAsync<TraktException>(() => _client.DiscoverAsync(TraktMediaType.Movies, "best", null, null, null, 1, 10, null, CancellationToken.None));
        Assert.Equal(TraktFailureKind.InvalidArgument, e.Kind);
    }

    [Fact]
    public async Task A_title_comes_with_its_full_overview_and_related_titles()
    {
        var (title, related) = await _client.GetTitleAsync(TraktMediaType.Movies, "heat-1995", 5, CancellationToken.None);
        Assert.Equal(400, title.Overview!.Length);
        Assert.Equal("Ronin", Assert.Single(related).Title);
    }

    [Fact]
    public async Task Search_and_genres_need_no_sign_in()
    {
        var found = await _client.SearchAsync("heat", TraktMediaType.All, 5, CancellationToken.None);
        Assert.Equal("Heat", Assert.Single(found).Title);
        var genres = await _client.GetGenresAsync(TraktMediaType.Movies, CancellationToken.None);
        Assert.Contains(genres, g => g.Slug == "comedy");
        Assert.All(_site.Requests, r => Assert.Null(r.Authorization));
    }
}
