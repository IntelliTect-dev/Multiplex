using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Multiplex.Server.Identity;
using Multiplex.Server.SignIn;
using Multiplex.Tests.Auth;
using Multiplex.Tests.Identity;
using Multiplex.Tests.Services.GoogleTakeout;
using Multiplex.Tests.Services.TripIt;
using Multiplex.Tests.SignIn;
using Multiplex.Web.Jobs;
using Multiplex.Web.Services.GoogleTakeout;
using TripIt;
using TripIt.Models;
using TripIt.Tools;

namespace Multiplex.Tests.Jobs;

/// <summary>
/// The hourly TripIt job inside the server (#568): a person turns it on for a TripIt account they connected, and each hour it
/// moves the misfiled plans with that account's own session and tells the phone. TripIt and Pushover are faked.
/// </summary>
public sealed class TripItMisfiledJobTests : IAsyncLifetime
{
    private const string Account = "acct-1";
    private const string MyTrip = "11111111-1111-4111-8111-111111111111";
    private const string NewTrip = "22222222-2222-4222-8222-222222222222";
    private const string Flight = "33333333-3333-4333-8333-333333333333";
    private static readonly string s_owner = TestPeople.OwnerOf();

    private readonly GoogleTakeoutTestApp.FakePhone _phone = new();
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero));
    private readonly TripItTestHost _trip;
    private WebApplicationFactory<Program> _host = null!;
    private bool _phoneSetUp = true;
    private bool _misfiled = true;

    public TripItMisfiledJobTests() => _trip = new TripItTestHost { Clock = _clock };

    public Task InitializeAsync()
    {
        _host = _trip.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<OwnerNotice>();
            services.AddTransient(sp => new OwnerNotice(new HttpClient(_phone, disposeHandler: false), new ConfigurationBuilder()
                .AddInMemoryCollection(_phoneSetUp ? new Dictionary<string, string?> { ["PUSHOVER_APP_TOKEN"] = "app", ["PUSHOVER_USER_KEY"] = "user" } : [])
                .Build(), sp.GetRequiredService<ILogger<OwnerNotice>>()));
        }));
        var tripIt = _trip.TripIt;
        tripIt.OnJson("/api/v2/get/profile", _ => """{"Profile":{"@attributes":{"ref":"p1"},"public_display_name":"Pat Example","first_name":"Pat","last_name":"Example"}}""");
        tripIt.OnJson("/api/v2/list/trip", _ => $$$"""
            {"timestamp":"1","Trip":[{"uuid":"{{{MyTrip}}}","display_name":"My trip","start_date":"2026-12-01","end_date":"2027-01-10",
              "TripInvitees":{"Invitee":{"@attributes":{"profile_ref":"p1"},"is_owner":"true","is_traveler":"true","is_read_only":"false"} } }],
             "AirObject":[{{{(_misfiled ? Air : "")}}}],
             "Profile":[{"@attributes":{"ref":"p1"},"public_display_name":"Pat Example"}],"page_num":"1","page_size":"100","max_page":"1"}
            """);
        tripIt.OnJson("/api/v2/autocompleteAddress", _ => """[{"place_id":"x1","display_name":"Example Falls International Airport (EXF), Airport Drive, Falls City, WA, USA"}]""");
        foreach (var path in new[] { "create/trip", $"replace/trip/uuid/{NewTrip}", $"get/trip/uuid/{NewTrip}" })
            tripIt.OnJson("/api/v2/" + path, _ => $$$"""{"Trip":{"uuid":"{{{NewTrip}}}","display_name":"created","start_date":"2026-12-18","end_date":"2026-12-18"}}""");
        tripIt.On($"/api/v2/move/air/uuid/{Flight}", (_, _) =>
        {
            _misfiled = false;
            return FakeTripIt.Json($$$"""{"AirObject":{"uuid":"{{{Flight}}}","trip_uuid":"{{{NewTrip}}}"}}""");
        });
        _trip.SignIn(Account, "cookie-1");
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _host.DisposeAsync();
        await _trip.DisposeAsync();
    }

    private static string Air => $$$"""
        {"uuid":"{{{Flight}}}","trip_uuid":"{{{MyTrip}}}","supplier_conf_num":"CONF1","Traveler":[{"first_name":"ABIGAIL","last_name":"EXAMPLE"}],
         "Segment":[{"start_airport_code":"HOM","end_airport_code":"EXF","end_city_name":"Falls City","marketing_airline_code":"EX","marketing_flight_number":"1",
          "StartDateTime":{"date":"2026-12-18","time":"09:00:00","utc_offset":"-08:00"},"EndDateTime":{"date":"2026-12-18","time":"11:00:00","utc_offset":"-08:00"}}]}
        """;

    private T Get<T>() where T : notnull => _host.Services.GetRequiredService<T>();

    private Task RunDueAsync() => Get<TripItMisfiledJob>().RunDueAsync(CancellationToken.None);

    private Task<TripItMisfiledJobState?> StateAsync(string? owner = null) => Get<TripItMisfiledJobStore>().GetAsync(owner ?? s_owner, CancellationToken.None);

    private IReadOnlyList<string> Messages => [.. _phone.Notices.Select(n => QueryHelpers.ParseQuery(n)["message"].ToString())];

    /// <summary>Presses a button of the page, with the form token of <paramref name="html"/>.</summary>
    private static Task<HttpResponseMessage> PressAsync(ConnectClient client, string handler, string html)
    {
        var field = Regex.Match(html, "<input[^>]*name=\"__RequestVerificationToken\"[^>]*>").Value;
        var token = WebUtility.HtmlDecode(Regex.Match(field, "value=\"([^\"]+)\"").Groups[1].Value);
        return client.Http.PostAsync($"{TripItMisfiledJob.Path}?handler={handler}",
            new FormUrlEncodedContent([new("__RequestVerificationToken", token), new("account", Account)]));
    }

    private async Task<ConnectClient> TurnOnAsync()
    {
        await Get<SiteAccountIndex>().UpsertAsync(s_owner, new Multiplex.Hosting.SiteAccount("tripit", Account, ["pat@example.test"], "Pat"), CancellationToken.None);
        var client = new ConnectClient(_host);
        await client.SignInAsync();
        var (_, page) = await client.GetAsync(TripItMisfiledJob.Path);
        Assert.Contains("Turn on for pat@example.test", page);
        var on = await PressAsync(client, "On", page);
        Assert.Equal(HttpStatusCode.Redirect, on.StatusCode);
        return client;
    }

    [Fact]
    public async Task Turned_on_it_moves_a_misfiled_plan_with_the_persons_session_and_tells_the_phone()
    {
        var client = await TurnOnAsync();

        await RunDueAsync();

        Assert.Equal(["TripIt: moved EX 1 HOM → EXF Dec 18 (Abigail) to '2026-12: Abigail Falls City, WA'"], Messages);
        Assert.All(_trip.TripIt.Requests, r => Assert.Equal("cookie-1", r.Cookie));
        Assert.Contains("Moved 1, left 0 in place.", (await client.GetAsync(TripItMisfiledJob.Path)).Html);
    }

    [Fact]
    public async Task It_runs_once_an_hour()
    {
        await TurnOnAsync();
        int Runs() => _trip.TripIt.Count("GET", "/api/v2/list/trip");

        await RunDueAsync();
        var first = Runs();
        _clock.Advance(TimeSpan.FromMinutes(59));
        await RunDueAsync();
        Assert.Equal(first, Runs());

        _clock.Advance(TimeSpan.FromMinutes(1));
        await RunDueAsync();
        Assert.True(Runs() > first);
    }

    [Fact]
    public async Task Nobody_who_did_not_turn_it_on_gets_it()
    {
        await RunDueAsync();
        Assert.Empty(_trip.TripIt.Requests);

        var client = await TurnOnAsync();
        var (_, page) = await client.GetAsync(TripItMisfiledJob.Path);
        await PressAsync(client, "Off", page);
        await RunDueAsync();

        Assert.Empty(_trip.TripIt.Requests);
        Assert.Null(await StateAsync());
    }

    [Fact]
    public async Task Only_an_account_the_person_connected_can_be_turned_on()
    {
        await TurnOnAsync();
        var friend = new ConnectClient(_host);
        await friend.SignInAsync(TestPeople.Friend);
        var (_, page) = await friend.GetAsync(TripItMisfiledJob.Path);
        Assert.DoesNotContain("pat@example.test", page);

        // The friend's page has no form without an account, so its token comes from the Bitwarden page.
        var (_, form) = await friend.GetAsync(BitwardenEndpoints.Path);
        var refused = await PressAsync(friend, "On", form);

        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        Assert.Null(await StateAsync(TestPeople.OwnerOf(TestPeople.Friend)));
    }

    [Fact]
    public async Task Each_persons_job_uses_their_own_session_and_one_persons_fault_stops_no_other()
    {
        await TurnOnAsync();
        var friend = TestPeople.OwnerOf(TestPeople.Friend);
        await TestPeople.SignInAsync(_host.Services, TestPeople.Friend);
        _trip.SignIn(Account, "cookie-friend", TestPeople.Friend);
        await Get<TripItMisfiledJobStore>().UpdateAsync(friend, _ => new TripItMisfiledJobState(Account), CancellationToken.None);
        // Neither a folder that is no person's nor a file that cannot be read is in the way.
        var users = Get<SignInPaths>().UsersDirectory;
        Directory.CreateDirectory(Path.Combine(users, "lost+found", "jobs"));
        await File.WriteAllTextAsync(Path.Combine(users, "lost+found", "jobs", "tripit-misfiled.bin"), "x");
        Directory.CreateDirectory(Path.Combine(users, "u" + new string('0', 32), "jobs", "tripit-misfiled.bin"));
        await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(Path.Combine(users, "u" + new string('1', 32), "jobs")).FullName, "tripit-misfiled.bin"), "x");

        await RunDueAsync();

        Assert.Equal(["cookie-1", "cookie-friend"], _trip.TripIt.Requests.Select(r => r.Cookie).Distinct().Order());
        Assert.NotNull((await StateAsync(friend))!.LastRun);
    }

    [Fact]
    public async Task A_person_taken_off_the_allowlist_loses_the_job()
    {
        await TurnOnAsync();
        Get<IConfiguration>()[AllowedPeople.Key] = TestPeople.Friend;

        await RunDueAsync();

        Assert.Empty(_trip.TripIt.Requests);
    }

    [Fact]
    public async Task A_button_without_the_pages_form_token_is_refused()
    {
        var client = await TurnOnAsync();

        Assert.Equal(HttpStatusCode.BadRequest, (await PressAsync(client, "Off", "<html></html>")).StatusCode);
        Assert.NotNull(await StateAsync());
    }

    [Fact]
    public async Task Without_Pushover_keys_nothing_moves()
    {
        _phoneSetUp = false;
        var client = await TurnOnAsync();

        await RunDueAsync();

        Assert.Empty(_trip.TripIt.Requests);
        Assert.Contains("no Pushover keys", (await client.GetAsync(TripItMisfiledJob.Path)).Html);
    }

    [Fact]
    public async Task A_message_the_phone_did_not_take_is_sent_at_the_next_run()
    {
        await TurnOnAsync();
        _phone.Accepts = false;
        await RunDueAsync();
        Assert.Empty(Messages);

        _phone.Accepts = true;
        _clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync();

        Assert.StartsWith("TripIt: moved EX 1", Assert.Single(Messages));
        Assert.Empty((await StateAsync())!.Unsent!);
    }

    [Fact]
    public async Task An_ended_TripIt_sign_in_is_told_once()
    {
        await TurnOnAsync();
        _trip.Store.Data.Clear();

        for (var i = 0; i < 3; i++)
        {
            await RunDueAsync();
            _clock.Advance(TimeSpan.FromHours(1));
        }

        Assert.StartsWith("TripIt job failed: ", Assert.Single(Messages));
        Assert.NotNull((await StateAsync())!.Error);
    }

    [Fact]
    public void A_skipped_plan_is_told_once_for_each_reason_without_trip_ids()
    {
        SkippedMisfiledPlan Skipped(string reason) =>
            new(TripItObjectType.Lodging, "p2", "Hotel 2026-12-09", new(MyTrip, "NZ"), ["Hanna"], reason);
        var start = new TripItMisfiledJobState(Account, Error: "old");

        var (first, state) = TripItMisfiledNotices.Of(new([], [], [Skipped($"Two trips fit ({MyTrip}).")]), start);
        var (second, _) = TripItMisfiledNotices.Of(new([], [], [Skipped($"Two trips fit ({MyTrip}).")]), state);
        var (changed, _) = TripItMisfiledNotices.Of(new([], [], [Skipped("No trip fits.")]), state);

        Assert.Equal(["TripIt: left Hotel Dec 9 (Hanna) in 'NZ': Two trips fit."], first);
        Assert.Null(state.Error);
        Assert.Empty(second);
        Assert.Single(changed);
    }
}
