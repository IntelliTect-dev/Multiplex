using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Multiplex.Server.SignIn;
using Multiplex.Web.Services.GoogleMaps;
using Xunit.Abstractions;

namespace Multiplex.Tests.Services.GoogleMaps;

/// <summary>
/// A live Google Maps (Signed In) test, against the real Google Maps with a session stored by connecting the connector
/// once. It runs only when every one of these test-only settings (read here, never by the service) is set:
/// <list type="bullet">
/// <item><c>MULTIPLEX_LIVE_TESTS=1</c>;</item>
/// <item><c>Multiplex__DataPath</c>, the server's own data folder, where the session is stored;</item>
/// <item><c>GOOGLEMAPS_TEST_ACCOUNT</c>, the email of the Google account to use. It must be a separate throwaway Google
/// account, never the person's main account: Google may lock an account it thinks is automated, with no recourse.</item>
/// </list>
/// Exactly one person must have stored a session for that account; nothing ever falls back to "the first stored" one.
/// <see cref="Writes"/> also needs <c>GOOGLEMAPS_ALLOW_WRITES=1</c>.
/// </summary>
public sealed class GoogleMapsSignedInLiveFactAttribute : FactAttribute
{
    public const string LiveVariable = "MULTIPLEX_LIVE_TESTS";
    public const string DataPathVariable = "Multiplex__DataPath";
    public const string AccountVariable = "GOOGLEMAPS_TEST_ACCOUNT";
    public const string WritesVariable = "GOOGLEMAPS_ALLOW_WRITES";

    private const string Throwaway =
        "It must be a separate throwaway Google account, never your main one: Google may lock an account it thinks is automated.";

    public GoogleMapsSignedInLiveFactAttribute() => Skip = SkipReason(Environment.GetEnvironmentVariable, writes: false, StoredOwners);

    /// <summary>Also needs <c>GOOGLEMAPS_ALLOW_WRITES=1</c>: the test changes the account's lists.</summary>
    public bool Writes
    {
        get => _writes;
        set
        {
            _writes = value;
            Skip = SkipReason(Environment.GetEnvironmentVariable, value, StoredOwners);
        }
    }

    private bool _writes;

    /// <summary>Why the live test cannot run with these settings, or null when it can.</summary>
    public static string? SkipReason(Func<string, string?> setting, bool writes, Func<string, string, IReadOnlyList<string>> storedOwners)
    {
        if (setting(LiveVariable) != "1")
            return $"Live test against Google Maps signed in. Set {LiveVariable}=1, {DataPathVariable} and {AccountVariable} to run it. {Throwaway}";
        if (setting(AccountVariable) is not { Length: > 0 } account || !account.Contains('@'))
            return $"Set {AccountVariable} to the email of the Google account to test with. {Throwaway}";
        if (writes && setting(WritesVariable) != "1")
            return $"Set {WritesVariable}=1 to run the live write test (it makes, changes and deletes a throwaway list). {Throwaway}";
        var dataPath = setting(DataPathVariable) ?? "";
        return storedOwners(dataPath, account.Trim().ToLowerInvariant()).Count switch
        {
            0 => $"No Google Maps (Signed In) session for {AccountVariable} is stored under {DataPathVariable} ({dataPath}): point it at the " +
                 "server's data folder and connect the connector once with that account.",
            1 => null,
            _ => $"More than one person has stored a Google Maps (Signed In) session for {AccountVariable}; refusing to pick one.",
        };
    }

    /// <summary>The people (owner ids) who have stored a session for <paramref name="account"/> under <paramref name="dataPath"/>.</summary>
    public static IReadOnlyList<string> StoredOwners(string dataPath, string account)
    {
        if (dataPath.Length == 0) return [];
        var paths = Paths(dataPath);
        if (!Directory.Exists(paths.UsersDirectory)) return [];
        return [.. Directory.GetDirectories(paths.UsersDirectory)
            .Select(Path.GetFileName)
            .OfType<string>()
            .Where(owner =>
            {
                try { return File.Exists(paths.SessionFile(owner, GoogleMapsServiceRegistration.SignedInSlug, account)); }
                catch (ArgumentException) { return false; }
            })];
    }

    public static SignInPaths Paths(string dataPath) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Multiplex:DataPath"] = dataPath }).Build());
}

/// <summary>
/// The signed-in calls against the real Google Maps with the session stored for <c>GOOGLEMAPS_TEST_ACCOUNT</c>, which must
/// be a separate throwaway Google account, never the person's main one (Google may lock an account it thinks is
/// automated). Reads: the lists, one list, a second page of reviews. Writes (with <c>GOOGLEMAPS_ALLOW_WRITES=1</c>): a
/// throwaway list made, given a place, emptied and deleted, deleted even when the test fails. Assertions are on structure.
/// </summary>
public sealed class GoogleMapsSignedInLiveTests(ITestOutputHelper output)
{
    private const string RockwoodBakery = "Rockwood Bakery Spokane WA";

    private static async Task<(WebApplicationFactory<Program> Factory, GoogleMapsClient Client, GoogleMapsSession Session)> SignedInAsync()
    {
        var account = Environment.GetEnvironmentVariable(GoogleMapsSignedInLiveFactAttribute.AccountVariable)!.Trim().ToLowerInvariant();
        var dataPath = Environment.GetEnvironmentVariable(GoogleMapsSignedInLiveFactAttribute.DataPathVariable)!;
        var owner = Assert.Single(GoogleMapsSignedInLiveFactAttribute.StoredOwners(dataPath, account));
        var factory = new WebApplicationFactory<Program>();
        var json = await factory.Services.GetRequiredService<ISiteSessionStore>()
            .GetAsync(owner, GoogleMapsServiceRegistration.SignedInSlug, account, CancellationToken.None);
        var session = GoogleMapsSession.FromSnapshotJson(json);
        Assert.True(session is not null, "The stored session could not be read with this server's keys.");
        Assert.Equal(account, session.Email);
        return (factory, factory.Services.GetRequiredService<GoogleMapsClient>(), session);
    }

    [GoogleMapsSignedInLiveFact]
    public async Task TheSignedInReads_WorkAgainstTheRealGoogleMaps()
    {
        var (factory, client, session) = await SignedInAsync();
        await using var _ = factory;
        var ct = CancellationToken.None;

        var lists = await client.ListListsAsync(session, ct);
        output.WriteLine($"lists: {lists.Lists.Count}");
        Assert.NotEmpty(lists.Lists);
        Assert.All(lists.Lists, l => GoogleMapsListHandle.Parse(l.ListId));

        var page = await client.GetListAsync(session, GoogleMapsListHandle.Parse(lists.Lists[0].ListId), null, ct);
        output.WriteLine($"first list: {page.Places.Count} places on page one, more: {page.NextPageToken is not null}");
        Assert.All(page.Places, p => Assert.Matches("^0x[0-9a-f]+:0x[0-9a-f]+$", p.PlaceId));

        var place = (await client.SearchAsync(RockwoodBakery, 1, null, ct, session)).Results[0];
        var reviews = await client.GetReviewsAsync(place.PlaceId, GoogleMapsReviewSort.Newest, ct, session);
        output.WriteLine($"reviews: {reviews.Reviews.Count}, next page: {reviews.NextPageToken is not null}");
        if (reviews.NextPageToken is { } next)
            Assert.NotEmpty((await client.GetReviewsAsync(place.PlaceId, GoogleMapsReviewSort.Newest, ct, session, next)).Reviews);
    }

    [GoogleMapsSignedInLiveFact(Writes = true)]
    public async Task AThrowawayList_IsMadeFilledEmptiedAndDeleted_OnTheRealGoogleMaps()
    {
        var (factory, client, session) = await SignedInAsync();
        await using var _ = factory;
        var ct = CancellationToken.None;
        var place = (await client.SearchAsync(RockwoodBakery, 1, null, ct, session)).Results[0];

        var created = await client.CreateListAsync(session, $"Multiplex live test {DateTime.UtcNow:yyyyMMddHHmmss}", ct);
        var handle = GoogleMapsListHandle.Parse(created.ListId);
        try
        {
            await client.ChangeListItemAsync(session, handle, place.PlaceId, add: true, ct);
            Assert.Contains((await client.GetListAsync(session, handle, null, ct)).Places, p => p.PlaceId == place.PlaceId);

            await client.ChangeListItemAsync(session, handle, place.PlaceId, add: false, ct);
            Assert.Empty((await client.GetListAsync(session, handle, null, ct)).Places);
        }
        finally
        {
            await client.DeleteListAsync(session, handle, ct);
        }
        Assert.DoesNotContain((await client.ListListsAsync(session, ct)).Lists, l => l.ListId == created.ListId);
    }
}

/// <summary>When the live tests may run: never without the named test account, and writes never without their own opt-in.</summary>
public sealed class GoogleMapsSignedInLiveGateTests
{
    private static readonly Dictionary<string, string?> AllSet = new()
    {
        ["MULTIPLEX_LIVE_TESTS"] = "1",
        ["Multiplex__DataPath"] = "C:/data",
        ["GOOGLEMAPS_TEST_ACCOUNT"] = "throwaway@example.test",
        ["GOOGLEMAPS_ALLOW_WRITES"] = "1",
    };

    private static string? Reason(bool writes, string? without = null, int owners = 1) =>
        GoogleMapsSignedInLiveFactAttribute.SkipReason(name => name == without ? null : AllSet[name], writes,
            (_, _) => [.. Enumerable.Range(0, owners).Select(i => $"u{i:x32}")]);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithEverySetting_AndOnePersonsSession_ItRuns(bool writes) => Assert.Null(Reason(writes));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithoutTheTestAccount_NothingRuns_EvenWithLiveTestsOn(bool writes)
    {
        var reason = Reason(writes, without: "GOOGLEMAPS_TEST_ACCOUNT");

        Assert.NotNull(reason);
        Assert.Contains("GOOGLEMAPS_TEST_ACCOUNT", reason);
        Assert.Contains("throwaway", reason);
    }

    [Fact]
    public void WithoutAllowWrites_TheWriteTestSkips_ButTheReadsRun()
    {
        Assert.Contains("GOOGLEMAPS_ALLOW_WRITES", Reason(writes: true, without: "GOOGLEMAPS_ALLOW_WRITES"));
        Assert.Null(Reason(writes: false, without: "GOOGLEMAPS_ALLOW_WRITES"));
    }

    [Fact]
    public void WithoutLiveTestsOn_NothingRuns() => Assert.NotNull(Reason(writes: false, without: "MULTIPLEX_LIVE_TESTS"));

    [Theory]
    [InlineData(0, "No Google Maps (Signed In) session")]
    [InlineData(2, "More than one person")]
    public void UnlessExactlyOnePersonStoredTheAccount_NothingRuns(int owners, string expected) =>
        Assert.Contains(expected, Reason(writes: false, owners: owners));

    [Fact]
    public void TheStoredOwners_AreThoseWithASessionFileForThatAccount()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), "multiplex-tests", "live-gate-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = GoogleMapsSignedInLiveFactAttribute.Paths(dataPath);
            const string Owner = "u0123456789abcdef0123456789abcdef";
            var file = paths.SessionFile(Owner, GoogleMapsServiceRegistration.SignedInSlug, "throwaway@example.test");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "x");
            Directory.CreateDirectory(Path.Combine(paths.UsersDirectory, "u" + new string('f', 32)));

            Assert.Equal([Owner], GoogleMapsSignedInLiveFactAttribute.StoredOwners(dataPath, "throwaway@example.test"));
            Assert.Empty(GoogleMapsSignedInLiveFactAttribute.StoredOwners(dataPath, "other@example.test"));
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public void TheServiceItself_NeverReadsTheTestOnlySettings()
    {
        var source = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "services", "GoogleMaps", "src"));
        Assert.True(Directory.Exists(source), source);

        var readers = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => File.ReadAllText(f) is var text && (text.Contains("GOOGLEMAPS_TEST_ACCOUNT") || text.Contains("GOOGLEMAPS_ALLOW_WRITES")));

        Assert.Empty(readers);
    }
}
