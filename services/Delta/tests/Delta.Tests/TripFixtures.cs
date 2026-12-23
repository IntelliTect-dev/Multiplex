namespace Multiplex.Sites.Delta.Tests;

/// <summary>Delta trip answers in the shape Delta's trip service sent its page on 2026-12-20 (#512); every value invented.</summary>
public static class TripFixtures
{
    /// <summary>A round trip: SEA-ICN nonstop out, ICN-SEA back through MSP on one through flight of two legs.</summary>
    public const string Booking = """
        {"travelReservationRequest":{"using":"CONF","confirmationNum":"ABC123","givenNames":"ALEX","surname":"SAMPLE"},
         "travelReservations":[{"reservationResourceId":"r-1",
          "reservation":{"bookingReferences":[{"id":"ABC123","organization":{"id":"DL"}}],"tripType":"ROUND_TRIP","ticketed":true,
            "bookingCreationDt":"2026-12-20T06:10:00"},
          "trips":[
           {"tripId":1,"ordinal":1,
            "transportOrigin":{"station":{"code":"SEA"},"scheduledDepartureLocalDateTime":"2027-05-03T13:25:00"},
            "transportDestination":{"station":{"code":"ICN"},"scheduledArrivalLocalDateTime":"2027-05-04T17:20:00"},
            "segments":[{"segmentId":1,"ordinal":1,"flightNum":"197",
              "marketingSegment":{"carrier":[{"code":"DL","name":"Delta"}],"flightNum":"197","fareBasisCode":"PLA7A0MQ"},
              "operatingCarrier":[{"code":"DL","name":"Delta"}],
              "originStation":{"code":"SEA"},"destinationStation":{"code":"ICN"},
              "legs":[{"legId":1,"ordinal":1,"status":"CONFIRMED",
                "cabinClass":{"code":"P","name":"Delta Premium Select"},
                "transportEquipment":{"code":"359","name":"Airbus A350-900"},
                "transportOrigin":{"station":{"code":"SEA"},"scheduledDepartureLocalDateTime":"2027-05-03T13:25:00","boardingTerminal":{"name":"S"}},
                "transportDestination":{"station":{"code":"ICN"},"scheduledArrivalLocalDateTime":"2027-05-04T17:20:00","disembarkTerminal":{"name":"2"}}}]}]},
           {"tripId":2,"ordinal":2,
            "transportOrigin":{"station":{"code":"ICN"},"scheduledDepartureLocalDateTime":"2027-05-20T10:00:00"},
            "transportDestination":{"station":{"code":"SEA"},"scheduledArrivalLocalDateTime":"2027-05-20T12:30:00"},
            "segments":[{"segmentId":2,"ordinal":1,"flightNum":"170",
              "marketingSegment":{"carrier":[{"code":"DL"}],"flightNum":"170","fareBasisCode":"VLX0A0MN"},
              "operatingCarrier":[{"code":"KE","name":"Korean Air"}],
              "originStation":{"code":"ICN"},"destinationStation":{"code":"SEA"},
              "legs":[
                {"legId":2,"ordinal":1,"status":"CONFIRMED","cabinClass":{"code":"Y","name":"Main Cabin"},
                 "transportOrigin":{"station":{"code":"ICN"},"scheduledDepartureLocalDateTime":"2027-05-20T10:00:00"},
                 "transportDestination":{"station":{"code":"MSP"},"scheduledArrivalLocalDateTime":"2027-05-20T09:00:00"}},
                {"legId":3,"ordinal":2,"status":"CONFIRMED","cabinClass":{"code":"Y","name":"Main Cabin"},
                 "transportOrigin":{"station":{"code":"MSP"},"scheduledDepartureLocalDateTime":"2027-05-20T10:15:00"},
                 "transportDestination":{"station":{"code":"SEA"},"scheduledArrivalLocalDateTime":"2027-05-20T12:30:00"}}]}]}],
          "passengers":[{"givenNames":"ALEX","surname":"SAMPLE","passengerResourceId":"p-1",
            "tickets":[{"number":"0062100000001","issueDt":"2026-12-20"}],
            "passengerTrips":[
              {"tripId":1,"checkinStatus":"NOT_CHECKED_IN","passengerSegments":[{"segmentId":1,"bookedCabinClass":{"code":"P"},
                "passengerLegs":[{"legId":1,"seatAssignments":[{"seat":{"number":"21C","seatRow":{"number":21},"column":"C"},"seatStatus":"CONFIRMED"}]}]}]},
              {"tripId":2,"passengerSegments":[{"segmentId":2,
                "passengerLegs":[{"legId":2,"seatAssignments":[{"seat":{"seatRow":{"number":40},"column":"B"}}]},{"legId":3,"seatAssignments":[]}]}]}]}]}]}
        """;
}
