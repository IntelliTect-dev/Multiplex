using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Multiplex.Server.SignIn;
using Multiplex.Server.Sites;
using Multiplex.Tests.Identity;

namespace Multiplex.Tests.SignIn;

/// <summary>
/// One sign-in for every site of a sign-in group, as in one browser (#439): the sites share the person's browser profile
/// for each account, so a person signed in on one site is offered "Continue as" that account on the others and needs no
/// second sign-in. Signed out found on one is signed out on all. Sites outside the group keep their own sign-in.
/// </summary>
public sealed class SignInGroupTests : IAsyncLifetime
{
    private const string Group = "test-group";
    private static readonly string s_owner = TestPeople.OwnerOf();
    private static readonly string s_friend = TestPeople.OwnerOf(TestPeople.Friend);

    /// <summary>The account as the first site of the group (the stub) knows it.</summary>
    private static readonly SiteAccount s_account =
        new(StubSignInDefinition.SiteSlug, StubLoginSite.AccountId, [StubLoginSite.Email], StubLoginSite.DisplayName);

    private readonly FakeRefresher _refresher = new();
    private SignInTestHost _host = null!;

    public Task InitializeAsync()
    {
        _host = new SignInTestHost(new SignInTestOptions
        {
            Refresher = _refresher,
            Group = Group,
            ExecutablePath = Path.Combine(Path.GetTempPath(), "no-such-chrome.exe"),
        });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    /// <summary>What a finished sign-in on the first site leaves behind: its index entry, its session, the kept profile.</summary>
    private async Task SeedFirstSiteSignInAsync(string? owner = null)
    {
        owner ??= s_owner;
        await _host.Get<SiteAccountIndex>().UpsertAsync(owner, s_account, CancellationToken.None);
        await _host.Get<SiteSessionStore>().SetAsync(owner, s_account.Site, s_account.AccountId, """{"cookie":"first"}""", CancellationToken.None);
        Directory.CreateDirectory(_host.Get<SignInPaths>().AccountProfile(owner, s_account.Site, s_account.AccountId));
    }

    [Fact]
    public void Sites_of_one_group_keep_one_profile_per_account_and_other_sites_keep_their_own()
    {
        var paths = _host.Get<SignInPaths>();

        var first = paths.AccountProfile(s_owner, StubSignInDefinition.SiteSlug, "acct");
        Assert.Equal(first, paths.AccountProfile(s_owner, SignInTestHost.GroupSlug, "acct"));
        Assert.StartsWith(Path.Combine(_host.DataPath, "users", s_owner, "signin-groups", Group, "profiles"), first);
        // Another person's profile for the same account is still their own.
        Assert.NotEqual(first, paths.AccountProfile(s_friend, SignInTestHost.GroupSlug, "acct"));
        // A site in no group keeps its own folder.
        Assert.Equal(Path.Combine(_host.DataPath, "users", s_owner, "sites", "lonely", "profiles", "acct"), paths.AccountProfile(s_owner, "lonely", "acct"));
        Assert.Equal([SignInTestHost.GroupSlug, StubSignInDefinition.SiteSlug], paths.SitesSharingSignIn(SignInTestHost.GroupSlug));
        Assert.Equal(["lonely"], paths.SitesSharingSignIn("lonely"));
    }

    [Fact]
    public async Task Sites_of_one_group_share_the_account_lock_so_Chrome_never_opens_one_profile_twice()
    {
        var manager = _host.Get<SiteBrowserManager>();
        using var held = await manager.LockAccountAsync(s_owner, StubSignInDefinition.SiteSlug, "acct", CancellationToken.None);

        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            manager.LockAccountAsync(s_owner, SignInTestHost.GroupSlug, "acct", timeout.Token));

        // Another account, or a site outside the group, is not held up.
        using var otherAccount = await manager.LockAccountAsync(s_owner, SignInTestHost.GroupSlug, "other", CancellationToken.None);
        using var lonely = await manager.LockAccountAsync(s_owner, "lonely", "acct", CancellationToken.None);
    }

    [Fact]
    public async Task A_sign_in_on_one_site_of_the_group_is_offered_as_Continue_as_on_another()
    {
        await SeedFirstSiteSignInAsync();
        _host.Completer.Add("p1", SignInTestHost.GroupSlug);
        var client = _host.NewClient();

        await client.SignInAsync();
        var (_, page) = await client.GetAsync($"/connect/{SignInTestHost.GroupSlug}?p=p1");

        Assert.Contains($"Continue as {StubLoginSite.DisplayName}", page);
        Assert.Contains($"value=\"{StubLoginSite.AccountId}\"", page);
        Assert.Contains($"/connect/{SignInTestHost.GroupSlug}/continue?p=p1", page);
        Assert.Empty(_refresher.Calls);
    }

    [Fact]
    public async Task Already_signed_in_on_the_group_the_page_says_so_and_folds_the_live_sign_in_away()
    {
        await SeedFirstSiteSignInAsync();
        _host.Completer.Add("p1", SignInTestHost.GroupSlug);
        var client = _host.NewClient();

        await client.SignInAsync();
        var (_, page) = await client.GetAsync($"/connect/{SignInTestHost.GroupSlug}?p=p1");

        Assert.Contains("you should not need to sign in again", page);
        // Outside the fold: only the way on with the account that is already signed in.
        var fold = page.IndexOf("<details>", StringComparison.Ordinal);
        var end = page.IndexOf("</details>", StringComparison.Ordinal);
        Assert.InRange(page.IndexOf("Continue as", StringComparison.Ordinal), 0, fold);
        Assert.InRange(page.IndexOf($"/connect/{SignInTestHost.GroupSlug}/start?p=p1", StringComparison.Ordinal), fold, end);
        Assert.InRange(page.IndexOf("including your password", StringComparison.Ordinal), fold, end);
        Assert.True(page.IndexOf($"/connect/{SignInTestHost.GroupSlug}/cancel?p=p1", StringComparison.Ordinal) > end);
    }

    [Fact]
    public async Task With_no_saved_sign_in_the_live_sign_in_stands_open_as_the_only_way_on()
    {
        _host.Completer.Add("p1", SignInTestHost.GroupSlug);
        var client = _host.NewClient();

        await client.SignInAsync();
        var (_, page) = await client.GetAsync($"/connect/{SignInTestHost.GroupSlug}?p=p1");

        Assert.DoesNotContain("<details>", page);
        Assert.DoesNotContain("you should not need to sign in again", page);
        Assert.Contains($"/connect/{SignInTestHost.GroupSlug}/start?p=p1", page);
    }

    [Fact]
    public async Task Continue_as_the_groups_account_captures_this_sites_session_with_no_second_sign_in()
    {
        await SeedFirstSiteSignInAsync();
        _host.Completer.Add("p1", SignInTestHost.GroupSlug);
        var client = _host.NewClient();
        await client.SignInAsync();
        var (_, page) = await client.GetAsync($"/connect/{SignInTestHost.GroupSlug}?p=p1");

        var (continued, _) = await client.PostAsync($"/connect/{SignInTestHost.GroupSlug}/continue?p=p1", page, ("account", s_account.AccountId));

        Assert.Equal(HttpStatusCode.SeeOther, continued.StatusCode);
        Assert.StartsWith("https://client.example.test/callback?code=", continued.Headers.Location!.AbsoluteUri);
        // This site's own session, captured from the shared profile.
        Assert.Equal((s_owner, SignInTestHost.GroupSlug, s_account.AccountId), Assert.Single(_refresher.Calls));
        Assert.Equal([SiteCaptureKind.ContinueAs], _refresher.Kinds);
        var completed = Assert.Single(_host.Completer.Completed);
        Assert.Equal(("p1", s_owner), (completed.PendingId, completed.Owner));
        Assert.Equal((SignInTestHost.GroupSlug, s_account.AccountId), (completed.Account!.Site, completed.Account.AccountId));
    }

    [Fact]
    public async Task The_groups_account_is_not_offered_once_its_shared_profile_is_gone()
    {
        await SeedFirstSiteSignInAsync();
        Directory.Delete(_host.Get<SignInPaths>().AccountProfile(s_owner, s_account.Site, s_account.AccountId));
        _host.Completer.Add("p1", SignInTestHost.GroupSlug);
        var client = _host.NewClient();

        await client.SignInAsync();
        var (_, page) = await client.GetAsync($"/connect/{SignInTestHost.GroupSlug}?p=p1");

        Assert.DoesNotContain("Continue as", page);
        Assert.DoesNotContain("name=\"account\"", page);
    }

    [Fact]
    public async Task Another_persons_sign_in_on_the_group_is_never_offered_or_accepted()
    {
        await SeedFirstSiteSignInAsync(s_friend);
        _host.Completer.Add("p1", SignInTestHost.GroupSlug);
        var client = _host.NewClient();
        await client.SignInAsync();
        var (_, page) = await client.GetAsync($"/connect/{SignInTestHost.GroupSlug}?p=p1");

        Assert.DoesNotContain(s_account.AccountId, page);
        Assert.DoesNotContain(s_account.DisplayName, page);
        Assert.DoesNotContain("name=\"account\"", page);

        var (continued, _) = await client.PostAsync($"/connect/{SignInTestHost.GroupSlug}/continue?p=p1", page, ("account", s_account.AccountId));

        Assert.Equal(HttpStatusCode.Forbidden, continued.StatusCode);
        Assert.Empty(_refresher.Calls);
        Assert.Empty(_host.Completer.Completed);
    }
}

/// <summary>The real refresher, a real Chromium and the stub site, with two sites of one sign-in group (#439).</summary>
[Collection(SignInBrowserCollection.Name)]
public sealed class SignInGroupRefresherTests
{
    private static readonly string Owner = TestPeople.OwnerOf();

    private static readonly SiteAccount s_account =
        new(StubSignInDefinition.SiteSlug, StubLoginSite.AccountId, [StubLoginSite.Email], StubLoginSite.DisplayName);

    [ChromiumFact]
    public async Task A_second_site_of_the_group_captures_its_own_session_from_the_first_sites_sign_in()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl, Group = "test-group" });
        // Signed in once, on the first site.
        await RefresherTests.SignInDirectlyAsync(host.Get<SignInPaths>().AccountProfile(Owner, "stub", s_account.AccountId), site);
        await host.Get<SiteSessionStore>().SetAsync(Owner, "stub", s_account.AccountId, "first-site", CancellationToken.None);
        await host.Get<SiteAccountIndex>().UpsertAsync(Owner, s_account, CancellationToken.None);

        var result = await host.Get<ISiteSessionRefresher>().RefreshAsync(Owner, SignInTestHost.GroupSlug, s_account.AccountId,
            SiteCaptureKind.ContinueAs, CancellationToken.None);

        Assert.Contains($"{StubLoginSite.CookieName}=", result);
        Assert.Equal([SiteCaptureKind.ContinueAs], host.GroupDefinition!.Captures);
        Assert.Equal(result, await host.Get<ISiteSessionStore>().GetAsync(Owner, SignInTestHost.GroupSlug, s_account.AccountId, CancellationToken.None));
        Assert.Equal(StubLoginSite.AccountId, Assert.Single(await host.Get<SiteAccountIndex>().ListAsync(Owner, SignInTestHost.GroupSlug, CancellationToken.None)).AccountId);
        // The first site's own session is its own.
        Assert.Equal("first-site", await host.Get<ISiteSessionStore>().GetAsync(Owner, "stub", s_account.AccountId, CancellationToken.None));
    }

    [ChromiumFact]
    public async Task A_group_site_that_names_the_account_differently_changes_nothing()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl, Group = "test-group" });
        // The shared profile kept for "earlier-account" shows the stub's own account: an id the group's sites disagree on.
        const string earlier = "earlier-account";
        var profile = host.Get<SignInPaths>().AccountProfile(Owner, "stub", earlier);
        await RefresherTests.SignInDirectlyAsync(profile, site);
        await host.Get<SiteSessionStore>().SetAsync(Owner, "stub", earlier, "first-site", CancellationToken.None);

        await Assert.ThrowsAsync<SiteRefreshException>(() =>
            host.Get<ISiteSessionRefresher>().RefreshAsync(Owner, SignInTestHost.GroupSlug, earlier, CancellationToken.None));

        Assert.Equal("first-site", await host.Get<ISiteSessionStore>().GetAsync(Owner, "stub", earlier, CancellationToken.None));
        Assert.Empty(host.Revoker.Revoked);
        Assert.True(Directory.Exists(profile));
    }

    [ChromiumFact]
    public async Task Signed_out_on_one_site_of_the_group_signs_the_account_out_of_every_site_of_it()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl, Group = "test-group" });
        // A kept profile that holds no session any more, used by both sites of the group.
        var profile = host.Get<SignInPaths>().AccountProfile(Owner, "stub", s_account.AccountId);
        Directory.CreateDirectory(profile);
        foreach (var slug in new[] { "stub", SignInTestHost.GroupSlug })
        {
            await host.Get<SiteSessionStore>().SetAsync(Owner, slug, s_account.AccountId, """{"cookie":"stale"}""", CancellationToken.None);
            await host.Get<SiteAccountIndex>().UpsertAsync(Owner, s_account with { Site = slug }, CancellationToken.None);
        }

        var result = await host.Get<ISiteSessionRefresher>().RefreshAsync(Owner, SignInTestHost.GroupSlug, s_account.AccountId, CancellationToken.None);

        Assert.Null(result);
        foreach (var slug in new[] { "stub", SignInTestHost.GroupSlug })
        {
            Assert.Null(await host.Get<ISiteSessionStore>().GetAsync(Owner, slug, s_account.AccountId, CancellationToken.None));
            Assert.Empty(await host.Get<SiteAccountIndex>().ListAsync(Owner, slug, CancellationToken.None));
        }
        Assert.Equal([(Owner, SignInTestHost.GroupSlug, s_account.AccountId), (Owner, "stub", s_account.AccountId)],
            host.Revoker.Revoked.OrderByDescending(r => r.Site, StringComparer.Ordinal));
        Assert.False(Directory.Exists(profile));
    }
}

/// <summary>
/// A site's profiles kept in its own folder before it joined a sign-in group move into the group's folder when the server
/// starts (#439), so the person stays signed in and every site of the group can use the profile.
/// </summary>
public sealed class SignInGroupProfileMoveTests : IDisposable
{
    private static readonly string Owner = TestPeople.OwnerOf();
    private readonly string _dataPath = Path.Combine(Path.GetTempPath(), "multiplex-tests", Guid.NewGuid().ToString("N"));
    private readonly SignInPaths _paths;
    private readonly SiteBrowserManager _manager;
    private readonly ISiteSignInDefinition[] _definitions =
    [
        new StubSignInDefinition(new Uri("http://127.0.0.1:9/"), "first", "test-group"),
        new StubSignInDefinition(new Uri("http://127.0.0.1:9/"), "second", "test-group"),
        new StubSignInDefinition(new Uri("http://127.0.0.1:9/"), "lonely"),
    ];

    public SignInGroupProfileMoveTests()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Multiplex:DataPath"] = _dataPath }).Build();
        _paths = new SignInPaths(config, _definitions);
        _manager = new SiteBrowserManager(config, Options.Create(new SignInOptions()), _paths, NullLogger<SiteBrowserManager>.Instance);
    }

    public void Dispose()
    {
        _manager.Dispose();
        if (Directory.Exists(_dataPath)) Directory.Delete(_dataPath, recursive: true);
    }

    private Task RunAsync() =>
        new SignInGroupProfileMover(_definitions, _manager, NullLogger<SignInGroupProfileMover>.Instance).StartAsync(CancellationToken.None);

    private string Seed(string profilesDirectory, string name, string content)
    {
        var dir = Path.Combine(profilesDirectory, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "Preferences"), content);
        return dir;
    }

    [Fact]
    public async Task A_sites_own_profile_moves_into_its_group_and_serves_every_site_of_it()
    {
        var old = Seed(_paths.SiteProfilesDirectory(Owner, "first"), "acct", "signed-in");

        await RunAsync();

        Assert.False(Directory.Exists(old));
        Assert.False(Directory.Exists(_paths.SiteProfilesDirectory(Owner, "first")));
        Assert.Equal("signed-in", File.ReadAllText(Path.Combine(_paths.AccountProfile(Owner, "second", "acct"), "Preferences")));

        // Running again changes nothing.
        await RunAsync();
        Assert.Equal("signed-in", File.ReadAllText(Path.Combine(_paths.AccountProfile(Owner, "first", "acct"), "Preferences")));
    }

    [Fact]
    public async Task When_the_group_already_keeps_the_accounts_profile_it_is_kept_and_the_sites_copy_goes()
    {
        Seed(_paths.ProfilesDirectory(Owner, "second"), "acct", "group");
        var old = Seed(_paths.SiteProfilesDirectory(Owner, "first"), "acct", "site");
        var leftover = Seed(_paths.SiteProfilesDirectory(Owner, "first"), "temp-abc", "half-done");

        await RunAsync();

        Assert.Equal("group", File.ReadAllText(Path.Combine(_paths.AccountProfile(Owner, "first", "acct"), "Preferences")));
        Assert.False(Directory.Exists(old));
        Assert.False(Directory.Exists(leftover));
        Assert.False(Directory.Exists(Path.Combine(_paths.ProfilesDirectory(Owner, "first"), "temp-abc")));
    }

    [Fact]
    public async Task The_server_moves_a_grouped_sites_own_profiles_and_sweeps_the_groups_leftovers_when_it_starts()
    {
        var owner = TestPeople.OwnerOf();
        await using var host = new SignInTestHost(new SignInTestOptions { Group = "test-group" });
        var own = Seed(Path.Combine(host.DataPath, "users", owner, "sites", "stub", "profiles"), "acct", "signed-in");
        var groupFolder = Path.Combine(host.DataPath, "users", owner, "signin-groups", "test-group", "profiles");
        var leftover = Seed(groupFolder, "temp-" + Guid.NewGuid().ToString("N"), "half-done");

        _ = host.Services; // starts the server

        Assert.False(Directory.Exists(own));
        Assert.Equal("signed-in", File.ReadAllText(Path.Combine(groupFolder, "acct", "Preferences")));
        Assert.False(Directory.Exists(leftover));
    }

    [Fact]
    public async Task A_site_in_no_group_keeps_its_profiles_where_they_are()
    {
        var own = Seed(_paths.SiteProfilesDirectory(Owner, "lonely"), "acct", "mine");

        await RunAsync();

        Assert.Equal("mine", File.ReadAllText(Path.Combine(own, "Preferences")));
        Assert.Equal(own, _paths.AccountProfile(Owner, "lonely", "acct"));
    }
}
