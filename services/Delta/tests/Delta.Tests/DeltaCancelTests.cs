using System.Text.Json;
using Multiplex.Sites.Delta.Cancel;

namespace Multiplex.Sites.Delta.Tests;

public class DeltaCancelTests
{
    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void The_preview_lists_the_trips_and_each_refund_option()
    {
        var preview = DeltaCancel.Preview(Parse(CancelFixtures.Orders));

        Assert.Equal(("ZZZ999", false, true), (preview.Confirmation, preview.Refundable, preview.RiskFree));
        Assert.Equal(["DL9101", "DL9102"], preview.Trips.SelectMany(t => t.Flights).Select(f => f.Flight));
        Assert.Equal(["ALEX SAMPLE"], preview.Passengers);
        Assert.Equal([("ECREDIT", true), ("REFUND_TO_OFOP", false)], preview.Options.Select(o => (o.Type, o.Selected)));
        var card = preview.Options[1].Refunds.Single();
        Assert.Equal(("Credit Card", 412.30m, 0m, "Visa ending 0000"), (card.RefundType, card.Amount!.Amount, card.Fee!.Amount, card.PaidWith));
        Assert.Equal("2027-12-20", preview.Options[0].Refunds.Single().ECreditExpires);
        Assert.Equal(new CancelMoney(412.30m, "USD"), preview.TotalRefund);
    }

    [Fact]
    public void Deltas_error_on_the_preview_reaches_the_person() =>
        Assert.Contains("not found", Assert.Throws<DeltaCancelException>(() =>
            DeltaCancel.Preview(Parse("""{"errors":[{"code":"X","message":"Booking not found"}]}"""))).Message);

    [Theory]
    [InlineData(null, "ECREDIT")]
    [InlineData("refund_to_ofop", "REFUND_TO_OFOP")]
    public void The_option_is_the_one_named_or_deltas_selected_one(string? named, string expected) =>
        Assert.Equal(expected, DeltaCancel.Option(DeltaCancel.Preview(Parse(CancelFixtures.Orders)), named).Type);

    [Fact]
    public void An_option_delta_does_not_offer_is_refused() =>
        Assert.Contains("ECREDIT, REFUND_TO_OFOP", Assert.Throws<DeltaCancelException>(() =>
            DeltaCancel.Option(DeltaCancel.Preview(Parse(CancelFixtures.Orders)), "MILES")).Message);

    [Fact]
    public void The_cancel_body_is_built_from_the_preview_as_deltas_page_builds_it()
    {
        var body = DeltaCancel.Request(Parse(CancelFixtures.Orders), "REFUND_TO_OFOP", CancelFixtures.Link);

        Assert.Equal(
            ["emailAddress", "isMixedCompEligible", "itineraryType", "mockResponse", "noRefundCancelEligible", "optionType", "orderBookingType", "orderId",
             "originalPaxCount", "passengerDocuments", "paymentReferenceId", "recordLocator", "refundTransactionID", "riskFreeCancellation", "tripList"],
            body.Select(p => p.Key));
        Assert.Equal(("REFUND_TO_OFOP", "ORDER-0001", "RTX-0001", false, true, 1),
            ((string?)body["optionType"], (string?)body["orderId"], (string?)body["refundTransactionID"], (bool)body["mockResponse"]!,
             (bool)body["riskFreeCancellation"]!, (int)body["originalPaxCount"]!));
        Assert.Equal(CancelFixtures.Link.Locator, (string?)body["recordLocator"]); // the encrypted number, never the preview's plain one (#569)
        var document = body["passengerDocuments"]![0]!["accountableDocuments"]![0]!.AsObject();
        Assert.Equal(["accountableDocumentNum", "baseFare", "flightDocument", "hasCompanionCertificate", "refundable", "taxInfos", "tripType"],
            document.Select(p => p.Key));
        Assert.Equal(2, body["tripList"]!.AsArray().Count);
        Assert.Equal("9102", (string?)body["tripList"]![1]!["flightSegmentLegInfoList"]![0]!["marketingFlightNumber"]);
    }

    [Fact]
    public void The_fingerprint_changes_when_delta_changes_the_refund()
    {
        var before = DeltaCancel.Fingerprint(Parse(CancelFixtures.Orders), "ECREDIT");

        Assert.Equal(before, DeltaCancel.Fingerprint(Parse(CancelFixtures.Orders), "ECREDIT"));
        Assert.NotEqual(before, DeltaCancel.Fingerprint(Parse(CancelFixtures.Orders), "REFUND_TO_OFOP"));
        Assert.NotEqual(before, DeltaCancel.Fingerprint(Parse(CancelFixtures.Orders.Replace("\"currencyAmount\":412.3,\"currencyCode\":\"USD\"},\"refundFee\":{\"currencyPrice\":{\"currencyAmount\":0",
            "\"currencyAmount\":300.0,\"currencyCode\":\"USD\"},\"refundFee\":{\"currencyPrice\":{\"currencyAmount\":0")), "ECREDIT"));
        Assert.NotEqual(before, DeltaCancel.Fingerprint(Parse(CancelFixtures.Orders.Replace("ORDER-0001", "ORDER-0002")), "ECREDIT"));
    }

    [Theory]
    [InlineData("\"riskFreeCancellation\":true,", "riskFreeCancellation")]
    [InlineData("\"orderId\":\"ORDER-0001\",", "orderId")]
    public void A_value_missing_from_the_preview_is_never_guessed(string removed, string named) =>
        Assert.Contains(named, Assert.Throws<DeltaCancelException>(() =>
            DeltaCancel.Request(Parse(CancelFixtures.Orders.Replace(removed, "", StringComparison.Ordinal)), "ECREDIT", CancelFixtures.Link)).Message);

    [Fact]
    public void The_fingerprint_changes_when_the_card_changes() =>
        Assert.NotEqual(DeltaCancel.Fingerprint(Parse(CancelFixtures.Orders), "REFUND_TO_OFOP"),
            DeltaCancel.Fingerprint(Parse(CancelFixtures.Orders.Replace("\"lastFourDigits\":\"0000\"", "\"lastFourDigits\":\"1111\"", StringComparison.Ordinal)), "REFUND_TO_OFOP"));

    [Fact]
    public void Deltas_cancel_answer_says_where_the_refund_went()
    {
        var result = DeltaCancel.Result(Parse(CancelFixtures.Cancelled));

        Assert.Equal(("ZZZ999", "REFUND_TO_OFOP", 1), (result.Confirmation, result.RefundOption, result.Receipts));
        Assert.Equal(("Visa ending 0000", 412.30m), (result.CardRefunds.Single().PaidWith, result.CardRefunds.Single().Amount!.Amount));
    }

    [Theory]
    [InlineData("""{"errors":[{"message":"Cancel failed"}]}""", "Cancel failed")]
    [InlineData("""{"status":"x"}""", "expected shape")]
    public void A_cancel_answer_that_is_not_a_cancel_is_an_error(string json, string says) =>
        Assert.Contains(says, Assert.Throws<DeltaCancelException>(() => DeltaCancel.Result(Parse(json))).Message);

    [Fact]
    public void The_cancel_page_address_escapes_the_names() =>
        Assert.Equal("https://www.delta.com/cancel-trip?firstname=Mary%20Ann&lastname=O%27Neil&recordlocator=enc%2BZZZ%2F999%3D",
            DeltaCancel.PageFor(new CancelLink("enc+ZZZ/999=", "Mary Ann", "O'Neil")).AbsoluteUri);

    [Fact]
    public void The_cancel_link_comes_from_the_encrypted_number_Delta_gives_its_trip_page() =>
        Assert.Equal(CancelFixtures.Link, DeltaCancel.Link(Parse(CancelFixtures.Encrypted)));

    [Theory]
    [InlineData("""{"errors":[{"message":"Encrypt failed"}]}""", "Encrypt failed")]
    [InlineData("""{"recordLocator":"enc","passengers":[]}""", "no link")]
    [InlineData("""{"passengers":[{"firstName":"ALEX","lastName":"SAMPLE"}]}""", "no link")]
    public void An_answer_with_no_encrypted_number_or_name_is_an_error(string json, string says) =>
        Assert.Contains(says, Assert.Throws<DeltaCancelException>(() => DeltaCancel.Link(Parse(json))).Message);
}
