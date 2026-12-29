using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Multiplex.Sites.Delta.Booking;

/// <summary>One flight in a Google Flights "Book with Delta" link: <c>trip:class:from:to:carrier:flight:MON:DD:YYYY:hhA</c>.</summary>
public sealed record HandoffSegment(int Trip, string BookingClass, string From, string To, string Carrier, string FlightNumber, DateOnly Date, string DepartsHour);

/// <summary>A checked "Book with Delta" link, rebuilt from its known parameters alone.</summary>
public sealed record HandoffLink(Uri Address, IReadOnlyList<HandoffSegment> Segments, decimal Price, string Currency, int Passengers, string TripType);

/// <summary>One flight Delta priced for the link.</summary>
public sealed record HandoffFlight(string Flight, string? OperatedBy, string? Origin, string? Destination, string? Departs, string? Arrives,
    int Stops, string? BookingClass, string? Brand, string? Aircraft);

/// <summary>One direction of the itinerary Delta priced.</summary>
public sealed record HandoffTrip(string? Origin, string? Destination, string? Departs, string? Arrives, IReadOnlyList<HandoffFlight> Flights);

/// <summary>An amount of money in one currency.</summary>
public sealed record HandoffMoney(decimal Amount, string? Currency);

/// <summary>What Delta will sell for the link: its itinerary, fare rules and price. Nothing is booked.</summary>
public sealed record HandoffOffer(IReadOnlyList<HandoffTrip> Trips, IReadOnlyList<string> FareBasis, bool? Refundable, bool? Changeable, int? SeatsLeft,
    HandoffMoney? Price, HandoffMoney? TotalDue, HandoffMoney? BaseFare, HandoffMoney? Taxes);

/// <summary>Delta's answer for a hand-off link was not an offer.</summary>
public sealed class DeltaHandoffException(string message) : DeltaException(message);

/// <summary>
/// Google Flights' hand-off to Delta (#516, recording S3): the link Google sends the browser to, Delta's deep-link answer
/// (<c>POST www.delta.com/shop/deeplink</c>) and its trip total (<c>POST www.delta.com/checkout/tripTotalForAllPax</c>).
/// </summary>
public static partial class DeltaHandoff
{
    public const string Host = "www.delta.com";
    public static readonly Uri Search = new("https://www.delta.com/flight-search/search");

    public const string NotALink =
        "Give the delta.com link that Google Flights' \"Book with Delta\" button opens: it starts with https://www.delta.com/flight-search/search " +
        "and lists each flight. Copy it from the browser's address bar after the click.";

    // The parameters Google sends, each with the form it must have; nothing else is passed to Delta.
    private static readonly (string Name, Regex Form, bool Required)[] Parameters =
    [
        ("cabin", CabinForm(), true),
        ("paxCount", new Regex(@"^[1-9]\z"), true),
        ("price", new Regex(@"^[0-9]{1,6}(\.[0-9]{1,2})?\z"), true),
        ("tripType", new Regex(@"^[A-Za-z]{1,20}\z"), true),
        ("exitCountry", new Regex(@"^[A-Z]{2}\z"), false),
        ("currencyCd", new Regex(@"^[A-Z]{3}\z"), true),
        ("fareBasis", new Regex(@"^[A-Z0-9]{1,15}(:[A-Z0-9]{1,15}){0,7}\z"), true),
        ("vendorRedirectFlag", new Regex(@"^(true|false)\z"), false),
        ("vendorID", new Regex(@"^[A-Za-z]{1,20}\z"), false),
    ];

    [GeneratedRegex(@"^[A-Z0-9]{1,4}\z")]
    private static partial Regex CabinForm();

    [GeneratedRegex(@"^(?<trip>[0-9]):(?<class>[A-Z]):(?<from>[A-Z]{3}):(?<to>[A-Z]{3}):(?<carrier>[A-Z0-9]{2}):(?<flight>[0-9]{1,4}):(?<mon>[A-Z]{3}):(?<day>[0-9]{2}):(?<year>[0-9]{4}):(?<hour>[0-9]{2}[AP])\z")]
    private static partial Regex SegmentForm();

    [GeneratedRegex(@"^[A-Za-z0-9-]{1,64}\z")]
    private static partial Regex CampaignForm();

    /// <summary>Checks a "Book with Delta" link and rebuilds it from its known parameters; throws <see cref="ArgumentException"/> otherwise.</summary>
    public static HandoffLink Link(string? link)
    {
        if (!Uri.TryCreate(link?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !uri.Host.Equals(Host, StringComparison.OrdinalIgnoreCase) || uri.UserInfo.Length > 0 || !uri.IsDefaultPort
            || uri.AbsolutePath.TrimEnd('/').ToLowerInvariant() is not ("/flight-search/search" or "/flightsearch/search"))
            throw new ArgumentException(NotALink);
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        var kept = new List<KeyValuePair<string, string>>();
        foreach (var (name, form, required) in Parameters)
        {
            var value = query[name];
            if (value is null)
            {
                if (required) throw new ArgumentException($"The link has no {name}. {NotALink}");
                continue;
            }
            if (!form.IsMatch(value)) throw new ArgumentException($"The link's {name} is not in Delta's form. {NotALink}");
            kept.Add(new(name, value));
        }
        if (query["numOfSegments"] is not { Length: 1 } segmentCount || segmentCount[0] is < '1' or > '8')
            throw new ArgumentException($"The link has no flights. {NotALink}");
        var count = segmentCount[0] - '0';
        var segments = new List<HandoffSegment>();
        for (var i = 0; i < count; i++)
        {
            var match = SegmentForm().Match(query[$"itinSegment[{i}]"] ?? "");
            if (!match.Success
                || !DateOnly.TryParseExact($"{match.Groups["day"].Value} {match.Groups["mon"].Value} {match.Groups["year"].Value}", "dd MMM yyyy",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                throw new ArgumentException($"The link's flight {i + 1} is not in Delta's form. {NotALink}");
            segments.Add(new HandoffSegment(int.Parse(match.Groups["trip"].Value, CultureInfo.InvariantCulture), match.Groups["class"].Value,
                match.Groups["from"].Value, match.Groups["to"].Value, match.Groups["carrier"].Value, match.Groups["flight"].Value, date,
                match.Groups["hour"].Value));
            kept.Add(new($"itinSegment[{i}]", match.Value));
        }
        kept.Add(new("numOfSegments", count.ToString(CultureInfo.InvariantCulture)));
        if (query["mkcpgn"] is { } campaign && CampaignForm().IsMatch(campaign)) kept.Add(new("mkcpgn", campaign));

        var address = new Uri(Search + "?" + string.Join("&", kept.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}")));
        return new HandoffLink(address, segments, decimal.Parse(query["price"]!, CultureInfo.InvariantCulture), query["currencyCd"]!,
            int.Parse(query["paxCount"]!, CultureInfo.InvariantCulture), query["tripType"]!);
    }

    /// <summary>Delta's offer for the link, from its deep-link answer and, when the trip summary loaded, its trip total.</summary>
    public static HandoffOffer Offer(JsonElement deeplink, JsonElement? total)
    {
        if (deeplink.ValueKind != JsonValueKind.Object || !deeplink.TryGetProperty("selectedItinerary", out var itinerary)
            || itinerary.ValueKind != JsonValueKind.Object)
            throw new DeltaHandoffException(
                "Delta could not price this itinerary: the fare in the link may be gone. Search again on Google Flights for a fresh link.");
        var fare = Items(itinerary, "fare").FirstOrDefault();
        var brands = Items(fare, "brandByFlightLeg")
            .Where(b => Int(b, "flightSegmentId") is not null)
            .GroupBy(b => Int(b, "flightSegmentId")!.Value)
            .ToDictionary(g => g.Key, g => Text(g.First(), "brandName"));
        var trips = Items(itinerary, "trip").Select(t => new HandoffTrip(
            Text(t, "originAirportCode"), Text(t, "destAirportCode"), Text(t, "schedDepartLocalTs"), Text(t, "schedArrivalLocalTs"),
            Items(t, "flightSegment").Select(s => new HandoffFlight(
                $"{Text(Obj(s, "marketingCarrier"), "code")}{Text(s, "marketingFlightNum")}",
                Text(Obj(s, "operatingCarrier"), "code") == Text(Obj(s, "marketingCarrier"), "code") ? null : Text(Obj(s, "operatingCarrier"), "name"),
                Text(s, "originAirportCode"), Text(s, "destAirportCode"), Text(s, "schedDepartLocalTs"), Text(s, "schedArrivalLocalTs"),
                Int(s, "stopCount") ?? 0, Text(s, "marketingCos"),
                Int(s, "id") is { } id && brands.TryGetValue(id, out var brand) ? brand : null,
                Text(Obj(Items(s, "flightLeg").FirstOrDefault(), "aircraft"), "fleetName"))).ToList())).ToList();
        if (trips.Count == 0 || trips.Any(t => t.Flights.Count == 0))
            throw new DeltaHandoffException("Delta's answer for this link had no flights; try a fresh link from Google Flights.");
        var fareBasis = Items(fare, "fareRestrictionByFlightSeg")
            .SelectMany(r => Items(r, "fareBasisCode")).Select(c => c.GetString()).OfType<string>().Distinct().ToList();
        var due = total is { ValueKind: JsonValueKind.Object } t2 ? t2 : default;
        return new HandoffOffer(trips, fareBasis, Bool(fare, "refundable"), Bool(fare, "changeable"), Int(fare, "seatsAvailableCount"),
            Money(Obj(fare, "totalPrice")), Money(Obj(due, "totalAmountDue")), Money(Obj(due, "subTotalWithoutTax")),
            Money(Obj(Obj(due, "taxTotalsAndLineItems"), "totalTaxAndFees")));
    }

    private static HandoffMoney? Money(JsonElement price) =>
        Obj(price, "currency") is { ValueKind: JsonValueKind.Object } c && c.TryGetProperty("amount", out var a) && a.ValueKind == JsonValueKind.Number
            ? new HandoffMoney(a.GetDecimal(), Text(c, "code"))
            : null;

    private static JsonElement Obj(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : default;

    private static IEnumerable<JsonElement> Items(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray()
            : [];

    private static string? Text(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? Int(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)
            ? i
            : null;

    private static bool? Bool(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;
}
