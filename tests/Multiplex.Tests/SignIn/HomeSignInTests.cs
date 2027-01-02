using System.Net;
using Multiplex.Server.SignIn;
using Multiplex.Server.Sites;
using Multiplex.Tests.Identity;

namespace Multiplex.Tests.SignIn;

/// <summary>
/// A person signs in to a service's site from the home page, with no client being connected (#580): on the connect page's
/// own ways, for themselves only, and back to the home page. The account they use is the one the service then acts on.
/// </summary>
public sealed class HomeSignInTests : IAsyncLifetime
{
    private const string Site = StubSignInDefinition.SiteSlug;
    private const string Page = "/connect/stub?p=direct";
    private static readonly string s_owner = TestPeople.OwnerOf();
    private static readonly string s_friend = TestPeople.OwnerOf(TestPeople.Friend);

    private readonly FakeRefresher _refresher = new();
    private SignInTestHost _host = null!;
    private ConnectClient _client = null!;

    public async Task InitializeAsync()
    {
        _host = UsedSiteTests.NewHost(new SignInTestOptions
        {
            Refresher = _refresher,
            ExecutablePath = Path.Combine(Path.GetTempPath(), "no-such-chrome.exe"),
        });
        _client = _host.NewClient();
        await _client.SignInAsync();
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private async Task SeedAsync(string id, string name, string owner)
    {
        await _host.Get<SiteAccountIndex>().UpsertAsync(owner, new SiteAccount(Site, id, [$"{id}@example.test"], name), CancellationToken.None);
        await _host.Get<SiteSessionStore>().SetAsync(owner, Site, id, """{"cookie":"old"}""", CancellationToken.None);
        Directory.CreateDirectory(_host.Get<SignInPaths>().AccountProfile(owner, Site, id));
    }

    private static string Own(string owner) => Uri.EscapeDataString($"direct:{Site}:{owner}");

    [Fact]
    public async Task Choosing_a_saved_account_returns_home_and_makes_it_the_one_in_use()
    {
        await SeedAsync("acct-1", "Ada", s_owner);
        await SeedAsync("acct-2", "Bea", s_owner);
        await SeedAsync("friend-1", "Friend Name", s_friend);
        var (shown, page) = await _client.GetAsync(Page);
        Assert.Equal(HttpStatusCode.OK, shown.StatusCode);
        Assert.DoesNotContain("Friend Name", page);

        var (chosen, _) = await _client.PostAsync($"/connect/stub/continue?p={Own(s_owner)}", page, ("account", "acct-1"));

        Assert.Equal("/#service-stub", chosen.Headers.Location!.OriginalString);
        Assert.Equal("acct-1", (await _host.Get<PersonSiteAccounts>().OfAsync(s_owner, Site, CancellationToken.None)).Current!.AccountId);
        Assert.Empty(_host.Completer.Completed);
    }

    [Fact]
    public async Task Another_persons_sign_in_page_is_refused()
    {
        var (_, page) = await _client.GetAsync(Page);

        Assert.Equal(HttpStatusCode.Forbidden, (await _client.GetAsync($"/connect/stub?p={Own(s_friend)}")).Response.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.PostAsync($"/connect/stub/start?p={Own(s_friend)}", page)).Response.StatusCode);
    }

    [Fact]
    public async Task A_service_with_no_sign_in_or_none_at_all_has_no_such_page()
    {
        foreach (var slug in new[] { "amazon", "nope", "all", "gemini" })
            Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/connect/{slug}?p=direct")).Response.StatusCode);
    }

    [Fact]
    public async Task Cancel_returns_home()
    {
        var (_, page) = await _client.GetAsync(Page);

        var (cancelled, _) = await _client.PostAsync($"/connect/stub/cancel?p={Own(s_owner)}", page);

        Assert.Equal("/#service-stub", cancelled.Headers.Location!.OriginalString);
        Assert.Empty(_host.Completer.Failed);
    }

    [Fact]
    public async Task It_issues_no_code_to_any_client()
    {
        await SeedAsync("acct-1", "Ada", s_owner);
        var (_, page) = await _client.GetAsync(Page);

        var (allowed, _) = await _client.PostAsync($"/connect/stub/allow?p={Own(s_owner)}", page);

        Assert.Equal(HttpStatusCode.BadRequest, allowed.StatusCode);
        Assert.Empty(_host.Completer.Completed);
    }
}

/// <summary>The same, on the site's own page in a real browser.</summary>
[Collection(SignInBrowserCollection.Name)]
public sealed class HomeSignInBrowserTests
{
    [ChromiumFact]
    public async Task A_live_sign_in_from_home_can_be_cancelled_then_done_and_returns_home()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = UsedSiteTests.NewHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        var client = host.NewClient();
        await client.SignInAsync();

        var (started, _) = await client.StartSignInAsync("direct");
        var first = LiveMirrorTests.Attempt(host, started);
        await using (var mirror = await client.OpenMirrorAsync(first.Id))
        {
            await mirror.WaitForStatusAsync("live", TimeSpan.FromSeconds(60));
            var (_, live) = await client.GetAsync(started.Headers.Location!.OriginalString);
            var (cancelled, _) = await client.PostAsync($"/connect/stub/cancel?a={first.Id}", live);
            Assert.Equal("/#service-stub", cancelled.Headers.Location!.OriginalString);
        }

        var (again, _) = await client.StartSignInAsync("direct");
        var second = LiveMirrorTests.Attempt(host, again);
        Assert.NotEqual(first.Id, second.Id);
        await using var mirrorAgain = await client.OpenMirrorAsync(second.Id);
        await mirrorAgain.WaitForStatusAsync("live", TimeSpan.FromSeconds(60));
        await LiveMirrorTests.SignInAsync(second, mirrorAgain, StubLoginSite.Email, StubLoginSite.Password);
        var next = (await mirrorAgain.WaitForStatusAsync("ready", TimeSpan.FromSeconds(60))).GetProperty("next").GetString()!;

        var (done, _) = await client.GetAsync(next);

        Assert.Equal("/#service-stub", done.Headers.Location!.OriginalString);
        var used = await host.Get<PersonSiteAccounts>().OfAsync(TestPeople.OwnerOf(), StubSignInDefinition.SiteSlug, CancellationToken.None);
        Assert.NotNull(used.Current);
        Assert.Equal(second.Account!.AccountId, used.Current.AccountId);
        Assert.Empty(host.Completer.Completed);
    }
}
