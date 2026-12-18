using System.Net;
using Multiplex.Sites.GooglePhotos;
using static Multiplex.Tests.Services.GooglePhotos.GooglePhotosAnswers;

namespace Multiplex.Tests.Services.GooglePhotos;

/// <summary>The client against a fake Google Photos: what it sends, and how it handles expired tokens and a lost session.</summary>
public class GooglePhotosClientTests
{
    private sealed class FakeGoogle(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Sent { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Sent.Add((request, body));
            var response = answer(request, body);
            response.RequestMessage ??= request;
            return response;
        }
    }

    private static HttpResponseMessage Ok(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };

    private static (GooglePhotosClient Client, FakeGoogle Google) Client(Func<HttpRequestMessage, string, HttpResponseMessage> answer)
    {
        var google = new FakeGoogle(answer);
        return (new GooglePhotosClient(new HttpClient(google)), google);
    }

    [Fact]
    public async Task AFirstCall_ReadsThePageTokens_ThenPostsTheRpc_WithAt()
    {
        var (client, google) = Client((r, _) => r.Method == HttpMethod.Get ? Ok(Page()) : Ok(Search(null, Item(Key1))));

        var page = await client.SearchMonthAsync(2024, 6);

        Assert.Equal(Key1, Assert.Single(page.Items).MediaKey);
        Assert.Equal(2, google.Sent.Count);
        var (post, body) = google.Sent[1];
        Assert.Equal(HttpMethod.Post, post.Method);
        Assert.Contains("rpcids=EzkLib", post.RequestUri!.Query);
        Assert.Contains("f.sid=-123456789", post.RequestUri.Query);
        Assert.Contains("bl=boq_photosuiserver_20261210.03_p0", post.RequestUri.Query);
        Assert.True(post.Headers.TryGetValues("x-same-domain", out var sameDomain) && sameDomain.Single() == "1");
        Assert.EndsWith("&at=" + Uri.EscapeDataString("AT-token:1700000000000"), body);
        Assert.Equal("[[2024,6,0]]", Args(body)[7][1][0][0][3].GetRawText());
    }

    [Fact]
    public async Task LaterCalls_ReuseThePageTokens()
    {
        var (client, google) = Client((r, _) => r.Method == HttpMethod.Get ? Ok(Page()) : Ok(Info(Key1)));

        await client.GetInfoAsync(Key1);
        await client.GetInfoAsync(Key1);

        Assert.Single(google.Sent, s => s.Request.Method == HttpMethod.Get);
    }

    [Fact]
    public async Task WhenGoogleRefusesExpiredTokens_TheyAreReadAgainOnce_AndTheCallRetried()
    {
        var pages = 0;
        var (client, google) = Client((r, body) =>
        {
            if (r.Method == HttpMethod.Get) return Ok(Page(at: $"AT-token:{++pages}000000000000"));
            return body.Contains("AT-token%3A1", StringComparison.Ordinal)
                ? Ok(")]}'\n\n30\n[[\"er\",null,null,null,null,401]]\n")
                : Ok(Info(Key1));
        });

        var info = await client.GetInfoAsync(Key1);

        Assert.Equal(Key1, info.MediaKey);
        Assert.Equal(2, pages);
        Assert.Equal(4, google.Sent.Count);
    }

    [Fact]
    public async Task ASignedOutPage_SaysToSignInAgain()
    {
        var (client, _) = Client((_, _) => Ok("<html>Sign in to continue</html>"));

        await Assert.ThrowsAsync<GooglePhotosSignedOutException>(() => client.GetInfoAsync(Key1));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ARefusedSession_SaysToSignInAgain(HttpStatusCode status)
    {
        var (client, _) = Client((_, _) => new HttpResponseMessage(status));

        await Assert.ThrowsAsync<GooglePhotosSignedOutException>(() => client.SearchTextAsync("dog"));
    }

    [Fact]
    public async Task ARedirectToGooglesSignInPage_SaysToSignInAgain()
    {
        var (client, _) = Client((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>login</html>"),
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://accounts.google.com/ServiceLogin"),
        });

        await Assert.ThrowsAsync<GooglePhotosSignedOutException>(() => client.GetDetailAsync(Key1));
    }

    [Fact]
    public async Task SearchRange_RunsOneMonthSearchPerMonth_FollowsEveryPage_AndKeepsOnlyItemsInRange()
    {
        var june = new DateTimeOffset(2024, 6, 10, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var julyEarly = new DateTimeOffset(2024, 7, 2, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var julyLate = new DateTimeOffset(2024, 7, 20, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var months = new List<string>();
        var (client, _) = Client((r, body) =>
        {
            if (r.Method == HttpMethod.Get) return Ok(Page());
            var args = Args(body);
            var month = args[7][1][0][0][3][0].GetRawText();
            var token = args[2].ValueKind == System.Text.Json.JsonValueKind.String ? args[2].GetString() : null;
            months.Add(month + (token ?? ""));
            return month switch
            {
                "[2024,6,0]" => Ok(Search(null, Item("june", june, 0))),
                "[2024,7,0]" when token is null => Ok(Search("p2", Item("july-early", julyEarly, 0))),
                "[2024,7,0]" => Ok(Search(null, Item("july-late", julyLate, 0))),
                _ => Ok(Search(null)),
            };
        });

        var items = new List<string>();
        await foreach (var item in client.SearchRangeAsync(new DateTimeOffset(2024, 6, 15, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2024, 7, 25, 0, 0, 0, TimeSpan.Zero)))
            items.Add(item.MediaKey);

        Assert.Equal(["july-early", "july-late"], items);
        Assert.Equal(["[2024,5,0]", "[2024,6,0]", "[2024,7,0]", "[2024,7,0]p2", "[2024,8,0]"], months);
    }
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task WhenGoogleRefusesTheRpcByStatus_TheTokensAreReadAgainOnce_AndTheCallRetried(HttpStatusCode refusal)
    {
        var pages = 0;
        var (client, google) = Client((r, body) =>
        {
            if (r.Method == HttpMethod.Get) return Ok(Page(at: $"AT-token:{++pages}000000000000"));
            return body.Contains("AT-token%3A1", StringComparison.Ordinal)
                ? new HttpResponseMessage(refusal) { Content = new StringContent(")]}'\n\n30\n[[\"er\",null,null,null,null,400]]\n") }
                : Ok(Info(Key1));
        });

        var info = await client.GetInfoAsync(Key1);

        Assert.Equal(Key1, info.MediaKey);
        Assert.Equal(2, pages);
        Assert.Equal(4, google.Sent.Count);
    }

    [Fact]
    public async Task WhenTheRetryIsRefusedToo_TheCallFails_WithoutAThirdTry()
    {
        var (client, google) = Client((r, _) => r.Method == HttpMethod.Get ? Ok(Page()) : new HttpResponseMessage(HttpStatusCode.BadRequest));

        await Assert.ThrowsAsync<Multiplex.Hosting.SiteException>(() => client.GetInfoAsync(Key1));
        Assert.Equal(4, google.Sent.Count);
    }

    [Fact]
    public async Task AForbiddenRpc_WhileThePageStillShowsASignedInSession_IsABlock_NotASignOut()
    {
        var (client, _) = Client((r, _) => r.Method == HttpMethod.Get ? Ok(Page()) : new HttpResponseMessage(HttpStatusCode.Forbidden));

        await Assert.ThrowsAsync<Multiplex.Hosting.SiteBlockedException>(() => client.GetInfoAsync(Key1));
    }

    [Fact]
    public async Task TooManyRequests_IsABlock()
    {
        var (client, google) = Client((r, _) => r.Method == HttpMethod.Get ? Ok(Page()) : new HttpResponseMessage(HttpStatusCode.TooManyRequests));

        await Assert.ThrowsAsync<Multiplex.Hosting.SiteBlockedException>(() => client.GetInfoAsync(Key1));
        Assert.Equal(2, google.Sent.Count);
    }

    [Fact]
    public async Task AServerError_IsUnavailable()
    {
        var (client, _) = Client((r, _) => r.Method == HttpMethod.Get ? Ok(Page()) : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        await Assert.ThrowsAsync<Multiplex.Hosting.SiteUnavailableException>(() => client.GetInfoAsync(Key1));
    }

    [Fact]
    public void SearchRange_WithToNotAfterFrom_ThrowsAtTheCall()
    {
        var (client, _) = Client((_, _) => Ok(Page()));
        var at = new DateTimeOffset(2024, 6, 1, 0, 0, 0, TimeSpan.Zero);

        Assert.Throws<ArgumentException>(() => client.SearchRangeAsync(at, at));
    }

    [Fact]
    public async Task SearchRange_GivesAnItemFoundInTwoMonthsOnce_AndStopsOnARepeatedPageToken()
    {
        var june = new DateTimeOffset(2024, 6, 10, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var calls = 0;
        var (client, _) = Client((r, _) =>
        {
            if (r.Method == HttpMethod.Get) return Ok(Page());
            calls++;
            return Ok(Search("same-token", Item("june", june, 0)));
        });

        var items = new List<string>();
        await foreach (var item in client.SearchRangeAsync(new DateTimeOffset(2024, 6, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2024, 6, 30, 0, 0, 0, TimeSpan.Zero)))
            items.Add(item.MediaKey);

        Assert.Equal(["june"], items);
        Assert.Equal(3 * 2, calls); // three months, each stops on the second page that repeats the token
    }

    [Fact]
    public async Task SearchRange_StopsWhenPageTokensGoRoundInACircle()
    {
        var calls = 0;
        var (client, _) = Client((r, body) =>
        {
            if (r.Method == HttpMethod.Get) return Ok(Page());
            calls++;
            var args = Args(body);
            var token = args[2].ValueKind == System.Text.Json.JsonValueKind.String ? args[2].GetString() : null;
            return Ok(Search(token == "A" ? "B" : "A"));
        });

        await foreach (var _ in client.SearchRangeAsync(new DateTimeOffset(2024, 6, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2024, 6, 30, 0, 0, 0, TimeSpan.Zero)))
        {
        }

        Assert.Equal(3 * 3, calls); // each month: first page, A, B, then A again stops it
    }

    [Fact]
    public async Task SearchRange_AtTheYearLimits_SearchesOnlyAcceptedMonths()
    {
        var months = new List<string>();
        var (client, _) = Client((r, body) =>
        {
            if (r.Method == HttpMethod.Get) return Ok(Page());
            months.Add(Args(body)[7][1][0][0][3][0].GetRawText());
            return Ok(Search(null));
        });

        await foreach (var _ in client.SearchRangeAsync(new DateTimeOffset(1800, 1, 5, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(1800, 1, 20, 0, 0, 0, TimeSpan.Zero)))
        {
        }
        await foreach (var _ in client.SearchRangeAsync(new DateTimeOffset(9999, 12, 5, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(9999, 12, 20, 0, 0, 0, TimeSpan.Zero)))
        {
        }

        Assert.Equal(["[1800,1,0]", "[1800,2,0]", "[9999,11,0]", "[9999,12,0]"], months);
    }
}
