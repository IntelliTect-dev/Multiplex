using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Multiplex.Sites.Delta.Cancel;

/// <summary>An amount of money in one currency.</summary>
public sealed record CancelMoney(decimal Amount, string? Currency);

/// <summary>One flight of the booking to cancel.</summary>
public sealed record CancelFlight(string Flight, string? Origin, string? Destination, string? Departs, bool Flown);

/// <summary>One direction of the booking to cancel.</summary>
public sealed record CancelTrip(string? Origin, string? Destination, string? Departs, bool Departed, IReadOnlyList<CancelFlight> Flights);

/// <summary>One part of a refund: what kind (eCredit, card), how much, the fee, and where it goes.</summary>
public sealed record CancelRefund(string? Passenger, string? RefundType, CancelMoney? Amount, CancelMoney? Fee, string? ECreditExpires,
    string? PaidWith);

/// <summary>One way Delta offers to refund the booking.</summary>
public sealed record CancelOption(string Type, bool Selected, IReadOnlyList<CancelRefund> Refunds);

/// <summary>What cancelling the booking would do, from Delta's cancel preview. Nothing is cancelled.</summary>
public sealed record CancelPreview(string Confirmation, bool? Refundable, bool? RiskFree, IReadOnlyList<CancelTrip> Trips,
    IReadOnlyList<string> Passengers, IReadOnlyList<CancelOption> Options, CancelMoney? TotalRefund);

/// <summary>What Delta did when it cancelled the booking.</summary>
public sealed record CancelResult(string? Confirmation, string? RefundOption, IReadOnlyList<CancelRefund> CardRefunds, int Receipts, string? Email);

/// <summary>What Delta's trip page puts in its link to the cancel page (#569).</summary>
/// <param name="Locator">The confirmation number as Delta encrypted it; the cancel page and the cancel call take only this, never the plain one.</param>
public sealed record CancelLink(string Locator, string FirstName, string LastName);

/// <summary>Delta's cancel answer was not what the tools can use; nothing was cancelled by this code.</summary>
public sealed class DeltaCancelException(string message) : DeltaException(message);

/// <summary>
/// Delta's trip cancel (#518): the preview its cancel page gets (<c>POST www.delta.com/newtripcancel/orders</c>), the body
/// of its cancel call (<c>POST www.delta.com/newtripcancel/cancel</c>) built from that preview, and the cancel answer.
/// </summary>
public static class DeltaCancel
{
    public static readonly Uri Page = new("https://www.delta.com/cancel-trip");

    /// <summary>Delta's cancel page for one booking, as Delta's own links write it.</summary>
    public static Uri PageFor(CancelLink link) =>
        new($"{Page}?firstname={Uri.EscapeDataString(link.FirstName)}&lastname={Uri.EscapeDataString(link.LastName)}&recordlocator={Uri.EscapeDataString(link.Locator)}");

    /// <summary>
    /// The link values in the answer Delta's trip page gets from <c>mytrips-api.delta.com/v1/encrypt/…</c>: the encrypted
    /// confirmation number and the first passenger's name, as that page's own cancel link uses them.
    /// </summary>
    public static CancelLink Link(JsonElement encrypted)
    {
        if (Errors(encrypted) is { } error) throw new DeltaCancelException(error);
        var passenger = Items(encrypted, "passengers").FirstOrDefault();
        return Text(encrypted, "recordLocator") is { Length: > 0 } locator && Text(passenger, "firstName") is { } first && Text(passenger, "lastName") is { } last
            ? new CancelLink(locator, first, last)
            : throw new DeltaCancelException("Delta's trip page gave no link to its cancel page for this booking.");
    }

    public static CancelPreview Preview(JsonElement orders)
    {
        if (orders.ValueKind != JsonValueKind.Object || !orders.TryGetProperty("orderInfo", out var info) || info.ValueKind != JsonValueKind.Object)
            throw new DeltaCancelException(Errors(orders) ?? "Delta's cancel page did not show this booking; check the confirmation number and name.");
        var trips = Items(orders, "tripList").Select(t => new CancelTrip(
            Text(t, "tripOriginAirportCode"), Text(t, "tripDestinationAirportCode"), Text(t, "tripDepartureFullDate") ?? Text(t, "tripDepartureDate"),
            Bool(t, "tripDeparted") ?? false,
            Items(t, "flightSegmentLegInfoList").Select(f => new CancelFlight(
                $"{Text(f, "marketingCarrierCode")}{Text(f, "marketingFlightNumber")}", Text(f, "originAirportCode"), Text(f, "destinationAirportCode"),
                Text(f, "departureFullDate") ?? Text(f, "departureDate"), Bool(f, "segmentFlown") ?? false)).ToList())).ToList();
        var options = Items(orders, "refundOptionList").Select(o => new CancelOption(
            Text(o, "optionType") ?? "", Bool(o, "selected") ?? false,
            Items(o, "flightRefundList").Select(Refund).ToList())).Where(o => o.Type.Length > 0).ToList();
        return new CancelPreview(Text(info, "recordLocator") ?? "", Bool(info, "refundable"), Bool(info, "riskFreeCancellation"), trips,
            Items(orders, "passengerList").Select(p => $"{Text(p, "firstName")} {Text(p, "lastName")}".Trim()).ToList(), options,
            Money(Obj(Obj(orders, "totalRefundSummary"), "totalRefundAmount")));
    }

    /// <summary>
    /// The refund option to use: the one named, or Delta's selected one when none is named. Throws when Delta offers no
    /// such option.
    /// </summary>
    public static CancelOption Option(CancelPreview preview, string? named)
    {
        var option = string.IsNullOrWhiteSpace(named)
            ? preview.Options.FirstOrDefault(o => o.Selected) ?? (preview.Options.Count == 1 ? preview.Options[0] : null)
            : preview.Options.FirstOrDefault(o => o.Type.Equals(named.Trim(), StringComparison.OrdinalIgnoreCase));
        return option ?? throw new DeltaCancelException(preview.Options.Count == 0
            ? "Delta offers no refund option for this booking, so it cannot be cancelled here; use delta.com or call Delta."
            : $"Delta offers these refund options: {string.Join(", ", preview.Options.Select(o => o.Type))}. Name one as refund_option.");
    }

    /// <summary>
    /// A short fingerprint of what the preview offers for the chosen option: the order, the option and every amount. The
    /// commit refuses when Delta's preview no longer matches it.
    /// </summary>
    public static string Fingerprint(JsonElement orders, string optionType)
    {
        var preview = Preview(orders);
        var option = Option(preview, optionType);
        var text = new StringBuilder()
            .Append(Text(Obj(orders, "orderInfo"), "orderId")).Append('|').Append(option.Type).Append('|')
            .Append(preview.TotalRefund?.Amount.ToString(CultureInfo.InvariantCulture)).Append(':').Append(preview.TotalRefund?.Currency);
        foreach (var r in option.Refunds)
            text.Append('|').Append(r.Passenger).Append(':').Append(r.RefundType)
                .Append(':').Append(r.Amount?.Amount.ToString(CultureInfo.InvariantCulture)).Append(':').Append(r.Amount?.Currency)
                .Append(':').Append(r.Fee?.Amount.ToString(CultureInfo.InvariantCulture)).Append(':').Append(r.Fee?.Currency)
                .Append(':').Append(r.ECreditExpires).Append(':').Append(r.PaidWith);
        text.Append('|').AppendJoin(',', preview.Passengers);
        foreach (var f in preview.Trips.SelectMany(t => t.Flights))
            text.Append('|').Append(f.Flight).Append(':').Append(f.Origin).Append(':').Append(f.Destination).Append(':').Append(f.Departs);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..16];
    }

    /// <summary>The body of Delta's cancel call, built from its preview as Delta's own page builds it.</summary>
    public static JsonObject Request(JsonElement orders, string optionType, CancelLink link)
    {
        var preview = Preview(orders);
        var option = Option(preview, optionType);
        var info = Obj(orders, "orderInfo");
        var passengers = Items(orders, "passengerList").ToList();
        // Every value Delta's page copies from the preview must be there: a missing one is never guessed.
        var hasTrips = orders.TryGetProperty("tripList", out var trips) && trips.ValueKind == JsonValueKind.Array;
        var missing = new[] { "orderId", "recordLocator", "refundTransactionId", "itineraryType", "orderBookingType" }
            .Where(n => Text(info, n) is null)
            .Concat(new[] { "isMixedCompEligible", "noRefundCancelEligible", "riskFreeCancellation" }.Where(n => Bool(info, n) is null))
            .Concat(passengers.Count == 0 ? ["passengerList"] : Array.Empty<string>())
            .Concat(hasTrips ? Array.Empty<string>() : ["tripList"])
            .ToList();
        if (missing.Count > 0)
            throw new DeltaCancelException($"Delta's cancel preview lacks {string.Join(", ", missing)}, so this server does not build the cancel " +
                                           "call. Cancel on delta.com instead.");
        return new JsonObject
        {
            ["emailAddress"] = Text(info, "emailAddress"),
            ["isMixedCompEligible"] = Bool(info, "isMixedCompEligible"),
            ["itineraryType"] = Text(info, "itineraryType"),
            ["mockResponse"] = false,
            ["noRefundCancelEligible"] = Bool(info, "noRefundCancelEligible"),
            ["optionType"] = option.Type,
            ["orderBookingType"] = Text(info, "orderBookingType"),
            ["orderId"] = Text(info, "orderId"),
            ["originalPaxCount"] = passengers.Count,
            ["passengerDocuments"] = new JsonArray(passengers.Select(p => (JsonNode)new JsonObject
            {
                ["accountableDocuments"] = new JsonArray(Items(p, "accountableDocumentList").Select(d => (JsonNode)Pick(d,
                    "accountableDocumentNum", "baseFare", "flightDocument", "hasCompanionCertificate", "refundable", "taxInfos", "tripType")).ToArray()),
                ["firstName"] = Text(p, "firstName"),
                ["lastName"] = Text(p, "lastName"),
                ["passengerId"] = Text(p, "passengerId"),
            }).ToArray()),
            ["paymentReferenceId"] = null,
            // The encrypted number from the page's address, as Delta's page sends it: the preview itself holds the plain one (#569).
            ["recordLocator"] = link.Locator,
            ["refundTransactionID"] = Text(info, "refundTransactionId"),
            ["riskFreeCancellation"] = Bool(info, "riskFreeCancellation"),
            ["tripList"] = JsonNode.Parse(trips.GetRawText()),
        };
    }

    /// <summary>Delta's answer to a sent cancel call. Throws when it is not a cancel answer; the caller says what that means.</summary>
    public static CancelResult Result(JsonElement cancel)
    {
        if (cancel.ValueKind != JsonValueKind.Object)
            throw new DeltaCancelException("Delta's answer to the cancel call was empty.");
        if (Errors(cancel) is { } error)
            throw new DeltaCancelException($"Delta did not cancel the booking: {error}");
        if (!cancel.TryGetProperty("recordLocator", out _) && !cancel.TryGetProperty("orderID", out _))
            throw new DeltaCancelException("Delta's answer to the cancel call was not in the expected shape.");
        return new CancelResult(Text(cancel, "recordLocator"), Text(cancel, "refundOption"),
            Items(cancel, "fopRefunds").Select(f => new CancelRefund(null, Text(Obj(f, "formOfPayment"), "fopTypeCode"),
                PriceOf(Obj(f, "amount")), null, null, PaidWith(Obj(f, "formOfPayment")))).ToList(),
            Items(cancel, "passengerReceipts").Count(), Text(cancel, "email"));
    }

    private static CancelRefund Refund(JsonElement r) => new(
        $"{Text(Obj(r, "accountableDocument"), "firstName")} {Text(Obj(r, "accountableDocument"), "lastName")}".Trim() is { Length: > 0 } name ? name : null,
        Text(r, "refundType"), Money(r), Money(Obj(r, "refundFee")), Text(r, "ecreditExpDate"), PaidWith(Obj(r, "formOfPayment")));

    private static string? PaidWith(JsonElement fop) =>
        Text(fop, "fopDesc") is { } desc
            ? Text(fop, "lastFourDigits") is { Length: > 0 } last ? $"{desc} ending {last}" : desc
            : null;

    /// <summary>The first message of Delta's own error list, if the answer has one.</summary>
    public static string? Errors(JsonElement owner) =>
        Items(owner, "errors").Select(e => Text(e, "message") ?? Text(e, "code")).OfType<string>().FirstOrDefault();

    private static JsonObject Pick(JsonElement owner, params string[] names)
    {
        var picked = new JsonObject();
        foreach (var name in names)
            if (owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var v))
                picked[name] = JsonNode.Parse(v.GetRawText());
        return picked;
    }

    private static CancelMoney? Money(JsonElement owner) => PriceOf(Obj(owner, "currencyPrice"));

    private static CancelMoney? PriceOf(JsonElement price) =>
        price.ValueKind == JsonValueKind.Object && price.TryGetProperty("currencyAmount", out var a) && a.ValueKind == JsonValueKind.Number
            ? new CancelMoney(a.GetDecimal(), Text(price, "currencyCode"))
            : null;

    private static JsonElement Obj(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : default;

    private static IEnumerable<JsonElement> Items(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray()
            : [];

    private static string? Text(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool? Bool(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;
}
