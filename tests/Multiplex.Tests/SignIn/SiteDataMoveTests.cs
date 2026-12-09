using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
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
}
