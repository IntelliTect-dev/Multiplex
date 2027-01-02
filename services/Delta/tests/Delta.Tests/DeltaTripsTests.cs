using System.Text.Json;
using Multiplex.Sites.Delta.Trips;

namespace Multiplex.Sites.Delta.Tests;

/// <summary>
/// Reading Delta's My Trips answers (#512), in the shape Delta's trip service sent its page on 2026-12-20. Every
/// booking, name, ticket and seat here is invented.
/// </summary>
public sealed class DeltaTripsTests
{
    private const string Booking = TripFixtures.Booking;

    [Fact]
    public void A_booking_lists_its_trips_flights_and_passengers()
    {
        var booking = Assert.Single(DeltaTrips.ParseBookings(Parse(Booking)));

        Assert.Equal(("ABC123", "ROUND_TRIP", true, "2026-12-20T06:10:00"), (booking.Confirmation, booking.TripType, booking.Ticketed, booking.BookedOn));
        Assert.Equal([("SEA", "NRT"), ("NRT", "SEA")], booking.Trips.Select(t => (t.Origin, t.Destination)));
        var out1 = Assert.Single(booking.Trips[0].Flights);
        Assert.Equal("DL9001", out1.Flight);
        Assert.Null(out1.OperatedBy);
        Assert.Equal(("SEA", "NRT", "2027-02-17T08:00:00", "2027-02-18T11:00:00"), (out1.Origin, out1.Destination, out1.Departs, out1.Arrives));
        Assert.Equal(("Delta Premium Select", "ZFAKE1", "Airbus A330-900", "CONFIRMED"), (out1.Cabin, out1.FareBasis, out1.Aircraft, out1.Status));
        Assert.Equal(("S", "2"), (out1.DepartureTerminal, out1.ArrivalTerminal));
    }

    [Fact]
    public void A_through_flight_runs_from_its_first_legs_origin_to_its_last_legs_arrival_with_its_stop()
    {
        var back = Assert.Single(DeltaTrips.ParseBookings(Parse(Booking))[0].Trips[1].Flights);

        Assert.Equal(("DL9002", "Korean Air"), (back.Flight, back.OperatedBy));
        Assert.Equal(("NRT", "SEA", "2027-03-01T10:00:00", "2027-03-01T12:30:00"), (back.Origin, back.Destination, back.Departs, back.Arrives));
        Assert.Equal(["MSP"], back.Stops);
    }

    [Fact]
    public void Each_passenger_has_tickets_seats_by_flight_and_check_in_status()
    {
        var passenger = Assert.Single(DeltaTrips.ParseBookings(Parse(Booking))[0].Passengers);

        Assert.Equal(("ALEX", "SAMPLE"), (passenger.FirstName, passenger.LastName));
        Assert.Equal(["0062100000001"], passenger.Tickets);
        Assert.Equal([("DL9001", "SEA", "21C"), ("DL9002", "NRT", "40B"), ("DL9002", "MSP", "12A")], passenger.Seats.Select(s => (s.Flight, s.From, s.Seat)));
        Assert.Equal("NOT_CHECKED_IN", passenger.CheckIn);
    }

    [Fact]
    public void A_booking_Delta_does_not_find_is_an_empty_list() =>
        Assert.Empty(DeltaTrips.ParseBookings(Parse("""{"travelReservationRequest":{"using":"CONF"},"travelReservations":[]}""")));

    [Fact]
    public void An_answer_without_a_list_of_bookings_is_an_error_not_a_missing_booking() =>
        Assert.Throws<DeltaTripException>(() => DeltaTrips.ParseBookings(Parse("""{"message":"Unauthorized"}""")));

    [Fact]
    public void Deltas_error_answer_is_reported_with_its_message()
    {
        var e = Assert.Throws<DeltaTripException>(() => DeltaTrips.ParseBookings(Parse("""{"errors":[{"code":"NGTMYTR404","message":"Reservation not found"}]}""")));

        Assert.Contains("Reservation not found", e.Message);
        Assert.Contains("NGTMYTR404", e.Message);
    }

    [Fact]
    public void The_signed_in_list_gives_each_trips_confirmation_and_first_departure()
    {
        const string list = """
            {"travelReservationRequest":{"using":"LOYALTYNUM","loyaltyNum":"9000000001"},
             "travelReservations":[{"reservationResourceId":"r-1","reservation":{"bookingReferences":[{"id":"ABC123"}]},"passengers":[],
               "trips":[{"transportOrigin":{"station":{"code":"SEA","name":"Seattle"},"scheduledDepartureLocalDateTime":"2027-02-17T08:00:00"}}]}]}
            """;
        var root = Parse(list);

        Assert.True(DeltaTrips.IsList(root));
        Assert.False(DeltaTrips.IsList(Parse(Booking)));
        var trip = Assert.Single(DeltaTrips.ParseList(root));
        Assert.Equal(("ABC123", "SEA", "2027-02-17T08:00:00"), (trip.Confirmation, trip.Origin, trip.Departs));
    }

    [Theory]
    [InlineData("abc123", "ABC123")]
    [InlineData(" ab c123 ", "ABC123")]
    public void A_confirmation_number_is_six_letters_or_digits(string given, string expected) =>
        Assert.Equal(expected, DeltaTrips.Confirmation(given));

    [Theory]
    [InlineData("")]
    [InlineData("ABC12")]
    [InlineData("ABC1234")]
    [InlineData("ABC-12")]
    public void Anything_else_is_refused_before_Delta_is_asked(string given) =>
        Assert.Throws<ArgumentException>(() => DeltaTrips.Confirmation(given));

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
