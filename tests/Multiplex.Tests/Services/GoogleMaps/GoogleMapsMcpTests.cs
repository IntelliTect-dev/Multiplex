using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Multiplex.Tests.Services.TripIt;
using Multiplex.Web.Services.GoogleMaps;

namespace Multiplex.Tests.Services.GoogleMaps;

/// <summary>The Google Maps service through its MCP address, on the real host with a fake Google behind it.</summary>
public sealed class GoogleMapsMcpTests : IDisposable
{
    private readonly FakeGoogleMaps _google = new();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly McpTestClient _mcp;

    public GoogleMapsMcpTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient(GoogleMapsClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _google);
            // The same gate, without the real waits between requests.
            services.AddSingleton(new GoogleMapsGate(new SiteGate(
                new SiteGateOptions { Site = "Google Maps", PageSpacing = TimeSpan.Zero, PageJitter = TimeSpan.Zero }, TimeProvider.System)));
        }));
        _mcp = new McpTestClient(_factory.CreateClient(), token: null, path: "/googlemaps-noauth/mcp");
    }

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task TheGoogleMapsAddress_ListsExactlyItsFourReadOnlyTools()
    {
        var tools = await _mcp.ListToolsAsync();

        Assert.Equal(["googlemaps-noauth_get_directions", "googlemaps-noauth_get_place", "googlemaps-noauth_get_reviews", "googlemaps-noauth_search"],
            tools.Select(t => t.GetProperty("name").GetString()).Order());
        Assert.All(tools, t => Assert.True(t.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean()));
    }

    [Fact]
    public async Task NoOtherAddress_ListsTheGoogleMapsTools()
    {
        var amazon = new McpTestClient(_factory.CreateClient(), token: null, path: "/amazon/mcp");

        Assert.DoesNotContain(await amazon.ListToolsAsync(), t => t.GetProperty("name").GetString()!.StartsWith("googlemaps"));
    }

    [Fact]
    public async Task Search_ReturnsThePlaces_AskedForWithoutCookies()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_search", new { query = "coffee shops in Spokane WA", limit = 5 });

        Assert.False(isError, text);
        var answer = JsonDocument.Parse(text).RootElement;
        Assert.Equal("coffee shops in Spokane WA", answer.GetProperty("query").GetString());
        var first = answer.GetProperty("results")[0];
        Assert.Equal("First Avenue Coffee", first.GetProperty("name").GetString());
        Assert.Equal("0x549e19cecc39b959:0xf769f4ca6f1ca531", first.GetProperty("placeId").GetString());
        Assert.Equal(4.6, first.GetProperty("rating").GetDouble());
        var request = Assert.Single(_google.Requests);
        Assert.Equal("/search", request.Url.AbsolutePath);
        Assert.Contains("!7i5!", Uri.UnescapeDataString(request.Url.Query));
        Assert.False(request.Headers.ContainsKey("Cookie"));
        Assert.Contains("Multiplex-GoogleMaps", request.Headers["User-Agent"]);
    }

    [Fact]
    public async Task GetPlace_ReturnsTheDetails()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_get_place", new { placeId = "0x549e22816021bae3:0x9f2980aa46d621c1" });

        Assert.False(isError, text);
        var place = JsonDocument.Parse(text).RootElement;
        Assert.Equal("Rockwood Bakery", place.GetProperty("name").GetString());
        Assert.Equal("(509) 747-8691", place.GetProperty("phone").GetString());
        Assert.Equal(7, place.GetProperty("hours").GetArrayLength());
    }

    [Fact]
    public async Task GetPlace_WithSomethingThatIsNotAPlaceId_FailsWithoutAskingGoogle()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_get_place", new { placeId = "Rockwood Bakery" });

        Assert.True(isError);
        Assert.Contains("googlemaps-noauth_search", text);
        Assert.Empty(_google.Requests);
    }

    [Fact]
    public async Task GetReviews_PostsTheRpc_AndReturnsTheReviews()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_get_reviews",
            new { placeId = "0x549e22816021bae3:0x9f2980aa46d621c1", sort = "newest" });

        Assert.False(isError, text);
        var answer = JsonDocument.Parse(text).RootElement;
        Assert.Equal("newest", answer.GetProperty("sort").GetString());
        Assert.Equal(5, answer.GetProperty("reviews").GetArrayLength());
        Assert.Contains("sign", answer.GetProperty("note").GetString());
        var request = Assert.Single(_google.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/maps/_/MapsWizUi/data/batchexecute", request.Url.AbsolutePath);
        Assert.Equal("1", request.Headers["x-same-domain"]);
        Assert.Contains("qv9Egd", request.Body);
    }

    [Fact]
    public async Task GetDirections_SendsTheOptions_AndReturnsRoutesAndAShareLink()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_get_directions", new
        {
            stops = new[] { "Spokane, WA", "Cheney, WA", "Medical Lake, WA" },
            avoidHighways = true,
            avoidTolls = true,
        });

        Assert.False(isError, text);
        var answer = JsonDocument.Parse(text).RootElement;
        Assert.Equal(2, answer.GetProperty("routes")[0].GetProperty("legs").GetArrayLength());
        Assert.StartsWith("https://www.google.com/maps/dir/", answer.GetProperty("shareUrl").GetString());
        var request = Assert.Single(_google.Requests);
        Assert.Equal("/maps/preview/directions", request.Url.AbsolutePath);
        Assert.Contains("!6m6!2m2!1b1!2b1!20m2!1e0!2e3", Uri.UnescapeDataString(request.Url.Query));
    }

    [Fact]
    public async Task GetDirections_InTransit_AtATime()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_get_directions", new
        {
            stops = new[] { "Spokane, WA", "Cheney, WA" },
            travelMode = "transit",
            departAt = "2026-12-07T09:00",
        });

        Assert.False(isError, text);
        Assert.Equal("5:02 PM", JsonDocument.Parse(text).RootElement.GetProperty("routes")[0].GetProperty("departureTime").GetString());
        Assert.Contains("!19m3!1e0!2e2!3j", Uri.UnescapeDataString(Assert.Single(_google.Requests).Url.Query));
    }

    [Fact]
    public async Task AnUnusualTrafficCheck_StopsTheService_SoTheNextCallDoesNotReachGoogle()
    {
        _google.Next = () =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found) { Content = new StringContent("") };
            response.Headers.Location = new Uri("https://www.google.com/sorry/index?continue=x");
            return response;
        };

        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_search", new { query = "pizza" });
        var (againIsError, againText) = await _mcp.CallAsync("googlemaps-noauth_search", new { query = "pizza" });

        Assert.True(isError);
        Assert.Contains("paused", text);
        Assert.True(againIsError);
        Assert.Contains("paused", againText);
        Assert.Single(_google.Requests);
    }

    [Fact]
    public async Task TooManyRequests_PausesTheService()
    {
        _google.Next = () => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("") };

        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_get_place", new { placeId = "0x1:0x2" });

        Assert.True(isError);
        Assert.Contains("paused", text);
    }

    [Fact]
    public async Task Forbidden_PausesTheService_SoTheNextCallDoesNotReachGoogle()
    {
        _google.Next = () => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("") };

        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_get_place", new { placeId = "0x1:0x2" });
        var (againIsError, againText) = await _mcp.CallAsync("googlemaps-noauth_search", new { query = "pizza" });

        Assert.True(isError);
        Assert.Contains("403", text);
        Assert.Contains("paused", text);
        Assert.True(againIsError);
        Assert.Contains("paused", againText);
        Assert.Single(_google.Requests);
    }

    [Fact]
    public async Task AnUnusualTrafficPage_ServedWithOk_PausesTheService()
    {
        _google.Next = () => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html><body>Our systems have detected unusual traffic from your computer network.</body></html>",
                Encoding.UTF8, "text/html"),
        };

        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_search", new { query = "pizza" });

        Assert.True(isError);
        Assert.Contains("unusual traffic", text);
        Assert.Contains("paused", text);
    }

    [Fact]
    public async Task AnAnswerBehindTheGuard_ThatQuotesUnusualTraffic_IsStillAnAnswer()
    {
        // A place, review or note may say anything; only a page without the )]}' guard can be Google's check.
        var place = GoogleMapsFixture.Read("place-rockwood.json").Replace("Rockwood Bakery", "Unusual Traffic Bakery", StringComparison.Ordinal);
        _google.Next = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(place, Encoding.UTF8, "application/json") };

        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_get_place", new { placeId = "0x549e22816021bae3:0x9f2980aa46d621c1" });
        var (againIsError, againText) = await _mcp.CallAsync("googlemaps-noauth_get_place", new { placeId = "0x549e22816021bae3:0x9f2980aa46d621c1" });

        Assert.False(isError, text);
        Assert.Equal("Unusual Traffic Bakery", JsonDocument.Parse(text).RootElement.GetProperty("name").GetString());
        Assert.False(againIsError, againText);
        Assert.Equal(2, _google.Requests.Count);
    }

    public static TheoryData<string> NoAnswers => ["timeout", "io"];

    [Theory]
    [MemberData(nameof(NoAnswers))]
    public async Task NoAnswerAtAll_IsAnErrorToTryAgain_NotAPause(string kind)
    {
        _google.Next = () => throw (kind == "timeout"
            ? new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.")
            : new IOException("The response ended prematurely."));

        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_get_place", new { placeId = "0x1:0x2" });
        _google.Next = null;
        var (againIsError, againText) = await _mcp.CallAsync("googlemaps-noauth_get_place", new { placeId = "0x549e22816021bae3:0x9f2980aa46d621c1" });

        Assert.True(isError);
        Assert.Contains("could not be reached", text);
        Assert.DoesNotContain("paused", text);
        Assert.False(againIsError, againText);
    }

    [Fact]
    public async Task Search_ReturnsNoMoreThanTheLimit()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_search", new { query = "coffee shops in Spokane WA", limit = 3 });

        Assert.False(isError, text);
        Assert.Equal(3, JsonDocument.Parse(text).RootElement.GetProperty("results").GetArrayLength());
    }

    [Fact]
    public async Task Search_WithALimitOverTwenty_IsRefusedWithoutAskingGoogle()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_search", new { query = "pizza", limit = 50 });

        Assert.True(isError);
        Assert.Contains("1 to 20", text);
        Assert.Empty(_google.Requests);
    }

    [Theory]
    [InlineData("2026-12-07T09:00Z")]
    [InlineData("2026-12-07T09:00-08:00")]
    [InlineData("next Monday")]
    public async Task GetDirections_WithATimeThatIsNotALocalTime_SaysToGiveOneWithNoTimeZone(string departAt)
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_get_directions",
            new { stops = new[] { "Spokane, WA", "Cheney, WA" }, departAt });

        Assert.True(isError);
        Assert.Contains("give a local time with no time zone", text);
        Assert.Empty(_google.Requests);
    }

    [Fact]
    public async Task GetReviews_WhenGoogleHasMore_SaysSo()
    {
        var payload = JsonSerializer.Serialize(JsonSerializer.Serialize(new object?[]
        {
            null, "next-page",
            new object?[] { new object?[] { new object?[] { "fake-review-1", null, new object?[] { new object?[] { 5 } } } } },
        }));
        _google.Next = () => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($")]}}'\n\n123\n[[\"wrb.fr\",\"qv9Egd\",{payload},null,null,null,\"generic\"]]\n"),
        };

        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_get_reviews", new { placeId = "0x549e22816021bae3:0x9f2980aa46d621c1" });

        Assert.False(isError, text);
        var answer = JsonDocument.Parse(text).RootElement;
        Assert.Single(answer.GetProperty("reviews").EnumerateArray());
        Assert.Contains("more reviews", answer.GetProperty("note").GetString());
    }
}

/// <summary>
/// A fake www.google.com for the Maps endpoints: it serves the saved answers by path. <see cref="Next"/>, when set,
/// answers every request instead.
/// </summary>
internal sealed class FakeGoogleMaps : HttpMessageHandler
{
    public sealed record Request(HttpMethod Method, Uri Url, IReadOnlyDictionary<string, string> Headers, string Body);

    private readonly Lock _lock = new();
    private readonly List<Request> _requests = [];

    public Func<HttpResponseMessage>? Next { get; set; }

    /// <summary>Answers a request it recognises (by path, say) instead of the saved answer; null passes it on.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? When { get; set; }

    public IReadOnlyList<Request> Requests { get { lock (_lock) return [.. _requests]; } }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(" ", h.Value), StringComparer.OrdinalIgnoreCase);
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        lock (_lock) _requests.Add(new Request(request.Method, request.RequestUri!, headers, body));
        if (Next is { } next) return next();
        if (When?.Invoke(request) is { } answer) return answer;

        var query = Uri.UnescapeDataString(request.RequestUri!.Query);
        var fixture = request.RequestUri.AbsolutePath switch
        {
            "/search" => query.Contains("Rockwood") ? "search-single.json" : "search-coffee.json",
            "/maps/preview/place" => "place-rockwood.json",
            // Signed in (authuser is an email): a page with a continuation, then the last page.
            "/maps/_/MapsWizUi/data/batchexecute" when query.Contains("authuser=") && body.Contains("fake-review-continuation-1") => "signedin-reviews-last.txt",
            "/maps/_/MapsWizUi/data/batchexecute" when query.Contains("authuser=") => "signedin-reviews-page1.txt",
            "/maps/_/MapsWizUi/data/batchexecute" => "reviews-rockwood.txt",
            "/maps" => "signedin-maps-page.html",
            "/locationhistory/preview/mas" => "signedin-lists.json",
            "/maps/preview/entitylist/getlist" when query.Contains("!5B") => "signedin-list-empty.json",
            "/maps/preview/entitylist/getlist" => "signedin-list-page1.json",
            "/maps/preview/entitylist/create" => "signedin-list-created.json",
            "/maps/preview/entitylist/update" or "/maps/preview/entitylist/delete" or "/maps/preview/entitylist/createitem"
                or "/maps/preview/entitylist/deleteitem" => "signedin-list-write.json",
            "/maps/preview/directions" when query.Contains("!1e3") => "directions-transit.json",
            "/maps/preview/directions" when query.Contains("Medical Lake") => "directions-multistop-avoid.json",
            "/maps/preview/directions" => "directions-driving.json",
            _ => null,
        };
        return fixture is null
            ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") }
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(GoogleMapsFixture.Read(fixture), Encoding.UTF8, "application/json"),
            };
    }
}
