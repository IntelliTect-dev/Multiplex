using Multiplex.Sites.Delta.Cancel;

namespace Multiplex.Sites.Delta.Tests;

/// <summary>
/// An invented cancel preview and cancel answer (#518), shaped like the 2026-12-20 recordings with made-up values:
/// booking ZZZ999 for ALEX SAMPLE, SEA-JFK on DL9101 and back on DL9102, with an eCredit option (selected) and a
/// refund to the card.
/// </summary>
public static class CancelFixtures
{
    /// <summary>The invented encrypted confirmation number and name that Delta's trip page would link with (#569).</summary>
    public static readonly CancelLink Link = new("enc+ZZZ/999=", "ALEX", "SAMPLE");

    public const string Encrypted = """{"recordLocator":"enc+ZZZ/999=","passengers":[{"firstName":"ALEX","lastName":"SAMPLE","firstNameNum":"1"}],"trips":[]}""";

    public const string Orders = """
        {"orderInfo":{"orderId":"ORDER-0001","refundTransactionId":"RTX-0001","recordLocator":"ZZZ999","refundable":false,
                      "riskFreeCancellation":true,"noRefundCancelEligible":false,"isMixedCompEligible":false,"itineraryType":"RT",
                      "orderBookingType":"Revenue","orderState":"Current","emailAddress":"alex@example.test"},
         "passengerList":[{"firstName":"ALEX","lastName":"SAMPLE","passengerId":"1","selected":true,
            "accountableDocumentList":[{"accountableDocumentNum":"0060000000001","baseFare":"355.00","flightDocument":true,
               "hasCompanionCertificate":false,"refundable":false,"tripType":"RT","internalOnly":"x",
               "taxInfos":[{"taxCode":"US","currencyPrice":{"currencyAmount":26.63,"currencyCode":"USD"}}]}]}],
         "refundOptionList":[
            {"optionType":"ECREDIT","selected":true,"autoFulfill":true,
             "flightRefundList":[{"refundType":"Delta eCredit","productType":"FLIGHT","ecreditExpDate":"2027-12-20",
                "currencyPrice":{"currencyAmount":412.3,"currencyCode":"USD"},"refundFee":{"currencyPrice":{"currencyAmount":0,"currencyCode":"USD"}},
                "accountableDocument":{"firstName":"ALEX","lastName":"SAMPLE"}}]},
            {"optionType":"REFUND_TO_OFOP","selected":false,
             "flightRefundList":[{"refundType":"Credit Card","productType":"FLIGHT",
                "currencyPrice":{"currencyAmount":412.3,"currencyCode":"USD"},"refundFee":{"currencyPrice":{"currencyAmount":0,"currencyCode":"USD"}},
                "formOfPayment":{"fopDesc":"Visa","lastFourDigits":"0000","fopTypeCode":"CC"},
                "accountableDocument":{"firstName":"ALEX","lastName":"SAMPLE"}}]}],
         "totalRefundSummary":{"totalRefundAmount":{"currencyPrice":{"currencyAmount":412.3,"currencyCode":"USD"}}},
         "tripList":[
            {"tripId":"1","tripType":"Outbound","tripOriginAirportCode":"SEA","tripDestinationAirportCode":"JFK","tripDepartureFullDate":"2027-02-17","tripDeparted":false,
             "flightSegmentLegInfoList":[{"marketingCarrierCode":"DL","marketingFlightNumber":"9101","originAirportCode":"SEA","destinationAirportCode":"JFK",
               "departureFullDate":"2027-02-17","segmentFlown":false,"legId":"1","flightSegmentID":"1"}]},
            {"tripId":"2","tripType":"Return","tripOriginAirportCode":"JFK","tripDestinationAirportCode":"SEA","tripDepartureFullDate":"2027-02-24","tripDeparted":false,
             "flightSegmentLegInfoList":[{"marketingCarrierCode":"DL","marketingFlightNumber":"9102","originAirportCode":"JFK","destinationAirportCode":"SEA",
               "departureFullDate":"2027-02-24","segmentFlown":false,"legId":"1","flightSegmentID":"2"}]}]}
        """;

    public const string Cancelled = """
        {"recordLocator":"ZZZ999","orderID":"ORDER-0001","refundOption":"REFUND_TO_OFOP","email":"alex@example.test","manualRefund":false,
         "fopRefunds":[{"amount":{"currencyAmount":412.3,"currencyCode":"USD"},"formOfPayment":{"fopDesc":"Visa","lastFourDigits":"0000","fopTypeCode":"CC"}}],
         "passengerReceipts":[{"accountableDocumentNum":"0060000000001","cancelAuthCode":"AUTH01","refundDate":"2027-01-05"}]}
        """;
}
