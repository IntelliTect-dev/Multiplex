using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using Multiplex.Sites.Delta;
using Multiplex.Sites.Delta.Trips;

namespace Multiplex.Web.Services.Delta;

/// <summary>The trip tools' answers (#512), shared by the Delta and Delta SkyMiles connectors.</summary>
public static class DeltaTripAnswers
{
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public const string NotFound =
        "Delta found no booking with that confirmation number and name. Check the number and the name as it is on the ticket.";

    public static async Task<string> TripAsync(IDeltaTripPage page, string confirmation, string firstName, string lastName, DeltaPageProfile? profile,
        CancellationToken ct)
    {
        string code;
        try
        {
            code = DeltaTrips.Confirmation(confirmation);
        }
        catch (ArgumentException e)
        {
            throw new McpException(e.Message.Split(" (Parameter")[0]);
        }
        if (string.IsNullOrWhiteSpace(firstName) || string.IsNullOrWhiteSpace(lastName))
            throw new McpException("Give a passenger's first and last name as on the booking: Delta finds a trip by its number and a name.");
        return await RunAsync(() => page.ReadTripAsync(code, firstName.Trim(), lastName.Trim(), profile, ct), (root, member) =>
        {
            var bookings = DeltaTrips.ParseBookings(root);
            return bookings.Count == 0
                ? new { found = false, signed_in = member, note = NotFound }
                : (object)new { found = true, signed_in = member, bookings = bookings.Select(Shape) };
        }).ConfigureAwait(false);
    }

    public static Task<string> ListAsync(IDeltaTripPage page, DeltaPageProfile profile, CancellationToken ct) =>
        RunAsync(() => page.ListTripsAsync(profile, ct), (root, _) => new
        {
            trips = DeltaTrips.ParseList(root).Select(t => new { confirmation = t.Confirmation, origin = t.Origin, departs = t.Departs }),
            note = "Use delta_skymiles_get_trip with a confirmation number and a passenger's name for its flights, seats and tickets.",
        });

    private static object Shape(TripBooking b) => new
    {
        confirmation = b.Confirmation,
        trip_type = b.TripType,
        ticketed = b.Ticketed,
        booked_on = b.BookedOn,
        trips = b.Trips.Select(t => new
        {
            origin = t.Origin,
            destination = t.Destination,
            departs = t.Departs,
            arrives = t.Arrives,
            flights = t.Flights.Select(f => new
            {
                flight = f.Flight,
                operated_by = f.OperatedBy,
                origin = f.Origin,
                destination = f.Destination,
                departs = f.Departs,
                arrives = f.Arrives,
                stops = f.Stops.Count > 0 ? f.Stops : null,
                cabin = f.Cabin,
                fare_basis = f.FareBasis,
                booking_class = f.FareBasis is { Length: > 0 } basis ? basis[..1] : null,
                aircraft = f.Aircraft,
                status = f.Status,
                departure_terminal = f.DepartureTerminal,
                arrival_terminal = f.ArrivalTerminal,
            }),
        }),
        passengers = b.Passengers.Select(p => new
        {
            first_name = p.FirstName,
            last_name = p.LastName,
            tickets = p.Tickets,
            seats = p.Seats.Select(s => new { flight = s.Flight, from = s.From, seat = s.Seat }),
            check_in = p.CheckIn,
        }),
    };

    private static async Task<string> RunAsync(Func<Task<DeltaPageAnswer>> read, Func<JsonElement, bool, object> shape)
    {
        try
        {
            var answer = await read().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(answer.Json);
            return JsonSerializer.Serialize(shape(doc.RootElement, answer.AsMember), Json);
        }
        catch (DeltaPageException e)
        {
            throw new McpException(e.Message);
        }
        catch (DeltaTripException e)
        {
            throw new McpException(e.Message);
        }
        catch (JsonException)
        {
            throw new McpException("Delta's page got a trip answer that was not in the expected shape; try again later.");
        }
    }
}
