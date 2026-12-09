using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Multiplex.Server.Auth.Store;
using Multiplex.Server.SignIn;
using Multiplex.Tests.Auth;
using Multiplex.Tests.Identity;
using Multiplex.Web.Services.GoogleMaps;

namespace Multiplex.Tests.SignIn;

/// <summary>
/// When a service's slug changes, the sign-ins people stored under the old slug move to the new one when the server
/// starts (#371): every file of <c>users/{owner}/sites/{old}</c> ends up in <c>users/{owner}/sites/{new}</c>, nothing is
/// ever deleted, and running it again changes nothing.
/// </summary>
public sealed class SiteDataMoveTests : IDisposable
{
    private const string From = "oldsite";
    private const string To = "newsite";
    private static readonly string Owner = TestPeople.OwnerOf();
    private static readonly string Friend = TestPeople.OwnerOf(TestPeople.Friend);

    private readonly string _dataPath = Path.Combine(Path.GetTempPath(), "multiplex-tests", Guid.NewGuid().ToString("N"));
    private readonly SignInPaths _paths;

    public SiteDataMoveTests() =>
        _paths = new SignInPaths(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Multiplex:DataPath"] = _dataPath }).Build());

    public void Dispose()
    {
        if (Directory.Exists(_dataPath)) Directory.Delete(_dataPath, recursive: true);
    }

    private Task RunAsync() =>
        new SiteDataMover([new SiteDataMove(From, To)], _paths, NullLogger<SiteDataMover>.Instance).StartAsync(CancellationToken.None);

    private string Seed(string owner, string site, string relative, string content)
    {
        var path = Path.Combine(_paths.SiteDirectory(owner, site), relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private string[] SitesOf(string owner) =>
        [.. Directory.GetDirectories(Path.Combine(_paths.UserDirectory(owner), "sites")).Select(Path.GetFileName).Order()!];

    [Fact]
    public async Task EachPersonsSignIns_MoveToTheNewSlug()
    {
        Seed(Owner, From, "accounts.bin", "owner-accounts");
        Seed(Owner, From, Path.Combine("sessions", "a.bin"), "owner-session");
        Seed(Owner, From, Path.Combine("profiles", "someone", "Preferences"), "owner-profile");
        Seed(Friend, From, Path.Combine("sessions", "b.bin"), "friend-session");

        await RunAsync();

        Assert.Equal([To], SitesOf(Owner));
        Assert.Equal([To], SitesOf(Friend));
        Assert.Equal("owner-accounts", File.ReadAllText(Path.Combine(_paths.SiteDirectory(Owner, To), "accounts.bin")));
        Assert.Equal("owner-session", File.ReadAllText(Path.Combine(_paths.SessionsDirectory(Owner, To), "a.bin")));
        Assert.Equal("owner-profile", File.ReadAllText(Path.Combine(_paths.ProfilesDirectory(Owner, To), "someone", "Preferences")));
        Assert.Equal("friend-session", File.ReadAllText(Path.Combine(_paths.SessionsDirectory(Friend, To), "b.bin")));
    }

    [Fact]
    public async Task RunningAgain_ChangesNothing()
    {
        Seed(Owner, From, Path.Combine("sessions", "a.bin"), "owner-session");
        await RunAsync();

        await RunAsync();

        Assert.Equal([To], SitesOf(Owner));
        Assert.Equal("owner-session", File.ReadAllText(Path.Combine(_paths.SessionsDirectory(Owner, To), "a.bin")));
    }

    [Fact]
    public async Task ANewSlugFolderHoldingNoSignIn_IsMovedAside_NotDeleted_AndTheSignInsTakeItsPlace()
    {
        Seed(Owner, From, Path.Combine("sessions", "a.bin"), "owner-session");
        Seed(Owner, To, "leftover.txt", "kept");

        await RunAsync();

        Assert.Equal("owner-session", File.ReadAllText(Path.Combine(_paths.SessionsDirectory(Owner, To), "a.bin")));
        Assert.False(File.Exists(Path.Combine(_paths.SiteDirectory(Owner, To), "leftover.txt")));
        var aside = Assert.Single(SitesOf(Owner), s => s.StartsWith(To + ".moved-aside-", StringComparison.Ordinal));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(_paths.UserDirectory(Owner), "sites", aside, "leftover.txt")));
        Assert.DoesNotContain(From, SitesOf(Owner));
    }

    [Theory]
    [InlineData("accounts.bin")]
    [InlineData("sessions/c.bin")]
    public async Task ANewSlugFolderHoldingASignIn_IsKept_AndTheOldSignInsAreMovedAside_NotDeleted(string signIn)
    {
        Seed(Owner, From, Path.Combine("sessions", "a.bin"), "old-session");
        Seed(Owner, To, signIn.Replace('/', Path.DirectorySeparatorChar), "new-sign-in");

        await RunAsync();
        await RunAsync();

        Assert.Equal("new-sign-in", File.ReadAllText(Path.Combine(_paths.SiteDirectory(Owner, To), signIn.Replace('/', Path.DirectorySeparatorChar))));
        Assert.False(File.Exists(Path.Combine(_paths.SessionsDirectory(Owner, To), "a.bin")));
        var aside = Assert.Single(SitesOf(Owner), s => s.StartsWith(From + ".moved-aside-", StringComparison.Ordinal));
        Assert.Equal("old-session", File.ReadAllText(Path.Combine(_paths.UserDirectory(Owner), "sites", aside, "sessions", "a.bin")));
        Assert.DoesNotContain(From, SitesOf(Owner));
    }

    [Fact]
    public async Task WithNoDataYet_NothingHappens()
    {
        await RunAsync();

        Assert.False(Directory.Exists(_dataPath));
    }

    [Fact]
    public async Task AMoveThatFails_LeavesTheSignInsWhereTheyAre_DoesNotStopTheStart_AndIsTriedAgainNextStart()
    {
        Seed(Owner, From, Path.Combine("sessions", "a.bin"), "owner-session");
        Seed(Friend, From, Path.Combine("sessions", "b.bin"), "friend-session");
        // A file where the owner's new folder would go: the rename fails, on every platform.
        var blocker = _paths.SiteDirectory(Owner, To);
        File.WriteAllText(blocker, "in the way");

        await RunAsync();

        Assert.Equal("owner-session", File.ReadAllText(Path.Combine(_paths.SessionsDirectory(Owner, From), "a.bin")));
        Assert.Equal("friend-session", File.ReadAllText(Path.Combine(_paths.SessionsDirectory(Friend, To), "b.bin")));

        File.Delete(blocker);
        await RunAsync();

        Assert.Equal([To], SitesOf(Owner));
        Assert.Equal("owner-session", File.ReadAllText(Path.Combine(_paths.SessionsDirectory(Owner, To), "a.bin")));
    }

    [Fact]
    public async Task AFolderUnderUsersThatIsNoPersonsId_IsLeftAlone()
    {
        var stray = Path.Combine(_paths.UsersDirectory, "not-a-person", "sites", From, "accounts.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(stray)!);
        File.WriteAllText(stray, "stray");

        await RunAsync();

        Assert.Equal("stray", File.ReadAllText(stray));
        Assert.False(Directory.Exists(Path.Combine(_paths.UsersDirectory, "not-a-person", "sites", To)));
    }

    [Theory]
    [InlineData("oldsite>newsite", "newsite", null)]
    [InlineData("oldsite>missing", "newsite", "'missing' is not a service this server serves")]
    [InlineData("newsite>other", "newsite,other", "'newsite' is still served")]
    [InlineData("a>b|b>c", "c", "'b' is both moved to and moved from")]
    [InlineData("a>b|b>a", "a,b", "is both moved to and moved from")]
    [InlineData("a>b|a>c", "b,c", "'a' is moved twice")]
    public void Moves_ToAServedSlug_FromOneNoLongerServed_WithoutChainsOrCycles(string moves, string served, string? problem)
    {
        var list = moves.Split('|').Select(m => m.Split('>')).Select(p => new SiteDataMove(p[0], p[1])).ToList();

        var problems = SiteDataMover.ProblemsOf(list, served.Split(','));

        if (problem is null) Assert.Empty(problems);
        else Assert.Contains(problems, p => p.Contains(problem, StringComparison.Ordinal));
    }
}

/// <summary>The Google Maps slug swap of #371 on the real host: a sign-in stored before it is used after it.</summary>
public sealed class GoogleMapsSlugSwapTests : IDisposable
{
    private readonly string _dataPath = Path.Combine(Path.GetTempPath(), "multiplex-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dataPath)) Directory.Delete(_dataPath, recursive: true);
    }

    [Fact]
    public async Task AGoogleSignInStoredUnderTheFormerSignedInSlug_IsReadUnderGoogleMaps_AfterARestart()
    {
        var owner = TestPeople.OwnerOf();
        const string account = "someone@example.test";
        using (var before = new FileStoreAuthTestApp(_dataPath))
        {
            await before.Services.GetRequiredService<ISiteSessionStore>()
                .SetAsync(owner, GoogleMapsServiceRegistration.FormerSignedInSlug, account, "{\"fake\":\"session\"}", CancellationToken.None);
            await before.Services.GetRequiredService<SiteAccountIndex>().UpsertAsync(owner,
                new SiteAccount(GoogleMapsServiceRegistration.FormerSignedInSlug, account, [account], "Someone"), CancellationToken.None);
        }

        using var after = new FileStoreAuthTestApp(_dataPath);
        var session = await after.Services.GetRequiredService<ISiteSessionStore>()
            .GetAsync(owner, GoogleMapsServiceRegistration.SignedInSlug, account, CancellationToken.None);
        var accounts = await after.Services.GetRequiredService<SiteAccountIndex>()
            .ListAsync(owner, GoogleMapsServiceRegistration.SignedInSlug, CancellationToken.None);

        Assert.Equal("{\"fake\":\"session\"}", session);
        Assert.Equal([account], accounts.Select(a => a.AccountId));
        Assert.Equal(GoogleMapsServiceRegistration.SignedInSlug, accounts.Single().Site);
        Assert.False(Directory.Exists(Path.Combine(_dataPath, "users", owner, "sites", GoogleMapsServiceRegistration.FormerSignedInSlug)));
    }

    [Fact]
    public void AMoveToASlugNoServiceHas_StopsTheServerAtStart()
    {
        using var host = new FileStoreAuthTestApp(_dataPath);
        using var app = host.WithWebHostBuilder(b => b.ConfigureServices(s =>
            s.AddSingleton(new SiteDataMove("retired-maps", "nowhere"))));

        var ex = Assert.ThrowsAny<Exception>(() => app.Services);

        Assert.Contains("'nowhere' is not a service this server serves", ex.ToString());
    }

    [Fact]
    public async Task GrantsTokensAndCodesForTheFormerSignedInAddress_AreRevokedAtStart_AndOtherSitesGrantsKept()
    {
        var owner = TestPeople.OwnerOf();
        var former = GoogleMapsServiceRegistration.FormerSignedInSlug;
        var formerResource = AuthTestApp.BaseUrl + "/" + former + "/mcp";
        using (var before = new FileStoreAuthTestApp(_dataPath))
        {
            var now = DateTimeOffset.UtcNow;
            await before.Services.GetRequiredService<IAuthStore>().WriteAsync(s =>
            {
                s.Grants["old"] = new GrantRecord("old", "client", former, "someone@example.test", formerResource, former, now, owner);
                s.AccessTokens["old-token"] = new AccessTokenRecord("old", "client", former, "someone@example.test", formerResource, former, now.AddHours(1), owner);
                s.RefreshTokens["old-refresh"] = new RefreshTokenRecord("old", "client", now.AddDays(30));
                s.AuthorizationCodes["old-code"] = new AuthorizationCodeRecord("client", "https://client.example.test/cb", "challenge",
                    formerResource, former, former, "someone@example.test", now.AddMinutes(5), Owner: owner);
                s.PendingAuthorizations["old-pending"] = new PendingAuthorizationRecord("old-pending", former, "client", "Client",
                    "https://client.example.test/cb", "state", "challenge", formerResource, former, now.AddMinutes(5), Owner: owner);
                s.Grants["kept"] = new GrantRecord("kept", "client", "tripit", "acct", AuthTestApp.TripItResource, "tripit", now, owner);
                s.RefreshTokens["kept-refresh"] = new RefreshTokenRecord("kept", "client", now.AddDays(30));
                return StoreWrite.Changed(0);
            }, CancellationToken.None);
        }

        using var after = new FileStoreAuthTestApp(_dataPath);
        var left = await after.Services.GetRequiredService<IAuthStore>().ReadAsync(s => (
            Grants: s.Grants.Keys.Order().ToList(),
            Access: s.AccessTokens.Count(t => t.Value.Site == former),
            Refresh: s.RefreshTokens.Keys.Order().ToList(),
            Codes: s.AuthorizationCodes.Count(c => c.Value.Site == former),
            Pending: s.PendingAuthorizations.Count(p => p.Value.Site == former)), CancellationToken.None);

        Assert.Equal(["kept"], left.Grants);
        Assert.Equal(["kept-refresh"], left.Refresh);
        Assert.Equal(0, left.Access);
        Assert.Equal(0, left.Codes);
        Assert.Equal(0, left.Pending);
    }
}
