using System.Text.Json;
using System.Text.Json.Serialization;

namespace Multiplex.Web.Services.GoogleMaps;

/// <summary>How to travel, as Google Maps' directions name it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GoogleMapsTravelMode>))]
public enum GoogleMapsTravelMode
{
    [JsonStringEnumMemberName("driving")] Driving = 0,
    [JsonStringEnumMemberName("bicycling")] Bicycling = 1,
    [JsonStringEnumMemberName("walking")] Walking = 2,
    [JsonStringEnumMemberName("transit")] Transit = 3,
}

/// <summary>The order of a place's reviews, as Google Maps' "Sort" menu names it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GoogleMapsReviewSort>))]
public enum GoogleMapsReviewSort
{
    [JsonStringEnumMemberName("relevant")] Relevant = 1,
    [JsonStringEnumMemberName("newest")] Newest = 2,
    [JsonStringEnumMemberName("highest")] Highest = 3,
    [JsonStringEnumMemberName("lowest")] Lowest = 4,
}

public sealed record GoogleMapsPoint(double Latitude, double Longitude);

/// <summary>
/// A route to ask for. <paramref name="DepartAt"/> and <paramref name="ArriveBy"/> are clock times where the trip
/// starts and ends, with no time zone: Google reads them as local time there.
/// </summary>
public sealed record GoogleMapsDirectionsRequest(
    IReadOnlyList<string> Stops,
    GoogleMapsTravelMode Mode = GoogleMapsTravelMode.Driving,
    DateTime? DepartAt = null,
    DateTime? ArriveBy = null,
    bool AvoidHighways = false,
    bool AvoidTolls = false);

public sealed record GoogleMapsHours(string Day, string Hours);

public sealed record GoogleMapsPlace(
    string PlaceId,
    string Name,
    string? Address,
    IReadOnlyList<string> Categories,
    double? Rating,
    int? ReviewCount,
    string? Phone,
    string? Website,
    string? Neighborhood,
    double? Latitude,
    double? Longitude,
    string? OpenNow,
    IReadOnlyList<GoogleMapsHours> Hours,
    string? TimeZone,
    string? MapsUrl);

public sealed record GoogleMapsSearchAnswer(string Query, IReadOnlyList<GoogleMapsPlace> Results);

public sealed record GoogleMapsReview(string? Id, string? Author, int? Stars, string? When, DateTimeOffset? PublishedAt, string? Text);

/// <summary>One page of reviews as Google sent it; <see cref="MoreExist"/> when it held a continuation for another page.</summary>
public sealed record GoogleMapsReviewsPage(IReadOnlyList<GoogleMapsReview> Reviews, bool MoreExist);

public sealed record GoogleMapsReviewsAnswer(string PlaceId, GoogleMapsReviewSort Sort, IReadOnlyList<GoogleMapsReview> Reviews, string Note);

public sealed record GoogleMapsStop(string? Name, string? PlaceId, double? Latitude, double? Longitude);

public sealed record GoogleMapsLeg(int? DistanceMeters, string? Distance, int? DurationSeconds, string? Duration);

public sealed record GoogleMapsRoute(
    string? TravelMode,
    string? Via,
    int? DistanceMeters,
    string? Distance,
    int? DurationSeconds,
    string? Duration,
    int? DurationInTrafficSeconds,
    string? DurationRange,
    string? DepartureTime,
    string? ArrivalTime,
    IReadOnlyList<GoogleMapsLeg> Legs);

public sealed record GoogleMapsDirectionsAnswer(IReadOnlyList<GoogleMapsStop> Stops, IReadOnlyList<GoogleMapsRoute> Routes, string? ShareUrl);

internal static class GoogleMapsJson
{
    /// <summary>How answers are written: camelCase names, nulls kept so a missing value is visible.</summary>
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
