using Multiplex.Web.Services.GoogleMaps;

namespace Multiplex.Tests.Services.GoogleMaps;

/// <summary>Reads Google Maps' answers, saved from live requests without cookies on 2026-12-05 (services/GoogleMaps/src/GoogleMaps.Multiplex/README.md, "Test fixtures").</summary>
public class GoogleMapsResponsesTests
{
    private const string Rockwood = "0x549e22816021bae3:0x9f2980aa46d621c1";

    [Fact]
    public void Search_ReadsEveryListedPlace()
    {
        var answer = GoogleMapsResponses.ParseSearch("coffee shops in Spokane WA", GoogleMapsFixture.Read("search-coffee.json"));

        Assert.Equal(
            ["First Avenue Coffee", "Ladder Coffee Roasters-Downtown", "Atticus Coffee & Gifts", "Indaba Coffee", "Kapè Cha"],
            answer.Results.Select(r => r.Name));
        var first = answer.Results[0];
        Assert.Equal("0x549e19cecc39b959:0xf769f4ca6f1ca531", first.PlaceId);
        Assert.Equal("1011 W 1st Ave Ste A, Spokane, WA 99201", first.Address);
        Assert.Equal(["Coffee shop", "Catering food and drink supplier", "Event venue"], first.Categories);
        Assert.Equal(4.6, first.Rating);
        Assert.Equal(640, first.ReviewCount);
        Assert.Equal("(509) 970-8185", first.Phone);
        Assert.Equal("http://firstavenuecoffee.com/", first.Website);
        Assert.Equal("Downtown Spokane", first.Neighborhood);
        Assert.Equal(47.656253799999995, first.Latitude);
        Assert.Equal(-117.4272072, first.Longitude);
        Assert.Equal("Open · Closes 4 PM", first.OpenNow);
        Assert.Equal("America/Los_Angeles", first.TimeZone);
        Assert.Equal(7, first.Hours.Count);
        Assert.Equal(new GoogleMapsHours("Monday", "7 AM–4 PM"), first.Hours.Single(h => h.Day == "Monday"));
        Assert.Equal("https://www.google.com/maps/search/?api=1&query=First%20Avenue%20Coffee&query_place_id=ChIJWbk5zM4ZnlQRMaUcb8r0afc",
            first.MapsUrl);
    }

    [Fact]
    public void Search_APlaceWithoutPhoneOrWebsite_LeavesThemEmpty()
    {
        var kapeCha = GoogleMapsResponses.ParseSearch("q", GoogleMapsFixture.Read("search-coffee.json")).Results[4];

        Assert.Null(kapeCha.Phone);
        Assert.Null(kapeCha.Website);
        Assert.Equal("Closed", kapeCha.Hours.Single(h => h.Day == "Monday").Hours);
    }

    [Fact]
    public void Search_ThatGoogleAnswersWithOnePlace_ReadsThatPlace()
    {
        var answer = GoogleMapsResponses.ParseSearch("Rockwood Bakery Spokane", GoogleMapsFixture.Read("search-single.json"));

        var place = Assert.Single(answer.Results);
        Assert.Equal(Rockwood, place.PlaceId);
        Assert.Equal("Rockwood Bakery", place.Name);
    }

    [Fact]
    public void Place_ReadsTheDetails()
    {
        var place = GoogleMapsResponses.ParsePlace(GoogleMapsFixture.Read("place-rockwood.json"));

        Assert.Equal(Rockwood, place.PlaceId);
        Assert.Equal("Rockwood Bakery", place.Name);
        Assert.Equal("315 E 18th Ave, Spokane, WA 99203", place.Address);
        Assert.Equal(["Bakery", "Breakfast restaurant", "Dessert shop"], place.Categories);
        Assert.Equal(4.7, place.Rating);
        Assert.Equal(755, place.ReviewCount);
        Assert.Equal("(509) 747-8691", place.Phone);
        Assert.Equal("Rockwood", place.Neighborhood);
        Assert.Equal("Closed", place.Hours.Single(h => h.Day == "Sunday").Hours);
        Assert.Equal("8 AM–2 PM", place.Hours.Single(h => h.Day == "Wednesday").Hours);
    }

    [Fact]
    public void Place_ADayWithTwoOpenings_ListsBoth()
    {
        // The fixture's Tuesday was edited by hand to two openings: [3] is a list of intervals, not one.
        var place = GoogleMapsResponses.ParsePlace(GoogleMapsFixture.Read("place-rockwood.json"));

        Assert.Equal("8 AM–11 AM, 12–2 PM", place.Hours.Single(h => h.Day == "Tuesday").Hours);
    }

    [Theory]
    [InlineData(")]}'\n[1]")]
    [InlineData(")]}'\n{}")]
    public void Place_AnAnswerTooShortToHoldAPlace_IsALayoutChange(string body)
    {
        Assert.Throws<SiteLayoutChangedException>(() => GoogleMapsResponses.ParsePlace(body));
    }

    [Theory]
    [InlineData(")]}'\n[]")]
    [InlineData(")]}'\n[[\"q\"]]")]
    public void Search_AnAnswerWithoutItsBlocks_IsALayoutChange(string body)
    {
        Assert.Throws<SiteLayoutChangedException>(() => GoogleMapsResponses.ParseSearch("q", body));
    }

    [Fact]
    public void Search_WithNothingFound_IsAnEmptyAnswer_NotALayoutChange()
    {
        var root = "[[\"q\",null]" + string.Concat(Enumerable.Repeat(",null", 71)) + "]";

        Assert.Empty(GoogleMapsResponses.ParseSearch("q", ")]}'\n" + root).Results);
    }

    [Fact]
    public void Directions_WithoutAStatus_IsALayoutChange_NotANoRoute()
    {
        Assert.Throws<SiteLayoutChangedException>(() => GoogleMapsResponses.ParseDirections(")]}'\n[[null,null]]"));
    }

    [Fact]
    public void Place_AnAnswerWithoutAPlace_IsNotFound()
    {
        Assert.Throws<SiteNotFoundException>(() => GoogleMapsResponses.ParsePlace(")]}'\n[null,null,null,null,null,null,null]"));
    }

    [Theory]
    [InlineData("<html>not json</html>")]
    [InlineData("[]")]
    public void AnAnswerWithoutTheGuard_IsALayoutChange(string body)
    {
        Assert.Throws<SiteLayoutChangedException>(() => GoogleMapsResponses.ParsePlace(body));
    }

    [Fact]
    public void Reviews_ReadsEachReview()
    {
        var page = GoogleMapsResponses.ParseReviews(GoogleMapsFixture.Read("reviews-rockwood.txt"));

        Assert.False(page.MoreExist);
        var reviews = page.Reviews;
        Assert.Equal(5, reviews.Count);
        var first = reviews[0];
        Assert.Equal("fake-review-1", first.Id);
        Assert.Equal("Reviewer 1", first.Author);
        Assert.Equal(5, first.Stars);
        Assert.Equal("6 months ago", first.When);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1778870000766), first.PublishedAt);
        Assert.Equal("Lorem ipsum dolor sit amet, review 1.", first.Text);
        Assert.All(reviews, r => Assert.False(string.IsNullOrEmpty(r.Text)));
    }

    [Fact]
    public void Reviews_WhenGoogleHoldsAContinuation_SayMoreExist()
    {
        var page = GoogleMapsResponses.ParseReviews(")]}'\n\n40\n[[\"wrb.fr\",\"qv9Egd\",\"[null,\\\"next\\\",[]]\",null,null,null,\"generic\"]]\n");

        Assert.True(page.MoreExist);
        Assert.Empty(page.Reviews);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\\\"\\\"")]
    [InlineData("0")]
    [InlineData("[]")]
    public void Reviews_WithoutAContinuationString_SayNoMore(string continuation)
    {
        var page = GoogleMapsResponses.ParseReviews(
            $")]}}'\n\n40\n[[\"wrb.fr\",\"qv9Egd\",\"[null,{continuation},[]]\",null,null,null,\"generic\"]]\n");

        Assert.False(page.MoreExist);
    }

    [Fact]
    public void Reviews_APayloadTooShort_IsALayoutChange()
    {
        Assert.Throws<SiteLayoutChangedException>(() =>
            GoogleMapsResponses.ParseReviews(")]}'\n\n40\n[[\"wrb.fr\",\"qv9Egd\",\"[null]\",null,null,null,\"generic\"]]\n"));
    }

    [Fact]
    public void Reviews_AnErrorFrameForTheRpc_IsALayoutChange()
    {
        Assert.Throws<SiteLayoutChangedException>(() =>
            GoogleMapsResponses.ParseReviews(")]}'\n\n40\n[[\"wrb.fr\",\"qv9Egd\",null,null,null,[3],\"generic\"]]\n"));
    }

    [Fact]
    public void Reviews_AFrameWithoutTheRpc_IsALayoutChange()
    {
        Assert.Throws<SiteLayoutChangedException>(() =>
            GoogleMapsResponses.ParseReviews(")]}'\n\n12\n[[\"di\",42]]\n"));
    }

    [Fact]
    public void Directions_Driving_ReadsEachRouteWithTrafficAndTheShareLink()
    {
        var answer = GoogleMapsResponses.ParseDirections(GoogleMapsFixture.Read("directions-driving.json"));

        Assert.Equal(["Spokane, Washington", "Cheney, Washington 99004"], answer.Stops.Select(s => s.Name));
        Assert.Equal("0x549e185c30bbe7e5:0xddfcc9d60b84d9b1", answer.Stops[0].PlaceId);
        Assert.Equal(3, answer.Routes.Count);
        var best = answer.Routes[0];
        Assert.Equal("driving", best.TravelMode);
        Assert.Equal("I-90 W and Lt. Col. Michael P. Anderson Memorial Hwy", best.Via);
        Assert.Equal(26729, best.DistanceMeters);
        Assert.Equal("16.6 miles", best.Distance);
        Assert.Equal(1315, best.DurationSeconds);
        Assert.Equal("22 min", best.Duration);
        Assert.Equal(1280, best.DurationInTrafficSeconds);
        Assert.Equal("19–27 min", best.DurationRange);
        var leg = Assert.Single(best.Legs);
        Assert.Equal("16.6 mi", leg.Distance);
        Assert.StartsWith("https://www.google.com/maps/dir/Spokane,+Washington/Cheney,+Washington+99004/data=!4m14", answer.ShareUrl);
        Assert.EndsWith("!3e0", answer.ShareUrl);
    }

    [Fact]
    public void Directions_WithStops_GivesOneLegPerStretch()
    {
        var answer = GoogleMapsResponses.ParseDirections(GoogleMapsFixture.Read("directions-multistop-avoid.json"));

        Assert.Equal(3, answer.Stops.Count);
        var route = Assert.Single(answer.Routes);
        Assert.Equal(43431, route.DistanceMeters);
        Assert.Equal(["16.6 mi", "10.4 mi"], route.Legs.Select(l => l.Distance));
        Assert.Equal([1707, 949], route.Legs.Select(l => l.DurationSeconds));
        // Google's own link keeps the options: avoid highways and tolls, driving.
        Assert.EndsWith("!2m2!1b1!2b1!3e0", answer.ShareUrl);
    }

    [Fact]
    public void Directions_Transit_ReadsDepartureAndArrival()
    {
        var answer = GoogleMapsResponses.ParseDirections(GoogleMapsFixture.Read("directions-transit.json"));

        Assert.Equal(6, answer.Routes.Count);
        var first = answer.Routes[0];
        Assert.Equal("transit", first.TravelMode);
        Assert.Equal("5:02 PM", first.DepartureTime);
        Assert.Equal("5:40 PM", first.ArrivalTime);
        Assert.Equal("38 min", first.Duration);
        Assert.Contains("!8j1796662800!3e3", answer.ShareUrl);
    }

    [Fact]
    public void Directions_WithNoRoute_IsNotFound()
    {
        var ex = Assert.Throws<SiteNotFoundException>(() =>
            GoogleMapsResponses.ParseDirections(GoogleMapsFixture.Read("directions-no-route.json")));

        Assert.Contains("no route", ex.Message);
    }

    [Fact]
    public void HotelSearch_ReadsEachHotelsClassDatesAndOffers_CheapestFirst()
    {
        var hotels = GoogleMapsResponses.ParseHotelSearch(GoogleMapsFixture.Read("hotels-search.json"));

        Assert.Equal(["Fake Grand Hotel", "Fake Riverside Inn", "Fake Full House Hotel", "Fake Motor Lodge"], hotels.Select(h => h.Place.Name));
        var grand = hotels[0];
        Assert.Equal("4 stars", grand.HotelClass);
        Assert.Equal("2099-02-05", grand.CheckIn);
        Assert.Equal("2099-02-08", grand.CheckOut);
        Assert.Equal("$120", grand.LowestNightlyPrice);
        Assert.Equal(4.5, grand.Place.Rating);
        Assert.Equal(["Vendor A", "Fake Grand Hotel", "Vendor B"], grand.Offers.Select(o => o.Vendor));
        Assert.Equal(new GoogleMapsHotelOffer("Vendor A", "$120", "$139", "https://www.google.com/travel/lodging/clk?pc=fake-offer-2"), grand.Offers[0]);
    }

    [Fact]
    public void HotelSearch_APlaceWithNoPrice_HasNoneAndNoOffers()
    {
        var hotels = GoogleMapsResponses.ParseHotelSearch(GoogleMapsFixture.Read("hotels-search.json"));

        Assert.All(hotels.Skip(2), h => Assert.Null(h.LowestNightlyPrice));
        Assert.All(hotels.Skip(2), h => Assert.Empty(h.Offers));
    }

    [Fact]
    public void HotelSearch_ThatGoogleAnswersWithOneHotel_ReadsItsOffers()
    {
        var hotel = Assert.Single(GoogleMapsResponses.ParseHotelSearch(GoogleMapsFixture.Read("hotel-one.json")));

        Assert.Equal("0x1111111111111111:0x1", hotel.Place.PlaceId);
        Assert.Equal(3, hotel.Offers.Count);
    }

    [Theory]
    [InlineData("/travel/lodging/clk?pc=fake-offer-1", "https://www.google.com/travel/lodging/clk?pc=fake-offer-1")]
    [InlineData("http://www.example.invalid/x", null)]
    [InlineData("javascript:alert(1)", null)]
    public void HotelSearch_ABookingLink_IsMadeAbsoluteOnGoogle_AndOnlyHttpsIsKept(string link, string? expected)
    {
        var body = GoogleMapsFixture.Read("hotel-one.json").Replace("https://www.google.com/travel/lodging/clk?pc=fake-offer-2", link, StringComparison.Ordinal);

        var cheapest = Assert.Single(GoogleMapsResponses.ParseHotelSearch(body)).Offers[0];

        Assert.Equal("Vendor A", cheapest.Vendor);
        Assert.Equal(expected, cheapest.BookingUrl);
    }

    [Fact]
    public void HotelSearch_WithoutItsBlocks_IsALayoutChange()
    {
        Assert.Throws<SiteLayoutChangedException>(() => GoogleMapsResponses.ParseHotelSearch(")]}'\n[[]]"));
    }

    [Theory]
    [InlineData("$1,234", 1234.0)]
    [InlineData("$95", 95.0)]
    [InlineData("€87.50", 87.5)]
    [InlineData("free", null)]
    public void APrice_IsReadAsANumberForOrdering(string price, double? amount)
    {
        Assert.Equal(amount is null ? null : (decimal)amount, GoogleMapsResponses.Amount(price));
    }

    [Fact]
    public void Search_ReadsGooglesShortDescription_WhenThePlaceHasOne()
    {
        var places = GoogleMapsResponses.ParseSearch("q", GoogleMapsFixture.Read("search-things-to-do.json")).Results;

        Assert.Equal("A long fake description of a wilderness area.", places[0].Summary);
        Assert.Equal("Thousands of toys", places[1].Summary);
        Assert.Null(places[2].Summary);
    }
}

internal static class GoogleMapsFixture
{
    public static string Read(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Services", "GoogleMaps", "Fixtures", name));
}
