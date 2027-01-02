using System.Text.Json;

namespace Multiplex.Sites.Delta.Trips;

/// <summary>One Delta booking, as Delta's My Trips page shows it (#512).</summary>
/// <param name="Confirmation">The six-character confirmation number (record locator).</param>
/// <param name="TripType">Delta's trip type, such as <c>ROUND_TRIP</c> or <c>ONE_WAY</c>.</param>
/// <param name="Ticketed">Whether the booking is ticketed.</param>
/// <param name="BookedOn">When the booking was made, as Delta writes it.</param>
public sealed record TripBooking(
    string Confirmation,
    string? TripType,
    bool? Ticketed,
    string? BookedOn,
    IReadOnlyList<TripPart> Trips,
    IReadOnlyList<TripPassenger> Passengers);

/// <summary>One direction of a booking: the way out, or the way back.</summary>
/// <param name="Departs">The first flight's scheduled departure, local time.</param>
/// <param name="Arrives">The last flight's scheduled arrival, local time.</param>
public sealed record TripPart(string Origin, string Destination, string? Departs, string? Arrives, IReadOnlyList<TripFlight> Flights);

/// <summary>One flight (Delta's segment); a through flight with a stop is one flight of two or more legs.</summary>
/// <param name="Flight">The marketing airline's code and flight number, such as <c>DL197</c>.</param>
/// <param name="OperatedBy">The operating airline's name, when another airline flies it.</param>
/// <param name="Stops">Airports a through flight stops at without changing flight number.</param>
/// <param name="FareBasis">The fare basis code; its first letter is the booking class.</param>
public sealed record TripFlight(
    int SegmentId,
    string Flight,
    string? OperatedBy,
    string Origin,
    string Destination,
    string? Departs,
    string? Arrives,
    IReadOnlyList<string> Stops,
    string? Cabin,
    string? FareBasis,
    string? Aircraft,
    string? Status,
    string? DepartureTerminal,
    string? ArrivalTerminal);

/// <summary>One traveller on a booking.</summary>
/// <param name="CheckIn">Delta's check-in status for the first trip, such as <c>NOT_CHECKED_IN</c>.</param>
public sealed record TripPassenger(string FirstName, string LastName, IReadOnlyList<string> Tickets, IReadOnlyList<TripSeat> Seats, string? CheckIn);

/// <summary>A traveller's seat on one leg of a flight.</summary>
/// <param name="From">The airport the leg leaves from.</param>
public sealed record TripSeat(string Flight, string From, string Seat);

/// <summary>One upcoming trip in a signed-in member's list.</summary>
public sealed record TripSummary(string Confirmation, string? Origin, string? Departs);

/// <summary>Delta's trip service answered with an error.</summary>
public sealed class DeltaTripException(string message) : DeltaException(message);

/// <summary>
/// Reads the answers of Delta's trip service (<c>mytrips-api.delta.com/v1/mytrips/travelreservations</c>), the call
/// Delta's My Trips pages make. One answer is either a booking found by confirmation number and name, or (signed in)
/// the member's list of upcoming trips (<c>using: LOYALTYNUM</c>). See docs/protocol.md.
/// </summary>
public static class DeltaTrips
{
    /// <summary>A confirmation number cleaned up: six letters or digits, upper case; throws for anything else.</summary>
    public static string Confirmation(string value)
    {
        var code = new string((value ?? "").Where(c => !char.IsWhiteSpace(c)).ToArray()).ToUpperInvariant();
        return code.Length == 6 && code.All(char.IsAsciiLetterOrDigit)
            ? code
            : throw new ArgumentException("A Delta confirmation number is six letters or digits, such as ABC123.", nameof(value));
    }

    /// <summary>Whether the answer is the signed-in member's list of trips, not one booking.</summary>
    public static bool IsList(JsonElement root) =>
        root.TryGetProperty("travelReservationRequest", out var request)
        && Text(request, "using") is "LOYALTYNUM";

    /// <summary>The bookings in an answer to a lookup by confirmation number; empty when Delta found none.</summary>
    public static IReadOnlyList<TripBooking> ParseBookings(JsonElement root) =>
        Reservations(root).Select(Booking).ToList();

    /// <summary>The upcoming trips in the signed-in member's list.</summary>
    public static IReadOnlyList<TripSummary> ParseList(JsonElement root) =>
        Reservations(root).Select(r =>
        {
            var first = Items(r, "trips").FirstOrDefault();
            var origin = first.ValueKind == JsonValueKind.Object && first.TryGetProperty("transportOrigin", out var o) ? o : default;
            return new TripSummary(ConfirmationOf(r), Station(origin), Text(origin, "scheduledDepartureLocalDateTime"));
        }).ToList();

    private static IEnumerable<JsonElement> Reservations(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new DeltaTripException("Delta's trip service answered in an unexpected shape.");
        if (Items(root, "errors").FirstOrDefault() is { ValueKind: JsonValueKind.Object } error)
        {
            var code = Text(error, "code") is { Length: > 0 } c ? $" (Delta's code {c})" : "";
            throw new DeltaTripException($"Delta could not show the trip: {(Text(error, "message") ?? "no reason given").TrimEnd('.')}{code}.");
        }
        if (!root.TryGetProperty("travelReservations", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new DeltaTripException("Delta's trip service answered in an unexpected shape; try again later.");
        return list.EnumerateArray();
    }

    private static TripBooking Booking(JsonElement r)
    {
        var reservation = r.TryGetProperty("reservation", out var res) ? res : default;
        // Seats are keyed by segment and leg: Delta may number legs within each segment.
        var legs = new Dictionary<(int Segment, int Leg), (string Flight, string From)>();
        var trips = Items(r, "trips").Select(t =>
        {
            var parts = Items(t, "segments").Select(s => Flight(s, legs)).ToList();
            var origin = t.TryGetProperty("transportOrigin", out var o) ? o : default;
            var destination = t.TryGetProperty("transportDestination", out var d) ? d : default;
            return new TripPart(
                Station(origin) ?? parts.FirstOrDefault()?.Origin ?? "",
                Station(destination) ?? parts.LastOrDefault()?.Destination ?? "",
                Text(origin, "scheduledDepartureLocalDateTime") ?? parts.FirstOrDefault()?.Departs,
                Text(destination, "scheduledArrivalLocalDateTime") ?? parts.LastOrDefault()?.Arrives,
                parts);
        }).ToList();
        var passengers = Items(r, "passengers").Select(p => new TripPassenger(
            Text(p, "givenNames") ?? "",
            Text(p, "surname") ?? "",
            Items(p, "tickets").Select(x => Text(x, "number")).OfType<string>().ToList(),
            Items(p, "passengerTrips").SelectMany(pt => Items(pt, "passengerSegments"))
                .SelectMany(ps => Items(ps, "passengerLegs").Select(pl => (Segment: Int(ps, "segmentId") ?? 0, Leg: pl)))
                .SelectMany(x => Items(x.Leg, "seatAssignments").Take(1).Select(sa => (Key: (x.Segment, Int(x.Leg, "legId") ?? -1), Seat: Seat(sa))))
                .Where(x => x.Seat is not null && legs.ContainsKey(x.Key))
                .Select(x => new TripSeat(legs[x.Key].Flight, legs[x.Key].From, x.Seat!))
                .ToList(),
            Items(p, "passengerTrips").Select(pt => Text(pt, "checkinStatus")).FirstOrDefault(s => s is not null))).ToList();
        return new TripBooking(ConfirmationOf(r), Text(reservation, "tripType"), Bool(reservation, "ticketed"), Text(reservation, "bookingCreationDt"),
            trips, passengers);
    }

    private static TripFlight Flight(JsonElement s, Dictionary<(int Segment, int Leg), (string Flight, string From)> legsById)
    {
        var marketing = s.TryGetProperty("marketingSegment", out var m) ? m : default;
        var carrier = Items(marketing, "carrier").Select(c => Text(c, "code")).FirstOrDefault(c => c is not null) ?? "";
        var number = Text(marketing, "flightNum") ?? Text(s, "flightNum") ?? "";
        var flight = carrier + number;
        var operating = Items(s, "operatingCarrier").FirstOrDefault();
        var operatedBy = operating.ValueKind == JsonValueKind.Object && Text(operating, "code") is { } code && code != carrier
            ? Text(operating, "name") ?? code
            : null;
        var legs = Items(s, "legs").OrderBy(l => Int(l, "ordinal") ?? 0).ToList();
        var first = legs.FirstOrDefault();
        var last = legs.LastOrDefault();
        var departure = first.ValueKind == JsonValueKind.Object && first.TryGetProperty("transportOrigin", out var o) ? o : default;
        var arrival = last.ValueKind == JsonValueKind.Object && last.TryGetProperty("transportDestination", out var d) ? d : default;
        var origin = Station(departure) ?? Code(s, "originStation") ?? "";
        var segmentId = Int(s, "segmentId") ?? 0;
        foreach (var leg in legs)
            if (Int(leg, "legId") is { } id)
                legsById[(segmentId, id)] = (flight, leg.TryGetProperty("transportOrigin", out var lo) ? Station(lo) ?? origin : origin);
        var cabin = first.ValueKind == JsonValueKind.Object && first.TryGetProperty("cabinClass", out var c) ? c : default;
        var equipment = first.ValueKind == JsonValueKind.Object && first.TryGetProperty("transportEquipment", out var e) ? e : default;
        return new TripFlight(
            segmentId,
            flight,
            operatedBy,
            origin,
            Station(arrival) ?? Code(s, "destinationStation") ?? "",
            Text(departure, "scheduledDepartureLocalDateTime"),
            Text(arrival, "scheduledArrivalLocalDateTime"),
            legs.Skip(1).Select(l => l.TryGetProperty("transportOrigin", out var lo) ? Station(lo) : null).OfType<string>().ToList(),
            Text(cabin, "name") ?? Text(cabin, "code"),
            Text(marketing, "fareBasisCode"),
            Text(equipment, "name") ?? Text(equipment, "code"),
            Text(first, "status"),
            departure.ValueKind == JsonValueKind.Object && departure.TryGetProperty("boardingTerminal", out var bt) ? Text(bt, "name") : null,
            arrival.ValueKind == JsonValueKind.Object && arrival.TryGetProperty("disembarkTerminal", out var dt) ? Text(dt, "name") : null);
    }

    private static string? Seat(JsonElement assignment)
    {
        if (!assignment.TryGetProperty("seat", out var seat) || seat.ValueKind != JsonValueKind.Object) return null;
        if (Text(seat, "number") is { Length: > 0 } number) return number;
        var row = seat.TryGetProperty("seatRow", out var r) ? Int(r, "number") : null;
        return row is null ? null : row + (Text(seat, "column") ?? "");
    }

    private static string ConfirmationOf(JsonElement r) =>
        r.TryGetProperty("reservation", out var res)
            ? Items(res, "bookingReferences").Select(b => Text(b, "id")).FirstOrDefault(id => id is not null) ?? ""
            : "";

    private static string? Station(JsonElement place) =>
        place.ValueKind == JsonValueKind.Object && place.TryGetProperty("station", out var station) ? Text(station, "code") : null;

    private static string? Code(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var station) ? Text(station, "code") : null;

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
