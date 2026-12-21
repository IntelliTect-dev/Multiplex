using System.ComponentModel.DataAnnotations;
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

    [McpServerTool(Name = Prefix + "search_hotels", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.SearchHotels)]
    public static Task<CallToolResult> SearchHotels(
        GoogleMapsClient maps,
        [Description(Docs.HotelArea)] string area,
        [Required, Description(Docs.CheckIn)] string? checkIn = null,
        [Required, Description(Docs.CheckOut)] string? checkOut = null,
        [Description(Docs.Limit)] int limit = 10,
        [Description(Docs.Latitude)] double? latitude = null,
        [Description(Docs.Longitude)] double? longitude = null,
        CancellationToken ct = default)
    {
        var stay = Stay(checkIn, checkOut);
        var near = Near(latitude, longitude);
        return Run(() => maps.SearchHotelsAsync(area ?? "", stay, limit, near, ct));
    }

    [McpServerTool(Name = Prefix + "get_hotel_prices", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.GetHotelPrices)]
    public static Task<CallToolResult> GetHotelPrices(
        GoogleMapsClient maps,
        [Description(Docs.HotelPlaceId)] string placeId,
        [Required, Description(Docs.CheckIn)] string? checkIn = null,
        [Required, Description(Docs.CheckOut)] string? checkOut = null,
        CancellationToken ct = default)
    {
        var stay = Stay(checkIn, checkOut);
        return Run(() => maps.GetHotelPricesAsync(placeId, stay, ct));
    }

    [McpServerTool(Name = Prefix + "search_restaurants", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.SearchRestaurants)]
    public static Task<CallToolResult> SearchRestaurants(
        GoogleMapsClient maps,
        [Description(Docs.RestaurantQuery)] string query,
        [Description(Docs.OpenAt)] string? openAt = null,
        [Description(Docs.RestaurantMinRating)] double minRating = DefaultRestaurantRating,
        [Description(Docs.Limit)] int limit = 10,
        [Description(Docs.Latitude)] double? latitude = null,
        [Description(Docs.Longitude)] double? longitude = null,
        CancellationToken ct = default)
    {
        var at = OpenAt(openAt);
        var near = Near(latitude, longitude);
        return Run(() => maps.SearchRestaurantsAsync(query ?? "", minRating, at, limit, near, ct));
    }

    [McpServerTool(Name = Prefix + "search_things_to_do", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.SearchThingsToDo)]
    public static Task<CallToolResult> SearchThingsToDo(
        GoogleMapsClient maps,
        [Description(Docs.ThingsToDoArea)] string area,
        [Description(Docs.ThingsToDoMinRating)] double? minRating = null,
        [Description(Docs.Limit)] int limit = 10,
        [Description(Docs.Latitude)] double? latitude = null,
        [Description(Docs.Longitude)] double? longitude = null,
        CancellationToken ct = default)
    {
        var near = Near(latitude, longitude);
        return Run(() => maps.SearchThingsToDoAsync(area ?? "", minRating, limit, near, ct));
    }

    /// <summary>The lowest rating a restaurant search keeps unless asked otherwise: "highly rated" (owner, 2026-12-13).</summary>
    public const double DefaultRestaurantRating = 4.5;

    internal static GoogleMapsPoint? Near(double? latitude, double? longitude) => Input(() => GoogleMapsInput.Near(latitude, longitude));

    /// <summary>A stay from the tool's text dates, checked before anything is sent.</summary>
    internal static GoogleMapsStay Stay(string? checkIn, string? checkOut) => Input(() => GoogleMapsInput.Stay(checkIn, checkOut));

    internal static GoogleMapsOpenAt? OpenAt(string? text) => Input(() => GoogleMapsInput.OpenAt(text));

    internal static DateTime? LocalTime(string? text, string name) => Input(() => GoogleMapsInput.LocalTime(text, name));

    /// <summary>A check the client makes before any request, outside <see cref="Run{T}"/>: its refusal is the tool's error.</summary>
    internal static T Input<T>(Func<T> check)
    {
        try
        {
            return check();
        }
        catch (GoogleMapsInputException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    internal static void Input(Action check) => Input(() => { check(); return 0; });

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
