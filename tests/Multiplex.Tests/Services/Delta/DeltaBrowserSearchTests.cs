using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Multiplex.Sites.Delta.Shop;
using Multiplex.Tests.Services.TripIt;
using Multiplex.Web.Services.Delta;

namespace Multiplex.Tests.Services.Delta;

/// <summary>
/// Delta flight search with no sign-in (#496): the Delta connector's search tools, through its MCP address on the real
/// host, with a stand-in for Delta's page in the server's browser. Every fare here is invented.
/// </summary>
public sealed class DeltaBrowserSearchTests : IDisposable
{
    private static readonly object[] SeaJfk = [new { origin = "SEA", destination = "JFK", date = "2027-02-17" }];

    private readonly FakeSearchPage _page = new();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly McpTestClient _mcp;

    public DeltaBrowserSearchTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDeltaSearchPage>();
            services.AddSingleton<IDeltaSearchPage>(_page);
        }));
        _mcp = new McpTestClient(_factory.CreateClient(), token: null, path: "/delta/mcp");
    }

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task A_search_needs_no_sign_in_and_returns_Deltas_flights_priced_as_a_guest()
    {
        var (isError, answer) = await _mcp.CallAsync("delta_search_flights", new { flights = SeaJfk, price_in_miles = true });

        Assert.False(isError, answer);
        var result = JsonDocument.Parse(answer).RootElement;
        Assert.Equal("guest", result.GetProperty("priced_as").GetString());
        var itinerary = result.GetProperty("itineraries")[0];
        Assert.Equal("DL100", itinerary.GetProperty("trips")[0].GetProperty("flights")[0].GetProperty("flight").GetString());
        Assert.Equal(30000, itinerary.GetProperty("fares")[0].GetProperty("miles").GetInt64());
        var call = Assert.Single(_page.Calls);
        Assert.Equal(DeltaPageView.Search, call.View);
        Assert.Null(call.Profile);
        Assert.Equal(PriceIn.Miles, call.Search.PriceIn);
        Assert.False(call.Search.IncludeBasic);
        Assert.False(call.Search.RefundableOnly);
    }

    [Fact]
    public async Task Fares_show_the_brand_as_asked_for_with_Deltas_tier_beside_it()
    {
        var classicAndExtra = FakeSearchPage.SearchAnswer
            .Replace("\"offers\":[{\"offerId\":\"o1\"", "\"offers\":[{\"offerId\":\"o2\",\"additionalOfferProperties\":{\"offered\":true,\"dominantSegmentBrandId\":\"EMAIN\"},\"offerPricing\":[{\"totalAmt\":{\"currencyEquivalentPrice\":{\"formattedCurrencyAmt\":\"5.60\"},\"milesEquivalentPrice\":{\"mileCnt\":45000}}}]},{\"offerId\":\"o1\"")
            .Replace("\"dominantSegmentBrandId\":\"MAIN\"", "\"dominantSegmentBrandId\":\"CMAIN\"")
            .Replace("\"brandId\":\"MAIN\"", "\"brandId\":\"CMAIN\"");
        _page.Answer = _ => new DeltaPageAnswer(classicAndExtra, AsMember: false);

        var (isError, answer) = await _mcp.CallAsync("delta_search_flights", new { flights = SeaJfk, price_in_miles = true });

        Assert.False(isError, answer);
        var fares = JsonDocument.Parse(answer).RootElement.GetProperty("itineraries")[0].GetProperty("fares");
        Assert.Equal([("MAIN", "Extra"), ("MAIN", "Classic")],
            fares.EnumerateArray().Select(f => (f.GetProperty("brand").GetString(), f.GetProperty("fare_tier").GetString())));
        var certificate = fares.EnumerateArray().Single(f => f.GetProperty("fare_tier").GetString() == "Classic")
            .GetProperty("upgrade_certificates_by_flight")[0];
        Assert.Equal(("MAIN", "Classic"), (certificate.GetProperty("brand").GetString(), certificate.GetProperty("fare_tier").GetString()));
    }

    [Fact]
    public async Task A_guest_answer_says_upgrade_certificate_status_needs_a_sign_in()
    {
        var (_, guest) = await _mcp.CallAsync("delta_search_flights", new { flights = SeaJfk, price_in_miles = true });
        _page.Answer = _ => new DeltaPageAnswer(FakeSearchPage.SearchAnswer, AsMember: true);
        var (_, member) = await _mcp.CallAsync("delta_search_flights", new { flights = SeaJfk, price_in_miles = true });

        Assert.Contains("needs a Delta sign-in", JsonDocument.Parse(guest).RootElement.GetProperty("note").GetString());
        Assert.False(JsonDocument.Parse(member).RootElement.TryGetProperty("note", out _));
    }

    [Fact]
    public async Task Nonstop_only_keeps_only_the_nonstop_itineraries()
    {
        _page.Answer = _ => new DeltaPageAnswer(FakeSearchPage.NonstopAndOneStop, AsMember: false);

        var (isError, answer) = await _mcp.CallAsync("delta_search_flights", new { flights = SeaJfk, nonstop_only = true });

        Assert.False(isError, answer);
        var itineraries = JsonDocument.Parse(answer).RootElement.GetProperty("itineraries");
        var only = Assert.Single(itineraries.EnumerateArray());
        Assert.Equal(0, only.GetProperty("trips")[0].GetProperty("stops").GetInt32());
    }

    [Fact]
    public async Task The_price_calendar_reads_Deltas_calendar_answer()
    {
        _page.Answer = _ => new DeltaPageAnswer(FakeSearchPage.CalendarAnswer, AsMember: false);

        var (isError, answer) = await _mcp.CallAsync("delta_price_calendar", new { flights = SeaJfk, price_in_miles = true });

        Assert.False(isError, answer);
        var days = JsonDocument.Parse(answer).RootElement.GetProperty("days");
        Assert.Equal(["2027-01-03", "2027-01-04"], days.EnumerateArray().Select(d => d.GetProperty("date").GetString()));
        Assert.Equal(DeltaPageView.PriceCalendar, Assert.Single(_page.Calls).View);
    }

    [Fact]
    public async Task Flexible_dates_read_Deltas_grid()
    {
        _page.Answer = _ => new DeltaPageAnswer(FakeSearchPage.FlexAnswer, AsMember: false);

        var (isError, answer) = await _mcp.CallAsync("delta_flexible_dates",
            new { flights = new[] { new { origin = "SEA", destination = "JFK", date = "2027-01-10" }, new { origin = "JFK", destination = "SEA", date = "2027-01-17" } } });

        Assert.False(isError, answer);
        var fares = JsonDocument.Parse(answer).RootElement.GetProperty("fares");
        Assert.Equal(4, fares.GetArrayLength());
        Assert.Equal("2027-01-18", fares[3].GetProperty("returns").GetString());
        Assert.Equal(DeltaPageView.FlexibleDates, Assert.Single(_page.Calls).View);
    }

    [Fact]
    public async Task A_multi_city_search_is_refused_before_a_browser_opens()
    {
        var (isError, answer) = await _mcp.CallAsync("delta_search_flights", new
        {
            flights = new[]
            {
                new { origin = "SEA", destination = "JFK", date = "2027-02-17" },
                new { origin = "JFK", destination = "ATL", date = "2027-02-20" },
            },
        });

        Assert.True(isError);
        Assert.Contains("one-way and round trips only", answer);
        Assert.Empty(_page.Calls);
    }

    [Fact]
    public async Task A_bot_shield_refusal_in_the_browser_says_so()
    {
        _page.Fail = new DeltaPageException("Delta's bot shield refused the search in the server's browser just now; try again later.");

        var (isError, answer) = await _mcp.CallAsync("delta_search_flights", new { flights = SeaJfk });

        Assert.True(isError);
        Assert.Contains("bot shield", answer);
    }

    [Fact]
    public async Task Deltas_own_refusal_of_a_search_is_passed_on()
    {
        _page.Answer = _ => new DeltaPageAnswer("""{"errors":[{"message":"RetailOfferError"}],"data":{"gqlSearchOffers":null}}""", AsMember: false);

        var (isError, answer) = await _mcp.CallAsync("delta_search_flights", new { flights = SeaJfk });

        Assert.True(isError);
        Assert.Contains("RetailOfferError", answer);
    }

    [Fact]
    public async Task The_Delta_address_lists_its_search_tools_as_read_only()
    {
        var tools = (await _mcp.ListToolsAsync()).ToDictionary(t => t.GetProperty("name").GetString()!);

        foreach (var name in new[] { "delta_search_flights", "delta_price_calendar", "delta_flexible_dates" })
            Assert.True(tools[name].GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean(), name);
    }

    // The form Delta's page is given.

    private static FlightSearch Search(params SearchLeg[] legs) => new(legs);

    [Fact]
    public void A_one_way_miles_search_fills_in_the_form_as_a_person_would()
    {
        var plan = DeltaFormPlan.For(Search(new SearchLeg("sea", "jfk", new DateOnly(2027, 2, 17))) with { PriceIn = PriceIn.Miles }, DeltaPageView.Search);

        Assert.Equal(("One Way", "SEA", "JFK", 1, "Delta Main"), (plan.TripType, plan.Origin, plan.Destination, plan.Passengers, plan.BrandLabel));
        Assert.Equal(["February 17, 2027"], plan.Dates);
        Assert.True(plan.ShopWithMiles);
        Assert.False(plan.FlexibleDates);
        Assert.False(plan.IncludeBasic);
        Assert.False(plan.RefundableOnly);
    }

    [Fact]
    public void A_round_trip_picks_both_dates_and_the_grid_views_tick_flexible_dates()
    {
        var search = Search(new SearchLeg("SEA", "JFK", new DateOnly(2027, 1, 10)), new SearchLeg("JFK", "SEA", new DateOnly(2027, 1, 17)));

        var plan = DeltaFormPlan.For(search with { Brand = "D1", Adults = 2 }, DeltaPageView.FlexibleDates);

        Assert.Equal("Round Trip", plan.TripType);
        Assert.Equal(["January 10, 2027", "January 17, 2027"], plan.Dates);
        Assert.True(plan.FlexibleDates);
        Assert.Equal(("Delta One", 2), (plan.BrandLabel, plan.Passengers));
        Assert.True(DeltaFormPlan.For(search, DeltaPageView.PriceCalendar).FlexibleDates);
    }

    [Fact]
    public void Basic_economy_is_Main_with_Include_Basic_ticked()
    {
        var plan = DeltaFormPlan.For(Search(new SearchLeg("SEA", "JFK", new DateOnly(2027, 2, 17))) with { Brand = "BE" }, DeltaPageView.Search);

        Assert.Equal(("Delta Main", true), (plan.BrandLabel, plan.IncludeBasic));
    }

    [Fact]
    public void A_later_page_of_results_is_refused()
    {
        var e = Assert.Throws<DeltaPageException>(() =>
            DeltaFormPlan.For(Search(new SearchLeg("SEA", "JFK", new DateOnly(2027, 2, 17))) with { Page = 2 }, DeltaPageView.Search));

        Assert.Contains("page 1", e.Message);
    }

    [Theory]
    [InlineData("https://offer-api-prd.delta.com/prd/rm-offer-gql", "POST", true)]
    [InlineData("https://offer-api-prd.delta.com/prd/rm-offer-gql", "OPTIONS", false)]
    [InlineData("https://www.delta.com/prd/rm-offer-gql", "POST", false)]
    [InlineData("http://offer-api-prd.delta.com/prd/rm-offer-gql", "POST", false)]
    public void Only_Deltas_search_call_is_read(string url, string method, bool read) =>
        Assert.Equal(read, DeltaSearchPage.IsSearchCall(url, method));

    [Fact]
    public void A_bearer_token_means_Deltas_page_searched_as_the_member()
    {
        Assert.True(DeltaSearchPage.SentAsMember([new("Authorization", "Bearer abc")]));
        Assert.False(DeltaSearchPage.SentAsMember([new("authorization", "GUEST")]));
        Assert.False(DeltaSearchPage.SentAsMember(null));
    }

    [Fact]
    public async Task The_page_waits_for_the_route_it_needs_and_reports_a_shield_refusal()
    {
        var answers = new DeltaSearchPage.Answers();
        answers.Add("dates", new DeltaPageAnswer("{\"d\":1}", false));
        answers.Add("search", new DeltaPageAnswer("{\"s\":1}", true));
        answers.Add("calendar", (DeltaPageAnswer?)null);

        var search = await answers.NextAsync(["search"], CancellationToken.None);
        var refused = await Assert.ThrowsAsync<DeltaPageException>(() => answers.NextAsync(["calendar"], CancellationToken.None));

        Assert.Equal(("search", "{\"s\":1}", true), (search.Route, search.Answer.Json, search.Answer.AsMember));
        Assert.Contains("bot shield", refused.Message);
        Assert.True(refused.ShieldRefused);
        Assert.False(new DeltaPageException("Delta's page does not know the airport XYZ.").ShieldRefused);
    }

    [Fact]
    public async Task A_refusal_that_overtakes_a_slower_answer_is_not_lost()
    {
        // A refused call has no body to read, so it is known before the answer that came first (#575).
        var answers = new DeltaSearchPage.Answers();
        var body = new TaskCompletionSource<DeltaPageAnswer?>(TaskCreationOptions.RunContinuationsAsynchronously);
        answers.Add("trips", body.Task);
        answers.Add("encrypt", (DeltaPageAnswer?)null);

        // The wait for the body runs out once, as the page check does every few seconds, and keeps its place.
        using (var poll = new CancellationTokenSource(TimeSpan.FromMilliseconds(50)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answers.NextAsync(["trips"], poll.Token));
        var trip = answers.NextAsync(["trips"], CancellationToken.None);
        body.SetResult(new DeltaPageAnswer("{}", false));

        Assert.Equal("trips", (await trip).Route);
        using var end = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.True((await Assert.ThrowsAsync<DeltaPageException>(() => answers.NextAsync(["encrypt"], end.Token))).ShieldRefused);
    }

    [Fact]
    public async Task An_answer_whose_body_is_gone_is_passed_over()
    {
        var answers = new DeltaSearchPage.Answers();
        answers.Add("trips", Task.FromException<DeltaPageAnswer?>(new InvalidOperationException("the page moved on")));
        answers.Add("trips", new DeltaPageAnswer("{}", false));

        Assert.Equal("{}", (await answers.NextAsync(["trips"], CancellationToken.None)).Answer.Json);
    }

    [Fact]
    public async Task Waiting_for_an_answer_stops_when_Deltas_page_shows_its_rapid_search_error()
    {
        var answers = new DeltaSearchPage.Answers();
        var reads = 0;

        var refused = await Assert.ThrowsAsync<DeltaPageException>(() => DeltaSearchPage.NextOrRefusedAsync(answers, ["search"],
            _ => Task.FromResult(++reads < 3 ? "Searching..." : "Something went wrong. #SFAF052_444"), TimeSpan.FromMilliseconds(10),
            CancellationToken.None));

        Assert.True(refused.ShieldRefused);
        Assert.Equal(3, reads);
    }

    [Fact]
    public async Task Waiting_for_an_answer_returns_it_when_it_comes_after_a_page_check()
    {
        var answers = new DeltaSearchPage.Answers();
        var reads = 0;

        var result = await DeltaSearchPage.NextOrRefusedAsync(answers, ["search"], _ =>
        {
            if (++reads == 2) answers.Add("search", new DeltaPageAnswer("{}", false));
            return Task.FromResult("Searching...");
        }, TimeSpan.FromMilliseconds(10), CancellationToken.None);

        Assert.Equal("search", result.Route);
    }

    [Theory]
    [InlineData(444, true)]
    [InlineData(403, true)]
    [InlineData(200, false)]
    public void A_response_in_the_page_is_read_for_its_route_refusal_and_sign_in(int status, bool refused)
    {
        var seen = DeltaSearchPage.Answers.Read("https://offer-api-prd.delta.com/prd/rm-offer-gql", "POST", (System.Net.HttpStatusCode)status,
            [new("X-App-Route", "calendar"), new("authorization", "Bearer t")]);

        Assert.Equal(("calendar", refused, true), seen);
        Assert.Null(DeltaSearchPage.Answers.Read("https://www.delta.com/flightsearch/book-a-flight", "GET", System.Net.HttpStatusCode.OK, null));
    }

    [Fact]
    public void Passengers_are_chosen_by_either_text_Deltas_box_may_show()
    {
        Assert.Equal(["1", "1 Passenger"], DeltaSearchPage.PassengerChoices(1));
        Assert.Equal(["3", "3 Passengers"], DeltaSearchPage.PassengerChoices(3));
    }

    /// <summary>A stand-in for Delta's page in the server's browser.</summary>
    public sealed class FakeSearchPage : IDeltaSearchPage
    {
        public List<(FlightSearch Search, DeltaPageView View, DeltaPageProfile? Profile)> Calls { get; } = [];
        public Func<DeltaPageView, DeltaPageAnswer> Answer { get; set; } = _ => new DeltaPageAnswer(SearchAnswer, AsMember: false);
        public Exception? Fail { get; set; }

        public Task<DeltaPageAnswer> ReadAsync(FlightSearch search, DeltaPageView view, DeltaPageProfile? profile, CancellationToken ct)
        {
            Calls.Add((search, view, profile));
            return Fail is not null ? Task.FromException<DeltaPageAnswer>(Fail) : Task.FromResult(Answer(view));
        }

        public const string SearchAnswer = """
            {"data":{"gqlSearchOffers":{"offerResponseId":"r","gqlOffersSets":[{
              "trips":[{"originAirportCode":"SEA","destinationAirportCode":"JFK","scheduledDepartureLocalTs":"2027-02-17T08:00","scheduledArrivalLocalTs":"2027-02-17T16:30","stopCnt":0,
                "flightSegment":[{"originAirportCode":"SEA","destinationAirportCode":"JFK","marketingCarrier":{"carrierCode":"DL","carrierNum":"100"},"operatingCarrier":{"carrierCode":"DL"}}]}],
              "offers":[{"offerId":"o1","additionalOfferProperties":{"offered":true,"dominantSegmentBrandId":"MAIN"},
                "offerItems":[{"retailItems":[{"retailItemMetaData":{"fareInformation":[{"brandByFlightLegs":[{"brandId":"MAIN","cosCode":"X",
                  "globalUpgradeCertificateLegStatus":[{"upgradeAvailableStatusProductId":"UCF"}]}],
                  "farePrice":[{"totalFarePrice":{"currencyEquivalentPrice":{"formattedCurrencyAmt":"5.60"},"milesEquivalentPrice":{"mileCnt":30000}}}]}]}}]}]}]}]}}}
            """;

        public const string NonstopAndOneStop = """
            {"data":{"gqlSearchOffers":{"offerResponseId":"r","gqlOffersSets":[
              {"trips":[{"originAirportCode":"SEA","destinationAirportCode":"JFK","stopCnt":0,
                "flightSegment":[{"originAirportCode":"SEA","destinationAirportCode":"JFK","marketingCarrier":{"carrierCode":"DL","carrierNum":"100"}}]}],"offers":[]},
              {"trips":[{"originAirportCode":"SEA","destinationAirportCode":"JFK","stopCnt":1,
                "flightSegment":[{"originAirportCode":"SEA","destinationAirportCode":"MSP","marketingCarrier":{"carrierCode":"DL","carrierNum":"200"}},
                                 {"originAirportCode":"MSP","destinationAirportCode":"JFK","marketingCarrier":{"carrierCode":"DL","carrierNum":"300"}}]}],"offers":[]}]}}}
            """;

        public const string CalendarAnswer = """
            {"data":{"gqlSearchOffers":{"gqlOffersSets":[{"offers":[
              {"offerId":"c2","offerItems":[{"retailItems":[{"retailItemMetaData":{"fareInformation":[{"priceCalendar":{"priceCalendarDate":"2027-1-04"}}]}}]}],
               "additionalOfferProperties":{"offered":true,"totalTripStopCnt":0,"lowestFareInCalendar":true},"soldOut":false,
               "offerPricing":[{"totalAmt":{"currencyEquivalentPrice":{"formattedCurrencyAmt":"5.60"},"milesEquivalentPrice":{"mileCnt":90000}}}]},
              {"offerId":"c1","offerItems":[{"retailItems":[{"retailItemMetaData":{"fareInformation":[{"priceCalendar":{"priceCalendarDate":"2027-1-03"}}]}}]}],
               "additionalOfferProperties":{"offered":true,"totalTripStopCnt":1},"soldOut":false,
               "offerPricing":[{"totalAmt":{"currencyEquivalentPrice":{"formattedCurrencyAmt":"5.60"},"milesEquivalentPrice":{"mileCnt":120000}}}]}]}]}}}
            """;

        public const string FlexAnswer = """
            {"data":{"gqlSearchOffers":{"gqlOffersSets":[
              {"itineraryDepartureDate":"2027-01-10","offers":[
                {"offerId":"f1","additionalOfferProperties":{"lowestFare":false},"offerPricing":[{"totalAmt":{"currencyEquivalentPrice":{"currencyAmt":99.5}}}]},
                {"offerId":"f2","additionalOfferProperties":{"lowestFare":false},"offerPricing":[{"totalAmt":{"currencyEquivalentPrice":{"currencyAmt":120}}}]}]},
              {"itineraryDepartureDate":"2027-01-11","offers":[
                {"offerId":"f3","additionalOfferProperties":{"lowestFare":false},"offerPricing":[{"totalAmt":{"currencyEquivalentPrice":{"currencyAmt":101}}}]},
                {"offerId":"f4","additionalOfferProperties":{"lowestFare":true},"offerPricing":[{"totalAmt":{"currencyEquivalentPrice":{"currencyAmt":80}}}]}]}],
              "offerDataList":{"flexReturnDates":["2027-01-17","2027-01-18"],"pricingOptions":[{"pricingOptionDetail":{"currencyCode":"USD"}}]}}}}
            """;
    }
}
