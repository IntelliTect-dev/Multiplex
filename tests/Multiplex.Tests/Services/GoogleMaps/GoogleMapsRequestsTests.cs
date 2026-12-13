using System.Text.Json;
using ModelContextProtocol;
using Multiplex.Web.Services.GoogleMaps;

namespace Multiplex.Tests.Services.GoogleMaps;

/// <summary>
/// The requests the Google Maps service sends: the same shapes the discovery found and the live probes of 2026-12-05
/// confirmed over plain HTTPS without cookies (services/GoogleMaps/src/GoogleMaps.Multiplex/README.md). None of them
/// carries a session value: no <c>psi</c>, no <c>kEI</c>, no <c>at</c> and no <c>!50s</c> page token.
/// </summary>
public class GoogleMapsRequestsTests
{
    private static string Pb(Uri url) => Param(url, "pb");

    private static string Param(Uri url, string name) =>
        Uri.UnescapeDataString(url.Query.TrimStart('?').Split('&').Single(p => p.StartsWith(name + "=", StringComparison.Ordinal))[(name.Length + 1)..]);

    [Fact]
    public void Search_AsksForTheQueryAndCount_AroundThePlaceGiven()
    {
        var url = GoogleMapsRequests.Search("coffee shops", 5, new GoogleMapsPoint(47.6577, -117.42));

        Assert.Equal("https://www.google.com/search", url.GetLeftPart(UriPartial.Path));
        Assert.Equal("map", Param(url, "tbm"));
        Assert.Equal("coffee shops", Param(url, "q"));
        Assert.Equal("en", Param(url, "hl"));
        var pb = Pb(url);
        Assert.StartsWith("!4m12!1m3!1d50000!2d-117.42!3d47.6577!2m3!1f0!2f0!3f0!3m2!1i1024!2i768!4f13.1!7i5!", pb);
    }

    [Fact]
    public void Search_WithoutAPlace_LooksAcrossTheUnitedStates()
    {
        var pb = Pb(GoogleMapsRequests.Search("Rockwood Bakery Spokane", GoogleMapsRequests.MaxResults, near: null));

        Assert.StartsWith("!4m12!1m3!1d5000000!2d-98.5795!3d39.8283!", pb);
        Assert.Contains("!7i20!", pb);
    }

    [Fact]
    public void Search_CarriesNoSessionValue()
    {
        var url = GoogleMapsRequests.Search("pizza", 10, null);

        Assert.DoesNotContain("psi=", url.Query);
        // The browser's !22m block names its page load (kEI) and a timer; the service sends none of it.
        Assert.DoesNotContain("!22m", Pb(url));
        Assert.DoesNotMatch(@"[A-Za-z0-9_-]{20,}:\d+", Pb(url));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(21)]
    public void Search_RefusesALimitOutsideOneToTwenty_RatherThanChangingIt(int limit)
    {
        var ex = Assert.Throws<McpException>(() => GoogleMapsRequests.Search("pizza", limit, null));

        Assert.Contains("limit", ex.Message);
        Assert.Contains("1 to 20", ex.Message);
    }

    [Theory]
    [InlineData(90.0001, 0)]
    [InlineData(-90.5, 0)]
    [InlineData(0, 180.1)]
    [InlineData(0, -181)]
    public void Search_RefusesAPointOffTheGlobe(double latitude, double longitude)
    {
        var ex = Assert.Throws<McpException>(() => GoogleMapsRequests.Search("pizza", 5, new GoogleMapsPoint(latitude, longitude)));

        Assert.Contains(latitude is < -90 or > 90 ? "latitude" : "longitude", ex.Message);
    }

    [Fact]
    public void Search_TakesThePolesAndTheDateLine()
    {
        GoogleMapsRequests.Search("pizza", 1, new GoogleMapsPoint(90, 180));
        GoogleMapsRequests.Search("pizza", 20, new GoogleMapsPoint(-90, -180));
    }

    [Fact]
    public void Search_RefusesAQueryOver500Characters()
    {
        GoogleMapsRequests.Search(new string('a', 500), 5, null);

        var ex = Assert.Throws<McpException>(() => GoogleMapsRequests.Search(new string('a', 501), 5, null));

        Assert.Contains("500", ex.Message);
    }

    [Fact]
    public void Directions_RefusesAStopOver500Characters()
    {
        GoogleMapsRequests.Directions(new GoogleMapsDirectionsRequest([new string('a', 500), "B"]));

        var ex = Assert.Throws<McpException>(() => GoogleMapsRequests.Directions(new GoogleMapsDirectionsRequest(["A", new string('a', 501)])));

        Assert.Contains("500", ex.Message);
    }

    [Fact]
    public void Place_AsksForTheFeatureIdAlone()
    {
        var url = GoogleMapsRequests.Place("0x549e22816021bae3:0x9f2980aa46d621c1");

        Assert.Equal("https://www.google.com/maps/preview/place", url.GetLeftPart(UriPartial.Path));
        Assert.Equal("!1m1!1s0x549e22816021bae3:0x9f2980aa46d621c1", Pb(url));
    }

    [Theory]
    [InlineData("")]
    [InlineData("ChIJ47ohYIEinlQRwSHWRqqAKZ8")]
    [InlineData("0x549e22816021bae3:0x9f2980aa46d621c1!1m1")]
    [InlineData("Rockwood Bakery")]
    public void APlaceIdThatIsNotAFeatureId_IsRefusedBeforeAnyRequest(string placeId)
    {
        var ex = Assert.Throws<McpException>(() => GoogleMapsRequests.Place(placeId));

        Assert.Contains("placeId", ex.Message);
    }

    [Fact]
    public void Directions_SendsOneBlockPerStop_ThenTheTravelMode()
    {
        var url = GoogleMapsRequests.Directions(new GoogleMapsDirectionsRequest(["Spokane, WA", "Seattle, WA"]));

        Assert.Equal("https://www.google.com/maps/preview/directions", url.GetLeftPart(UriPartial.Path));
        Assert.Equal("!1m1!1sSpokane, WA!1m1!1sSeattle, WA!6m3!20m2!1e0!2e3", Pb(url));
    }

    [Theory]
    [InlineData(GoogleMapsTravelMode.Driving, "!1e0")]
    [InlineData(GoogleMapsTravelMode.Bicycling, "!1e1")]
    [InlineData(GoogleMapsTravelMode.Walking, "!1e2")]
    [InlineData(GoogleMapsTravelMode.Transit, "!1e3")]
    public void Directions_NamesTheTravelMode(GoogleMapsTravelMode mode, string field)
    {
        var pb = Pb(GoogleMapsRequests.Directions(new GoogleMapsDirectionsRequest(["A", "B"], mode)));

        Assert.EndsWith($"!20m2{field}!2e3", pb);
    }

    [Fact]
    public void Directions_WithSeveralStopsAndBothAvoids()
    {
        var pb = Pb(GoogleMapsRequests.Directions(new GoogleMapsDirectionsRequest(
            ["Spokane, WA", "Cheney, WA", "Medical Lake, WA"], AvoidHighways: true, AvoidTolls: true)));

        Assert.Equal("!1m1!1sSpokane, WA!1m1!1sCheney, WA!1m1!1sMedical Lake, WA!6m6!2m2!1b1!2b1!20m2!1e0!2e3", pb);
    }

    [Fact]
    public void Directions_AvoidingTollsAlone()
    {
        var pb = Pb(GoogleMapsRequests.Directions(new GoogleMapsDirectionsRequest(["A", "B"], AvoidTolls: true)));

        Assert.EndsWith("!6m5!2m1!2b1!20m2!1e0!2e3", pb);
    }

    [Fact]
    public void Directions_DepartAt_IsTheLocalClockTimeWrittenAsIfUtc()
    {
        // Google reads !3j as the wall-clock time where the trip starts: 9:00 is sent as 09:00 "UTC" (probe 2026-12-05).
        var pb = Pb(GoogleMapsRequests.Directions(new GoogleMapsDirectionsRequest(["A", "B"], GoogleMapsTravelMode.Transit,
            DepartAt: new DateTime(2026, 12, 7, 9, 0, 0))));

        var seconds = new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        Assert.EndsWith($"!6m7!19m3!1e0!2e2!3j{seconds}!20m2!1e3!2e3", pb);
    }

    [Fact]
    public void Directions_ArriveBy_UsesTheArrivalKind()
    {
        var pb = Pb(GoogleMapsRequests.Directions(new GoogleMapsDirectionsRequest(["A", "B"],
            ArriveBy: new DateTime(2026, 12, 7, 17, 30, 0))));

        var seconds = new DateTimeOffset(2026, 12, 7, 17, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        Assert.Contains($"!19m3!1e1!2e2!3j{seconds}", pb);
    }

    [Fact]
    public void Directions_EscapesPbSyntaxInsideAStop()
    {
        var pb = Pb(GoogleMapsRequests.Directions(new GoogleMapsDirectionsRequest(["Yahoo!*Inc", "B"])));

        Assert.StartsWith("!1m1!1sYahoo*21*2AInc!1m1!1sB!", pb);
    }

    [Fact]
    public void Directions_NeedsTwoToTwentyFiveStops()
    {
        Assert.Throws<McpException>(() => GoogleMapsRequests.Directions(new GoogleMapsDirectionsRequest(["Only one"])));
        Assert.Throws<McpException>(() => GoogleMapsRequests.Directions(new GoogleMapsDirectionsRequest(
            [.. Enumerable.Range(1, 26).Select(i => $"Stop {i}")])));
        Assert.Throws<McpException>(() => GoogleMapsRequests.Directions(new GoogleMapsDirectionsRequest(["A", " "])));
    }

    [Fact]
    public void Directions_TakesADepartureOrAnArrival_NotBoth()
    {
        var ex = Assert.Throws<McpException>(() => GoogleMapsRequests.Directions(new GoogleMapsDirectionsRequest(["A", "B"],
            DepartAt: new DateTime(2026, 12, 7, 9, 0, 0), ArriveBy: new DateTime(2026, 12, 7, 10, 0, 0))));

        Assert.Contains("departAt", ex.Message);
    }

    [Theory]
    [InlineData(GoogleMapsReviewSort.Relevant, 1)]
    [InlineData(GoogleMapsReviewSort.Newest, 2)]
    [InlineData(GoogleMapsReviewSort.Highest, 3)]
    [InlineData(GoogleMapsReviewSort.Lowest, 4)]
    public void Reviews_PostsTheFeatureIdAndSort_WithNoXsrfToken(GoogleMapsReviewSort sort, int code)
    {
        var body = GoogleMapsRequests.ReviewsBody("0x549e22816021bae3:0x9f2980aa46d621c1", sort);

        Assert.StartsWith("f.req=", body);
        Assert.DoesNotContain("at=", body);
        var outer = JsonDocument.Parse(Uri.UnescapeDataString(body["f.req=".Length..])).RootElement;
        var call = outer[0][0];
        Assert.Equal("qv9Egd", call[0].GetString());
        var inner = JsonDocument.Parse(call[1].GetString()!).RootElement;
        Assert.Equal("0x549e22816021bae3:0x9f2980aa46d621c1", inner[0][0][0].GetString());
        Assert.Equal(code, inner[inner.GetArrayLength() - 1][0].GetInt32());
        // No page load's kEI: the session slot stays empty.
        Assert.Equal(JsonValueKind.Null, inner[4][0].ValueKind);
        Assert.Contains("rpcids=qv9Egd", GoogleMapsRequests.ReviewsUrl.Query);
    }

    private static readonly GoogleMapsStay Feb5To8 = new(new DateOnly(2099, 2, 5), new DateOnly(2099, 2, 8));
    private const string Id = "fakeRequestId0000000001";

    [Fact]
    public void HotelSearch_SendsTheDatesAsTheMapsPageDoes()
    {
        var pb = Pb(GoogleMapsRequests.HotelSearch("hotels in Spokane, WA", 20, null, Feb5To8, Id));

        // The page's own block for these dates (2026-12-13), with the counts Google checks.
        Assert.Contains("!50m19!1m15!1m14!1u14!2m12!2m11!14m10!5m9!1m3!1i2099!2i2!3i5!2m3!1i2099!2i2!3i8!3e1!2e2!3m1!3b1!61b1", pb);
        Assert.StartsWith("!4m8!1m3!1d5000000!2d-98.5795!3d39.8283!3m2!1i1024!2i768!4f13.1!7i20!10b1", pb);
    }

    [Fact]
    public void HotelSearch_CarriesTheRequestBlock_WithTheIdGiven_AndNoPageLoad()
    {
        var url = GoogleMapsRequests.HotelSearch("hotels in Spokane, WA", 20, null, Feb5To8, Id);

        Assert.Contains($"!22m5!1s{Id}!7e81!14m1!3s{Id}!15i9937!24m108", Pb(url));
        Assert.DoesNotContain("psi=", url.Query);
        Assert.Equal("hotels in Spokane, WA", Param(url, "q"));
    }

    [Fact]
    public void HotelSearch_WithoutDates_LeavesThemToGoogle()
    {
        var pb = Pb(GoogleMapsRequests.HotelSearch("hotels in Spokane, WA", 20, null, new GoogleMapsStay(), Id));

        Assert.Contains("!10e2!50m3!2e2!3m1!3b1!61b1", pb);
        Assert.DoesNotContain("!1u14", pb);
    }

    [Fact]
    public void ANewRequestId_IsRandom_AndFitsTheRequest()
    {
        var first = GoogleMapsRequests.NewRequestId();
        var second = GoogleMapsRequests.NewRequestId();

        Assert.NotEqual(first, second);
        Assert.Matches("^[A-Za-z0-9_-]{22}$", first);
        Assert.Contains(first, Pb(GoogleMapsRequests.HotelSearch("hotels in Boise", 5, null, Feb5To8, first)));
    }

    public static TheoryData<string?, string?, string> BadStays => new()
    {
        { "2099-02-05", null, "together" },
        { null, "2099-02-08", "together" },
        { "2099-02-05", "2099-02-05", "after checkIn" },
        { "2099-02-08", "2099-02-05", "after checkIn" },
        { "2099-02-01", "2099-03-04", "at most 30 nights" },
        { "2020-01-01", "2020-01-03", "in the past" },
    };

    [Theory]
    [MemberData(nameof(BadStays))]
    public void AStayThatCannotBeBooked_IsRefusedBeforeAnyRequest(string? checkIn, string? checkOut, string message)
    {
        var stay = new GoogleMapsStay(checkIn is null ? null : DateOnly.Parse(checkIn), checkOut is null ? null : DateOnly.Parse(checkOut));

        var ex = Assert.Throws<McpException>(() => GoogleMapsRequests.HotelSearch("hotels in Boise", 5, null, stay, Id));

        Assert.Contains(message, ex.Message);
    }

    [Fact]
    public void AThirtyNightStay_IsTaken()
    {
        var pb = Pb(GoogleMapsRequests.HotelSearch("hotels in Boise", 5, null, new GoogleMapsStay(new DateOnly(2099, 2, 1), new DateOnly(2099, 3, 3)), Id));

        Assert.Contains("!1i2099!2i3!3i3!3e1", pb);
    }
}
