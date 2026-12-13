using System.Globalization;
using System.Text.Json;

namespace Multiplex.Web.Services.GoogleMaps;

/// <summary>
/// Reads Google Maps' answers: positional JSON behind the <c>)]}'</c> guard (and, for the reviews RPC, inside a
/// batchexecute <c>wrb.fr</c> frame). The positions are in README.md, "Answers". A value that is missing or of the wrong
/// kind reads as null, so a shifted answer gives missing fields rather than an exception deep in a loop; an answer
/// without its guard or its main block is a <see cref="SiteLayoutChangedException"/>.
/// </summary>
public static partial class GoogleMapsResponses
{
    private const string Site = "Google Maps";
    private const string Guard = ")]}'";

    /// <summary>The fewest entries a search answer has: the list of places sits at [64].</summary>
    private const int SearchLength = 65;

    /// <summary>The fewest entries a place answer has: the place sits at [6].</summary>
    private const int PlaceLength = 7;

    public static GoogleMapsSearchAnswer ParseSearch(string query, string body)
    {
        var root = Unguard(body);
        // An answer that found nothing still has its blocks; one without them is a different answer.
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() < SearchLength || root.At(0) is not { ValueKind: JsonValueKind.Array })
            throw new SiteLayoutChangedException(Site, "the search answer's blocks");
        return new GoogleMapsSearchAnswer(query, [.. SearchPlaces(root).Select(ReadPlace).OfType<GoogleMapsPlace>()]);
    }

    /// <summary>
    /// A hotel search's answer: every place it lists, each with its hotel block (<c>[35]</c>) read: the stay's dates
    /// (<c>[0]</c>, <c>[1]</c>), the hotel class (<c>[6]</c>), the lowest nightly price (<c>[9]</c>) and each vendor's
    /// offer (<c>[44]</c>), cheapest first. A place with no price (no hotel block, or no offer for the dates) has a null
    /// <see cref="GoogleMapsHotel.LowestNightlyPrice"/> and no offers: the caller decides what to do with it.
    /// </summary>
    public static IReadOnlyList<GoogleMapsHotel> ParseHotelSearch(string body)
    {
        var root = Unguard(body);
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() < SearchLength || root.At(0) is not { ValueKind: JsonValueKind.Array })
            throw new SiteLayoutChangedException(Site, "the hotel search answer's blocks");
        return [.. SearchPlaces(root).Select(p => ReadPlace(p) is { } place ? ReadHotel(place, p.At(35)) : null).OfType<GoogleMapsHotel>()];
    }

    /// <summary>The places a search lists. Several: <c>[64][i][1]</c>. One: Google answers as if it were opened, at <c>[0][1][i][14]</c>.</summary>
    private static List<JsonElement> SearchPlaces(JsonElement root)
    {
        var places = root.Items(64).Select(r => r.At(1)).ToList();
        if (places.Count == 0) places = [.. root.Items(0, 1).Select(r => r.At(14))];
        return [.. places.OfType<JsonElement>()];
    }

    private static GoogleMapsHotel ReadHotel(GoogleMapsPlace place, JsonElement? h)
    {
        // An offer: [0] the vendor, [1] the nightly price with taxes and fees, [2] the nightly price Google shows, [5][0]
        // Google's link to book it.
        var offers = h.Items(44)
            .Select(o => o.Str(0) is { Length: > 0 } vendor ? new GoogleMapsHotelOffer(vendor, o.Str(2), o.Str(1), BookingUrl(o.Str(5, 0))) : null)
            .OfType<GoogleMapsHotelOffer>()
            .Where(o => o.NightlyPrice is not null || o.NightlyPriceWithTaxes is not null)
            .OrderBy(o => Amount(o.NightlyPrice ?? o.NightlyPriceWithTaxes) ?? decimal.MaxValue)
            .ToList();
        var lowest = h.Str(9) ?? offers.Select(o => o.NightlyPrice).FirstOrDefault(p => p is not null);
        return new GoogleMapsHotel(place, h.Str(6), h.Str(0), h.Str(1), lowest, offers);
    }

    /// <summary>Google's booking link made absolute on www.google.com when it is relative; anything but https reads as missing.</summary>
    private static string? BookingUrl(string? link) =>
        link is not null && Uri.TryCreate(new Uri("https://www.google.com/"), link, out var url) && url.Scheme == Uri.UriSchemeHttps
            ? url.AbsoluteUri
            : null;

    /// <summary>The number in a price as Google writes it ("$1,234", "€95"), for ordering; null when it holds none.</summary>
    internal static decimal? Amount(string? price)
    {
        if (price is null) return null;
        var digits = new string([.. price.Where(c => char.IsAsciiDigit(c) || c == '.')]);
        return decimal.TryParse(digits, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var amount)
            ? amount
            : null;
    }

    public static GoogleMapsPlace ParsePlace(string body)
    {
        var root = Unguard(body);
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() < PlaceLength)
            throw new SiteLayoutChangedException(Site, "the place answer's blocks");
        return root.At(6) is { } place && ReadPlace(place) is { } read
            ? read
            : throw new SiteNotFoundException("Google Maps has no place with that placeId.");
    }

    public static GoogleMapsReviewsPage ParseReviews(string body)
    {
        if (!body.StartsWith(Guard, StringComparison.Ordinal)) throw new SiteLayoutChangedException(Site, "the reviews answer's )]}' guard");
        foreach (var line in body.Split('\n'))
        {
            if (!line.StartsWith("[[", StringComparison.Ordinal)) continue;
            using var frames = Parse(line, "the reviews answer's frame");
            foreach (var frame in frames.RootElement.EnumerateArray())
            {
                if (frame.Str(0) != "wrb.fr" || frame.Str(1) != "qv9Egd" || frame.Str(2) is not { } payload) continue;
                using var answer = Parse(payload, "the reviews payload");
                // [1] is the continuation for the next page (a non-empty string when there is one), [2] the reviews.
                if (answer.RootElement is not { ValueKind: JsonValueKind.Array } page || page.GetArrayLength() < 3)
                    throw new SiteLayoutChangedException(Site, "the reviews payload");
                var continuation = page.Str(1) is { Length: > 0 } c ? c : null;
                return new GoogleMapsReviewsPage(
                    [.. page.Items(2).Select(r => r.At(0)).OfType<JsonElement>().Select(ReadReview)],
                    MoreExist: continuation is not null)
                { Continuation = continuation };
            }
        }
        throw new SiteLayoutChangedException(Site, "the reviews (qv9Egd) frame");
    }

    public static GoogleMapsDirectionsAnswer ParseDirections(string body)
    {
        var answer = Unguard(body).At(0) ?? throw new SiteLayoutChangedException(Site, "the directions block");
        var routes = answer.Items(1).Select(ReadRoute).ToList();
        // No routes with a status ([3]: 0 found, 4 none) is Google's "no route"; without one, the answer has changed.
        if (routes.Count == 0 && answer.Int(3) is null) throw new SiteLayoutChangedException(Site, "the directions status");
        if (routes.Count == 0)
            throw new SiteNotFoundException("Google Maps found no route through those stops with these options. Check the stops, or try another travel mode or fewer avoids.");

        var stops = answer.Items(0).Select(w => w.At(0, 0)).OfType<JsonElement>()
            .Select(s => new GoogleMapsStop(s.Str(0), s.Str(1), s.Double(2, 2), s.Double(2, 3))).ToList();
        var path = answer.Str(11);
        return new GoogleMapsDirectionsAnswer(stops, routes, path is null ? null : "https://www.google.com/maps" + path);
    }

    private static GoogleMapsPlace? ReadPlace(JsonElement p)
    {
        if (p.Str(10) is not { } id || p.Str(11) is not { } name) return null;
        var googlePlaceId = p.Str(78);
        return new GoogleMapsPlace(
            PlaceId: id,
            Name: name,
            Address: p.Str(39) ?? string.Join(", ", p.Items(2).Select(a => a.ValueKind == JsonValueKind.String ? a.GetString() : null).OfType<string>()),
            Categories: [.. p.Items(13).Where(c => c.ValueKind == JsonValueKind.String).Select(c => c.GetString()!)],
            Rating: p.Double(4, 7),
            ReviewCount: p.Int(4, 8),
            Phone: p.Str(178, 0, 0),
            Website: p.Str(7, 0),
            Neighborhood: p.Str(14),
            Latitude: p.Double(9, 2),
            Longitude: p.Double(9, 3),
            OpenNow: p.Str(203, 1, 4, 0),
            // [3] lists the day's openings ("8 AM–11 AM", "12–2 PM"), or one "Closed".
            Hours: [.. p.Items(203, 0).Select(d => (Day: d.Str(0), Hours: string.Join(", ", d.Items(3).Select(i => i.Str(0)).OfType<string>())))
                .Where(d => d.Day is not null && d.Hours.Length > 0).Select(d => new GoogleMapsHours(d.Day!, d.Hours))],
            TimeZone: p.Str(30),
            MapsUrl: googlePlaceId is null
                ? null
                : $"https://www.google.com/maps/search/?api=1&query={Uri.EscapeDataString(name)}&query_place_id={Uri.EscapeDataString(googlePlaceId)}")
        {
            // [32][1][1] the longer description, [32][0][1] the one-line one.
            Summary = p.Str(32, 1, 1) ?? p.Str(32, 0, 1),
            OpeningDays = ReadOpeningDays(p),
        };
    }

    /// <summary>
    /// [203][0][i] is one day: [1] the weekday (1 Monday to 7 Sunday), [2] its date (year, month, day), and [3] its openings,
    /// each [0] the text ("4–9 PM", "Closed") and [1] the open and close as [hour, minute], a missing number being 0
    /// ("12 AM" is []). Null when Google gives no hours, or a day it cannot be read from (unknown is not closed).
    /// </summary>
    internal static IReadOnlyList<GoogleMapsOpeningDay>? ReadOpeningDays(JsonElement p)
    {
        var days = new List<GoogleMapsOpeningDay>();
        foreach (var d in p.Items(203, 0))
        {
            if (d.Int(1) is not { } weekday || weekday is < 1 or > 7) return null;
            DateOnly? date = d.Int(2, 0) is { } y && d.Int(2, 1) is { } m && d.Int(2, 2) is { } day && DateOnly.TryParseExact(
                $"{y:0000}-{m:00}-{day:00}", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
            var openings = new List<GoogleMapsOpening>();
            // A day with nothing listed is not known to be closed: only "Closed" says so.
            if (!d.Items(3).Any()) return null;
            foreach (var o in d.Items(3))
            {
                var text = o.Str(0);
                if (text == "Closed") continue;
                if (text == "Open 24 hours") { openings.Add(new GoogleMapsOpening(0, 24 * 60)); continue; }
                if (o.At(1, 0) is not { ValueKind: JsonValueKind.Array } open || o.At(1, 1) is not { ValueKind: JsonValueKind.Array } close) return null;
                openings.Add(new GoogleMapsOpening(Minutes(open), Minutes(close)));
            }
            days.Add(new GoogleMapsOpeningDay(weekday, date, openings));
        }
        return days.Count == 0 ? null : days;

        static int Minutes(JsonElement t) => (t.Int(0) ?? 0) * 60 + (t.Int(1) ?? 0);
    }

    private static GoogleMapsReview ReadReview(JsonElement r) => new(
        Id: r.Str(0),
        Author: r.Str(1, 4, 5, 0),
        Stars: r.Int(2, 0, 0),
        When: r.Str(1, 6),
        // Microseconds since the epoch.
        PublishedAt: r.At(1, 2) is { ValueKind: JsonValueKind.Number } us && us.TryGetInt64(out var micro)
            ? DateTimeOffset.FromUnixTimeMilliseconds(micro / 1000)
            : null,
        Text: r.Str(2, 15, 0, 0));

    private static GoogleMapsRoute ReadRoute(JsonElement route)
    {
        var r = route.At(0);
        return new GoogleMapsRoute(
            TravelMode: r.Int(0) is { } mode && Enum.IsDefined((GoogleMapsTravelMode)mode)
                ? JsonNamingPolicy.CamelCase.ConvertName(((GoogleMapsTravelMode)mode).ToString())
                : null,
            Via: r.Str(1),
            DistanceMeters: r.Int(2, 0),
            Distance: r.Str(2, 1),
            DurationSeconds: r.Int(3, 0),
            Duration: r.Str(3, 1),
            DurationInTrafficSeconds: r.Int(10, 0, 0),
            DurationRange: r.Str(10, 4, 2),
            DepartureTime: r.Str(5, 0, 2),
            ArrivalTime: r.Str(5, 1, 2),
            Legs: [.. route.Items(1).Select(l => l.At(0)).OfType<JsonElement>().Where(l => l.At(2) is not null)
                .Select(l => new GoogleMapsLeg(l.Int(2, 0), l.Str(2, 1), l.Int(3, 0), l.Str(3, 1)))]);
    }

    private static JsonElement Unguard(string body)
    {
        if (!body.StartsWith(Guard, StringComparison.Ordinal)) throw new SiteLayoutChangedException(Site, "the answer's )]}' guard");
        // The documents are small enough to keep; a JsonElement outliving its document needs Clone.
        using var document = Parse(body[Guard.Length..], "the answer's JSON");
        return document.RootElement.Clone();
    }

    private static JsonDocument Parse(string json, string what)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            throw new SiteLayoutChangedException(Site, what);
        }
    }
}

/// <summary>Safe reads from Google's positional arrays: a missing index, a null or the wrong kind reads as null.</summary>
internal static class Positional
{
    public static JsonElement? At(this JsonElement element, params ReadOnlySpan<int> path)
    {
        var current = element;
        foreach (var index in path)
        {
            if (current.ValueKind != JsonValueKind.Array || index < 0 || index >= current.GetArrayLength()) return null;
            current = current[index];
        }
        return current.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : current;
    }

    public static JsonElement? At(this JsonElement? element, params ReadOnlySpan<int> path) => element is { } e ? e.At(path) : null;

    /// <summary>A string, with the narrow and thin spaces Google writes in times ("5:02&#x202F;PM") made plain spaces.</summary>
    public static string? Str(this JsonElement element, params ReadOnlySpan<int> path) =>
        element.At(path) is { ValueKind: JsonValueKind.String } s
            ? s.GetString()!.Replace(' ', ' ').Replace(' ', ' ').Replace(' ', ' ')
            : null;

    public static string? Str(this JsonElement? element, params ReadOnlySpan<int> path) => element is { } e ? e.Str(path) : null;

    public static int? Int(this JsonElement element, params ReadOnlySpan<int> path) =>
        element.At(path) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var v) ? v : null;

    public static int? Int(this JsonElement? element, params ReadOnlySpan<int> path) => element is { } e ? e.Int(path) : null;

    public static double? Double(this JsonElement element, params ReadOnlySpan<int> path) =>
        element.At(path) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : null;

    public static IEnumerable<JsonElement> Items(this JsonElement element, params ReadOnlySpan<int> path) =>
        element.At(path) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    public static IEnumerable<JsonElement> Items(this JsonElement? element, params ReadOnlySpan<int> path) =>
        element is { } e ? e.Items(path) : [];
}
