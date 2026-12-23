namespace Multiplex.Sites.Delta.Tests;

/// <summary>
/// An invented Google Flights hand-off (#516), shaped like recording S3's Delta side with made-up flights and fares:
/// out SEA-JFK on DL9101 in Main Classic, back JFK-SEA via MSP on DL9102 and DL9103, operated by an invented partner.
/// </summary>
public static class HandoffFixtures
{
    public const string Link =
        "https://www.delta.com/flight-search/search?cabin=MC1&paxCount=1&price=412.30&tripType=roundTrip&exitCountry=ZZ&currencyCd=USD" +
        "&fareBasis=ZFAKE1:YFAKE2&vendorRedirectFlag=true&vendorID=Google" +
        "&itinSegment%5B0%5D=0:Z:SEA:JFK:DL:9101:FEB:17:2027:08A&itinSegment%5B1%5D=1:Y:JFK:MSP:DL:9102:FEB:24:2027:06P" +
        "&itinSegment%5B2%5D=1:Y:MSP:SEA:DL:9103:FEB:24:2027:10P&numOfSegments=3&mkcpgn=test-campaign-1";

    public const string Deeplink = """
        {"tripType":"ROUND_TRIP","selectedItinerary":{"id":1,
          "trip":[
            {"id":1,"originAirportCode":"SEA","destAirportCode":"JFK","schedDepartLocalTs":"2027-02-17T08:00","schedArrivalLocalTs":"2027-02-17T16:30","stopCount":0,
             "flightSegment":[{"id":1,"originAirportCode":"SEA","destAirportCode":"JFK","schedDepartLocalTs":"2027-02-17T08:00","schedArrivalLocalTs":"2027-02-17T16:30",
               "marketingCarrier":{"code":"DL","name":"Delta Air Lines"},"operatingCarrier":{"code":"DL","name":"Delta Air Lines"},
               "marketingFlightNum":"9101","operatingFlightNum":"9101","marketingCos":"Z","stopCount":0,
               "flightLeg":[{"id":1,"aircraft":{"fleetName":"Airbus A321neo"}}]}]},
            {"id":2,"originAirportCode":"JFK","destAirportCode":"SEA","schedDepartLocalTs":"2027-02-24T18:00","schedArrivalLocalTs":"2027-02-25T00:40","stopCount":1,
             "flightSegment":[
               {"id":2,"originAirportCode":"JFK","destAirportCode":"MSP","schedDepartLocalTs":"2027-02-24T18:00","schedArrivalLocalTs":"2027-02-24T20:30",
                "marketingCarrier":{"code":"DL","name":"Delta Air Lines"},"operatingCarrier":{"code":"ZZ","name":"Example Air"},
                "marketingFlightNum":"9102","marketingCos":"Y","stopCount":0,"flightLeg":[{"id":2,"aircraft":{"fleetName":"Boeing 737-900"}}]},
               {"id":3,"originAirportCode":"MSP","destAirportCode":"SEA","schedDepartLocalTs":"2027-02-24T22:00","schedArrivalLocalTs":"2027-02-25T00:40",
                "marketingCarrier":{"code":"DL","name":"Delta Air Lines"},"operatingCarrier":{"code":"DL","name":"Delta Air Lines"},
                "marketingFlightNum":"9103","marketingCos":"Y","stopCount":0,"flightLeg":[{"id":3,"aircraft":{"fleetName":"Airbus A220-300"}}]}]}],
          "fare":[{"refundable":false,"changeable":true,"seatsAvailableCount":4,
            "brandByFlightLeg":[{"tripId":1,"flightSegmentId":1,"flightLegId":1,"brandId":"MAIN","brandName":"Delta Main Classic","cos":"Z"},
                                {"tripId":2,"flightSegmentId":2,"flightLegId":2,"brandId":"MAIN","brandName":"Delta Main Classic","cos":"Y"},
                                {"tripId":2,"flightSegmentId":3,"flightLegId":3,"brandId":"MAIN","brandName":"Delta Main Classic","cos":"Y"}],
            "fareRestrictionByFlightSeg":[{"flightNumber":"9101","fareBasisCode":["ZFAKE1"]},{"flightNumber":"9102","fareBasisCode":["YFAKE2"]},
                                          {"flightNumber":"9103","fareBasisCode":["YFAKE2"]}],
            "totalPrice":{"currency":{"code":"USD","amount":412.3,"formattedAmount":"412.30"}}}]}}
        """;

    public const string Total = """
        {"totalAmountDue":{"currency":{"amount":412.3,"code":"USD","formattedAmount":"412.30"}},
         "subTotalWithoutTax":{"currency":{"amount":355.0,"code":"USD"}},
         "taxTotalsAndLineItems":{"totalTaxAndFees":{"currency":{"amount":57.3,"code":"USD"}},"taxLineItemTotalCharges":[]}}
        """;
}
