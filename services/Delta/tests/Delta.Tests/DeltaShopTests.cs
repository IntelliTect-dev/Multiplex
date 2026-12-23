using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Multiplex.Sites.Delta.Shop;
using Multiplex.Sites.Delta.SkyMiles;

namespace Multiplex.Sites.Delta.Tests;

/// <summary>
/// The flight shopping call: the request a delta.com page sends, and reading Delta's answer. Every answer here is
/// invented, in the shape Delta's search returned on 2026-12-20 (issue #343); no recorded value is copied.
/// </summary>
public sealed class DeltaShopTests
{
    private static readonly DateOnly Out = new(2027, 2, 17);
    private static readonly DateOnly Back = new(2027, 2, 24);

    private static FlightSearch RoundTrip(PriceIn priceIn = PriceIn.Cash, bool includeBasic = false) =>
        new([new SearchLeg("sea", "ICN", Out), new SearchLeg("ICN", "SEA", Back)], priceIn, IncludeBasic: includeBasic);

    [Fact]
    public void A_search_excludes_basic_and_refundable_only_by_default_and_asks_for_upgrade_certificates()
    {
        var body = DeltaShop.SearchBody(RoundTrip());
        var offers = body["variables"]!["offerSearchCriteria"]!["offersCriteria"]!;

        Assert.Equal("""["BASIC"]""", offers["preferences"]!["excludeBrandTypes"]!.ToJsonString());
        Assert.False((bool)offers["preferences"]!["refundableOnly"]!);
        Assert.True((bool)offers["preferences"]!["showGlobalRegionalUpgradeCertificate"]!);
        Assert.Equal("""["CURRENCY"]""", offers["pricingCriteria"]!["priceableIn"]!.ToJsonString());
        var legs = offers["flightRequestCriteria"]!["searchOriginDestination"]!.AsArray();
        Assert.Equal("SEA", (string?)legs[0]!["origins"]![0]!["airportCode"]);
        Assert.Equal("2027-02-24T00:00:00", (string?)legs[1]!["departureLocalTs"]);
        Assert.Contains("gqlSearchOffers", (string?)body["query"]);
    }

    [Fact]
    public void Including_basic_drops_the_exclusion_and_miles_prices_in_miles()
    {
        var offers = DeltaShop.SearchBody(RoundTrip(PriceIn.Miles, includeBasic: true))["variables"]!["offerSearchCriteria"]!["offersCriteria"]!;

        Assert.Null(offers["preferences"]!["excludeBrandTypes"]);
        Assert.Equal("""["MILES"]""", offers["pricingCriteria"]!["priceableIn"]!.ToJsonString());
    }

    [Fact]
    public void A_signed_in_search_sends_the_members_tier()
    {
        var criteria = DeltaShop.SearchBody(RoundTrip(), new DeltaShop.Member("DM"))["variables"]!["offerSearchCriteria"]!;

        Assert.Equal("DM", (string?)criteria["sender"]!["loyaltyMember"]!["loyaltyProgramTierCode"]);
    }

    [Fact]
    public void The_trip_kind_follows_the_legs()
    {
        Assert.Equal(TripKind.RoundTrip, RoundTrip().Kind);
        Assert.Equal(TripKind.OneWay, new FlightSearch([new SearchLeg("SEA", "JFK", Out)]).Kind);
        Assert.Equal(TripKind.MultiCity,
            new FlightSearch([new SearchLeg("SEA", "ICN", Out), new SearchLeg("ICN", "MLE", Back)]).Kind);
    }

    [Fact]
    public void A_bad_search_is_refused_with_every_problem_before_anything_is_sent()
    {
        var ex = Assert.Throws<DeltaValidationException>(() => DeltaShop.SearchBody(
            new FlightSearch([new SearchLeg("SEATTLE", "SEA", Back), new SearchLeg("SEA", "ICN", Out)], Adults: 0, Brand: "GOLD")));

        Assert.StartsWith("The flight search is not valid:", ex.Message);
        Assert.Contains(ex.Problems, p => p.Contains("origin must be a three-letter airport code"));
        Assert.Contains(ex.Problems, p => p.Contains("leaves before"));
        Assert.Contains(ex.Problems, p => p.Contains("Adults"));
        Assert.Contains(ex.Problems, p => p.Contains("brand"));
    }

    [Fact]
    public void The_calendar_and_flexible_dates_bodies_ask_for_those_views()
    {
        var calendar = DeltaShop.CalendarBody(RoundTrip());
        Assert.True((bool)calendar["variables"]!["offerSearchCriteria"]!["offersCriteria"]!["flightRequestCriteria"]!["calendarSearch"]!);
        Assert.Contains("priceCalendar", (string?)calendar["query"]);

        var dates = DeltaShop.FlexibleDatesBody(RoundTrip(), days: 2);
        var leg = dates["variables"]!["offerSearchCriteria"]!["offersCriteria"]!["flightRequestCriteria"]!["searchOriginDestination"]![0]!;
        Assert.Equal(2, (int)leg["calenderDateRequest"]!["daysBeforeCnt"]!);
        Assert.Throws<ArgumentException>(() => DeltaShop.FlexibleDatesBody(
            new FlightSearch([new SearchLeg("SEA", "ICN", Out), new SearchLeg("ICN", "MLE", Back)])));
    }

    [Fact]
    public void A_search_answer_reads_flights_fares_and_upgrade_certificates_per_trip_and_leg()
    {
        using var doc = JsonDocument.Parse(SearchAnswer);
        var result = DeltaShop.ParseSearch(doc.RootElement, RoundTrip(PriceIn.Miles));

        Assert.Equal("resp-1", result.ResponseId);
        var option = Assert.Single(result.Itineraries);
        var trip = Assert.Single(option.Trips);
        Assert.Equal(1, trip.Stops);
        Assert.Equal(2, trip.Legs.Count);
        Assert.Equal("DL", trip.Legs[0].Airline);
        Assert.Equal("1234", trip.Legs[0].FlightNumber);
        Assert.Equal("KE", trip.Legs[1].OperatedBy);
        Assert.Equal(129, trip.Legs[0].DurationMinutes);
        // Delta's dayCnt is the date change (arrives the next day); hourCnt already holds every elapsed hour.
        Assert.Equal(16 * 60 + 5, trip.DurationMinutes);

        Assert.Equal(UpgradeCertificateStatus.GlobalOnly, Assert.Single(option.UpgradeCertificates).Status);
        var fare = Assert.Single(option.Fares);
        Assert.Equal("D1", fare.Brand);
        Assert.Equal(new Price(19.99m, "USD", 250000), fare.Price);
        Assert.Equal(300000, fare.PriceBeforeDiscount!.Miles);
        Assert.True(fare.Refundable);
        Assert.Equal(4, fare.SeatsLeft);
        Assert.Equal(["Z", "J"], fare.FareClasses);
        Assert.Equal([UpgradeCertificateStatus.RegionalOrGlobal, UpgradeCertificateStatus.UnknownPartner],
            fare.LegUpgradeCertificates.Select(c => c.Status));
        Assert.Equal("250,000 miles + 19.99 USD", fare.Price.ToString());
    }

    [Fact]
    public void An_overnight_flight_lasts_its_hours_not_an_extra_day()
    {
        var answer = JsonNode.Parse(SearchAnswer)!;
        var leg = answer["data"]!["gqlSearchOffers"]!["gqlOffersSets"]![0]!["trips"]![0]!["flightSegment"]![0]!["flightLeg"]![0]!;
        // DL452 as Delta answered on xr12: SEA 23:11 -> JFK 07:25 the next day.
        leg["duration"] = JsonNode.Parse("""{"dayCnt":1,"hourCnt":5,"minuteCnt":14}""");
        using var doc = JsonDocument.Parse(answer.ToJsonString());

        var trip = DeltaShop.ParseSearch(doc.RootElement, RoundTrip(PriceIn.Miles)).Itineraries[0].Trips[0];

        Assert.Equal(314, trip.Legs[0].DurationMinutes);
    }

    [Theory]
    [InlineData("CMAIN", "MAIN", "Classic")]
    [InlineData("EMAIN", "MAIN", "Extra")]
    [InlineData("CDCP", "DCP", "Classic")]
    [InlineData("CFIRST", "FIRST", "Classic")]
    [InlineData("CD1", "D1", "Classic")]
    [InlineData("CDPS", "DPPS", "Classic")]
    [InlineData("D1", "D1", null)]
    [InlineData("CVSCL", "CVSCL", null)]
    public void Fares_name_brands_as_the_brand_input_does_and_keep_Deltas_tier(string delta, string shown, string? tier)
    {
        var answer = JsonNode.Parse(SearchAnswer)!;
        var set = answer["data"]!["gqlSearchOffers"]!["gqlOffersSets"]![0]!;
        set["additionalOfferSetProperties"]!["globalUpgradeCertificateTripStatus"]![0]!["brandId"] = delta;
        var offer = set["offers"]![0]!;
        offer["additionalOfferProperties"]!["dominantSegmentBrandId"] = delta;
        foreach (var leg in offer["offerItems"]![0]!["retailItems"]![0]!["retailItemMetaData"]!["fareInformation"]![0]!["brandByFlightLegs"]!.AsArray())
            leg!["brandId"] = delta;
        using var doc = JsonDocument.Parse(answer.ToJsonString());

        var option = DeltaShop.ParseSearch(doc.RootElement, RoundTrip(PriceIn.Miles)).Itineraries[0];
        var fare = option.Fares[0];

        Assert.Equal((shown, tier), (fare.Brand, fare.Tier));
        Assert.All(fare.LegUpgradeCertificates, c => Assert.Equal(shown, c.Brand));
        Assert.Equal(shown, Assert.Single(option.UpgradeCertificates).Brand);
    }

    [Fact]
    public void An_offer_Delta_does_not_offer_is_left_out()
    {
        var answer = JsonNode.Parse(SearchAnswer)!;
        answer["data"]!["gqlSearchOffers"]!["gqlOffersSets"]![0]!["offers"]![0]!["additionalOfferProperties"]!["offered"] = false;
        using var doc = JsonDocument.Parse(answer.ToJsonString());

        Assert.Empty(Assert.Single(DeltaShop.ParseSearch(doc.RootElement, RoundTrip()).Itineraries).Fares);
    }

    [Fact]
    public void A_graphql_refusal_is_reported_and_an_unknown_shape_is_a_format_error()
    {
        using var refused = JsonDocument.Parse("""{"errors":[{"message":"Invalid airport"}]}""");
        Assert.Contains("Invalid airport", Assert.Throws<DeltaServiceException>(() => DeltaShop.ParseSearch(refused.RootElement, RoundTrip())).Message);

        using var odd = JsonDocument.Parse("""{"data":{}}""");
        Assert.Throws<DeltaFormatException>(() => DeltaShop.ParseSearch(odd.RootElement, RoundTrip()));
    }

    [Fact]
    public void The_calendar_reads_each_day_in_order_with_its_lowest_fare()
    {
        using var doc = JsonDocument.Parse(CalendarAnswer);
        var days = DeltaShop.ParseCalendar(doc.RootElement);

        Assert.Equal([new DateOnly(2027, 1, 3), new DateOnly(2027, 1, 4), new DateOnly(2027, 1, 5)], days.Select(d => d.Date));
        Assert.Equal(120000, days[0].Price!.Miles);
        Assert.True(days[1].Lowest);
        Assert.False(days[2].Available);
    }

    [Fact]
    public void The_flexible_dates_grid_pairs_each_outbound_day_with_each_return_day()
    {
        using var doc = JsonDocument.Parse(FlexAnswer);
        var cells = DeltaShop.ParseFlexibleDates(doc.RootElement);

        Assert.Equal(4, cells.Count);
        Assert.Equal((new DateOnly(2027, 1, 10), (DateOnly?)new DateOnly(2027, 1, 17)), (cells[0].Departs, cells[0].Returns));
        Assert.Equal((new DateOnly(2027, 1, 11), (DateOnly?)new DateOnly(2027, 1, 18)), (cells[3].Departs, cells[3].Returns));
        Assert.True(cells[3].Lowest);
        Assert.Equal(99.5m, cells[0].Price!.Cash);
    }

    [Theory]
    [InlineData("UCF", UpgradeCertificateStatus.RegionalOrGlobal)]
    [InlineData("UCFNO", UpgradeCertificateStatus.GlobalOnly)]
    [InlineData("UCFNOCX", UpgradeCertificateStatus.GlobalDominantLeg)]
    [InlineData("UCFNONDOM", UpgradeCertificateStatus.NotOnDominantLeg)]
    [InlineData("UCNO", UpgradeCertificateStatus.NotAvailable)]
    [InlineData("UCOA", UpgradeCertificateStatus.UnknownPartner)]
    [InlineData("UCXYZ", UpgradeCertificateStatus.Other)]
    public void Each_upgrade_certificate_code_reads_as_Delta_labels_it(string code, UpgradeCertificateStatus status) =>
        Assert.Equal(status, DeltaShop.Certificate(code).Status);

    [Fact]
    public async Task A_signed_in_call_sends_the_session_cookie_its_hosts_token_and_an_honest_user_agent()
    {
        var handler = new Answering(HttpStatusCode.OK, SearchAnswer);
        using var client = new DeltaSkyMilesClient(new HttpClient(handler));

        await client.SearchFlightsAsync(Session, RoundTrip());

        var sent = Assert.Single(handler.Sent);
        Assert.Equal(DeltaShop.Endpoint, sent.Uri);
        Assert.Equal("a=1; b=2", sent.Headers["Cookie"]);
        Assert.Equal("Bearer shop-token", sent.Headers["Authorization"]);
        Assert.Equal("dcom-shop", sent.Headers["x-app-type"]);
        Assert.Equal("search", sent.Headers["x-app-route"]);
        Assert.StartsWith("Multiplex-Delta/", sent.Headers["User-Agent"]);
        Assert.DoesNotContain("http", sent.Headers["User-Agent"]);
    }

    [Fact]
    public async Task The_account_read_uses_the_account_pages_token()
    {
        var handler = new Answering(HttpStatusCode.OK, AccountAnswer);
        using var client = new DeltaSkyMilesClient(new HttpClient(handler));

        var account = await client.GetAccountAsync(Session);

        Assert.Equal("Bearer www-token", handler.Sent.Single().Headers["Authorization"]);
        Assert.Equal("w=1", handler.Sent.Single().Headers["Cookie"]);
        Assert.Equal("9000000001", account.Number);
        Assert.Equal(123456, account.MilesBalance);
        Assert.Equal("Gold Medallion", account.Medallion);
        Assert.True(account.MillionMiler);
        Assert.Equal(["Example Card"], account.Cards);
    }

    [Theory]
    [InlineData(444, typeof(DeltaBlockedException))]
    [InlineData(401, typeof(DeltaSignedOutException))]
    [InlineData(403, typeof(DeltaBlockedException))]
    [InlineData(500, typeof(DeltaServiceException))]
    public async Task A_refusal_says_what_kind_it_is(int status, Type expected)
    {
        using var client = new DeltaSkyMilesClient(new HttpClient(new Answering((HttpStatusCode)status, "<html>Access Denied</html>")));

        var ex = await Assert.ThrowsAnyAsync<DeltaException>(() => client.SearchFlightsAsync(Session, RoundTrip()));

        Assert.IsType(expected, ex);
    }

    [Fact]
    public async Task A_403_from_Delta_itself_on_its_account_pages_means_sign_in_again()
    {
        using var client = new DeltaSkyMilesClient(new HttpClient(new Answering(HttpStatusCode.Forbidden, """{"error":"unauthorized"}""")));

        await Assert.ThrowsAsync<DeltaSignedOutException>(() => client.GetAccountAsync(Session));
    }

    [Fact]
    public async Task A_host_refusing_a_token_it_never_minted_while_the_account_pages_take_it_is_not_called_signed_out()
    {
        var noShopToken = Session with { Tokens = new Dictionary<string, string> { ["www.delta.com"] = "www-token" } };
        var handler = new ByHost { [DeltaSession.ShopHost] = (HttpStatusCode.Unauthorized, "{}"), ["www.delta.com"] = (HttpStatusCode.OK, AccountAnswer) };
        using var client = new DeltaSkyMilesClient(new HttpClient(handler));

        var ex = await Assert.ThrowsAsync<DeltaServiceException>(() => client.SearchFlightsAsync(noShopToken, RoundTrip()));

        Assert.Contains("signing in again will not change this", ex.Message);
    }

    [Fact]
    public async Task A_host_refusing_a_token_it_never_minted_after_the_sign_in_ended_means_sign_in_again()
    {
        var noShopToken = Session with { Tokens = new Dictionary<string, string> { ["www.delta.com"] = "www-token" } };
        var handler = new ByHost { [DeltaSession.ShopHost] = (HttpStatusCode.Unauthorized, "{}"), ["www.delta.com"] = (HttpStatusCode.Unauthorized, "{}") };
        using var client = new DeltaSkyMilesClient(new HttpClient(handler));

        await Assert.ThrowsAsync<DeltaSignedOutException>(() => client.SearchFlightsAsync(noShopToken, RoundTrip()));
    }

    [Fact]
    public void Miles_written_with_a_fraction_still_read()
    {
        var answer = SearchAnswer.Replace("\"mileCnt\":250000", "\"mileCnt\":250000.0", StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(answer);

        Assert.Equal(250000, DeltaShop.ParseSearch(doc.RootElement, RoundTrip()).Itineraries[0].Fares[0].Price.Miles);
    }

    [Fact]
    public void An_error_with_an_empty_result_reports_Deltas_message()
    {
        using var doc = JsonDocument.Parse("""{"errors":[{"message":"No flights"}],"data":{"gqlSearchOffers":null}}""");

        Assert.Contains("No flights", Assert.Throws<DeltaServiceException>(() => DeltaShop.ParseSearch(doc.RootElement, RoundTrip())).Message);
    }

    [Fact]
    public void An_account_answer_that_is_not_signed_in_means_sign_in_again()
    {
        using var doc = JsonDocument.Parse("""{"loggedIn":false}""");
        Assert.Throws<DeltaSignedOutException>(() => DeltaSkyMilesClient.ParseAccount(doc.RootElement));
    }

    [Fact]
    public void A_session_survives_its_round_trip_and_a_broken_one_reads_as_none()
    {
        var back = DeltaSession.FromJson(Session.ToJson())!;

        Assert.Equal(Session.AccountId, back.AccountId);
        Assert.Equal("a=1; b=2", back.CookieFor("offer-api-prd.delta.com"));
        Assert.Null(back.CookieFor("other.delta.com"));
        Assert.Null(back.CookieFor("example.com"));
        Assert.Equal("shop-token", back.TokenFor("offer-api-prd.delta.com"));
        Assert.Null(back.TokenFor("unknown.delta.com"));
        Assert.Null(DeltaSession.FromJson("{"));
        Assert.Null(DeltaSession.FromJson("""{"accountId":"","cookies":{"www.delta.com":"x"}}"""));
        Assert.Null(DeltaSession.FromJson("""{"accountId":"1","cookies":{}}"""));
    }

    private static readonly DeltaSession Session = new("9000000001",
        new Dictionary<string, string> { ["www.delta.com"] = "w=1", ["offer-api-prd.delta.com"] = "a=1; b=2" },
        new Dictionary<string, string> { ["www.delta.com"] = "www-token", ["offer-api-prd.delta.com"] = "shop-token" },
        new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));

    private const string SearchAnswer = """
        {"data":{"gqlSearchOffers":{"offerResponseId":"resp-1","gqlOffersSets":[{
          "trips":[{"tripId":"1","scheduledDepartureLocalTs":"2027-02-17T08:00","scheduledArrivalLocalTs":"2027-02-18T14:05",
            "originAirportCode":"SEA","destinationAirportCode":"ICN","stopCnt":1,"totalTripTime":{"dayCnt":1,"hourCnt":16,"minuteCnt":5},
            "flightSegment":[
              {"originAirportCode":"SEA","destinationAirportCode":"SLC","scheduledDepartureLocalTs":"2027-02-17T08:00","scheduledArrivalLocalTs":"2027-02-17T11:09",
               "marketingCarrier":{"carrierCode":"DL","carrierNum":"1234"},"operatingCarrier":{"carrierCode":"DL","carrierNum":"1234"},
               "aircraft":{"subFleetTypeCode":"739"},"flightLeg":[{"duration":{"dayCnt":0,"hourCnt":2,"minuteCnt":9}}]},
              {"originAirportCode":"SLC","destinationAirportCode":"ICN","scheduledDepartureLocalTs":"2027-02-17T13:00","scheduledArrivalLocalTs":"2027-02-18T14:05",
               "marketingCarrier":{"carrierCode":"DL","carrierNum":"7000"},"operatingCarrier":{"carrierCode":"KE","carrierNum":"18"},
               "aircraft":{"subFleetTypeCode":"77W"},"flightLeg":[{"duration":{"dayCnt":0,"hourCnt":12,"minuteCnt":5}}]}]}],
          "additionalOfferSetProperties":{"globalUpgradeCertificateTripStatus":[{"brandId":"D1","upgradeAvailableStatusProductId":"UCFNO"}]},
          "offers":[{"offerId":"offer-1","soldOut":false,
            "additionalOfferProperties":{"offered":true,"dominantSegmentBrandId":"D1","refundable":true,"soldOut":false,"unavailableForSale":false},
            "offerItems":[{"retailItems":[{"retailItemMetaData":{"fareInformation":[{"availableSeatCnt":4,
              "brandByFlightLegs":[
                {"brandId":"D1","cosCode":"Z","globalUpgradeCertificateLegStatus":[{"upgradeAvailableStatusProductId":"UCF"}],"regionalUpgradeCertificateLegStatus":[]},
                {"brandId":"D1","cosCode":"J","globalUpgradeCertificateLegStatus":[{"upgradeAvailableStatusProductId":"UCOA"}]}],
              "farePrice":[{"totalFarePrice":{"currencyEquivalentPrice":{"formattedCurrencyAmt":"19.99"},"milesEquivalentPrice":{"mileCnt":250000}},
                "originalTotalPrice":{"currencyEquivalentPrice":{"formattedCurrencyAmt":"19.99"},"milesEquivalentPrice":{"mileCnt":300000}}}]}]}}]}]}]}],
          "offerDataList":{"pricingOptions":[{"pricingOptionDetail":{"currencyCode":"USD"}}]}}}}
        """;

    private const string CalendarAnswer = """
        {"data":{"gqlSearchOffers":{"gqlOffersSets":[{"offers":[
          {"offerId":"c2","offerItems":[{"retailItems":[{"retailItemMetaData":{"fareInformation":[{"priceCalendar":{"priceCalendarDate":"2027-1-04"}}]}}]}],
           "additionalOfferProperties":{"offered":true,"totalTripStopCnt":0,"lowestFareInCalendar":true},"soldOut":false,
           "offerPricing":[{"totalAmt":{"currencyEquivalentPrice":{"formattedCurrencyAmt":"5.60"},"milesEquivalentPrice":{"mileCnt":90000}}}]},
          {"offerId":"c1","offerItems":[{"retailItems":[{"retailItemMetaData":{"fareInformation":[{"priceCalendar":{"priceCalendarDate":"2027-1-03"}}]}}]}],
           "additionalOfferProperties":{"offered":true,"totalTripStopCnt":1},"soldOut":false,
           "offerPricing":[{"totalAmt":{"currencyEquivalentPrice":{"formattedCurrencyAmt":"5.60"},"milesEquivalentPrice":{"mileCnt":120000}}}]},
          {"offerId":"c3","offerItems":[{"retailItems":[{"retailItemMetaData":{"fareInformation":[{"priceCalendar":{"priceCalendarDate":"2027-1-05"}}]}}]}],
           "additionalOfferProperties":{"offered":false},"soldOut":true}]}]}}}
        """;

    private const string FlexAnswer = """
        {"data":{"gqlSearchOffers":{"gqlOffersSets":[
          {"itineraryDepartureDate":"2027-01-10","offers":[
            {"offerId":"f1","additionalOfferProperties":{"lowestFare":false},"offerPricing":[{"totalAmt":{"currencyEquivalentPrice":{"currencyAmt":99.5}}}]},
            {"offerId":"f2","additionalOfferProperties":{"lowestFare":false},"offerPricing":[{"totalAmt":{"currencyEquivalentPrice":{"currencyAmt":120}}}]}]},
          {"itineraryDepartureDate":"2027-01-11","offers":[
            {"offerId":"f3","additionalOfferProperties":{"lowestFare":false},"offerPricing":[{"totalAmt":{"currencyEquivalentPrice":{"currencyAmt":101}}}]},
            {"offerId":"f4","additionalOfferProperties":{"lowestFare":true},"offerPricing":[{"totalAmt":{"currencyEquivalentPrice":{"currencyAmt":80}}}]}]}],
          "offerDataList":{"flexReturnDates":["2027-01-17","2027-01-18"],"pricingOptions":[{"pricingOptionDetail":{"currencyCode":"USD"}}]}}}}
        """;

    private const string AccountAnswer = """
        {"smNumber":"9000000001","firstName":"Pat","lastName":"Doe","smBalance":"123456","membershipLevel":"GM",
         "medallionMemberDesc":"Gold Medallion","MQMBalance":"0","millionMiler":true,"enrollmentDate":"2001-01-01",
         "usrProvdPrefHomeArptCd":"SEA","cobrandCardtypeDescList":"Example Card","isSkyClubMember":"N","loggedIn":true}
        """;

    /// <summary>Answers each host with its own status and body.</summary>
    private sealed class ByHost : HttpMessageHandler, System.Collections.IEnumerable
    {
        private readonly Dictionary<string, (HttpStatusCode, string)> _answers = new(StringComparer.OrdinalIgnoreCase);

        public (HttpStatusCode, string) this[string host] { set => _answers[host] = value; }

        public System.Collections.IEnumerator GetEnumerator() => _answers.GetEnumerator();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = _answers[request.RequestUri!.Host];
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    /// <summary>Answers every request with one status and body, and keeps what was sent.</summary>
    private sealed class Answering(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<(Uri Uri, Dictionary<string, string> Headers, string Body)> Sent { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(" ", h.Value), StringComparer.OrdinalIgnoreCase);
            Sent.Add((request.RequestUri!, headers, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
