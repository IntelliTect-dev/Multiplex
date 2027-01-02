using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Multiplex.Web.Services.GoogleMaps;
using Multiplex.Web.Services.GoogleMaps.SignIn;
using PuppeteerSharp;
using Xunit.Abstractions;

namespace Multiplex.Tests.Services.GoogleMaps;

/// <summary>
/// A live signed-in Google Maps test, against the real Google Maps with the Google test account's session snapshot,
/// saved on the owner's PC by the local test sign-in (<c>tests/Multiplex.GoogleTestSignIn</c>, #335) or written from the
/// <c>GOOGLEMAPS_TEST_SESSION</c> secret by the workflow_dispatch-only live-test workflow. No Multiplex server, session
/// store or connector is involved. It runs only when every one of these test-only settings (read here, never by the
/// service) is set:
/// <list type="bullet">
/// <item><c>MULTIPLEX_LIVE_TESTS=1</c>;</item>
/// <item><c>GOOGLEMAPS_TEST_SESSION_FILE</c>, the snapshot file;</item>
/// <item><c>GOOGLEMAPS_TEST_ACCOUNT</c>, the email of the Google account to use. It must be a separate throwaway Google
/// account, never the person's main account: Google may lock an account it thinks is automated, with no recourse.
/// The snapshot must be signed in as it, or every test fails.</item>
/// </list>
/// <see cref="Writes"/> also needs <c>GOOGLEMAPS_ALLOW_WRITES=1</c>.
/// </summary>
public sealed class GoogleMapsSignedInLiveFactAttribute : FactAttribute
{
    public const string LiveVariable = "MULTIPLEX_LIVE_TESTS";
    public const string SessionFileVariable = "GOOGLEMAPS_TEST_SESSION_FILE";
    public const string AccountVariable = "GOOGLEMAPS_TEST_ACCOUNT";
    public const string WritesVariable = "GOOGLEMAPS_ALLOW_WRITES";

    private const string Throwaway =
        "It must be a separate throwaway Google account, never your main one: Google may lock an account it thinks is automated.";

    private const string SignInCommand = "dotnet run --project tests/Multiplex.GoogleTestSignIn";

    public GoogleMapsSignedInLiveFactAttribute() => Skip = SkipReason(Environment.GetEnvironmentVariable, writes: false, File.Exists);

    /// <summary>Also needs <c>GOOGLEMAPS_ALLOW_WRITES=1</c>: the test changes the account's lists.</summary>
    public bool Writes
    {
        get => _writes;
        set
        {
            _writes = value;
            Skip = SkipReason(Environment.GetEnvironmentVariable, value, File.Exists);
        }
    }

    private bool _writes;

    /// <summary>Why the live test cannot run with these settings, or null when it can.</summary>
    public static string? SkipReason(Func<string, string?> setting, bool writes, Func<string, bool> fileExists)
    {
        if (setting(LiveVariable) != "1")
            return $"Live test against Google Maps signed in. Set {LiveVariable}=1, {SessionFileVariable} and {AccountVariable} to run it. {Throwaway}";
        if (setting(AccountVariable) is not { Length: > 0 } account || !account.Contains('@'))
            return $"Set {AccountVariable} to the email of the Google account to test with. {Throwaway}";
        if (writes && setting(WritesVariable) != "1")
            return $"Set {WritesVariable}=1 to run the live write test (it makes, changes and deletes a throwaway list). {Throwaway}";
        if (setting(SessionFileVariable) is not { Length: > 0 } file)
            return $"No Google test session given. Sign in to the test account once with `{SignInCommand}` and set {SessionFileVariable} to the file it saves.";
        if (!fileExists(file))
            return $"{SessionFileVariable} names a file that does not exist. Sign in to the test account again with `{SignInCommand}`.";
        return null;
    }
}

/// <summary>The Google test account's saved session, loaded for the live tests only.</summary>
public static class GoogleMapsTestSession
{
    /// <summary>
    /// Reads the snapshot in <paramref name="path"/> and checks it is signed in as <paramref name="account"/>. Throws
    /// otherwise, never naming the account the snapshot holds: it could be a real one.
    /// </summary>
    public static GoogleMapsSession Load(string path, string account)
    {
        var session = GoogleMapsSession.FromSnapshotJson(File.ReadAllText(path))
            ?? throw new InvalidOperationException(
                $"{GoogleMapsSignedInLiveFactAttribute.SessionFileVariable} does not hold a signed-in Google Maps session snapshot.");
        if (!string.Equals(session.Email, account.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"The session in {GoogleMapsSignedInLiveFactAttribute.SessionFileVariable} is not signed in as " +
                $"{GoogleMapsSignedInLiveFactAttribute.AccountVariable}. Refusing to run live tests against it.");
        return session;
    }
}

/// <summary>
/// The signed-in calls against the real Google Maps with the saved session of <c>GOOGLEMAPS_TEST_ACCOUNT</c>, which must
/// be a separate throwaway Google account, never the person's main one (Google may lock an account it thinks is
/// automated). Reads: the lists, one list, a second page of reviews. Writes (with <c>GOOGLEMAPS_ALLOW_WRITES=1</c>): a
/// throwaway list made, given a place, emptied and deleted, deleted even when the test fails. Assertions are on structure.
/// </summary>
public sealed class GoogleMapsSignedInLiveTests(ITestOutputHelper output)
{
    private const string RockwoodBakery = "Rockwood Bakery Spokane WA";

    private static Task<(WebApplicationFactory<Program> Factory, GoogleMapsClient Client, GoogleMapsSession Session)> SignedInAsync()
    {
        var session = GoogleMapsTestSession.Load(
            Environment.GetEnvironmentVariable(GoogleMapsSignedInLiveFactAttribute.SessionFileVariable)!,
            Environment.GetEnvironmentVariable(GoogleMapsSignedInLiveFactAttribute.AccountVariable)!);
        var factory = new WebApplicationFactory<Program>();
        return Task.FromResult((factory, factory.Services.GetRequiredService<GoogleMapsClient>(), session));
    }

    [GoogleMapsSignedInLiveFact]
    public async Task TheSignedInReads_WorkAgainstTheRealGoogleMaps()
    {
        var (factory, client, session) = await SignedInAsync();
        await using var _ = factory;
        var ct = CancellationToken.None;

        // The lists, read as sign-in and the daily refresh read them (#370), on Google's own Maps page, but in a headless browser.
        var lists = await GoogleMapsLiveBrowser.ReadListsAsync(session, ct);
        output.WriteLine($"lists read in the browser: {lists.Count}, with an id: {lists.Count(l => l.ListId is not null)}");
        // Counts and booleans only: a failure must never print a list's name.
        Assert.True(lists.Count > 0, "Google Maps gave no saved lists at all.");
        Assert.True(lists.Where(l => l.ListId is not null).All(l => GoogleMapsSignedInTools.SameList(l.ListId, l.ListId)),
            "A listId read in the browser is not one this service can use.");

        // Every other list call stays plain HTTP, by id.
        if (lists.FirstOrDefault(l => l.ListId is not null) is { } withId)
        {
            var page = await client.GetListAsync(session, GoogleMapsListHandle.Parse(withId.ListId), null, ct);
            output.WriteLine($"first list with an id: {page.Places.Count} places on page one, more: {page.NextPageToken is not null}");
            Assert.All(page.Places, p => Assert.Matches("^0x[0-9a-f]+:0x[0-9a-f]+$", p.PlaceId));
        }
        else
        {
            output.WriteLine("no list has an id yet (only Google's empty built-in lists), so no list was read by id");
        }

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
            Assert.True((await client.GetListAsync(session, handle, null, ct)).Places.Any(p => p.PlaceId == place.PlaceId),
                "The place added is not in the throwaway list.");

            await client.ChangeListItemAsync(session, handle, place.PlaceId, add: false, ct);
            Assert.True((await client.GetListAsync(session, handle, null, ct)).Places.Count == 0, "The throwaway list is not empty after the place was removed.");
        }
        finally
        {
            await client.DeleteListAsync(session, handle, ct);
        }
        // Google's own id, whatever type and flags the two listIds carry (as the kept copy matches it).
        Assert.False((await GoogleMapsLiveBrowser.ReadListsAsync(session, ct)).Any(l => GoogleMapsSignedInTools.SameList(l.ListId, created.ListId)),
            "The deleted throwaway list is still among the saved lists.");
    }
}

/// <summary>
/// The live tests' browser: Chrome (<c>MULTIPLEX_CHROMIUM</c>) headless on a fresh profile of its own holding only the
/// test session's cookies, driven as the server's sign-in browser is (no automation switches). It opens Google Maps, waits
/// until the page shows the test account signed in, and captures the session with the sign-in definition, which reads the
/// saved lists through Google's own page. Every page and the browser are closed (CDP Browser.close), and the profile is
/// deleted. Nothing it reads is printed.
/// </summary>
internal static class GoogleMapsLiveBrowser
{
    public static async Task<IReadOnlyList<GoogleMapsSavedList>> ReadListsAsync(GoogleMapsSession session, CancellationToken ct)
    {
        Assert.True(ChromiumLocator.Path is not null,
            "The signed-in live read test needs Chrome: set MULTIPLEX_CHROMIUM to its path (CI uses /usr/bin/google-chrome).");
        var definition = new GoogleMapsSignInDefinition();
        var profile = Path.Combine(Path.GetTempPath(), "multiplex-tests", "googlemaps-live-" + Guid.NewGuid().ToString("N"));
        var browser = await Puppeteer.LaunchAsync(new LaunchOptions
        {
            ExecutablePath = ChromiumLocator.Path,
            HeadlessMode = HeadlessMode.True,
            IgnoreDefaultArgs = true,
            Args = [$"--user-data-dir={profile}", "--remote-debugging-port=0", "--no-first-run", "--no-default-browser-check", "--headless=new", "about:blank"],
            DefaultViewport = new ViewPortOptions { Width = 1280, Height = 900 },
        });
        try
        {
            var page = (await browser.PagesAsync()).FirstOrDefault() ?? await browser.NewPageAsync();
            try
            {
                foreach (var cookie in session.Cookie.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = cookie.IndexOf('=');
                    if (eq > 0)
                        await page.SetCookieAsync(new CookieParam { Name = cookie[..eq], Value = cookie[(eq + 1)..], Url = "https://www.google.com/", Secure = true });
                }
                await page.GoToAsync(definition.RefreshUrl.AbsoluteUri, new NavigationOptions { Timeout = 60_000, WaitUntil = [WaitUntilNavigation.DOMContentLoaded] });
                var deadline = DateTime.UtcNow.AddSeconds(30);
                SiteAccount? account = null;
                while (account is null && DateTime.UtcNow < deadline)
                {
                    account = await definition.TryGetSignedInAccountAsync(page, ct);
                    if (account is null) await Task.Delay(500, ct);
                }
                Assert.True(account is not null, "Google Maps did not show the test session signed in. Sign in to the test account again.");
                Assert.True(string.Equals(account.AccountId, session.Email, StringComparison.OrdinalIgnoreCase),
                    "Google Maps showed another account than the test session's.");

                var captured = GoogleMapsSession.FromSnapshotJson(await definition.CaptureSnapshotAsync(page, ct));
                Assert.NotNull(captured);
                Assert.True(captured.Lists is { Lists: not null, FetchedAt: not null },
                    "Google's own Maps page did not give the saved lists in the browser (its Saved view's lists call).");
                return captured.Lists.Lists!;
            }
            finally
            {
                await page.CloseAsync();
            }
        }
        finally
        {
            try
            {
                await browser.CloseAsync();
            }
            finally
            {
                await DeleteProfileAsync(profile);
            }
        }
    }

    /// <summary>Chrome may hold its profile's files a moment after it exits: try a few times, then leave it to the temp folder.</summary>
    private static async Task DeleteProfileAsync(string profile)
    {
        for (var attempt = 1; attempt <= 5 && Directory.Exists(profile); attempt++)
        {
            try
            {
                Directory.Delete(profile, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(500 * attempt);
            }
        }
    }
}

/// <summary>When the live tests may run: never without the named test account and its saved session, and writes never without their own opt-in.</summary>
public sealed class GoogleMapsSignedInLiveGateTests
{
    private static readonly Dictionary<string, string?> AllSet = new()
    {
        ["MULTIPLEX_LIVE_TESTS"] = "1",
        ["GOOGLEMAPS_TEST_SESSION_FILE"] = "C:/sessions/google.json",
        ["GOOGLEMAPS_TEST_ACCOUNT"] = "throwaway@example.test",
        ["GOOGLEMAPS_ALLOW_WRITES"] = "1",
    };

    private static string? Reason(bool writes, string? without = null, bool fileExists = true) =>
        GoogleMapsSignedInLiveFactAttribute.SkipReason(name => name == without ? null : AllSet[name], writes, _ => fileExists);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithEverySetting_AndTheSavedSession_ItRuns(bool writes) => Assert.Null(Reason(writes));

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

    [Fact]
    public void WithoutASessionFile_NothingRuns_AndItSaysHowToSignIn()
    {
        var reason = Reason(writes: false, without: "GOOGLEMAPS_TEST_SESSION_FILE");

        Assert.NotNull(reason);
        Assert.Contains("GOOGLEMAPS_TEST_SESSION_FILE", reason);
        Assert.Contains("dotnet run --project tests/Multiplex.GoogleTestSignIn", reason);
    }

    [Fact]
    public void WithASessionFileThatIsGone_NothingRuns() =>
        Assert.Contains("does not exist", Reason(writes: false, fileExists: false));

    [Fact]
    public void AServersDataFolder_IsNoSubstituteForTheSessionFile()
    {
        var settings = new Dictionary<string, string?>(AllSet)
        {
            ["GOOGLEMAPS_TEST_SESSION_FILE"] = null,
            ["Multiplex__DataPath"] = "C:/data",
        };

        var reason = GoogleMapsSignedInLiveFactAttribute.SkipReason(
            name => settings.GetValueOrDefault(name), writes: false, _ => true);

        Assert.NotNull(reason);
        Assert.Contains("GOOGLEMAPS_TEST_SESSION_FILE", reason);
    }

    [Fact]
    public void TheServiceItself_NeverReadsTheTestOnlySettings()
    {
        var source = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "services", "GoogleMaps", "src"));
        Assert.True(Directory.Exists(source), source);

        var readers = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => File.ReadAllText(f) is var text && (text.Contains("GOOGLEMAPS_TEST_ACCOUNT") || text.Contains("GOOGLEMAPS_ALLOW_WRITES")
                || text.Contains("GOOGLEMAPS_TEST_SESSION")));

        Assert.Empty(readers);
    }
}

/// <summary>The saved session is used only when it is the named test account's.</summary>
public sealed class GoogleMapsTestSessionTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), "multiplex-tests", "google-session-" + Guid.NewGuid().ToString("N") + ".json");

    public GoogleMapsTestSessionTests() => Directory.CreateDirectory(Path.GetDirectoryName(_file)!);

    [Fact]
    public void TheTestAccountsSnapshot_IsLoaded()
    {
        File.WriteAllText(_file, GoogleMapsSession.ToSnapshotJson("throwaway@example.test", "SID=fake", DateTimeOffset.UnixEpoch));

        var session = GoogleMapsTestSession.Load(_file, " Throwaway@Example.test ");

        Assert.Equal("throwaway@example.test", session.Email);
        Assert.Equal("SID=fake", session.Cookie);
    }

    [Fact]
    public void AnotherAccountsSnapshot_IsRefused_WithoutNamingIt()
    {
        File.WriteAllText(_file, GoogleMapsSession.ToSnapshotJson("someone-else@example.test", "SID=fake", DateTimeOffset.UnixEpoch));

        var ex = Assert.Throws<InvalidOperationException>(() => GoogleMapsTestSession.Load(_file, "throwaway@example.test"));

        Assert.Contains("not signed in as GOOGLEMAPS_TEST_ACCOUNT", ex.Message);
        Assert.DoesNotContain("someone-else", ex.Message);
    }

    [Fact]
    public void AFileThatIsNotASnapshot_IsRefused()
    {
        File.WriteAllText(_file, "{}");
        Assert.Throws<InvalidOperationException>(() => GoogleMapsTestSession.Load(_file, "throwaway@example.test"));
    }

    public void Dispose() => File.Delete(_file);
}