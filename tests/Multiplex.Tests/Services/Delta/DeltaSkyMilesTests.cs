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
using Multiplex.Tests.Auth;
using Multiplex.Tests.Identity;
using Multiplex.Tests.Services.TripIt;
using Multiplex.Web.Services.Delta;
using PuppeteerSharp;

namespace Multiplex.Tests.Services.Delta;

/// <summary>
/// The Delta SkyMiles connector through its MCP address, on the real host with its real sign-in protection, an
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
    public async Task The_address_refuses_a_request_without_a_Delta_sign_in()
    {
        var response = await new OAuthDriver(_app).InitializeAsync("/delta-skymiles/mcp", accessToken: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("scope=\"delta-skymiles\"", response.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_address_lists_the_tools_and_only_the_cancel_is_destructive()
    {
        var tools = await _mcp.ListToolsAsync();

        Assert.Equal(["delta_skymiles_cancel_trip", "delta_skymiles_flexible_dates", "delta_skymiles_get_account", "delta_skymiles_get_trip",
                "delta_skymiles_list_trips", "delta_skymiles_prepare_booking", "delta_skymiles_preview_cancel", "delta_skymiles_price_calendar",
                "delta_skymiles_search_flights"],
            tools.Select(t => t.GetProperty("name").GetString()).Order());
        Assert.Equal(["delta_skymiles_cancel_trip"], tools
            .Where(t => !t.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean())
            .Select(t => t.GetProperty("name").GetString()));
        Assert.True(tools.Single(t => t.GetProperty("name").GetString() == "delta_skymiles_cancel_trip")
            .GetProperty("annotations").GetProperty("destructiveHint").GetBoolean());
    }

    [Fact]
    public async Task The_account_is_read_with_the_persons_own_session()
    {
        var (isError, answer) = await _mcp.CallAsync("delta_skymiles_get_account", new { });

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

        var (isError, answer) = await _mcp.CallAsync("delta_skymiles_get_account", new { });

        Assert.False(isError, answer);
        Assert.Equal(1, _app.Refresher.Calls);
        Assert.Equal(["Bearer www-token-1", "Bearer www-token-2"], _app.Delta.Sent.Select(s => s.Authorization));
    }

    [Fact]
    public async Task A_sign_in_that_cannot_be_renewed_asks_the_person_to_reconnect()
    {
        _app.Delta.RefusedTokens.Add("www-token-1");

        var (isError, answer) = await _mcp.CallAsync("delta_skymiles_get_account", new { });

        Assert.True(isError);
        Assert.Contains("Reconnect the Delta SkyMiles connector", answer);
    }

    [Fact]
    public async Task A_search_runs_in_Deltas_page_on_the_persons_saved_profile_and_says_member_pricing()
    {
        _app.Page.Answer = _ => new DeltaPageAnswer(DeltaBrowserSearchTests.FakeSearchPage.SearchAnswer, AsMember: true);

        var (isError, answer) = await _mcp.CallAsync("delta_skymiles_search_flights",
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
        var (isError, answer) = await _mcp.CallAsync("delta_skymiles_list_trips", new { });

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

        var (isError, answer) = await _mcp.CallAsync("delta_skymiles_get_trip", new { confirmation_number = "ABC123", first_name = "Alex", last_name = "Sample" });

        Assert.False(isError, answer);
        Assert.True(JsonDocument.Parse(answer).RootElement.GetProperty("signed_in").GetBoolean());
        Assert.Equal(new DeltaPageProfile(TestPeople.OwnerOf(), Member), Assert.Single(_app.Trips.Trips).Profile);
    }

    [Fact]
    public async Task A_google_flights_link_is_prepared_on_the_persons_saved_profile()
    {
        var (isError, answer) = await _mcp.CallAsync("delta_skymiles_prepare_booking", new { delta_link = Multiplex.Sites.Delta.Tests.HandoffFixtures.Link });

        Assert.False(isError, answer);
        Assert.Equal(412.30m, JsonDocument.Parse(answer).RootElement.GetProperty("price").GetProperty("total").GetDecimal());
        Assert.Equal(new DeltaPageProfile(TestPeople.OwnerOf(), Member), Assert.Single(_app.Booking.Calls).Profile);
        Assert.Empty(_app.Delta.Sent);
    }

    [Fact]
    public async Task A_cancel_preview_then_its_token_cancels_on_the_persons_saved_profile()
    {
        var (isError, answer) = await _mcp.CallAsync("delta_skymiles_preview_cancel",
            new { confirmation_number = "ZZZ999", first_name = "Alex", last_name = "Sample" });
        Assert.False(isError, answer);
        var token = JsonDocument.Parse(answer).RootElement.GetProperty("refund_options")[0].GetProperty("confirm_token").GetString();
        Assert.Empty(_app.Cancel.Sent);

        (isError, answer) = await _mcp.CallAsync("delta_skymiles_cancel_trip",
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
        var (isError, answer) = await _mcp.CallAsync("delta_skymiles_search_flights",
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

        var (calendarError, calendar) = await _mcp.CallAsync("delta_skymiles_price_calendar", new { flights = leg });
        var (datesError, dates) = await _mcp.CallAsync("delta_skymiles_flexible_dates", new { flights = leg });

        Assert.False(calendarError, calendar);
        Assert.False(datesError, dates);
        Assert.Equal("guest", JsonDocument.Parse(calendar).RootElement.GetProperty("priced_as").GetString());
        Assert.Equal([DeltaPageView.PriceCalendar, DeltaPageView.FlexibleDates], _app.Page.Calls.Select(c => c.View));
        Assert.All(_app.Page.Calls, c => Assert.Equal(Member, c.Profile?.AccountId));
    }

    // The sign-in definition's own rules.

    [Fact]
    public void A_signed_in_account_answer_names_the_SkyMiles_account()
    {
        var account = DeltaSkyMilesSignInDefinition.Account("""{"smNumber":"9000000001","firstName":"Pat","lastName":"Doe","loggedIn":true}""");

        Assert.NotNull(account);
        Assert.Equal(("delta-skymiles", "9000000001", "Pat Doe"), (account.Site, account.AccountId, account.DisplayName));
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
                    (await new OAuthDriver(this).ConnectAsync(OAuthDriver.Account(a, "delta-skymiles"), BaseUrl + "/delta-skymiles/mcp", "delta-skymiles")).AccessToken),
                "/delta-skymiles/mcp");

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
            Task.FromResult(owner == TestPeople.OwnerOf() && site == "delta-skymiles" && _data.TryGetValue(accountId, out var json) ? json : null);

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
