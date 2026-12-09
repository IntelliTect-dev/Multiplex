using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using Docs = Multiplex.Sites.GoogleMaps.GoogleMapsDocs;

namespace Multiplex.Web.Services.GoogleMaps;

[McpServerToolType]
[McpEndpoint(GoogleMapsServiceRegistration.SignedOutSlug)]
public static class GoogleMapsTools
{
    private const string Prefix = GoogleMapsServiceRegistration.SignedOutSlug + "_";
    [McpServerTool(Name = Prefix + "search", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.Search)]
    public static Task<CallToolResult> Search(
        GoogleMapsClient maps,
        [Description(Docs.Query)] string query,
        [Description(Docs.Limit)] int limit = 10,
        [Description(Docs.Latitude)] double? latitude = null,
        [Description(Docs.Longitude)] double? longitude = null,
        CancellationToken ct = default)
    {
        if (latitude is null != longitude is null) throw new McpException("Give latitude and longitude together, or neither.");
        var near = latitude is { } lat && longitude is { } lng ? new GoogleMapsPoint(lat, lng) : null;
        return Run(() => maps.SearchAsync(query ?? "", limit, near, ct));
    }

    [McpServerTool(Name = Prefix + "get_place", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.GetPlace)]
    public static Task<CallToolResult> GetPlace(
        GoogleMapsClient maps,
        [Description(Docs.PlaceId)] string placeId,
        CancellationToken ct = default) =>
        Run(() => maps.GetPlaceAsync(placeId, ct));

    [McpServerTool(Name = Prefix + "get_reviews", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.GetReviews)]
    public static Task<CallToolResult> GetReviews(
        GoogleMapsClient maps,
        [Description(Docs.PlaceId)] string placeId,
        [Description(Docs.ReviewSort)] GoogleMapsReviewSort sort = GoogleMapsReviewSort.Relevant,
        CancellationToken ct = default) =>
        Run(() => maps.GetReviewsAsync(placeId, sort, ct));

    [McpServerTool(Name = Prefix + "get_directions", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.GetDirections)]
    public static Task<CallToolResult> GetDirections(
        GoogleMapsClient maps,
        [Description(Docs.Stops)] string[] stops,
        [Description(Docs.TravelMode)] GoogleMapsTravelMode travelMode = GoogleMapsTravelMode.Driving,
        [Description(Docs.DepartAt)] string? departAt = null,
        [Description(Docs.ArriveBy)] string? arriveBy = null,
        [Description(Docs.AvoidHighways)] bool avoidHighways = false,
        [Description(Docs.AvoidTolls)] bool avoidTolls = false,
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
