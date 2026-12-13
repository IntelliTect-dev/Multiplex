using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Multiplex.Tests.Services.TripIt;
using Xunit.Abstractions;

namespace Multiplex.Tests.Services.GoogleMaps;

/// <summary>A test that reaches the real Google Maps over plain HTTPS (no browser, no cookies); opt in with MULTIPLEX_LIVE_TESTS=1.</summary>
public sealed class GoogleMapsLiveFactAttribute : FactAttribute
{
    public GoogleMapsLiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("MULTIPLEX_LIVE_TESTS") != "1")
            Skip = "Live test against Google Maps. Set MULTIPLEX_LIVE_TESTS=1 to run it (four paced requests).";
    }
}

/// <summary>
/// Every Google Maps tool over the real MCP pipeline against the real Google Maps: four requests, one per tool, paced
/// by the service's gate. Assertions are on structure, never on ratings, hours or travel times.
/// </summary>
public sealed class GoogleMapsLiveTests(ITestOutputHelper output)
{
    [GoogleMapsLiveFact]
    public async Task EveryTool_WorksAgainstTheRealGoogleMaps_WithoutSigningIn()
    {
        await using var factory = new WebApplicationFactory<Program>();
        var mcp = new McpTestClient(factory.CreateClient(), token: null, path: "/googlemaps-noauth/mcp");

        var (searchError, searchText) = await mcp.CallAsync("googlemaps-noauth_search", new { query = "Rockwood Bakery Spokane WA", limit = 3 });
        Assert.False(searchError, searchText);
        var place = JsonDocument.Parse(searchText).RootElement.GetProperty("results")[0];
        var placeId = place.GetProperty("placeId").GetString()!;
        output.WriteLine($"search: {place.GetProperty("name")} {placeId} {place.GetProperty("address")}");
        Assert.Matches("^0x[0-9a-f]+:0x[0-9a-f]+$", placeId);

        var (detailsError, detailsText) = await mcp.CallAsync("googlemaps-noauth_get_place", new { placeId });
        Assert.False(detailsError, detailsText);
        var details = JsonDocument.Parse(detailsText).RootElement;
        output.WriteLine($"place: {details.GetProperty("name")}, {details.GetProperty("rating")} stars from {details.GetProperty("reviewCount")}, {details.GetProperty("phone")}, {details.GetProperty("hours").GetArrayLength()} days of hours");
        Assert.Equal(placeId, details.GetProperty("placeId").GetString());
        Assert.False(string.IsNullOrEmpty(details.GetProperty("address").GetString()));

        var (reviewsError, reviewsText) = await mcp.CallAsync("googlemaps-noauth_get_reviews", new { placeId, sort = "newest" });
        Assert.False(reviewsError, reviewsText);
        var reviews = JsonDocument.Parse(reviewsText).RootElement.GetProperty("reviews");
        output.WriteLine($"reviews: {reviews.GetArrayLength()} (newest first); first {reviews[0].GetProperty("stars")} stars, {reviews[0].GetProperty("when")}");
        Assert.InRange(reviews.GetArrayLength(), 1, 10);

        var (directionsError, directionsText) = await mcp.CallAsync("googlemaps-noauth_get_directions", new
        {
            stops = new[] { "Spokane, WA", "Cheney, WA", "Medical Lake, WA" },
            avoidHighways = true,
        });
        Assert.False(directionsError, directionsText);
        var directions = JsonDocument.Parse(directionsText).RootElement;
        var route = directions.GetProperty("routes")[0];
        output.WriteLine($"directions: {route.GetProperty("distance")}, {route.GetProperty("duration")}, {route.GetProperty("legs").GetArrayLength()} legs, via {route.GetProperty("via")}");
        output.WriteLine($"share: {directions.GetProperty("shareUrl")}");
        Assert.Equal(2, route.GetProperty("legs").GetArrayLength());
        Assert.StartsWith("https://www.google.com/maps/dir/", directions.GetProperty("shareUrl").GetString());
    }

    /// <summary>
    /// Hotels with prices for a stay about seven weeks out, one hotel's vendor prices, top-rated restaurants and things to do:
    /// five paced requests. Assertions are on structure (a price, vendors, ratings at or above the minimum), never on values.
    /// </summary>
    [GoogleMapsLiveFact]
    public async Task HotelsRestaurantsAndThingsToDo_WorkAgainstTheRealGoogleMaps_WithoutSigningIn()
    {
        await using var factory = new WebApplicationFactory<Program>();
        var mcp = new McpTestClient(factory.CreateClient(), token: null, path: "/googlemaps-noauth/mcp");
        var checkIn = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(50));
        var checkOut = checkIn.AddDays(2);

        var (hotelsError, hotelsText) = await mcp.CallAsync("googlemaps-noauth_search_hotels",
            new { area = "Spokane, WA", checkIn = checkIn.ToString("yyyy-MM-dd"), checkOut = checkOut.ToString("yyyy-MM-dd"), limit = 5 });
        Assert.False(hotelsError, hotelsText);
        var hotels = JsonDocument.Parse(hotelsText).RootElement;
        output.WriteLine($"hotels: {hotels.GetProperty("checkIn")} to {hotels.GetProperty("checkOut")}; {hotels.GetProperty("note")}");
        Assert.Equal(checkIn.ToString("yyyy-MM-dd"), hotels.GetProperty("checkIn").GetString());
        Assert.Equal(checkOut.ToString("yyyy-MM-dd"), hotels.GetProperty("checkOut").GetString());
        Assert.InRange(hotels.GetProperty("hotels").GetArrayLength(), 1, 5);
        foreach (var h in hotels.GetProperty("hotels").EnumerateArray())
        {
            output.WriteLine($"  {h.GetProperty("name")}: {h.GetProperty("lowestNightlyPrice")}, {h.GetProperty("hotelClass")}, {h.GetProperty("rating")} from {h.GetProperty("reviewCount")}, {h.GetProperty("offerCount")} vendors");
            Assert.False(string.IsNullOrEmpty(h.GetProperty("lowestNightlyPrice").GetString()));
        }

        var placeId = hotels.GetProperty("hotels")[0].GetProperty("placeId").GetString();
        var (pricesError, pricesText) = await mcp.CallAsync("googlemaps-noauth_get_hotel_prices",
            new { placeId, checkIn = checkIn.ToString("yyyy-MM-dd"), checkOut = checkOut.ToString("yyyy-MM-dd") });
        Assert.False(pricesError, pricesText);
        var prices = JsonDocument.Parse(pricesText).RootElement;
        output.WriteLine($"prices: {prices.GetProperty("name")} {prices.GetProperty("checkIn")} to {prices.GetProperty("checkOut")}, {prices.GetProperty("offers").GetArrayLength()} vendors");
        foreach (var o in prices.GetProperty("offers").EnumerateArray().Take(5))
            output.WriteLine($"  {o.GetProperty("vendor")}: {o.GetProperty("nightlyPrice")} ({o.GetProperty("nightlyPriceWithTaxes")} with taxes)");
        Assert.Equal(placeId, prices.GetProperty("placeId").GetString());
        Assert.Equal(checkIn.ToString("yyyy-MM-dd"), prices.GetProperty("checkIn").GetString());
        Assert.NotEmpty(prices.GetProperty("offers").EnumerateArray());

        // Friday evening a week out: most places Google lists are open then, and every one kept must have hours.
        var dinner = DateTime.Today.AddDays(7 + ((int)DayOfWeek.Friday - (int)DateTime.Today.DayOfWeek + 7) % 7).AddHours(19);
        var (foodError, foodText) = await mcp.CallAsync("googlemaps-noauth_search_restaurants",
            new { query = "restaurants in Spokane WA", openAt = dinner.ToString("yyyy-MM-ddTHH:mm"), limit = 5 });
        Assert.False(foodError, foodText);
        var food = JsonDocument.Parse(foodText).RootElement;
        output.WriteLine($"restaurants: {food.GetProperty("note")}");
        Assert.NotEmpty(food.GetProperty("results").EnumerateArray());
        foreach (var r in food.GetProperty("results").EnumerateArray())
        {
            output.WriteLine($"  {r.GetProperty("name")}: {r.GetProperty("rating")} from {r.GetProperty("reviewCount")}");
            Assert.True(r.GetProperty("rating").GetDouble() >= 4.5);
            Assert.NotEmpty(r.GetProperty("hours").EnumerateArray());
        }

        var (nowError, nowText) = await mcp.CallAsync("googlemaps-noauth_search_restaurants", new { query = "restaurants in Spokane WA", openAt = "now", limit = 5 });
        Assert.False(nowError, nowText);
        output.WriteLine($"open now: {JsonDocument.Parse(nowText).RootElement.GetProperty("note")}");

        var (todoError, todoText) = await mcp.CallAsync("googlemaps-noauth_search_things_to_do", new { area = "Leavenworth, WA", limit = 5 });
        Assert.False(todoError, todoText);
        var todo = JsonDocument.Parse(todoText).RootElement.GetProperty("results");
        foreach (var t in todo.EnumerateArray())
            output.WriteLine($"  {t.GetProperty("name")}: {t.GetProperty("rating")}; {(t.TryGetProperty("summary", out var s) ? s.GetString() : "")}");
        Assert.InRange(todo.GetArrayLength(), 1, 5);
    }
}
