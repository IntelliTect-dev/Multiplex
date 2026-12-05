using System.Text.Json;

namespace Multiplex.Web.Services.GoogleMaps;

/// <summary>
/// Reads Google Maps' answers: positional JSON behind the <c>)]}'</c> guard (and, for the reviews RPC, inside a
/// batchexecute <c>wrb.fr</c> frame). The positions are in README.md, "Answers". A value that is missing or of the wrong
/// kind reads as null, so a shifted answer gives missing fields rather than an exception deep in a loop; an answer
/// without its guard or its main block is a <see cref="SiteLayoutChangedException"/>.
/// </summary>
public static class GoogleMapsResponses
{
    private const string Site = "Google Maps";
    private const string Guard = ")]}'";

    public static GoogleMapsSearchAnswer ParseSearch(string query, string body)
    {
        var root = Unguard(body);
        // Several places: [64][i][1]. One place: Google answers as if it were opened, at [0][1][i][14].
        var places = root.Items(64).Select(r => r.At(1)).ToList();
        if (places.Count == 0) places = [.. root.Items(0, 1).Select(r => r.At(14))];
        return new GoogleMapsSearchAnswer(query, [.. places.OfType<JsonElement>().Select(ReadPlace).OfType<GoogleMapsPlace>()]);
    }

    public static GoogleMapsPlace ParsePlace(string body) =>
        Unguard(body).At(6) is { } place && ReadPlace(place) is { } read
            ? read
            : throw new SiteNotFoundException("Google Maps has no place with that placeId.");

    public static IReadOnlyList<GoogleMapsReview> ParseReviews(string body)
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
                return [.. answer.RootElement.Items(2).Select(r => r.At(0)).OfType<JsonElement>().Select(ReadReview)];
            }
        }
        throw new SiteLayoutChangedException(Site, "the reviews (qv9Egd) frame");
    }

    public static GoogleMapsDirectionsAnswer ParseDirections(string body)
    {
        var answer = Unguard(body).At(0) ?? throw new SiteLayoutChangedException(Site, "the directions block");
        var routes = answer.Items(1).Select(ReadRoute).ToList();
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
            Hours: [.. p.Items(203, 0).Select(d => (Day: d.Str(0), Hours: d.Str(3, 0, 0)))
                .Where(d => d.Day is not null && d.Hours is not null).Select(d => new GoogleMapsHours(d.Day!, d.Hours!))],
            TimeZone: p.Str(30),
            MapsUrl: googlePlaceId is null
                ? null
                : $"https://www.google.com/maps/search/?api=1&query={Uri.EscapeDataString(name)}&query_place_id={Uri.EscapeDataString(googlePlaceId)}");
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
