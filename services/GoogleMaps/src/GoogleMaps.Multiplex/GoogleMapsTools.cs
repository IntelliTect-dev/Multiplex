using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Multiplex.Web.Services.GoogleMaps;

[McpServerToolType]
[McpEndpoint(GoogleMapsServiceRegistration.Slug)]
public static class GoogleMapsTools
{
    [McpServerTool(Name = "googlemaps_search", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("Searches Google Maps for places (signed out) and returns each with its placeId, address, categories, star " +
                 "rating and review count, phone, website, neighborhood, coordinates, whether it is open now, opening hours " +
                 "and a Google Maps link. Put the area in the query (\"tacos in Boise ID\") or pass latitude and longitude " +
                 "to search around a point. Pass a placeId to googlemaps_get_place or googlemaps_get_reviews.")]
    public static Task<CallToolResult> Search(
        GoogleMapsClient maps,
        [Description("What to look for, as typed into Google Maps' search box, e.g. \"coffee shops in Spokane WA\".")] string query,
        [Description("How many places to return, 1 to 20. Default 10.")] int limit = 10,
        [Description("Latitude to search around; give it with longitude.")] double? latitude = null,
        [Description("Longitude to search around; give it with latitude.")] double? longitude = null,
        CancellationToken ct = default)
    {
        if (latitude is null != longitude is null) throw new McpException("Give latitude and longitude together, or neither.");
        var near = latitude is { } lat && longitude is { } lng ? new GoogleMapsPoint(lat, lng) : null;
        return Run(() => maps.SearchAsync(query ?? "", limit, near, ct));
    }

    [McpServerTool(Name = "googlemaps_get_place", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("Reads one place's details from Google Maps (signed out): name, address, categories, star rating and review " +
                 "count, phone, website, neighborhood, coordinates, open now, opening hours by day and time zone.")]
    public static Task<CallToolResult> GetPlace(
        GoogleMapsClient maps,
        [Description("The place's placeId (0x...:0x...) from googlemaps_search.")] string placeId,
        CancellationToken ct = default) =>
        Run(() => maps.GetPlaceAsync(placeId, ct));

    [McpServerTool(Name = "googlemaps_get_reviews", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("Reads a place's Google reviews (signed out): author, stars, when, and text. Signed out, Google gives only " +
                 "the first few reviews in each order and no further pages; ask with another sort for others.")]
    public static Task<CallToolResult> GetReviews(
        GoogleMapsClient maps,
        [Description("The place's placeId (0x...:0x...) from googlemaps_search.")] string placeId,
        [Description("relevant (default), newest, highest or lowest.")] GoogleMapsReviewSort sort = GoogleMapsReviewSort.Relevant,
        CancellationToken ct = default) =>
        Run(() => maps.GetReviewsAsync(placeId, sort, ct));

    [McpServerTool(Name = "googlemaps_get_directions", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("Gets directions from Google Maps (signed out) through 2 to 25 stops in order: each route's distance and " +
                 "duration (in metres and seconds, and as Google writes them), duration in traffic and its range when " +
                 "driving, departure and arrival times for transit, and each leg between stops. Google gives alternative " +
                 "routes only for two stops. shareUrl is a google.com/maps/dir link that opens the same route.")]
    public static Task<CallToolResult> GetDirections(
        GoogleMapsClient maps,
        [Description("Places or addresses in travel order: the start, any stops, then the destination.")] string[] stops,
        [Description("driving (default), walking, bicycling or transit.")] GoogleMapsTravelMode travelMode = GoogleMapsTravelMode.Driving,
        [Description("Leave at this local time where the trip starts, e.g. 2026-12-07T09:00 (no time zone).")] string? departAt = null,
        [Description("Arrive by this local time where the trip ends, e.g. 2026-12-07T17:30 (no time zone).")] string? arriveBy = null,
        [Description("Avoid highways.")] bool avoidHighways = false,
        [Description("Avoid tolls.")] bool avoidTolls = false,
        CancellationToken ct = default) =>
        Run(() => maps.GetDirectionsAsync(new GoogleMapsDirectionsRequest(stops ?? [], travelMode,
            LocalTime(departAt, nameof(departAt)), LocalTime(arriveBy, nameof(arriveBy)), avoidHighways, avoidTolls), ct));

    internal static DateTime? LocalTime(string? text, string name)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string[] formats = ["yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm"];
        return DateTime.TryParseExact(text.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            ? at
            : throw new McpException(
                $"{name} '{text}' is not a local date and time: give a local time with no time zone, such as 2026-12-07T09:00, the clock time where the trip {(name == "arriveBy" ? "ends" : "starts")}.");
    }

    internal static async Task<CallToolResult> Run<T>(Func<Task<T>> call)
    {
        try
        {
            var answer = await call().ConfigureAwait(false);
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = JsonSerializer.Serialize(answer, GoogleMapsJson.Options) }],
            };
        }
        catch (SiteException ex)
        {
            throw new McpException(ex.Message);
        }
    }
}
