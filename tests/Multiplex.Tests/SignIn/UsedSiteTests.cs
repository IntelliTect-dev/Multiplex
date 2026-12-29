using System.Net;
using System.Security.Claims;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Multiplex.Server;
using Multiplex.Server.Auth;
using Multiplex.Server.SignIn;
using Multiplex.Server.Sites;
using Multiplex.Tests.Identity;

namespace Multiplex.Tests.SignIn;

/// <summary>
/// A service that uses other services' sign-ins (#367): here <c>both</c>, which uses the stub site and a second one.
/// Connecting it needs a sign-in to each, made on that site's own connect page, and its tools read only the calling
/// person's sessions, only on those two sites.
/// </summary>
public sealed class UsedSiteTests : IAsyncLifetime
{
    private const string Composite = "both";
    private const string First = StubSignInDefinition.SiteSlug;
    private const string Second = SignInTestHost.GroupSlug;

    private static readonly string s_owner = TestPeople.OwnerOf();
    private static readonly string s_friend = TestPeople.OwnerOf(TestPeople.Friend);

    private readonly FakeRefresher _refresher = new();
    private SignInTestHost _host = null!;

    public Task InitializeAsync()
    {
        _host = NewHost(new SignInTestOptions
        {
            Refresher = _refresher,
            ExecutablePath = Path.Combine(Path.GetTempPath(), "no-such-chrome.exe"),
        });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    internal static SignInTestHost NewHost(SignInTestOptions options)
    {
        options.Services = services =>
        {
            services.AddSingleton<ISiteSignInDefinition>(new StubSignInDefinition(options.StubBaseUrl ?? new Uri("http://127.0.0.1:9/"), Second));
            var served = (ServedServices)services.Last(d => d.ServiceType == typeof(ServedServices)).ImplementationInstance!;
            served.Add(new MultiplexService(First, "Stub Site", "https://stub.example.test/") { SignIn = typeof(StubSignInDefinition) });
            served.Add(new MultiplexService(Second, "Second Site", "https://second.example.test/") { SignIn = typeof(SlugOnlyDefinition) });
            served.Add(new MultiplexService(Composite, "Both", "https://both.example.test/") { NeedsSiteAccount = false, UsesSites = [First, Second] });
            services.AddMultiplexAuth(new ConfigurationBuilder().Build())
                .RequireAuthFor(First, "Stub Site")
                .RequireAuthFor(Second, "Second Site")
                .RequireAuthFor(Composite, "Both", needsSiteAccount: false, usesOtherSites: true);
        };
        return new SignInTestHost(options);
    }

    private static SiteAccount Account(string site, string id = "acct-1", string name = "Ada") => new(site, id, [$"{id}@example.test"], name);

    /// <summary>What a finished sign-in leaves behind: index entry, stored session, kept profile.</summary>
    private async Task SeedAsync(SiteAccount account, string? owner = null, string snapshot = """{"cookie":"old"}""")
    {
        owner ??= s_owner;
        await _host.Get<SiteAccountIndex>().UpsertAsync(owner, account, CancellationToken.None);
        await _host.Get<SiteSessionStore>().SetAsync(owner, account.Site, account.AccountId, snapshot, CancellationToken.None);
        Directory.CreateDirectory(_host.Get<SignInPaths>().AccountProfile(owner, account.Site, account.AccountId));
    }

    private async Task<ConnectClient> ConnectingAsync()
    {
        _host.Completer.Add("p1", Composite, serviceName: "Both");
        var client = _host.NewClient();
        await client.SignInAsync();
        return client;
    }

    private static ClaimsPrincipal CallBy(string owner, string service = Composite) =>
        new(new ClaimsIdentity([new Claim(SiteClaims.Owner, owner), new Claim(SiteClaims.Site, service)], "Bearer"));

    private IUsedSiteSessions Sessions => _host.Get<IUsedSiteSessions>();

    // ---------------------------------------------------------------- connecting

    [Fact]
    public async Task The_connect_page_sends_the_person_to_each_site_they_are_not_signed_in_to()
    {
        await SeedAsync(Account(First));
        var client = await ConnectingAsync();

        var (response, page) = await client.GetAsync("/connect/both?p=p1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Signed in as <strong>Ada</strong>", page);
        Assert.Contains("href=\"/connect/stub-two?p=p1\">Sign in to Second Site<", page);
        Assert.DoesNotContain("/connect/both/allow", page);
    }

    [Fact]
    public async Task Another_persons_sign_in_does_not_count()
    {
        await SeedAsync(Account(First, name: "Friend Name"), s_friend);
        await SeedAsync(Account(Second), s_friend);
        var client = await ConnectingAsync();

        var (_, page) = await client.GetAsync("/connect/both?p=p1");

        Assert.DoesNotContain("Friend Name", page);
        Assert.Contains(">Sign in to Stub Site<", page);
        Assert.Contains(">Sign in to Second Site<", page);
    }

    [Fact]
    public async Task Allow_is_refused_while_a_site_is_missing()
    {
        await SeedAsync(Account(First));
        var client = await ConnectingAsync();
        var (_, page) = await client.GetAsync("/connect/both?p=p1");

        var (allowed, html) = await client.PostAsync("/connect/both/allow?p=p1", page);

        Assert.Equal(HttpStatusCode.BadRequest, allowed.StatusCode);
        Assert.Contains("needs a sign-in to Second Site", html);
        Assert.Empty(_host.Completer.Completed);
    }

    [Fact]
    public async Task With_every_site_signed_in_Allow_connects_the_service_with_no_account_of_its_own()
    {
        await SeedAsync(Account(First));
        await SeedAsync(Account(Second));
        var client = await ConnectingAsync();
        var (_, page) = await client.GetAsync("/connect/both?p=p1");

        var (allowed, _) = await client.PostAsync("/connect/both/allow?p=p1", page);

        Assert.StartsWith("https://client.example.test/callback?code=", allowed.Headers.Location!.AbsoluteUri);
        Assert.Equal(("p1", s_owner, null), Assert.Single(_host.Completer.Completed));
    }

    [Fact]
    public async Task Continue_as_on_a_used_site_returns_to_the_service_and_issues_no_code()
    {
        await SeedAsync(Account(First));
        var client = await ConnectingAsync();
        var (_, page) = await client.GetAsync("/connect/stub?p=p1");
        Assert.Contains("<h1>Use your Stub Site account for Both</h1>", page);

        var (continued, _) = await client.PostAsync("/connect/stub/continue?p=p1", page, ("account", "acct-1"));

        Assert.Equal(HttpStatusCode.SeeOther, continued.StatusCode);
        Assert.Equal("/connect/both?p=p1", continued.Headers.Location!.OriginalString);
        Assert.Equal((s_owner, First, "acct-1"), Assert.Single(_refresher.Calls));
        Assert.Empty(_host.Completer.Completed);
    }

    [Fact]
    public async Task Cancel_on_a_used_site_returns_to_the_service_and_keeps_the_connection_open()
    {
        var client = await ConnectingAsync();
        var (_, page) = await client.GetAsync("/connect/stub?p=p1");
        Assert.Contains("<h1>Sign in to Stub Site for Both</h1>", page);

        var (cancelled, _) = await client.PostAsync("/connect/stub/cancel?p=p1", page);

        Assert.Equal("/connect/both?p=p1", cancelled.Headers.Location!.OriginalString);
        Assert.Empty(_host.Completer.Failed);
    }

    [Fact]
    public async Task A_used_sites_page_is_refused_to_anyone_but_the_person_connecting()
    {
        _host.Completer.Add("p1", Composite, owner: s_friend, serviceName: "Both");
        var client = _host.NewClient();
        await client.SignInAsync();

        var (shown, _) = await client.GetAsync("/connect/stub?p=p1");

        Assert.Equal(HttpStatusCode.Forbidden, shown.StatusCode);
    }

    [Fact]
    public async Task A_site_the_service_does_not_use_is_not_reached_with_its_connection()
    {
        var client = await ConnectingAsync();

        var (shown, _) = await client.GetAsync("/connect/tripit?p=p1");

        Assert.Equal(HttpStatusCode.NotFound, shown.StatusCode);
    }

    [Fact]
    public async Task A_site_cannot_be_reached_from_another_sites_own_connection()
    {
        _host.Completer.Add("p1", First, serviceName: "Stub Site");
        var client = _host.NewClient();
        await client.SignInAsync();

        var (shown, _) = await client.GetAsync("/connect/stub-two?p=p1");

        Assert.Equal(HttpStatusCode.NotFound, shown.StatusCode);
    }

    [Fact]
    public async Task Allow_on_a_used_site_issues_no_code()
    {
        await SeedAsync(Account(First));
        await SeedAsync(Account(Second));
        var client = await ConnectingAsync();
        var (_, page) = await client.GetAsync("/connect/both?p=p1");

        var (allowed, _) = await client.PostAsync("/connect/stub/allow?p=p1", page);

        Assert.Equal(HttpStatusCode.BadRequest, allowed.StatusCode);
        Assert.Empty(_host.Completer.Completed);
    }

    // ---------------------------------------------------------------- what its tools may read

    [Fact]
    public async Task A_call_reads_the_callers_own_sessions_on_the_sites_the_service_uses()
    {
        await SeedAsync(Account(First), snapshot: "mine");
        await SeedAsync(Account(First), s_friend, "the friend's");

        Assert.Equal("acct-1", Assert.Single(await Sessions.ListAccountsAsync(CallBy(s_owner), First, CancellationToken.None)).AccountId);
        Assert.Equal("mine", await Sessions.GetSessionAsync(CallBy(s_owner), First, "acct-1", CancellationToken.None));
    }

    [Fact]
    public async Task Another_persons_account_reads_as_none()
    {
        await SeedAsync(Account(First, "theirs"), s_friend);

        Assert.Empty(await Sessions.ListAccountsAsync(CallBy(s_owner), First, CancellationToken.None));
        Assert.Null(await Sessions.GetSessionAsync(CallBy(s_owner), First, "theirs", CancellationToken.None));
        Assert.Null(await Sessions.RefreshSessionAsync(CallBy(s_owner), First, "theirs", CancellationToken.None));
        Assert.Empty(_refresher.Calls);
    }

    [Fact]
    public async Task A_site_the_service_did_not_declare_is_refused()
    {
        await SeedAsync(Account("tripit"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Sessions.GetSessionAsync(CallBy(s_owner), "tripit", "acct-1", CancellationToken.None));
        Assert.Contains("'both' does not declare that it uses the site 'tripit'", error.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Sessions.ListAccountsAsync(CallBy(s_owner), "tripit", CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Sessions.RefreshSessionAsync(CallBy(s_owner), "tripit", "acct-1", CancellationToken.None));
    }

    [Fact]
    public async Task A_service_that_declares_no_sites_reads_none()
    {
        await SeedAsync(Account(Second));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Sessions.GetSessionAsync(CallBy(s_owner, First), Second, "acct-1", CancellationToken.None));
    }

    [Fact]
    public async Task A_removed_account_is_gone_at_once()
    {
        await SeedAsync(Account(First));

        // The account list alone, as a sign-out removes both: a session left behind must not be read either.
        await _host.Get<SiteAccountIndex>().RemoveAsync(s_owner, First, "acct-1", CancellationToken.None);

        Assert.Empty(await Sessions.ListAccountsAsync(CallBy(s_owner), First, CancellationToken.None));
        Assert.Null(await Sessions.GetSessionAsync(CallBy(s_owner), First, "acct-1", CancellationToken.None));
        Assert.Null(await Sessions.RefreshSessionAsync(CallBy(s_owner), First, "acct-1", CancellationToken.None));
    }

    [Fact]
    public async Task An_account_whose_session_is_gone_is_not_listed()
    {
        await SeedAsync(Account(First));
        await _host.Get<ISiteSessionStore>().RemoveAsync(s_owner, First, "acct-1", CancellationToken.None);

        Assert.Empty(await Sessions.ListAccountsAsync(CallBy(s_owner), First, CancellationToken.None));
    }

    [Fact]
    public async Task A_rejected_session_is_renewed_for_the_caller()
    {
        await SeedAsync(Account(First));

        Assert.Equal(_refresher.Result, await Sessions.RefreshSessionAsync(CallBy(s_owner), First, "acct-1", CancellationToken.None));
        Assert.Equal((s_owner, First, "acct-1"), Assert.Single(_refresher.Calls));
    }

    [Fact]
    public async Task A_call_with_no_person_reads_nothing()
    {
        await SeedAsync(Account(First));
        var nobody = new ClaimsPrincipal(new ClaimsIdentity());

        Assert.Empty(await Sessions.ListAccountsAsync(nobody, First, CancellationToken.None));
        Assert.Null(await Sessions.GetSessionAsync(nobody, First, "acct-1", CancellationToken.None));
    }

    [Fact]
    public async Task Its_endpoint_needs_a_token_even_from_this_machine()
    {
        var response = await _host.NewClient().Http.PostAsync("/both/mcp", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}

/// <summary>The live sign-in to a used site, with a real browser.</summary>
[Collection(SignInBrowserCollection.Name)]
public sealed class UsedSiteLiveTests
{
    [ChromiumFact]
    public async Task A_live_sign_in_to_a_used_site_can_be_cancelled_then_done_and_returns_to_the_service()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = UsedSiteTests.NewHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        host.Completer.Add("p1", "both", serviceName: "Both");
        var client = host.NewClient();
        await client.SignInAsync();

        var (started, _) = await client.StartSignInAsync("p1");
        var first = LiveMirrorTests.Attempt(host, started);
        await using (var mirror = await client.OpenMirrorAsync(first.Id))
        {
            await mirror.WaitForStatusAsync("live", TimeSpan.FromSeconds(60));
            var (_, live) = await client.GetAsync(started.Headers.Location!.OriginalString);
            var (cancelled, _) = await client.PostAsync($"/connect/stub/cancel?a={first.Id}", live);
            Assert.Equal("/connect/both?p=p1", cancelled.Headers.Location!.OriginalString);
        }
        Assert.Empty(host.Completer.Failed);

        var (again, _) = await client.StartSignInAsync("p1");
        var second = LiveMirrorTests.Attempt(host, again);

        Assert.NotEqual(first.Id, second.Id);
        await using var mirrorAgain = await client.OpenMirrorAsync(second.Id);
        await mirrorAgain.WaitForStatusAsync("live", TimeSpan.FromSeconds(60));
        await LiveMirrorTests.SignInAsync(second, mirrorAgain, StubLoginSite.Email, StubLoginSite.Password);
        var next = (await mirrorAgain.WaitForStatusAsync("ready", TimeSpan.FromSeconds(60))).GetProperty("next").GetString()!;
        // The page may close before it gets there: the site can still be signed in to again.
        Assert.True(second.CanBeReplaced);

        var (done, _) = await client.GetAsync(next);

        // Signed in, but the client gets nothing yet: the person goes back to the service and allows it there.
        Assert.Equal("/connect/both?p=p1", done.Headers.Location!.OriginalString);
        Assert.Empty(host.Completer.Completed);
        var (_, page) = await client.GetAsync("/connect/both?p=p1");
        Assert.Contains($"Signed in as <strong>{StubLoginSite.DisplayName}</strong>", page);
    }

    [ChromiumFact]
    public async Task Starting_another_used_sites_sign_in_ends_the_one_left_running()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = UsedSiteTests.NewHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        host.Completer.Add("p1", "both", serviceName: "Both");
        var client = host.NewClient();
        await client.SignInAsync();
        var (started, _) = await client.StartSignInAsync("p1");
        var first = LiveMirrorTests.Attempt(host, started);
        await using (var mirror = await client.OpenMirrorAsync(first.Id))
            await mirror.WaitForStatusAsync("live", TimeSpan.FromSeconds(60));

        var (other, _) = await client.StartSignInAsync("p1", SignInTestHost.GroupSlug);
        var second = LiveMirrorTests.Attempt(host, other);

        Assert.StartsWith("/connect/stub-two/live?a=", other.Headers.Location!.OriginalString);
        Assert.Equal(AttemptState.Cancelled, first.State);
        Assert.Empty(host.Completer.Failed);

        // Cancel on the service's own page ends the connection, and the sign-in still running for it.
        var (_, page) = await client.GetAsync("/connect/both?p=p1");
        var (cancelled, _) = await client.PostAsync("/connect/both/cancel?p=p1", page);
        Assert.Contains("error=access_denied", cancelled.Headers.Location!.AbsoluteUri);
        Assert.Equal(AttemptState.Cancelled, second.State);
    }
}
