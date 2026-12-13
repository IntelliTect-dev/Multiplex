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
        _factory = NewHost(_google);
        _mcp = new McpTestClient(_factory.CreateClient(), token: null, path: "/googlemaps-noauth/mcp");
    }

    /// <summary>The real host with <paramref name="google"/> behind it, and the clock given (the system's when none).</summary>
    private static WebApplicationFactory<Program> NewHost(FakeGoogleMaps google, TimeProvider? clock = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient(GoogleMapsClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => google);
            if (clock is not null) services.AddSingleton(clock);
            // The same gate, without the real waits between requests.
            services.AddSingleton(new GoogleMapsGate(new SiteGate(
                new SiteGateOptions { Site = "Google Maps", PageSpacing = TimeSpan.Zero, PageJitter = TimeSpan.Zero }, TimeProvider.System)));
        }));

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task TheGoogleMapsAddress_ListsExactlyItsEightReadOnlyTools()
    {
        var tools = await _mcp.ListToolsAsync();

        Assert.Equal(["googlemaps-noauth_get_directions", "googlemaps-noauth_get_hotel_prices", "googlemaps-noauth_get_place",
            "googlemaps-noauth_get_reviews", "googlemaps-noauth_search", "googlemaps-noauth_search_hotels",
            "googlemaps-noauth_search_restaurants", "googlemaps-noauth_search_things_to_do"],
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

    [Fact]
    public async Task SearchHotels_LeavesOutHotelsWithNoPrice_AndSaysHowMany()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_search_hotels",
            new { area = "Spokane, WA", checkIn = "2099-02-05", checkOut = "2099-02-08" });

        Assert.False(isError, text);
        var answer = JsonDocument.Parse(text).RootElement;
        Assert.Equal(["Fake Grand Hotel", "Fake Riverside Inn"], answer.GetProperty("hotels").EnumerateArray().Select(h => h.GetProperty("name").GetString()));
        Assert.Equal("2099-02-05", answer.GetProperty("checkIn").GetString());
        Assert.Equal("2099-02-08", answer.GetProperty("checkOut").GetString());
        Assert.Contains("2 of the 4 places", answer.GetProperty("note").GetString());
        var grand = answer.GetProperty("hotels")[0];
        Assert.Equal("$120", grand.GetProperty("lowestNightlyPrice").GetString());
        Assert.Equal("4 stars", grand.GetProperty("hotelClass").GetString());
        Assert.Equal(4.5, grand.GetProperty("rating").GetDouble());
        Assert.Equal(4100, grand.GetProperty("reviewCount").GetInt32());
        Assert.Equal(3, grand.GetProperty("offerCount").GetInt32());
        var request = Assert.Single(_google.Requests);
        Assert.Equal("hotels in Spokane, WA", System.Web.HttpUtility.ParseQueryString(request.Url.Query)["q"]);
        Assert.Contains("!1i2099!2i2!3i5!2m3!1i2099!2i2!3i8", Uri.UnescapeDataString(request.Url.Query));
        Assert.False(request.Headers.ContainsKey("Cookie"));
    }

    [Fact]
    public async Task SearchHotels_ReturnsNoMoreThanTheLimit()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_search_hotels",
            new { area = "Spokane, WA", checkIn = "2099-02-05", checkOut = "2099-02-08", limit = 1 });

        Assert.False(isError, text);
        Assert.Equal(1, JsonDocument.Parse(text).RootElement.GetProperty("hotels").GetArrayLength());
        Assert.Contains("!7i20!", Uri.UnescapeDataString(Assert.Single(_google.Requests).Url.Query));
    }

    [Fact]
    public async Task SearchHotels_WithACheckOutBeforeCheckIn_IsRefusedWithoutAskingGoogle()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_search_hotels",
            new { area = "Spokane, WA", checkIn = "2099-02-08", checkOut = "2099-02-05" });

        Assert.True(isError);
        Assert.Contains("must be after checkIn", text);
        Assert.Empty(_google.Requests);
    }

    [Theory]
    [InlineData("googlemaps-noauth_search_hotels", "{\"area\":\"Spokane, WA\"}")]
    [InlineData("googlemaps-noauth_search_hotels", "{\"area\":\"Spokane, WA\",\"checkIn\":\"2099-02-05\"}")]
    [InlineData("googlemaps-noauth_get_hotel_prices", "{\"placeId\":\"0x1111111111111111:0x1\"}")]
    [InlineData("googlemaps-noauth_get_hotel_prices", "{\"placeId\":\"0x1111111111111111:0x1\",\"checkIn\":\"\",\"checkOut\":\"\"}")]
    public async Task AHotelToolWithoutStayDates_IsRefusedWithoutAskingGoogle(string tool, string arguments)
    {
        var (isError, text) = await _mcp.CallAsync(tool, JsonDocument.Parse(arguments).RootElement);

        Assert.True(isError, text);
        Assert.Matches("check(In|Out) is required", text);
        Assert.Empty(_google.Requests);
    }

    [Fact]
    public async Task HotelTools_ListTheStayDatesAsRequired()
    {
        var tools = await _mcp.ListToolsAsync();

        foreach (var name in new[] { "googlemaps-noauth_search_hotels", "googlemaps-noauth_get_hotel_prices" })
        {
            var required = tools.Single(t => t.GetProperty("name").GetString() == name).GetProperty("inputSchema").GetProperty("required")
                .EnumerateArray().Select(r => r.GetString()).ToList();
            Assert.Contains("checkIn", required);
            Assert.Contains("checkOut", required);
        }
    }

    [Fact]
    public async Task SearchHotels_WithADateThatIsNotADate_SaysHowToWriteIt()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_search_hotels",
            new { area = "Spokane, WA", checkIn = "Feb 5", checkOut = "2099-02-08" });

        Assert.True(isError);
        Assert.Contains("yyyy-MM-dd", text);
        Assert.Empty(_google.Requests);
    }

    [Fact]
    public async Task SearchHotels_WhenNoHotelHasAPrice_ShowsNone_AndSaysTheyAreMostLikelyFull()
    {
        _google.When = r => r.RequestUri!.AbsolutePath == "/search" ? Ok(StripPrices(GoogleMapsFixture.Read("hotels-search.json"))) : null;

        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_search_hotels",
            new { area = "Spokane, WA", checkIn = "2099-02-05", checkOut = "2099-02-08" });

        Assert.False(isError, text);
        var answer = JsonDocument.Parse(text).RootElement;
        Assert.Equal(0, answer.GetProperty("hotels").GetArrayLength());
        Assert.Contains("most likely full", answer.GetProperty("note").GetString());
    }

    [Fact]
    public async Task GetHotelPrices_ReadsThePlace_ThenListsEveryVendor_CheapestFirst()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_get_hotel_prices",
            new { placeId = "0x1111111111111111:0x1", checkIn = "2099-02-05", checkOut = "2099-02-08" });

        Assert.False(isError, text);
        var answer = JsonDocument.Parse(text).RootElement;
        Assert.Equal("Fake Grand Hotel", answer.GetProperty("name").GetString());
        Assert.Equal("2099-02-05", answer.GetProperty("checkIn").GetString());
        var offers = answer.GetProperty("offers").EnumerateArray().ToList();
        Assert.Equal(["Vendor A", "Fake Grand Hotel", "Vendor B"], offers.Select(o => o.GetProperty("vendor").GetString()));
        Assert.Equal("$120", offers[0].GetProperty("nightlyPrice").GetString());
        Assert.Equal("$139", offers[0].GetProperty("nightlyPriceWithTaxes").GetString());
        Assert.StartsWith("https://www.google.com/travel/lodging/clk", offers[0].GetProperty("bookingUrl").GetString());
        Assert.Equal(["/maps/preview/place", "/search"], _google.Requests.Select(r => r.Url.AbsolutePath));
        var search = _google.Requests[1];
        Assert.StartsWith("Fake Grand Hotel, ", System.Web.HttpUtility.ParseQueryString(search.Url.Query)["q"]);
        Assert.Contains("!7i20!", Uri.UnescapeDataString(search.Url.Query));
        Assert.Contains("!2d-117.4235!3d47.6566!", Uri.UnescapeDataString(search.Url.Query));
    }

    [Fact]
    public async Task GetHotelPrices_WhenGoogleListsNoPriceForTheHotel_SaysItIsMostLikelyFull()
    {
        _google.When = r => r.RequestUri!.AbsolutePath == "/search" ? Ok(StripPrices(GoogleMapsFixture.Read("hotel-one.json"))) : null;

        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_get_hotel_prices",
            new { placeId = "0x1111111111111111:0x1", checkIn = "2099-02-05", checkOut = "2099-02-08" });

        Assert.True(isError);
        Assert.Contains("no prices for Fake Grand Hotel for 2099-02-05 to 2099-02-08", text);
        Assert.Contains("most likely full", text);
    }

    [Fact]
    public async Task GetHotelPrices_WhenTheSearchDoesNotListTheHotel_SaysSo_NotThatItIsFull()
    {
        _google.When = r => r.RequestUri!.AbsolutePath == "/search"
            ? Ok(GoogleMapsFixture.Read("hotel-one.json").Replace("0x1111111111111111:0x1", "0x9999999999999999:0x9", StringComparison.Ordinal))
            : null;

        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_get_hotel_prices",
            new { placeId = "0x1111111111111111:0x1", checkIn = "2099-02-05", checkOut = "2099-02-08" });

        Assert.True(isError);
        Assert.Contains("did not list Fake Grand Hotel", text);
        Assert.DoesNotContain("most likely full", text);
    }

    [Fact]
    public async Task GetHotelPrices_WhenGooglePricesOtherDates_GivesNoPrices()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_get_hotel_prices",
            new { placeId = "0x1111111111111111:0x1", checkIn = "2099-03-01", checkOut = "2099-03-02" });

        Assert.True(isError);
        Assert.Contains("asked for 2099-03-01 to 2099-03-02, Google priced 2099-02-05 to 2099-02-08", text);
        Assert.DoesNotContain("$120", text);
    }

    [Fact]
    public async Task SearchHotels_WhenGooglePricesOtherDates_GivesNoPrices()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_search_hotels",
            new { area = "Spokane, WA", checkIn = "2099-03-01", checkOut = "2099-03-02" });

        Assert.True(isError);
        Assert.Contains("Google priced 2099-02-05 to 2099-02-08", text);
    }

    [Fact]
    public async Task SearchHotels_WithACheckInInThePast_IsRefusedWithoutAskingGoogle()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_search_hotels",
            new { area = "Spokane, WA", checkIn = "2020-01-01", checkOut = "2020-01-03" });

        Assert.True(isError);
        Assert.Contains("in the past", text);
        Assert.Empty(_google.Requests);
    }

    [Fact]
    public async Task SearchRestaurants_KeepsOnlyHighlyRatedPlacesByDefault_BestRatedThenMostReviewedFirst()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_search_restaurants", new { query = "restaurants in Spokane WA" });

        Assert.False(isError, text);
        var answer = JsonDocument.Parse(text).RootElement;
        Assert.Equal(["Fake Taco Stand", "Fake Steak Room", "Fake Bistro"],
            answer.GetProperty("results").EnumerateArray().Select(r => r.GetProperty("name").GetString()));
        Assert.Equal(4.5, answer.GetProperty("minRating").GetDouble());
        Assert.Contains("3 of the 5 places", answer.GetProperty("note").GetString());
        Assert.Contains("!7i20!", Uri.UnescapeDataString(Assert.Single(_google.Requests).Url.Query));
    }

    [Fact]
    public async Task SearchRestaurants_WithALowerMinimum_KeepsMore()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_search_restaurants", new { query = "restaurants in Spokane WA", minRating = 0, limit = 10 });

        Assert.False(isError, text);
        // A place with no rating yet is not rated 0 or higher: it has no rating to compare.
        Assert.Equal(4, JsonDocument.Parse(text).RootElement.GetProperty("results").GetArrayLength());
    }

    [Theory]
    // Tuesday evening: both places with hours are open; the third has none on Google Maps.
    [InlineData("2099-12-22T19:00", "Fake Taco Stand,Fake Steak Room", "2 are open at 2099-12-22T19:00 local time; 0 closed then and 1 whose hours Google Maps does not give")]
    // Christmas: the steak room's own hours for that date say closed, though Fridays are open.
    [InlineData("2099-12-25T19:00", "Fake Taco Stand", "1 closed then")]
    // 1:30 AM Wednesday: Tuesday's 11 AM-2 AM opening runs past midnight.
    [InlineData("2099-12-23T01:30", "Fake Taco Stand", "1 is open")]
    // 1:30 AM Tuesday: the taco stand is closed Mondays, so Monday's night does not run on.
    [InlineData("2099-12-22T01:30", "", "0 are open")]
    // A Monday past the week Google lists: its weekday's hours.
    [InlineData("2100-01-04T19:00", "Fake Steak Room", "1 is open at 2100-01-04T19:00 local time; 1 closed then and 1 whose hours Google Maps does not give are left out. Google Maps lists hours for the coming week only, so later dates use the usual hours for that weekday")]
    public async Task SearchRestaurants_OpenAtATime_KeepsOnlyPlacesOpenThen(string openAt, string expected, string note)
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_search_restaurants", new { query = "restaurants in Spokane WA", openAt });

        Assert.False(isError, text);
        var answer = JsonDocument.Parse(text).RootElement;
        Assert.Equal(expected.Split(',', StringSplitOptions.RemoveEmptyEntries),
            answer.GetProperty("results").EnumerateArray().Select(r => r.GetProperty("name").GetString()));
        Assert.Contains(note, answer.GetProperty("note").GetString());
        Assert.Equal(openAt, answer.GetProperty("openAt").GetString());
    }

    [Fact]
    public async Task SearchRestaurants_InTheListedWeek_DoesNotWarnAboutUsualHours()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_search_restaurants", new { query = "restaurants in Spokane WA", openAt = "2099-12-22T19:00" });

        Assert.False(isError, text);
        Assert.DoesNotContain("usual hours", JsonDocument.Parse(text).RootElement.GetProperty("note").GetString());
    }

    [Theory]
    // 03:00 UTC on Wednesday Dec 23 is 7 PM Tuesday in Los Angeles, where the fake places are: both with hours are open.
    [InlineData("2099-12-23T03:00:00Z", "Fake Taco Stand,Fake Steak Room", "2 are open now; 0 closed now and 1 whose hours")]
    // 06:00 UTC on Dec 22 is 10 PM Monday there: the steak room has closed and the taco stand is closed Mondays.
    [InlineData("2099-12-22T06:00:00Z", "", "0 are open now; 2 closed now")]
    public async Task SearchRestaurants_OpenNow_IsTheClockTimeWhereThePlaceIs(string utcNow, string expected, string note)
    {
        using var host = NewHost(_google, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.Parse(utcNow)));
        var mcp = new McpTestClient(host.CreateClient(), token: null, path: "/googlemaps-noauth/mcp");

        var (isError, text) = await mcp.CallAsync("googlemaps-noauth_search_restaurants", new { query = "restaurants in Spokane WA", openAt = "NOW" });

        Assert.False(isError, text);
        var answer = JsonDocument.Parse(text).RootElement;
        Assert.Equal(expected.Split(',', StringSplitOptions.RemoveEmptyEntries),
            answer.GetProperty("results").EnumerateArray().Select(r => r.GetProperty("name").GetString()));
        Assert.Contains(note, answer.GetProperty("note").GetString());
        Assert.Equal("now", answer.GetProperty("openAt").GetString());
    }

    [Fact]
    public async Task SearchRestaurants_WithoutOpenAt_KeepsPlacesWhateverTheirHours()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_search_restaurants", new { query = "restaurants in Spokane WA" });

        Assert.False(isError, text);
        var answer = JsonDocument.Parse(text).RootElement;
        Assert.Equal(3, answer.GetProperty("results").GetArrayLength());
        Assert.False(answer.TryGetProperty("openAt", out _));
    }

    [Fact]
    public async Task SearchRestaurants_WithAnOpenAtThatIsNotATime_SaysHowToWriteIt_WithoutAskingGoogle()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_search_restaurants", new { query = "restaurants in Spokane WA", openAt = "dinner" });

        Assert.True(isError);
        Assert.Contains("2027-02-05T19:00", text);
        Assert.Empty(_google.Requests);
    }

    [Fact]
    public async Task SearchRestaurants_WithAMinimumOverFive_IsRefusedWithoutAskingGoogle()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_search_restaurants", new { query = "restaurants in Spokane WA", minRating = 6 });

        Assert.True(isError);
        Assert.Contains("0 to 5", text);
        Assert.Empty(_google.Requests);
    }

    [Fact]
    public async Task SearchThingsToDo_AsksForThingsToDoInTheArea_AndGivesGooglesDescriptions()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_search_things_to_do", new { area = "Leavenworth, WA" });

        Assert.False(isError, text);
        var results = JsonDocument.Parse(text).RootElement.GetProperty("results").EnumerateArray().ToList();
        Assert.Equal(["Fake Canyon Trail", "Fake Toy Museum", "Fake Old Fort"], results.Select(r => r.GetProperty("name").GetString()));
        Assert.Equal("A long fake description of a wilderness area.", results[0].GetProperty("summary").GetString());
        Assert.False(results[2].TryGetProperty("summary", out _));
        Assert.Equal("things to do in Leavenworth, WA", System.Web.HttpUtility.ParseQueryString(Assert.Single(_google.Requests).Url.Query)["q"]);
    }

    [Fact]
    public async Task SearchThingsToDo_WithAMinimumRating_KeepsOnlyThoseRatedThatHigh()
    {
        var (isError, text) = await _mcp.CallAsync("googlemaps-noauth_search_things_to_do", new { area = "Leavenworth, WA", minRating = 4.5 });

        Assert.False(isError, text);
        Assert.Equal(["Fake Canyon Trail", "Fake Toy Museum"],
            JsonDocument.Parse(text).RootElement.GetProperty("results").EnumerateArray().Select(r => r.GetProperty("name").GetString()));
    }

    private static HttpResponseMessage Ok(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>The same answer with every hotel's prices taken out: the lowest price and the offers.</summary>
    private static string StripPrices(string fixture)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(fixture[4..])!.AsArray();
        var places = root[64] is { } list ? list.AsArray().Select(r => r![1]!) : root[0]![1]!.AsArray().Select(r => r![14]!);
        foreach (var place in places)
            if (place[35] is System.Text.Json.Nodes.JsonArray hotel)
            {
                hotel[9] = null;
                hotel[44] = new System.Text.Json.Nodes.JsonArray();
            }
        return ")]}'\n" + root.ToJsonString();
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
            // A dated hotel search carries the request block; an area's has "hotels in", one hotel's its name.
            "/search" when query.Contains("!22m5") => query.Contains("q=hotels in") ? "hotels-search.json" : "hotel-one.json",
            "/search" when query.Contains("q=things to do in") => "search-things-to-do.json",
            "/search" when query.Contains("q=restaurants") => "search-restaurants.json",
            "/search" => query.Contains("Rockwood") ? "search-single.json" : "search-coffee.json",
            "/maps/preview/place" when query.Contains("0x1111111111111111") => "place-hotel.json",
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
