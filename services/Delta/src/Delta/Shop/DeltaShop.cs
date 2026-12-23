using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Multiplex.Sites.Delta.Shop;

/// <summary>
/// Delta's flight shopping call (<c>POST offer-api-prd.delta.com/prd/rm-offer-gql</c>, GraphQL <c>gqlSearchOffers</c>):
/// builds the request a delta.com page sends, and reads Delta's answer. The query text is Delta's own, as its pages
/// send it (recorded 2026-12-20, issue #343). One call serves the search results, the price calendar and the
/// flexible-dates grid; only the query and two criteria differ.
/// </summary>
public static class DeltaShop
{
    public static readonly Uri Endpoint = new("https://offer-api-prd.delta.com/prd/rm-offer-gql");

    /// <summary>The headers a delta.com shopping page sends with the call, besides its sign-in.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Headers(string route) =>
    [
        new("airline", "DL"),
        new("applicationid", "XF"),
        new("channelid", "DCOM"),
        new("x-app-type", "dcom-shop"),
        new("x-app-route", route),
    ];

    internal static readonly string SearchQuery = Resource("SearchOffers.graphql");
    internal static readonly string CalendarQuery = Resource("PriceCalendar.graphql");
    internal static readonly string FlexibleDatesQuery = Resource("FlexibleDates.graphql");

    /// <summary>The brands Delta prices, by id: Delta's own names (its search page's catalogue).</summary>
    public static readonly IReadOnlyDictionary<string, string> BrandNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["BE"] = "Delta Main Basic",
        ["MAIN"] = "Delta Main",
        ["DCP"] = "Delta Comfort",
        ["FIRST"] = "Delta First",
        ["DPPS"] = "Delta Premium Select",
        ["D1"] = "Delta One",
    };

    /// <summary>The loyalty facts a signed-in search sends, from the person's account.</summary>
    /// <param name="TierCode">The Medallion tier code from the account (Delta's <c>membershipLevel</c>).</param>
    public sealed record Member(string? TierCode, bool PayWithMilesEligible = true, bool UpgradeEligible = true);

    /// <summary>The search-results request body.</summary>
    public static JsonObject SearchBody(FlightSearch search, Member? member = null)
    {
        Validate(search);
        var criteria = Criteria(search, member);
        var offers = (JsonObject)criteria["offersCriteria"]!;
        offers["resultsPageNum"] = search.Page;
        offers["resultsPerRequestNum"] = 20;
        var flight = (JsonObject)offers["flightRequestCriteria"]!;
        flight["currentTripIndexId"] = "0";
        flight["sortableOptionId"] = null;
        flight["selectedOfferId"] = "";
        flight["additionalCriteriaMap"] = new JsonObject { ["rollOutTag"] = "GBB" };
        ((JsonObject)offers["preferences"]!)["showGlobalRegionalUpgradeCertificate"] = search.ShowUpgradeCertificates;
        return Body(SearchQuery, criteria);
    }

    /// <summary>
    /// The price-calendar request body: the lowest fare for each day around the search's dates (Delta answers about
    /// five weeks). For a round trip, the days are outbound dates with the return a fixed length later.
    /// </summary>
    public static JsonObject CalendarBody(FlightSearch search, Member? member = null)
    {
        Validate(search);
        var criteria = Criteria(search, member);
        ((JsonObject)criteria["offersCriteria"]!["flightRequestCriteria"]!)["calendarSearch"] = true;
        return Body(CalendarQuery, criteria);
    }

    /// <summary>
    /// The flexible-dates grid request body: each outbound day within <paramref name="days"/> of the first leg's
    /// date, against each return day within <paramref name="days"/> of the second leg's (Delta's "My dates are
    /// flexible"). One way: outbound days only.
    /// </summary>
    public static JsonObject FlexibleDatesBody(FlightSearch search, int days = 3, Member? member = null)
    {
        Validate(search);
        if (search.Kind == TripKind.MultiCity) throw new ArgumentException("Flexible dates work for one-way and round trips only.", nameof(search));
        ArgumentOutOfRangeException.ThrowIfLessThan(days, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(days, 3);
        var criteria = Criteria(search, member);
        var offers = (JsonObject)criteria["offersCriteria"]!;
        offers["resultsPageNum"] = 4;
        foreach (var leg in ((JsonArray)offers["flightRequestCriteria"]!["searchOriginDestination"]!).OfType<JsonObject>())
            leg["calenderDateRequest"] = new JsonObject { ["daysBeforeCnt"] = days, ["daysAfterCnt"] = days };
        return Body(FlexibleDatesQuery, criteria);
    }

    private static JsonObject Body(string query, JsonObject criteria) =>
        new() { ["variables"] = new JsonObject { ["offerSearchCriteria"] = criteria }, ["query"] = query };

    private static JsonObject Criteria(FlightSearch search, Member? member)
    {
        var legs = new JsonArray();
        foreach (var leg in search.Legs)
        {
            legs.Add(new JsonObject
            {
                ["departureLocalTs"] = leg.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T00:00:00",
                ["destinations"] = new JsonArray(new JsonObject { ["airportCode"] = leg.Destination.Trim().ToUpperInvariant() }),
                ["origins"] = new JsonArray(new JsonObject { ["airportCode"] = leg.Origin.Trim().ToUpperInvariant() }),
            });
        }
        var preferences = new JsonObject { ["nonStopOnly"] = search.NonstopOnly, ["refundableOnly"] = search.RefundableOnly };
        if (!search.IncludeBasic) preferences["excludeBrandTypes"] = new JsonArray("BASIC");
        var customers = new JsonArray();
        for (var i = 1; i <= search.Adults; i++)
            customers.Add(new JsonObject { ["passengerTypeCode"] = "ADT", ["passengerId"] = i.ToString(CultureInfo.InvariantCulture) });
        var criteria = new JsonObject
        {
            ["productGroups"] = new JsonArray(new JsonObject { ["productCategoryCode"] = "FLIGHTS" }),
            ["customers"] = customers,
            ["offersCriteria"] = new JsonObject
            {
                ["pricingCriteria"] = new JsonObject { ["priceableIn"] = new JsonArray(search.PriceIn == PriceIn.Miles ? "MILES" : "CURRENCY") },
                ["preferences"] = preferences,
                ["flightRequestCriteria"] = new JsonObject
                {
                    ["sortByBrandId"] = search.Brand.Trim().ToUpperInvariant(),
                    ["searchOriginDestination"] = legs,
                },
            },
        };
        if (member is not null)
        {
            criteria["sender"] = new JsonObject
            {
                ["loyaltyMember"] = new JsonObject
                {
                    ["upgradeEligible"] = member.UpgradeEligible,
                    ["payWithMilesEligible"] = member.PayWithMilesEligible,
                    ["loyaltyProgramTierCode"] = member.TierCode,
                },
            };
        }
        return criteria;
    }

    /// <summary>Checks a search before anything is sent; a bad one is a <see cref="DeltaValidationException"/>.</summary>
    public static void Validate(FlightSearch search)
    {
        ArgumentNullException.ThrowIfNull(search);
        var problems = new List<string>();
        if (search.Legs is not { Count: > 0 }) problems.Add("Give at least one flight (from, to and date).");
        else if (search.Legs.Count > 6) problems.Add("Delta searches at most 6 flights at once.");
        else
        {
            for (var i = 0; i < search.Legs.Count; i++)
            {
                var leg = search.Legs[i];
                if (!IsAirport(leg.Origin)) problems.Add($"Flight {i + 1}: the origin must be a three-letter airport code.");
                if (!IsAirport(leg.Destination)) problems.Add($"Flight {i + 1}: the destination must be a three-letter airport code.");
                if (IsAirport(leg.Origin) && IsAirport(leg.Destination)
                    && string.Equals(leg.Origin.Trim(), leg.Destination.Trim(), StringComparison.OrdinalIgnoreCase))
                    problems.Add($"Flight {i + 1}: the origin and destination are the same.");
                if (i > 0 && leg.Date < search.Legs[i - 1].Date) problems.Add($"Flight {i + 1} leaves before flight {i}.");
            }
        }
        if (search.Adults is < 1 or > 9) problems.Add("Adults must be 1 to 9.");
        if (search.Page < 1) problems.Add("The page starts at 1.");
        if (string.IsNullOrWhiteSpace(search.Brand) || !BrandNames.ContainsKey(search.Brand.Trim()))
            problems.Add($"The brand must be one of {string.Join(", ", BrandNames.Keys)}.");
        if (problems.Count > 0) throw new DeltaValidationException(problems, "flight search");
    }

    private static bool IsAirport(string? code) => code is not null && code.Trim().Length == 3 && code.Trim().All(char.IsAsciiLetter);

    /// <summary>Reads a search-results answer.</summary>
    public static FlightSearchResult ParseSearch(JsonElement root, FlightSearch search)
    {
        var offers = Offers(root);
        var currency = Currency(offers);
        var options = new List<ItineraryOption>();
        foreach (var set in Array(offers, "gqlOffersSets"))
        {
            var trips = Array(set, "trips").Select(ParseTrip).ToList();
            var fares = new List<FareOffer>();
            foreach (var offer in Array(set, "offers"))
            {
                if (ParseFare(offer, currency) is { } fare) fares.Add(fare);
            }
            var tripCertificates = new List<UpgradeCertificate>();
            if (set.TryGetProperty("additionalOfferSetProperties", out var setProps))
            {
                foreach (var name in new[] { "globalUpgradeCertificateTripStatus", "regionalUpgradeCertificateTripStatus" })
                {
                    foreach (var s in Array(setProps, name))
                    {
                        if (Str(s, "upgradeAvailableStatusProductId") is { } code) tripCertificates.Add(TieredCertificate(code, Str(s, "brandId")));
                    }
                }
            }
            options.Add(new ItineraryOption(trips, fares, tripCertificates));
        }
        return new FlightSearchResult(Str(offers, "offerResponseId"), search.Kind, search.PriceIn, search.Page, options);
    }

    /// <summary>Reads a price-calendar answer: one entry per day, in date order.</summary>
    public static IReadOnlyList<CalendarDay> ParseCalendar(JsonElement root)
    {
        var offers = Offers(root);
        var currency = Currency(offers);
        var days = new List<CalendarDay>();
        foreach (var set in Array(offers, "gqlOffersSets"))
        {
            foreach (var offer in Array(set, "offers"))
            {
                var info = FirstFareInformation(offer);
                if (info is not { } fi || !fi.TryGetProperty("priceCalendar", out var cal) || Str(cal, "priceCalendarDate") is not { } text
                    || !TryDate(text, out var date)) continue;
                var props = Prop(offer, "additionalOfferProperties");
                var price = FirstPricing(offer, currency);
                var available = Bool(props, "offered") != false && Bool(offer, "soldOut") != true && price is not null;
                days.Add(new CalendarDay(date, price, available, Int(props, "totalTripStopCnt"), Bool(props, "lowestFareInCalendar") == true));
            }
        }
        return days.OrderBy(d => d.Date).ToList();
    }

    /// <summary>Reads a flexible-dates answer: each outbound date against each return date (one way: no return).</summary>
    public static IReadOnlyList<FlexibleDateFare> ParseFlexibleDates(JsonElement root)
    {
        var offers = Offers(root);
        var currency = Currency(offers);
        var returns = new List<DateOnly>();
        if (offers.TryGetProperty("offerDataList", out var data))
        {
            foreach (var r in Array(data, "flexReturnDates"))
            {
                if (r.ValueKind == JsonValueKind.String && TryDate(r.GetString()!, out var d)) returns.Add(d);
            }
        }
        var cells = new List<FlexibleDateFare>();
        foreach (var set in Array(offers, "gqlOffersSets"))
        {
            if (Str(set, "itineraryDepartureDate") is not { } departs || !TryDate(departs, out var outbound)) continue;
            var i = 0;
            foreach (var offer in Array(set, "offers"))
            {
                DateOnly? back = returns.Count > 0 && i < returns.Count ? returns[i] : null;
                var props = Prop(offer, "additionalOfferProperties");
                var price = FirstPricing(offer, currency);
                cells.Add(new FlexibleDateFare(outbound, back, price, price is not null && Bool(offer, "soldOut") != true,
                    Bool(props, "lowestFare") == true));
                i++;
            }
        }
        return cells;
    }

    /// <summary>Delta's upgrade-certificate code, read (its own labels, from its content service).</summary>
    public static UpgradeCertificate Certificate(string code, string? brand = null) => new(code.ToUpperInvariant() switch
    {
        "UCF" => UpgradeCertificateStatus.RegionalOrGlobal,
        "UCFNO" => UpgradeCertificateStatus.GlobalOnly,
        "UCFNOCX" => UpgradeCertificateStatus.GlobalDominantLeg,
        "UCFNONDOM" => UpgradeCertificateStatus.NotOnDominantLeg,
        "UCNO" => UpgradeCertificateStatus.NotAvailable,
        "UCOA" => UpgradeCertificateStatus.UnknownPartner,
        "" => UpgradeCertificateStatus.None,
        _ => UpgradeCertificateStatus.Other,
    }, code, brand);

    /// <summary>A certificate status for Delta's brand id: the brand as the input names it, with Delta's tier kept.</summary>
    private static UpgradeCertificate TieredCertificate(string code, string? brandId) =>
        Certificate(code, BrandId(brandId)) with { Tier = BrandTier(brandId) };

    private static ItineraryTrip ParseTrip(JsonElement trip)
    {
        var legs = new List<FlightLegInfo>();
        foreach (var segment in Array(trip, "flightSegment"))
        {
            var marketing = Prop(segment, "marketingCarrier");
            var operating = Prop(segment, "operatingCarrier");
            var airline = Str(marketing, "carrierCode") ?? "";
            var operatedBy = Str(operating, "carrierCode");
            var minutes = 0;
            var any = false;
            foreach (var leg in Array(segment, "flightLeg"))
            {
                if (Minutes(Prop(leg, "duration")) is { } m) { minutes += m; any = true; }
            }
            var aircraft = Prop(segment, "aircraft");
            legs.Add(new FlightLegInfo(
                airline,
                Str(marketing, "carrierNum") ?? "",
                Str(segment, "originAirportCode") ?? "",
                Str(segment, "destinationAirportCode") ?? "",
                Str(segment, "scheduledDepartureLocalTs") ?? "",
                Str(segment, "scheduledArrivalLocalTs") ?? "",
                Str(aircraft, "subFleetTypeCode") ?? Str(segment, "aircraftTypeCode"),
                operatedBy is not null && !string.Equals(operatedBy, airline, StringComparison.OrdinalIgnoreCase) ? operatedBy : null,
                any ? minutes : null));
        }
        return new ItineraryTrip(
            Str(trip, "originAirportCode") ?? "",
            Str(trip, "destinationAirportCode") ?? "",
            Str(trip, "scheduledDepartureLocalTs") ?? "",
            Str(trip, "scheduledArrivalLocalTs") ?? "",
            Int(trip, "stopCnt") ?? Math.Max(0, legs.Count - 1),
            Minutes(Prop(trip, "totalTripTime")),
            legs);
    }

    private static FareOffer? ParseFare(JsonElement offer, string? currency)
    {
        if (Str(offer, "offerId") is not { } id) return null;
        var props = Prop(offer, "additionalOfferProperties");
        if (Bool(props, "offered") == false) return null;
        var info = FirstFareInformation(offer);
        Price? price = null, original = null;
        var classes = new List<string>();
        var certificates = new List<UpgradeCertificate>();
        int? seats = null;
        if (info is { } fi)
        {
            seats = Int(fi, "availableSeatCnt");
            if (Array(fi, "farePrice").FirstOrDefault() is { ValueKind: JsonValueKind.Object } fp)
            {
                price = ReadPrice(Prop(fp, "totalFarePrice"), currency);
                original = ReadPrice(Prop(fp, "originalTotalPrice"), currency);
            }
            foreach (var leg in Array(fi, "brandByFlightLegs"))
            {
                if (Str(leg, "cosCode") is { } cos) classes.Add(cos);
                var codes = Array(leg, "globalUpgradeCertificateLegStatus").Concat(Array(leg, "regionalUpgradeCertificateLegStatus"))
                    .Select(s => Str(s, "upgradeAvailableStatusProductId")).OfType<string>().Distinct().ToList();
                certificates.Add(TieredCertificate(codes.Count == 0 ? "" : codes[0], Str(leg, "brandId")));
            }
        }
        price ??= FirstPricing(offer, currency);
        if (price is null) return null;
        return new FareOffer(
            id,
            BrandId(Str(props, "dominantSegmentBrandId")) ?? "",
            price,
            original is not null && original != price ? original : null,
            Bool(props, "refundable") == true,
            Bool(offer, "soldOut") == true || Bool(props, "soldOut") == true || Bool(props, "unavailableForSale") == true,
            seats,
            classes,
            certificates,
            BrandTier(Str(props, "dominantSegmentBrandId")));
    }

    private static JsonElement? FirstFareInformation(JsonElement offer)
    {
        foreach (var item in Array(offer, "offerItems"))
        foreach (var retail in Array(item, "retailItems"))
        {
            if (retail.TryGetProperty("retailItemMetaData", out var meta) && Array(meta, "fareInformation").FirstOrDefault() is { ValueKind: JsonValueKind.Object } fi)
                return fi;
        }
        return null;
    }

    private static Price? FirstPricing(JsonElement offer, string? currency) =>
        Array(offer, "offerPricing").FirstOrDefault() is { ValueKind: JsonValueKind.Object } p ? ReadPrice(Prop(p, "totalAmt"), currency) : null;

    private static Price? ReadPrice(JsonElement? amount, string? currency)
    {
        if (amount is not { ValueKind: JsonValueKind.Object } a) return null;
        decimal? cash = null;
        long? miles = null;
        if (a.TryGetProperty("currencyEquivalentPrice", out var c) && c.ValueKind == JsonValueKind.Object)
        {
            if (c.TryGetProperty("currencyAmt", out var amt) && amt.ValueKind == JsonValueKind.Number) cash = amt.GetDecimal();
            else if (Str(c, "formattedCurrencyAmt") is { } f && decimal.TryParse(f, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)) cash = parsed;
        }
        if (a.TryGetProperty("milesEquivalentPrice", out var m) && m.ValueKind == JsonValueKind.Object
            && m.TryGetProperty("mileCnt", out var count) && count.ValueKind == JsonValueKind.Number)
            miles = count.TryGetInt64(out var whole) ? whole : (long)Math.Round(count.GetDecimal());
        return cash is null && miles is null ? null : new Price(cash, cash is null ? null : currency, miles);
    }

    private static JsonElement Offers(JsonElement root)
    {
        var hasOffers = root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object
                        && d.TryGetProperty("gqlSearchOffers", out var o) && o.ValueKind == JsonValueKind.Object;
        if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0 && !hasOffers)
        {
            var first = errors[0];
            throw new DeltaServiceException($"Delta's flight search refused the request: {Str(first, "message") ?? "no reason given"}", DeltaStep.Lookup, 200);
        }
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("gqlSearchOffers", out var offers) && offers.ValueKind == JsonValueKind.Object)
            return offers;
        throw new DeltaFormatException("Delta's flight search answer did not have the expected shape.");
    }

    private static string? Currency(JsonElement offers) =>
        offers.TryGetProperty("offerDataList", out var data)
        && Array(data, "pricingOptions").FirstOrDefault() is { ValueKind: JsonValueKind.Object } option
        && option.TryGetProperty("pricingOptionDetail", out var detail)
            ? Str(detail, "currencyCode") ?? "USD"
            : "USD";

    /// <summary>
    /// Delta's duration in a search answer's trips and legs: <c>hourCnt</c> and <c>minuteCnt</c> hold the whole elapsed
    /// time (58 hours seen); <c>dayCnt</c> is the change of date from departure to arrival (1 for an overnight flight), not
    /// more time (#500). (A booked trip's <c>originalTrips</c> total counts days as time; it is not read here.)
    /// </summary>
    private static int? Minutes(JsonElement? duration) =>
        duration is { ValueKind: JsonValueKind.Object } d && (Int(d, "hourCnt") is not null || Int(d, "minuteCnt") is not null)
            ? (Int(d, "hourCnt") ?? 0) * 60 + (Int(d, "minuteCnt") ?? 0)
            : null;

    /// <summary>
    /// Delta's fare tiers of a brand, by id, as its answers name them: "Main Classic" (CMAIN), "Main Extra" (EMAIN),
    /// "Delta One Classic" (CD1). Each is the brand the search's brand input names (MAIN, D1) plus its tier (#500).
    /// The captures show CMAIN, EMAIN, CDCP, CFIRST, EFIRST and CD1; the other rows follow their pattern unseen.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, (string Brand, string Tier)> BrandTiers =
        new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase)
        {
            ["CMAIN"] = ("MAIN", "Classic"),
            ["EMAIN"] = ("MAIN", "Extra"),
            ["CDCP"] = ("DCP", "Classic"),
            ["EDCP"] = ("DCP", "Extra"),
            ["CFIRST"] = ("FIRST", "Classic"),
            ["EFIRST"] = ("FIRST", "Extra"),
            ["CDPPS"] = ("DPPS", "Classic"),
            ["CDPS"] = ("DPPS", "Classic"),
            ["EDPPS"] = ("DPPS", "Extra"),
            ["EDPS"] = ("DPPS", "Extra"),
            ["CD1"] = ("D1", "Classic"),
            ["ED1"] = ("D1", "Extra"),
        };

    /// <summary>A brand id as the search's brand input names it (CMAIN reads MAIN); any other id is kept as Delta sent it.</summary>
    public static string? BrandId(string? id) => id is not null && BrandTiers.TryGetValue(id, out var t) ? t.Brand : id;

    /// <summary>The fare tier a brand id names ("Classic", "Extra"), or null for a plain brand or an id not known.</summary>
    public static string? BrandTier(string? id) => id is not null && BrandTiers.TryGetValue(id, out var t) ? t.Tier : null;

    /// <summary>Delta writes calendar dates as <c>2027-1-03</c>: month without its leading zero.</summary>
    private static bool TryDate(string text, out DateOnly date) =>
        DateOnly.TryParseExact(text, ["yyyy-MM-dd", "yyyy-M-dd", "yyyy-M-d", "yyyy-MM-d"], CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static IEnumerable<JsonElement> Array(JsonElement? element, string name) =>
        element is { ValueKind: JsonValueKind.Object } e && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray()
            : [];

    private static JsonElement? Prop(JsonElement? element, string name) =>
        element is { ValueKind: JsonValueKind.Object } e && e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    private static string? Str(JsonElement? element, string name) =>
        Prop(element, name) is { } v ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        } : null;

    private static int? Int(JsonElement? element, string name) =>
        Prop(element, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt32(out var i) ? i : null;

    private static bool? Bool(JsonElement? element, string name) =>
        Prop(element, name) is { } v && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    private static string Resource(string name)
    {
        var assembly = typeof(DeltaShop).Assembly;
        using var stream = assembly.GetManifestResourceStream($"Multiplex.Sites.Delta.Shop.{name}")
                           ?? throw new InvalidOperationException($"The embedded query {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
