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
}
