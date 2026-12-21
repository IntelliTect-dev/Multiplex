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
    string? MapsUrl)
{
    /// <summary>Google's own short description of the place ("Wilderness area with many hiking trails"), when it has one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Summary { get; init; }

    /// <summary>The opening hours as numbers, to tell whether the place is open at a given time; null when Google gives none.</summary>
    [JsonIgnore]
    public IReadOnlyList<GoogleMapsOpeningDay>? OpeningDays { get; init; }
}

public sealed record GoogleMapsSearchAnswer(string Query, IReadOnlyList<GoogleMapsPlace> Results);

/// <summary>
/// A search filtered to places rated <see cref="MinRating"/> or higher (restaurants, things to do), best rated first
/// for restaurants; <see cref="Note"/> says how many of the places Google listed passed.
/// </summary>
public sealed record GoogleMapsRatedSearchAnswer(string Query, double? MinRating, IReadOnlyList<GoogleMapsPlace> Results, string Note)
{
    /// <summary>The time the results are open at, local to the place ("2027-02-05T19:00", or "now"), when one was asked for.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OpenAt { get; init; }
}

/// <summary>
/// When a restaurant must be open: <see cref="LocalTime"/> is the clock time where the place is, with no time zone;
/// null means now, where the place is.
/// </summary>
public sealed record GoogleMapsOpenAt(DateTime? LocalTime);

/// <summary>One opening, in minutes after midnight. A close at or before the open runs past midnight into the next day.</summary>
public sealed record GoogleMapsOpening(int Open, int Close);

/// <summary>
/// One day of a place's opening hours: the weekday (1 Monday to 7 Sunday), the date Google gives it for (it lists the
/// coming week, so a holiday shows its own hours), and its openings; none means closed all day.
/// </summary>
public sealed record GoogleMapsOpeningDay(int Weekday, DateOnly? Date, IReadOnlyList<GoogleMapsOpening> Openings);

/// <summary>
/// A hotel stay to price: check-in and check-out dates, always both (owner, 2026-12-13: with no dates Google picks its own,
/// and which hotels have rooms then says nothing about the stay). Google prices it for two adults, its own default.
/// </summary>
public sealed record GoogleMapsStay(DateOnly CheckIn, DateOnly CheckOut);

/// <summary>
/// One vendor's offer for a hotel stay, as Google Maps lists it: the nightly price Google shows (before taxes and
/// fees) and the nightly price with them, in the currency Google writes ("$120"), and Google's link to book it there.
/// </summary>
public sealed record GoogleMapsHotelOffer(string Vendor, string? NightlyPrice, string? NightlyPriceWithTaxes, string? BookingUrl);

/// <summary>
/// A hotel with a price for the stay: its place, Google's hotel class ("4 stars"), the lowest nightly price any vendor
/// offers, and every vendor's offer, cheapest first.
/// </summary>
public sealed record GoogleMapsHotel(
    GoogleMapsPlace Place,
    string? HotelClass,
    string? CheckIn,
    string? CheckOut,
    string? LowestNightlyPrice,
    IReadOnlyList<GoogleMapsHotelOffer> Offers);

/// <summary>A hotel in a hotel search's answer: the place's main fields, its class, lowest price and how many vendors offer it.</summary>
public sealed record GoogleMapsHotelSummary(
    string PlaceId,
    string Name,
    string? HotelClass,
    double? Rating,
    int? ReviewCount,
    string? LowestNightlyPrice,
    int OfferCount,
    string? Address,
    string? Neighborhood,
    double? Latitude,
    double? Longitude,
    string? Phone,
    string? Website,
    string? MapsUrl);

public sealed record GoogleMapsHotelSearchAnswer(
    string Query,
    string? CheckIn,
    string? CheckOut,
    IReadOnlyList<GoogleMapsHotelSummary> Hotels,
    string Note);

public sealed record GoogleMapsHotelPricesAnswer(
    string PlaceId,
    string Name,
    string? HotelClass,
    double? Rating,
    int? ReviewCount,
    string? CheckIn,
    string? CheckOut,
    string? LowestNightlyPrice,
    IReadOnlyList<GoogleMapsHotelOffer> Offers,
    string Note);

public sealed record GoogleMapsReview(string? Id, string? Author, int? Stars, string? When, DateTimeOffset? PublishedAt, string? Text);

public sealed record GoogleMapsReviewsAnswer(string PlaceId, GoogleMapsReviewSort Sort, IReadOnlyList<GoogleMapsReview> Reviews, string Note)
{
    /// <summary>Signed in only: Google's continuation for the next page of reviews, to pass back as pageToken.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextPageToken { get; init; }
}

/// <summary>
/// One page of reviews as Google sent it; <see cref="MoreExist"/> when it held a continuation for another page, which
/// is <see cref="Continuation"/>.
/// </summary>
public sealed record GoogleMapsReviewsPage(IReadOnlyList<GoogleMapsReview> Reviews, bool MoreExist)
{
    public string? Continuation { get; init; }
}

/// <summary>
/// What one load of the signed-in <c>/maps</c> page gives a later call: the page's <c>kEI</c> (the session id Maps
/// sends in its list calls), the per-action write tokens from <c>APP_OPTIONS[28]</c> (each <c>&lt;token&gt;:&lt;ms&gt;</c>), and
/// the batchexecute <c>at</c> value (<c>WIZ_global_data.SNlM0e</c>). None of them is ever baked in: each call loads the page.
/// </summary>
public sealed record GoogleMapsBootstrap(string Kei, IReadOnlyList<string?> WriteTokens, string? At)
{
    /// <summary>The write token at <c>APP_OPTIONS[28][index]</c>, or a layout-change error when the page has none there.</summary>
    public string WriteToken(int index) =>
        index < WriteTokens.Count && WriteTokens[index] is { Length: > 0 } token
            ? token
            : throw new SiteLayoutChangedException("Google Maps", $"the /maps page's write token APP_OPTIONS[28][{index}]");
}

/// <summary>
/// A saved list, as both the list of lists (<c>mas</c> <c>[29][3]</c> and <c>[30][3]</c>) and one list (<c>getlist</c>
/// <c>[0]</c>) describe it. <see cref="ListId"/> is this service's own handle: Google's id with the list's type and flags,
/// which every later call about the list must send back. It is null for one of Google's built-in lists (such as Want to
/// go) that Google gives no id yet: seen on 2026-12-09 for built-in lists holding no places (#370).
/// </summary>
public sealed record GoogleMapsSavedList(
    string? ListId,
    string Name,
    string? Description,
    int? PlaceCount,
    string? Sharing,
    bool? Owned,
    string? ShareUrl,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt);

public sealed record GoogleMapsListsAnswer(IReadOnlyList<GoogleMapsSavedList> Lists)
{
    /// <summary>When these lists were read from Google Maps (in the server's browser); later changes made here are included.</summary>
    public DateTimeOffset? AsOf { get; init; }

    /// <summary>Where the lists came from and how old they are, in words.</summary>
    public string? Note { get; init; }
}

/// <summary>
/// The person's saved lists as last read in the server's browser (#370), kept inside their encrypted session snapshot:
/// <see cref="Lists"/> and <see cref="FetchedAt"/> from the last read that worked (null when none has), and
/// <see cref="AttemptedAt"/> for the last read that did not, so a failing read is not tried again at once.
/// </summary>
public sealed record GoogleMapsListsCache(IReadOnlyList<GoogleMapsSavedList>? Lists, DateTimeOffset? FetchedAt, DateTimeOffset? AttemptedAt = null)
{
    /// <summary>The last read of either kind, the one the throttle counts from.</summary>
    public DateTimeOffset? LastAttempt => (FetchedAt, AttemptedAt) switch
    {
        ({ } f, { } a) => f > a ? f : a,
        (var f, var a) => f ?? a,
    };
}

/// <summary>A place saved in a list.</summary>
public sealed record GoogleMapsListItem(
    string? PlaceId,
    string? Name,
    string? Address,
    double? Latitude,
    double? Longitude,
    string? Note,
    DateTimeOffset? AddedAt);

/// <summary>One page (up to 500) of a list's places; <see cref="NextPageToken"/> is null on the last page.</summary>
public sealed record GoogleMapsListPage(GoogleMapsSavedList List, IReadOnlyList<GoogleMapsListItem> Places, string? NextPageToken);

/// <summary>What a list change did, in words, with the list it changed.</summary>
public sealed record GoogleMapsListChange(string Result, string ListId, string? Name = null, string? PlaceId = null);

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
