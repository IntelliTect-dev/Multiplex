namespace Multiplex.Sites.Delta.Tests;

/// <summary>Delta trip answers in the shape Delta's trip service sent its page on 2026-12-20 (#512); every value invented.</summary>
public static class TripFixtures
{
    /// <summary>A round trip: SEA-NRT nonstop out, NRT-SEA back through MSP on one through flight of two legs, its legs numbered within the segment.</summary>
    public const string Booking = """
        {"travelReservationRequest":{"using":"CONF","confirmationNum":"ABC123","givenNames":"ALEX","surname":"SAMPLE"},
         "travelReservations":[{"reservationResourceId":"r-1",
          "reservation":{"bookingReferences":[{"id":"ABC123","organization":{"id":"DL"}}],"tripType":"ROUND_TRIP","ticketed":true,
            "bookingCreationDt":"2026-12-20T06:10:00"},
          "trips":[
           {"tripId":1,"ordinal":1,
            "transportOrigin":{"station":{"code":"SEA"},"scheduledDepartureLocalDateTime":"2027-02-17T08:00:00"},
            "transportDestination":{"station":{"code":"NRT"},"scheduledArrivalLocalDateTime":"2027-02-18T11:00:00"},
            "segments":[{"segmentId":1,"ordinal":1,"flightNum":"9001",
              "marketingSegment":{"carrier":[{"code":"DL","name":"Delta"}],"flightNum":"9001","fareBasisCode":"ZFAKE1"},
              "operatingCarrier":[{"code":"DL","name":"Delta"}],
              "originStation":{"code":"SEA"},"destinationStation":{"code":"NRT"},
              "legs":[{"legId":1,"ordinal":1,"status":"CONFIRMED",
                "cabinClass":{"code":"P","name":"Delta Premium Select"},
                "transportEquipment":{"code":"359","name":"Airbus A330-900"},
                "transportOrigin":{"station":{"code":"SEA"},"scheduledDepartureLocalDateTime":"2027-02-17T08:00:00","boardingTerminal":{"name":"S"}},
                "transportDestination":{"station":{"code":"NRT"},"scheduledArrivalLocalDateTime":"2027-02-18T11:00:00","disembarkTerminal":{"name":"2"}}}]}]},
           {"tripId":2,"ordinal":2,
            "transportOrigin":{"station":{"code":"NRT"},"scheduledDepartureLocalDateTime":"2027-03-01T10:00:00"},
            "transportDestination":{"station":{"code":"SEA"},"scheduledArrivalLocalDateTime":"2027-03-01T12:30:00"},
            "segments":[{"segmentId":2,"ordinal":1,"flightNum":"9002",
              "marketingSegment":{"carrier":[{"code":"DL"}],"flightNum":"9002","fareBasisCode":"YFAKE2"},
              "operatingCarrier":[{"code":"KE","name":"Korean Air"}],
              "originStation":{"code":"NRT"},"destinationStation":{"code":"SEA"},
              "legs":[
                {"legId":1,"ordinal":1,"status":"CONFIRMED","cabinClass":{"code":"Y","name":"Main Cabin"},
                 "transportOrigin":{"station":{"code":"NRT"},"scheduledDepartureLocalDateTime":"2027-03-01T10:00:00"},
                 "transportDestination":{"station":{"code":"MSP"},"scheduledArrivalLocalDateTime":"2027-03-01T09:00:00"}},
                {"legId":2,"ordinal":2,"status":"CONFIRMED","cabinClass":{"code":"Y","name":"Main Cabin"},
                 "transportOrigin":{"station":{"code":"MSP"},"scheduledDepartureLocalDateTime":"2027-03-01T10:15:00"},
                 "transportDestination":{"station":{"code":"SEA"},"scheduledArrivalLocalDateTime":"2027-03-01T12:30:00"}}]}]}],
          "passengers":[{"givenNames":"ALEX","surname":"SAMPLE","passengerResourceId":"p-1",
            "tickets":[{"number":"0062100000001","issueDt":"2026-12-20"}],
            "passengerTrips":[
              {"tripId":1,"checkinStatus":"NOT_CHECKED_IN","passengerSegments":[{"segmentId":1,"bookedCabinClass":{"code":"P"},
                "passengerLegs":[{"legId":1,"seatAssignments":[{"seat":{"number":"21C","seatRow":{"number":21},"column":"C"},"seatStatus":"CONFIRMED"}]}]}]},
              {"tripId":2,"passengerSegments":[{"segmentId":2,
                "passengerLegs":[{"legId":1,"seatAssignments":[{"seat":{"seatRow":{"number":40},"column":"B"}}]},{"legId":2,"seatAssignments":[{"seat":{"number":"12A"}}]}]}]}]}]}]}
        """;
}
