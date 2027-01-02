using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Multiplex.Sites.Delta.SkyMiles;
using Multiplex.Server.Auth;
using Multiplex.Server.SignIn;
using Multiplex.Tests.Auth;
using Multiplex.Tests.Identity;
using Multiplex.Tests.Services.TripIt;
using Multiplex.Web.Services.Delta;
using PuppeteerSharp;

namespace Multiplex.Tests.Services.Delta;

/// <summary>
/// The Delta connector's signed-in tools through its MCP address, on the real host with its real sign-in protection, an
/// in-memory session store and a fake delta.com. Every number, cookie and token here is invented.
/// </summary>
public sealed class DeltaSkyMilesTests : IClassFixture<DeltaSkyMilesTests.App>, IDisposable
{
    private readonly string Member = "9" + Random.Shared.NextInt64(100_000_000, 999_999_999).ToString(System.Globalization.CultureInfo.InvariantCulture);
    private readonly App _app;
    private readonly McpTestClient _mcp;

    public DeltaSkyMilesTests(App app)
    {
        _app = app;
        _app.Reset();
        _app.Store.Put(Member, Session(Member, "www-token-1"));
        _mcp = _app.McpFor(Member);
    }

    public void Dispose() => _app.Reset();

    private static DeltaSession Session(string account, string token) => new(account,
        new Dictionary<string, string> { ["www.delta.com"] = $"isin=1; acct={account}; w={token}" },
        new Dictionary<string, string> { ["www.delta.com"] = token }, DateTimeOffset.UtcNow);

    [Fact]
    public async Task The_address_refuses_a_request_without_a_token()
    {
        var driver = new OAuthDriver(_app);
        driver.Http.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.7"); // Not from this machine.
        var response = await driver.InitializeAsync("/delta/mcp", accessToken: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("scope=\"delta\"", response.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_address_lists_the_tools_and_only_the_cancel_is_destructive()
    {
        var tools = await _mcp.ListToolsAsync();

        Assert.Equal(["delta_cancel_trip", "delta_find_trip", "delta_flexible_dates", "delta_get_account", "delta_get_trip", "delta_list_trips",
                "delta_prepare_booking", "delta_preview_cancel", "delta_price_calendar", "delta_reimbursement_form_options",
                "delta_request_reimbursement", "delta_search_flights"],
            tools.Select(t => t.GetProperty("name").GetString()).Order());
        Assert.Equal(["delta_cancel_trip", "delta_request_reimbursement"], tools
            .Where(t => !t.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean())
            .Select(t => t.GetProperty("name").GetString()).Order());
        Assert.True(tools.Single(t => t.GetProperty("name").GetString() == "delta_cancel_trip")
            .GetProperty("annotations").GetProperty("destructiveHint").GetBoolean());
    }

    [Fact]
    public async Task The_account_is_read_with_the_persons_own_session()
    {
        var (isError, answer) = await _mcp.CallAsync("delta_get_account", new { });

        Assert.False(isError, answer);
        var account = JsonDocument.Parse(answer).RootElement;
        Assert.Equal(Member, account.GetProperty("skymiles_number").GetString());
        Assert.Equal(54321, account.GetProperty("miles").GetInt64());
        Assert.Equal("Silver Medallion", account.GetProperty("medallion").GetString());
        var sent = Assert.Single(_app.Delta.Sent);
        Assert.Equal("Bearer www-token-1", sent.Authorization);
        Assert.Equal($"isin=1; acct={Member}; w=www-token-1", sent.Cookie);
    }

    [Fact]
    public async Task A_session_Delta_treats_as_signed_out_is_renewed_once_then_the_call_succeeds()
    {
        _app.Delta.RefusedTokens.Add("www-token-1");
        _app.Refresher.Next = () => Session(Member, "www-token-2").ToJson();

        var (isError, answer) = await _mcp.CallAsync("delta_get_account", new { });

        Assert.False(isError, answer);
        Assert.Equal(1, _app.Refresher.Calls);
        Assert.Equal(["Bearer www-token-1", "Bearer www-token-2"], _app.Delta.Sent.Select(s => s.Authorization));
    }

    [Fact]
    public async Task A_sign_in_that_cannot_be_renewed_gives_the_sign_in_page()
    {
        _app.Delta.RefusedTokens.Add("www-token-1");

        var (isError, answer) = await _mcp.CallAsync("delta_get_account", new { });

        Assert.True(isError);
        Assert.Contains($"Sign in again at {AuthTestApp.BaseUrl}/connect/delta?p=direct", answer);
    }

    [Fact]
    public async Task A_search_runs_in_Deltas_page_on_the_persons_saved_profile_and_says_member_pricing()
    {
        _app.Page.Answer = _ => new DeltaPageAnswer(DeltaBrowserSearchTests.FakeSearchPage.SearchAnswer, AsMember: true);

        var (isError, answer) = await _mcp.CallAsync("delta_search_flights",
            new { flights = new[] { new { origin = "SEA", destination = "JFK", date = "2027-02-17" } }, price_in_miles = true });

        Assert.False(isError, answer);
        var result = JsonDocument.Parse(answer).RootElement;
        Assert.Equal("member", result.GetProperty("priced_as").GetString());
        var fare = result.GetProperty("itineraries")[0].GetProperty("fares")[0];
        Assert.Equal(30000, fare.GetProperty("miles").GetInt64());
        Assert.Equal("RegionalOrGlobal", fare.GetProperty("upgrade_certificates_by_flight")[0].GetProperty("status").GetString());
        var call = Assert.Single(_app.Page.Calls);
        Assert.Equal(new DeltaPageProfile(TestPeople.OwnerOf(), Member), call.Profile);
        Assert.Empty(_app.Delta.Sent);
    }

    [Fact]
    public async Task My_trips_are_listed_on_the_persons_saved_profile()
    {
        var (isError, answer) = await _mcp.CallAsync("delta_list_trips", new { });

        Assert.False(isError, answer);
        var trip = JsonDocument.Parse(answer).RootElement.GetProperty("trips")[0];
        Assert.Equal(("ABC123", "SEA"), (trip.GetProperty("confirmation").GetString(), trip.GetProperty("origin").GetString()));
        Assert.Equal(new DeltaPageProfile(TestPeople.OwnerOf(), Member), Assert.Single(_app.Trips.ListProfiles));
        Assert.Empty(_app.Delta.Sent);
    }

    [Fact]
    public async Task A_trip_is_read_on_the_persons_saved_profile()
    {
        _app.Trips.Answer = new DeltaPageAnswer(DeltaTripToolsTests.FakeTripPage.Booking, AsMember: true);

        var (isError, answer) = await _mcp.CallAsync("delta_get_trip", new { confirmation_number = "ABC123", first_name = "Alex", last_name = "Sample" });

        Assert.False(isError, answer);
        Assert.True(JsonDocument.Parse(answer).RootElement.GetProperty("signed_in").GetBoolean());
        Assert.Equal(new DeltaPageProfile(TestPeople.OwnerOf(), Member), Assert.Single(_app.Trips.Trips).Profile);
    }

    [Fact]
    public async Task A_google_flights_link_is_prepared_on_the_persons_saved_profile()
    {
        var (isError, answer) = await _mcp.CallAsync("delta_prepare_booking", new { delta_link = Multiplex.Sites.Delta.Tests.HandoffFixtures.Link });

        Assert.False(isError, answer);
        Assert.Equal(412.30m, JsonDocument.Parse(answer).RootElement.GetProperty("price").GetProperty("total").GetDecimal());
        Assert.Equal(new DeltaPageProfile(TestPeople.OwnerOf(), Member), Assert.Single(_app.Booking.Calls).Profile);
        Assert.Empty(_app.Delta.Sent);
    }

    [Fact]
    public async Task A_cancel_preview_then_its_token_cancels_on_the_persons_saved_profile()
    {
        var (isError, answer) = await _mcp.CallAsync("delta_preview_cancel",
            new { confirmation_number = "ZZZ999", first_name = "Alex", last_name = "Sample" });
        Assert.False(isError, answer);
        var token = JsonDocument.Parse(answer).RootElement.GetProperty("refund_options")[0].GetProperty("confirm_token").GetString();
        Assert.Empty(_app.Cancel.Sent);

        (isError, answer) = await _mcp.CallAsync("delta_cancel_trip",
            new { confirmation_number = "ZZZ999", first_name = "Alex", last_name = "Sample", refund_option = "ECREDIT", confirm_token = token });

        Assert.False(isError, answer);
        Assert.True(JsonDocument.Parse(answer).RootElement.GetProperty("cancelled").GetBoolean());
        Assert.Single(_app.Cancel.Sent);
        Assert.Equal(new DeltaPageProfile(TestPeople.OwnerOf(), Member), _app.Cancel.Profile);
        Assert.Empty(_app.Delta.Sent);
    }

    [Fact]
    public async Task A_bad_search_is_refused_before_anything_is_sent()
    {
        var (isError, answer) = await _mcp.CallAsync("delta_search_flights",
            new { flights = new[] { new { origin = "SEATTLE", destination = "JFK", date = "17/02/2027" } } });

        Assert.True(isError);
        Assert.Contains("yyyy-MM-dd", answer);
        Assert.Empty(_app.Page.Calls);
        Assert.Empty(_app.Delta.Sent);
    }

    [Fact]
    public async Task The_calendar_and_flexible_dates_also_search_on_the_persons_profile()
    {
        var leg = new[] { new { origin = "SEA", destination = "JFK", date = "2027-01-10" } };
        _app.Page.Answer = view => new DeltaPageAnswer(view == DeltaPageView.PriceCalendar
            ? DeltaBrowserSearchTests.FakeSearchPage.CalendarAnswer : DeltaBrowserSearchTests.FakeSearchPage.FlexAnswer, AsMember: false);

        var (calendarError, calendar) = await _mcp.CallAsync("delta_price_calendar", new { flights = leg });
        var (datesError, dates) = await _mcp.CallAsync("delta_flexible_dates", new { flights = leg });

        Assert.False(calendarError, calendar);
        Assert.False(datesError, dates);
        Assert.Equal("guest", JsonDocument.Parse(calendar).RootElement.GetProperty("priced_as").GetString());
        Assert.Equal([DeltaPageView.PriceCalendar, DeltaPageView.FlexibleDates], _app.Page.Calls.Select(c => c.View));
        Assert.All(_app.Page.Calls, c => Assert.Equal(Member, c.Profile?.AccountId));
    }

    // Without a Delta sign-in (#579).

    private async Task<(McpTestClient Mcp, OAuthDriver Driver, OAuthDriver.Tokens Tokens)> ConnectedWithoutSigningInAsync()
    {
        var driver = new OAuthDriver(_app);
        var tokens = await driver.ConnectWithoutAccountAsync(AuthTestApp.BaseUrl + "/delta/mcp", "delta");
        return (new McpTestClient(_app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }),
            () => Task.FromResult(tokens.AccessToken), "/delta/mcp"), driver, tokens);
    }

    /// <summary>What a sign-in on the home page leaves behind, with no agent involved.</summary>
    private async Task SignedInElsewhereAsync(string account, string? owner = null)
    {
        owner ??= TestPeople.OwnerOf();
        await _app.Services.GetRequiredService<SiteAccountIndex>().UpsertAsync(owner, OAuthDriver.Account(account, "delta"), CancellationToken.None);
        await _app.Services.GetRequiredService<SiteSessionStore>().SetAsync(owner, "delta", account, Session(account, "www-token-1").ToJson(), CancellationToken.None);
    }

    private static readonly object SeaJfk = new { flights = new[] { new { origin = "SEA", destination = "JFK", date = "2027-02-17" } }, price_in_miles = true };

    [Theory]
    [InlineData("delta_get_account")]
    [InlineData("delta_list_trips")]
    [InlineData("delta_prepare_booking")]
    [InlineData("delta_preview_cancel")]
    [InlineData("delta_cancel_trip")]
    public async Task Without_a_sign_in_an_account_tool_gives_the_sign_in_page_and_asks_Delta_nothing(string tool)
    {
        var (mcp, _, _) = await ConnectedWithoutSigningInAsync();

        var (isError, answer) = await mcp.CallAsync(tool, new
        {
            delta_link = Multiplex.Sites.Delta.Tests.HandoffFixtures.Link,
            confirmation_number = "ZZZ999", first_name = "Alex", last_name = "Sample", refund_option = "ECREDIT", confirm_token = "x",
        });

        Assert.True(isError);
        Assert.Contains($"{AuthTestApp.BaseUrl}/connect/delta?p=direct", answer);
        Assert.Empty(_app.Delta.Sent);
        Assert.Empty(_app.Trips.ListProfiles);
        Assert.Empty(_app.Booking.Calls);
        Assert.Null(_app.Cancel.Profile);
    }

    [Fact]
    public async Task Without_a_sign_in_a_search_and_a_trip_lookup_run_as_a_guest()
    {
        var (mcp, _, _) = await ConnectedWithoutSigningInAsync();

        var (searchError, search) = await mcp.CallAsync("delta_search_flights", SeaJfk);
        var (tripError, trip) = await mcp.CallAsync("delta_get_trip", new { confirmation_number = "ABC123", first_name = "Alex", last_name = "Sample" });

        Assert.False(searchError, search);
        Assert.False(tripError, trip);
        Assert.Null(Assert.Single(_app.Page.Calls).Profile);
        Assert.Null(Assert.Single(_app.Trips.Trips).Profile);
    }

    [Fact]
    public async Task A_sign_in_made_later_reaches_an_app_already_connected()
    {
        var (mcp, _, _) = await ConnectedWithoutSigningInAsync();
        await SignedInElsewhereAsync(Member);

        var (accountError, account) = await mcp.CallAsync("delta_get_account", new { });
        var (searchError, search) = await mcp.CallAsync("delta_search_flights", SeaJfk);

        Assert.False(accountError, account);
        Assert.Equal(Member, JsonDocument.Parse(account).RootElement.GetProperty("skymiles_number").GetString());
        Assert.False(searchError, search);
        Assert.Equal(new DeltaPageProfile(TestPeople.OwnerOf(), Member), Assert.Single(_app.Page.Calls).Profile);
    }

    [Fact]
    public async Task Another_persons_sign_in_is_never_used()
    {
        var (mcp, _, _) = await ConnectedWithoutSigningInAsync();
        await SignedInElsewhereAsync(Member, TestPeople.OwnerOf(TestPeople.Friend));

        var (isError, answer) = await mcp.CallAsync("delta_get_account", new { });

        Assert.True(isError, answer);
        Assert.Empty(_app.Delta.Sent);
    }

    [Fact]
    public async Task With_two_sign_ins_and_no_way_to_tell_which_no_account_is_used()
    {
        var (mcp, _, _) = await ConnectedWithoutSigningInAsync();
        await SignedInElsewhereAsync(Member);
        await SignedInElsewhereAsync("9000000002");

        var (isError, answer) = await mcp.CallAsync("delta_get_account", new { });

        Assert.True(isError, answer);
        Assert.Contains("choose the account, at " + AuthTestApp.BaseUrl + "/connect/delta?p=direct", answer);
        Assert.Empty(_app.Delta.Sent);

        // The page in that answer records the choice, and the same connection then works.
        await _app.Services.GetRequiredService<PersonSiteAccounts>()
            .ChooseAsync(TestPeople.OwnerOf(), OAuthDriver.Account(Member, "delta"), CancellationToken.None);
        (isError, answer) = await mcp.CallAsync("delta_get_account", new { });

        Assert.False(isError, answer);
        Assert.Equal(Member, JsonDocument.Parse(answer).RootElement.GetProperty("skymiles_number").GetString());
    }

    [Fact]
    public async Task A_connection_that_names_an_account_keeps_it_when_the_person_chooses_another()
    {
        await SignedInElsewhereAsync("9000000002");
        await _app.Services.GetRequiredService<PersonSiteAccounts>()
            .ChooseAsync(TestPeople.OwnerOf(), OAuthDriver.Account("9000000002", "delta"), CancellationToken.None);

        var (isError, answer) = await _mcp.CallAsync("delta_list_trips", new { });

        Assert.False(isError, answer);
        Assert.Equal(Member, Assert.Single(_app.Trips.ListProfiles).AccountId);
    }

    [Fact]
    public async Task A_cancel_previewed_on_one_account_is_not_confirmed_on_another()
    {
        var (mcp, _, _) = await ConnectedWithoutSigningInAsync();
        var people = _app.Services.GetRequiredService<PersonSiteAccounts>();
        await SignedInElsewhereAsync(Member);
        await SignedInElsewhereAsync("9000000002");
        await people.ChooseAsync(TestPeople.OwnerOf(), OAuthDriver.Account(Member, "delta"), CancellationToken.None);
        var (_, preview) = await mcp.CallAsync("delta_preview_cancel", new { confirmation_number = "ZZZ999", first_name = "Alex", last_name = "Sample" });
        var token = JsonDocument.Parse(preview).RootElement.GetProperty("refund_options")[0].GetProperty("confirm_token").GetString();

        await people.ChooseAsync(TestPeople.OwnerOf(), OAuthDriver.Account("9000000002", "delta"), CancellationToken.None);
        var (isError, answer) = await mcp.CallAsync("delta_cancel_trip",
            new { confirmation_number = "ZZZ999", first_name = "Alex", last_name = "Sample", refund_option = "ECREDIT", confirm_token = token });

        Assert.True(isError);
        Assert.Contains("Nothing was cancelled", answer);
        Assert.Empty(_app.Cancel.Sent);
    }

    [Fact]
    public async Task A_trip_list_Delta_signed_out_gives_the_sign_in_page()
    {
        _app.Trips.Fail = new DeltaPageException($"Delta signed you out. {DeltaTripPage.SignInAgain}.");

        var (isError, answer) = await _mcp.CallAsync("delta_list_trips", new { });

        Assert.True(isError);
        Assert.Contains($"{DeltaTripPage.SignInAgain} at {AuthTestApp.BaseUrl}/connect/delta?p=direct", answer);
    }

    [Fact]
    public async Task Ending_one_persons_sign_in_leaves_other_accounts_and_people_connected_to_theirs()
    {
        var driver = new OAuthDriver(_app);
        var owner = TestPeople.OwnerOf();
        async Task<string?> AccountOfAsync(OAuthDriver.Tokens tokens)
        {
            var endpoint = _app.Services.GetRequiredService<AuthenticatedEndpoints>().FindBySlug("delta")!;
            var user = await _app.Services.GetRequiredService<TokenService>().ValidateAsync(tokens.AccessToken, endpoint, CancellationToken.None);
            return user!.FindFirst(SiteClaims.AccountId)?.Value;
        }
        var ended = await driver.ConnectAsync(OAuthDriver.Account("9000000004", "delta"), AuthTestApp.BaseUrl + "/delta/mcp", "delta");
        var other = await driver.ConnectAsync(OAuthDriver.Account("9000000005", "delta"), AuthTestApp.BaseUrl + "/delta/mcp", "delta");

        await driver.Revoker.RevokeAccountAsync(TestPeople.OwnerOf(TestPeople.Friend), "delta", "9000000004", CancellationToken.None);
        Assert.Equal("9000000004", await AccountOfAsync(ended));
        await driver.Revoker.RevokeAccountAsync(owner, "delta", "9000000004", CancellationToken.None);

        Assert.Null(await AccountOfAsync(ended));
        Assert.Equal("9000000005", await AccountOfAsync(other));
    }

    [Fact]
    public async Task The_tools_page_runs_Delta_with_and_without_a_sign_in()
    {
        var runner = _app.Services.GetRequiredService<Multiplex.Server.Mcp.WebToolRunner>();
        var person = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new(SiteClaims.Owner, TestPeople.OwnerOf())], authenticationType: Multiplex.Server.Identity.MultiplexIdentity.CookieScheme));
        Task<Multiplex.Server.Mcp.WebToolRun> RunAsync(string tool) =>
            runner.RunAsync(person, "delta", tool, new Dictionary<string, JsonElement>(), CancellationToken.None);

        var guest = Assert.IsType<Multiplex.Server.Mcp.WebToolRun.Ran>(await RunAsync("delta_reimbursement_form_options"));
        await SignedInElsewhereAsync(Member);
        var member = Assert.IsType<Multiplex.Server.Mcp.WebToolRun.Ran>(await RunAsync("delta_get_account"));

        Assert.Null(guest.Account);
        Assert.NotEqual(true, guest.Result.IsError);
        Assert.Equal(Member, member.Account?.AccountId);
        Assert.NotEqual(true, member.Result.IsError);
    }

    [Theory]
    [InlineData("delta-skymiles", HttpStatusCode.Redirect, "/connect/delta?p=direct")]
    [InlineData("Delta-SkyMiles", HttpStatusCode.Redirect, "/connect/delta?p=direct")]
    [InlineData("never-served", HttpStatusCode.NotFound, null)]
    public async Task A_sign_in_link_with_the_former_slug_leads_to_the_new_page(string slug, HttpStatusCode status, string? location)
    {
        var (_, cookie) = await TestPeople.SignInAsync(_app.Services);
        using var client = _app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("Cookie", cookie);

        var response = await client.GetAsync($"/connect/{slug}?p=direct");
        var page = await client.GetAsync("/connect/delta?p=direct");

        Assert.Equal((status, location), (response.StatusCode, response.Headers.Location?.OriginalString));
        Assert.Contains("Sign in to Delta", await page.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_combined_connection_lists_every_Delta_tool_without_a_sign_in()
    {
        var tokens = await new OAuthDriver(_app).ConnectWithoutAccountAsync(AuthTestApp.BaseUrl + "/all/mcp", "all");
        var all = new McpTestClient(_app.CreateClient(), () => Task.FromResult(tokens.AccessToken), "/all/mcp");
        var (own, _, _) = await ConnectedWithoutSigningInAsync();
        static IEnumerable<string?> Names(IEnumerable<JsonElement> tools) =>
            tools.Select(t => t.GetProperty("name").GetString()).Where(n => n!.StartsWith("delta_", StringComparison.Ordinal)).Order();

        var listed = Names(await all.ListToolsAsync()).ToList();

        Assert.Equal(12, listed.Count);
        Assert.Equal(Names(await own.ListToolsAsync()), listed);
        foreach (var tool in new[] { "delta_get_account", "delta_list_trips" })
        {
            var (isError, answer) = await all.CallAsync(tool, new { });
            Assert.True(isError);
            Assert.Contains($"{AuthTestApp.BaseUrl}/connect/delta?p=direct", answer);
        }
        Assert.Empty(_app.Delta.Sent);
    }

    /// <summary>The combined connection (#580) treats a service with an optional sign-in as its own address does.</summary>
    [Fact]
    public async Task In_the_combined_connection_Delta_also_works_without_an_account()
    {
        var driver = new OAuthDriver(_app);
        var tokens = await driver.ConnectWithoutAccountAsync(AuthTestApp.BaseUrl + "/all/mcp", "all");
        var all = new McpTestClient(_app.CreateClient(), () => Task.FromResult(tokens.AccessToken), "/all/mcp");
        await SignedInElsewhereAsync(Member);
        await SignedInElsewhereAsync("9000000002");

        var (searchError, search) = await all.CallAsync("delta_search_flights", SeaJfk);
        var (accountError, account) = await all.CallAsync("delta_get_account", new { });

        Assert.False(searchError, search);
        Assert.Null(Assert.Single(_app.Page.Calls).Profile);
        Assert.True(accountError);
        Assert.Contains("choose the account, at " + AuthTestApp.BaseUrl + "/connect/delta?p=direct", account);
    }

    [Fact]
    public async Task In_the_combined_connection_a_missing_session_does_not_hide_why_a_tool_without_sign_in_failed()
    {
        var driver = new OAuthDriver(_app);
        var tokens = await driver.ConnectWithoutAccountAsync(AuthTestApp.BaseUrl + "/all/mcp", "all");
        var all = new McpTestClient(_app.CreateClient(), () => Task.FromResult(tokens.AccessToken), "/all/mcp");
        await _app.Services.GetRequiredService<SiteAccountIndex>()
            .UpsertAsync(TestPeople.OwnerOf(), OAuthDriver.Account("9000000006", "delta"), CancellationToken.None);

        var (isError, answer) = await all.CallAsync("delta_search_flights",
            new { flights = new[] { new { origin = "SEA", destination = "JFK", date = "17/02/2027" } } });

        Assert.True(isError);
        Assert.Contains("yyyy-MM-dd", answer);
    }

    [Fact]
    public async Task When_Delta_ends_the_sign_in_the_connection_keeps_its_other_tools()
    {
        var driver = new OAuthDriver(_app);
        var tokens = await driver.ConnectAsync(OAuthDriver.Account("9000000003", "delta"), AuthTestApp.BaseUrl + "/delta/mcp", "delta");
        await driver.Revoker.RevokeAccountAsync(TestPeople.OwnerOf(), "delta", "9000000003", CancellationToken.None);
        var mcp = new McpTestClient(_app.CreateClient(), () => Task.FromResult(tokens.AccessToken), "/delta/mcp");

        var (searchError, search) = await mcp.CallAsync("delta_search_flights", SeaJfk);
        var (accountError, account) = await mcp.CallAsync("delta_get_account", new { });
        var (renewed, _, _) = await driver.TokenAsync(OAuthDriver.Refresh(tokens.ClientId, tokens.RefreshToken));

        Assert.False(searchError, search);
        Assert.Null(Assert.Single(_app.Page.Calls).Profile);
        Assert.True(accountError);
        Assert.Contains("/connect/delta?p=direct", account);
        Assert.Equal(HttpStatusCode.OK, renewed);
    }

    [Fact]
    public async Task The_former_Delta_SkyMiles_address_names_the_new_one()
    {
        var response = await new OAuthDriver(_app).InitializeAsync("/delta-skymiles/mcp", accessToken: null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains($"{AuthTestApp.BaseUrl}/delta/mcp", await response.Content.ReadAsStringAsync());
    }

    // The sign-in definition's own rules.

    [Fact]
    public void A_signed_in_account_answer_names_the_SkyMiles_account()
    {
        var account = DeltaSkyMilesSignInDefinition.Account("""{"smNumber":"9000000001","firstName":"Pat","lastName":"Doe","loggedIn":true}""");

        Assert.NotNull(account);
        Assert.Equal(("delta", "9000000001", "Pat Doe"), (account.Site, account.AccountId, account.DisplayName));
        Assert.Null(DeltaSkyMilesSignInDefinition.Account("""{"loggedIn":false}"""));
        Assert.Null(DeltaSkyMilesSignInDefinition.Account("<html>"));
    }

    [Theory]
    [InlineData("https://signin.delta.com/as/authorization.oauth2", true)]
    [InlineData("https://www.delta.com/login/loginPage", true)]
    [InlineData("https://www.delta.com/flightsearch/book-a-flight", false)]
    public void The_sign_in_pages_are_Deltas_own(string url, bool signIn) =>
        Assert.Equal(signIn, DeltaSkyMilesSignInDefinition.IsSignInPage(url));

    [Fact]
    public void Tokens_are_kept_for_the_host_their_client_serves()
    {
        Assert.Equal("deltacom", DeltaSkyMilesSignInDefinition.ClientIdOf("grant_type=authorization_code&code=x&client_id=deltacom&code_verifier=y"));
        Assert.Equal("www.delta.com", DeltaSkyMilesSignInDefinition.TokenHost("deltacom", null));
        Assert.Equal("offer-api-prd.delta.com", DeltaSkyMilesSignInDefinition.TokenHost("xz3hnwb67dvpC42ysjma8ulR", null));
        Assert.Equal("offer-api-prd.delta.com", DeltaSkyMilesSignInDefinition.TokenHost(null, "offer-api-prd.delta.com"));
        Assert.Null(DeltaSkyMilesSignInDefinition.TokenHost("other", "example.com"));
    }

    [Theory]
    [InlineData(401, "", true)]
    [InlineData(200, """{"loggedIn":false}""", true)]
    [InlineData(200, """{"loggedIn":"false"}""", true)]
    [InlineData(200, """{"smNumber":"9000000001","loggedIn":true}""", false)]
    [InlineData(0, "", false)]
    [InlineData(500, "", false)]
    public void An_expired_session_on_Deltas_public_page_reads_as_signed_out(int status, string body, bool signedOut) =>
        Assert.Equal(signedOut, DeltaSkyMilesSignInDefinition.DashboardSaysSignedOut((status, body)));

    [Fact]
    public void One_early_not_signed_in_answer_never_revokes_the_sign_in()
    {
        var t0 = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var first = DeltaSkyMilesSignInDefinition.ConfirmSignedOut(null, t0, saysSignedOut: true);
        var tooSoon = DeltaSkyMilesSignInDefinition.ConfirmSignedOut(first.FirstSeen, t0.AddSeconds(3), saysSignedOut: true);
        var again = DeltaSkyMilesSignInDefinition.ConfirmSignedOut(first.FirstSeen, t0.AddSeconds(10), saysSignedOut: true);
        var recovered = DeltaSkyMilesSignInDefinition.ConfirmSignedOut(first.FirstSeen, t0.AddSeconds(10), saysSignedOut: false);

        Assert.Equal((false, (DateTimeOffset?)t0), first);
        Assert.False(tooSoon.SignedOut);
        Assert.True(again.SignedOut);
        Assert.Equal((false, (DateTimeOffset?)null), recovered);
    }

    [Theory]
    [InlineData("_abck", true)]
    [InlineData("bm_sz", true)]
    [InlineData("ak_bmsc", true)]
    [InlineData("isin", false)]
    public void Akamais_bot_manager_cookies_are_never_kept(string name, bool dropped) =>
        Assert.Equal(dropped, DeltaSkyMilesSignInDefinition.IsBotManagerCookie(name));

    [Fact]
    public void Only_Deltas_signed_in_cookie_counts_as_signed_in()
    {
        Assert.True(DeltaSkyMilesSignInDefinition.HasSignedInCookie([new CookieParam { Name = "isin", Value = "1" }]));
        Assert.False(DeltaSkyMilesSignInDefinition.HasSignedInCookie([new CookieParam { Name = "_abck", Value = "1" }]));
    }

    public sealed class App : AuthTestApp
    {
        private readonly ConcurrentDictionary<string, Task<string>> _tokens = new();

        public FakeDeltaSite Delta { get; private set; } = new();
        public DeltaBrowserSearchTests.FakeSearchPage Page { get; private set; } = new();
        public DeltaTripToolsTests.FakeTripPage Trips { get; private set; } = new();
        public DeltaHandoffToolsTests.FakeBookingPage Booking { get; private set; } = new();
        public RecordingCancelPage Cancel { get; private set; } = new();
        public MemoryStore Store { get; } = new();
        public ScriptedRefresher Refresher { get; } = new();

        public void Reset()
        {
            Delta = new FakeDeltaSite();
            Page = new DeltaBrowserSearchTests.FakeSearchPage();
            Trips = new DeltaTripToolsTests.FakeTripPage();
            Booking = new DeltaHandoffToolsTests.FakeBookingPage();
            Cancel = new RecordingCancelPage();
            Store.Clear();
            Refresher.Next = () => null;
            Refresher.Calls = 0;
            Services.GetRequiredService<Multiplex.Server.Auth.Store.IAuthStore>().WriteAsync(s =>
            {
                s.Choices.Clear();
                return Multiplex.Server.Auth.Store.StoreWrite.Changed(0);
            }, CancellationToken.None).GetAwaiter().GetResult();
            foreach (var owner in new[] { TestPeople.OwnerOf(), TestPeople.OwnerOf(TestPeople.Friend) })
                if (Services.GetRequiredService<SignInPaths>().SiteDirectory(owner, "delta") is var dir && Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ISiteSessionStore>();
                services.AddSingleton<ISiteSessionStore>(Store);
                services.RemoveAll<ISiteSessionRefresher>();
                services.AddSingleton<ISiteSessionRefresher>(Refresher);
                services.RemoveAll<DeltaSkyMilesClient>();
                services.AddSingleton(new DeltaSkyMilesClient(new HttpClient(new Forward(this))));
                services.RemoveAll<IDeltaSearchPage>();
                services.AddSingleton<IDeltaSearchPage>(new ForwardPage(this));
                services.RemoveAll<IDeltaTripPage>();
                services.AddSingleton<IDeltaTripPage>(new ForwardTripPage(this));
                services.RemoveAll<IDeltaBookingPage>();
                services.AddSingleton<IDeltaBookingPage>(new ForwardBookingPage(this));
                services.RemoveAll<IDeltaCancelPage>();
                services.AddSingleton<IDeltaCancelPage>(new ForwardCancelPage(this));
            });
        }

        public McpTestClient McpFor(string account) =>
            new(CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }),
                () => _tokens.GetOrAdd(account, async a =>
                    (await new OAuthDriver(this).ConnectAsync(OAuthDriver.Account(a, "delta"), BaseUrl + "/delta/mcp", "delta")).AccessToken),
                "/delta/mcp");

        private sealed class ForwardPage(App app) : IDeltaSearchPage
        {
            public Task<DeltaPageAnswer> ReadAsync(Multiplex.Sites.Delta.Shop.FlightSearch search, DeltaPageView view, DeltaPageProfile? profile,
                CancellationToken ct) => app.Page.ReadAsync(search, view, profile, ct);
        }

        private sealed class ForwardBookingPage(App app) : IDeltaBookingPage
        {
            public Task<DeltaHandoffAnswer> PrepareAsync(Multiplex.Sites.Delta.Booking.HandoffLink link, DeltaPageProfile profile, CancellationToken ct) =>
                app.Booking.PrepareAsync(link, profile, ct);
        }

        private sealed class ForwardCancelPage(App app) : IDeltaCancelPage
        {
            public Task<DeltaPageAnswer> PreviewAsync(string confirmation, string firstName, string lastName, DeltaPageProfile profile, CancellationToken ct) =>
                app.Cancel.PreviewAsync(confirmation, firstName, lastName, profile, ct);

            public Task<DeltaPageAnswer> CancelAsync(string confirmation, string firstName, string lastName, Func<JsonElement, string> approve,
                DeltaPageProfile profile, CancellationToken ct) => app.Cancel.CancelAsync(confirmation, firstName, lastName, approve, profile, ct);
        }

        /// <summary>The fake cancel page, also noting the profile it was opened on.</summary>
        public sealed class RecordingCancelPage : IDeltaCancelPage
        {
            private readonly DeltaCancelToolsTests.FakeCancelPage _inner = new();
            public List<string> Sent => _inner.Sent;
            public DeltaPageProfile? Profile { get; private set; }

            public Task<DeltaPageAnswer> PreviewAsync(string confirmation, string firstName, string lastName, DeltaPageProfile profile, CancellationToken ct)
            {
                Profile = profile;
                return _inner.PreviewAsync(confirmation, firstName, lastName, profile, ct);
            }

            public Task<DeltaPageAnswer> CancelAsync(string confirmation, string firstName, string lastName, Func<JsonElement, string> approve,
                DeltaPageProfile profile, CancellationToken ct)
            {
                Profile = profile;
                return _inner.CancelAsync(confirmation, firstName, lastName, approve, profile, ct);
            }
        }

        private sealed class ForwardTripPage(App app) : IDeltaTripPage
        {
            public Task<DeltaPageAnswer> ReadTripAsync(string confirmation, string firstName, string lastName, DeltaPageProfile? profile,
                CancellationToken ct) => app.Trips.ReadTripAsync(confirmation, firstName, lastName, profile, ct);

            public Task<DeltaPageAnswer> ListTripsAsync(DeltaPageProfile profile, CancellationToken ct) => app.Trips.ListTripsAsync(profile, ct);
        }

        private sealed class Forward(App app) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                new HttpMessageInvoker(app.Delta, disposeHandler: false).SendAsync(request, ct);
        }
    }

    /// <summary>A stand-in for delta.com's account call, in the shape recorded 2026-12-20.</summary>
    public sealed class FakeDeltaSite : HttpMessageHandler
    {
        public List<(string Authorization, string Cookie, string Body)> Sent { get; } = [];
        public HashSet<string> RefusedTokens { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var auth = request.Headers.TryGetValues("Authorization", out var a) ? string.Join(" ", a) : "";
            var cookie = request.Headers.TryGetValues("Cookie", out var c) ? string.Join("; ", c) : "";
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Sent.Add((auth, cookie, body));
            if (RefusedTokens.Contains(auth.Replace("Bearer ", "", StringComparison.Ordinal)))
                return Answer(HttpStatusCode.Unauthorized, "{}");
            var number = cookie.Split("; ").FirstOrDefault(p => p.StartsWith("acct=", StringComparison.Ordinal))?[5..] ?? "0";
            return Answer(HttpStatusCode.OK,
                $$"""{"smNumber":"{{number}}","firstName":"Pat","lastName":"Doe","smBalance":"54321","membershipLevel":"SM","medallionMemberDesc":"Silver Medallion","loggedIn":true}""");
        }

        private static HttpResponseMessage Answer(HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    public sealed class MemoryStore : ISiteSessionStore
    {
        private readonly ConcurrentDictionary<string, string> _data = new();

        public void Put(string accountId, DeltaSession session)
        {
            _data[accountId] = session.ToJson();
        }

        public void Clear() => _data.Clear();

        public Task<string?> GetAsync(string owner, string site, string accountId, CancellationToken ct) =>
            Task.FromResult(owner == TestPeople.OwnerOf() && site == "delta" && _data.TryGetValue(accountId, out var json) ? json : null);

        public Task SetAsync(string owner, string site, string accountId, string snapshotJson, CancellationToken ct)
        {
            _data[accountId] = snapshotJson;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string owner, string site, string accountId, CancellationToken ct)
        {
            _data.TryRemove(accountId, out _);
            return Task.CompletedTask;
        }
    }

    public sealed class ScriptedRefresher : ISiteSessionRefresher
    {
        public Func<string?> Next { get; set; } = () => null;
        public int Calls { get; set; }

        public Task<string?> RefreshAsync(string owner, string site, string accountId, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(Next());
        }
    }
}
