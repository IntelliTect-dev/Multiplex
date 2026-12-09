using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Multiplex.Tests.Identity;
using Multiplex.Tests.Services.TripIt;
using Multiplex.Web.Services.GoogleMaps;

namespace Multiplex.Tests.Services.GoogleMaps;

/// <summary>
/// googlemaps_list_lists serves the person's saved lists from the copy kept with their session (#370): Google refuses the
/// plain-HTTP lists call, so the lists are read in the server's browser at sign-in and then at most once a day. Every
/// value is invented.
/// </summary>
public sealed class GoogleMapsSavedListsCacheTests : IDisposable
{
    private const string Email = "someone@example.test";
    private const string Cookie = "SID=fake-sid-1; HSID=fake-hsid-1";
    private const string Tool = GoogleMapsServiceRegistration.SignedInSlug + "_";
    private const string OwnListId = "1.1.fakeOwnListId000000001";

    private readonly GoogleMapsSignedInTestApp _app = new();
    private readonly McpTestClient _mcp;

    public GoogleMapsSavedListsCacheTests() => _mcp = _app.McpFor(Email);

    public void Dispose() => _app.Dispose();

    private DateTimeOffset Now => _app.Clock.GetUtcNow();

    private static GoogleMapsSavedList List(string? id, string name, int places = 3) =>
        new(id, name, null, places, "private", true, null, null, null);

    private static readonly IReadOnlyList<GoogleMapsSavedList> Kept = [List(OwnListId, "Coffee Crawl"), List(null, "Want to go", 0)];

    private void SignIn(GoogleMapsListsCache? lists, string cookie = Cookie) =>
        _app.Store.Data[(TestPeople.OwnerOf(), GoogleMapsServiceRegistration.SignedInSlug, Email)] =
            GoogleMapsSession.ToSnapshotJson(Email, cookie, DateTimeOffset.UnixEpoch, lists);

    private GoogleMapsSession Stored() =>
        GoogleMapsSession.FromSnapshotJson(_app.Store.Data[(TestPeople.OwnerOf(), GoogleMapsServiceRegistration.SignedInSlug, Email)])!;

    private void RefreshGives(IReadOnlyList<GoogleMapsSavedList>? lists, string cookie = "SID=fake-sid-2") =>
        _app.Refresher.Next[Email] = () => GoogleMapsSession.ToSnapshotJson(Email, cookie, Now,
            lists is null ? new GoogleMapsListsCache(null, null, Now) : new GoogleMapsListsCache(lists, Now));

    private int Refreshes => _app.Refresher.Calls.GetValueOrDefault(Email);

    private async Task<JsonElement> ListListsAsync(bool? refresh = null)
    {
        var (isError, text) = refresh is { } r ? await _mcp.CallAsync(Tool + "list_lists", new { refresh = r }) : await _mcp.CallAsync(Tool + "list_lists");
        Assert.False(isError, text);
        return JsonDocument.Parse(text).RootElement;
    }

    private static string[] Names(JsonElement answer) => [.. answer.GetProperty("lists").EnumerateArray().Select(l => l.GetProperty("name").GetString()!)];

    [Fact]
    public async Task AFreshCopy_IsServed_WithoutAskingGoogle_OrOpeningTheBrowser()
    {
        SignIn(new GoogleMapsListsCache(Kept, Now - TimeSpan.FromHours(23)));

        var answer = await ListListsAsync();

        Assert.Equal(["Coffee Crawl", "Want to go"], Names(answer));
        Assert.Equal(JsonValueKind.Null, answer.GetProperty("lists")[1].GetProperty("listId").ValueKind);
        Assert.Equal(Now - TimeSpan.FromHours(23), answer.GetProperty("asOf").GetDateTimeOffset());
        Assert.Contains("as of", answer.GetProperty("note").GetString());
        Assert.Empty(_app.Google.Requests);
        Assert.Equal(0, Refreshes);
    }

    [Fact]
    public async Task ACopyOlderThanADay_IsReadAgainOnce_InTheServersBrowser_AndKept()
    {
        SignIn(new GoogleMapsListsCache(Kept, Now - TimeSpan.FromHours(25)));
        RefreshGives([List(OwnListId, "Coffee Crawl"), List("1.1.fakeNewListId000000001", "Tacos")]);

        var answer = await ListListsAsync();

        Assert.Equal(["Coffee Crawl", "Tacos"], Names(answer));
        Assert.Equal(Now, answer.GetProperty("asOf").GetDateTimeOffset());
        Assert.Equal(1, Refreshes);
        Assert.Equal("SID=fake-sid-2", Stored().Cookie);
        Assert.Equal(["Coffee Crawl", "Tacos"], Stored().Lists!.Lists!.Select(l => l.Name));
        Assert.Empty(_app.Google.Requests);

        await ListListsAsync();
        Assert.Equal(1, Refreshes);
    }

    [Fact]
    public async Task WhenTheDailyReadFails_TheKeptCopyIsServed_SayingHowOldItIs_AndItIsNotTriedAgainForADay()
    {
        var fetched = Now - TimeSpan.FromHours(30);
        SignIn(new GoogleMapsListsCache(Kept, fetched));
        _app.Refresher.Next[Email] = () => throw new TimeoutException("the browser did not answer");

        var answer = await ListListsAsync();

        Assert.Equal(["Coffee Crawl", "Want to go"], Names(answer));
        Assert.Equal(fetched, answer.GetProperty("asOf").GetDateTimeOffset());
        Assert.Contains("Could not read your saved lists from Google Maps just now", answer.GetProperty("note").GetString());
        Assert.Contains(fetched.ToString("yyyy-MM-dd HH:mm 'UTC'"), answer.GetProperty("note").GetString());
        Assert.Equal(1, Refreshes);

        Assert.Equal(Now, Stored().Lists!.AttemptedAt);
        Assert.Contains("tried again after", (await ListListsAsync()).GetProperty("note").GetString());
        Assert.Equal(1, Refreshes);

        // A day after the failed read (moved in the store: the test's sign-in token would not outlive a day of clock).
        SignIn(new GoogleMapsListsCache(Kept, fetched, Now - TimeSpan.FromHours(24) + TimeSpan.FromMinutes(1)), Stored().Cookie);
        await ListListsAsync();
        Assert.Equal(1, Refreshes);

        SignIn(new GoogleMapsListsCache(Kept, fetched, Now - TimeSpan.FromHours(24)), Stored().Cookie);
        await ListListsAsync();
        Assert.Equal(2, Refreshes);
    }

    [Fact]
    public async Task AReadThatFindsNoLists_KeepsTheOldCopy_WithTheRenewedSession()
    {
        var fetched = Now - TimeSpan.FromHours(30);
        SignIn(new GoogleMapsListsCache(Kept, fetched));
        RefreshGives(null);

        var answer = await ListListsAsync();

        Assert.Equal(["Coffee Crawl", "Want to go"], Names(answer));
        Assert.Contains("Could not read", answer.GetProperty("note").GetString());
        Assert.Equal("SID=fake-sid-2", Stored().Cookie);
        Assert.Equal(fetched, Stored().Lists!.FetchedAt);
        Assert.Equal(["Coffee Crawl", "Want to go"], Stored().Lists!.Lists!.Select(l => l.Name));
    }

    [Fact]
    public async Task WithNoCopyAtAll_AndNoWayToReadOne_ItSaysToRefreshOrSignInAgain()
    {
        SignIn(null);
        _app.Refresher.Next[Email] = () => throw new TimeoutException("the browser did not answer");

        var (isError, text) = await _mcp.CallAsync(Tool + "list_lists");

        Assert.True(isError);
        Assert.Contains("refresh=true", text);
        Assert.Contains("reconnect", text, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_app.Google.Requests);
    }

    [Fact]
    public async Task WhenTheReadAtSignInFailed_QueriesWaitADay_ButAnExplicitRefreshMayTryAtOnce()
    {
        SignIn(new GoogleMapsListsCache(null, null, Now - TimeSpan.FromHours(1)));
        RefreshGives([List(OwnListId, "Coffee Crawl")]);

        var (isError, text) = await _mcp.CallAsync(Tool + "list_lists");
        Assert.True(isError);
        Assert.Contains("refresh=true", text);
        Assert.DoesNotContain("allowed after", text);
        Assert.Equal(0, Refreshes);

        Assert.Equal(["Coffee Crawl"], Names(await ListListsAsync(refresh: true)));
        Assert.Equal(1, Refreshes);
    }

    [Fact]
    public async Task WithNoCopyYet_TheFirstQueryReadsTheLists()
    {
        SignIn(null);
        RefreshGives([List(OwnListId, "Coffee Crawl")]);

        var answer = await ListListsAsync();

        Assert.Equal(["Coffee Crawl"], Names(answer));
        Assert.Equal(1, Refreshes);
    }

    [Fact]
    public async Task WhenTheReadFindsThePersonSignedOut_ItSaysReconnect()
    {
        SignIn(new GoogleMapsListsCache(Kept, Now - TimeSpan.FromDays(2)));
        _app.Refresher.Next[Email] = () => null;

        var (isError, text) = await _mcp.CallAsync(Tool + "list_lists");

        Assert.True(isError);
        Assert.Contains("Reconnect", text);
    }

    [Fact]
    public async Task AnExplicitRefresh_ReadsAFreshCopyAgain_ButNotTwiceWithinTheCooldown()
    {
        SignIn(new GoogleMapsListsCache(Kept, Now - TimeSpan.FromHours(1)));
        RefreshGives([List(OwnListId, "Coffee Crawl"), List("1.1.fakeNewListId000000001", "Tacos")]);

        Assert.Equal(["Coffee Crawl", "Tacos"], Names(await ListListsAsync(refresh: true)));
        Assert.Equal(1, Refreshes);

        _app.Clock.Advance(GoogleMapsSessions.ListsRefreshCooldown - TimeSpan.FromMinutes(1));
        var again = await ListListsAsync(refresh: true);
        Assert.Equal(1, Refreshes);
        Assert.Contains("refresh again after", again.GetProperty("note").GetString());

        _app.Clock.Advance(TimeSpan.FromMinutes(1));
        await ListListsAsync(refresh: true);
        Assert.Equal(2, Refreshes);
    }

    [Fact]
    public async Task ACreatedList_IsAddedToTheKeptCopy()
    {
        SignIn(new GoogleMapsListsCache(Kept, Now - TimeSpan.FromHours(1)));
        var (isError, text) = await _mcp.CallAsync(Tool + "create_list", new { name = "Coffee Crawl 2" });
        Assert.False(isError, text);
        var before = _app.Google.Requests.Count;

        var answer = await ListListsAsync();

        Assert.Equal(["Coffee Crawl", "Want to go", "Coffee Crawl 2"], Names(answer));
        Assert.Equal("1.1.fakeNewListId000000001", answer.GetProperty("lists")[2].GetProperty("listId").GetString());
        Assert.Equal(0, answer.GetProperty("lists")[2].GetProperty("placeCount").GetInt32());
        Assert.Equal(before, _app.Google.Requests.Count);
        Assert.Equal(0, Refreshes);
    }

    [Fact]
    public async Task ARenamedList_IsRenamedInTheKeptCopy()
    {
        SignIn(new GoogleMapsListsCache(Kept, Now - TimeSpan.FromHours(1)));
        var (isError, text) = await _mcp.CallAsync(Tool + "rename_list", new { listId = OwnListId, name = "Best coffee" });
        Assert.False(isError, text);

        Assert.Equal(["Best coffee", "Want to go"], Names(await ListListsAsync()));
    }

    [Fact]
    public async Task ADeletedList_IsTakenOutOfTheKeptCopy()
    {
        SignIn(new GoogleMapsListsCache(Kept, Now - TimeSpan.FromHours(1)));
        var preview = JsonDocument.Parse((await _mcp.CallAsync(Tool + "delete_list", new { listId = OwnListId })).Text).RootElement;
        var (isError, text) = await _mcp.CallAsync(Tool + "delete_list",
            new { listId = OwnListId, confirm_token = preview.GetProperty("confirm_token").GetString() });
        Assert.False(isError, text);

        Assert.Equal(["Want to go"], Names(await ListListsAsync()));
    }

    [Fact]
    public async Task ASessionRenewalThatReadsNoLists_KeepsTheListsAlreadyKept()
    {
        var fetched = Now - TimeSpan.FromHours(2);
        SignIn(new GoogleMapsListsCache(Kept, fetched));
        RefreshGives(null);
        var pages = 0;
        _app.Google.When = r => r.RequestUri!.AbsolutePath == "/maps" && pages++ == 0
            ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(GoogleMapsFixture.Read("signedin-maps-page-signed-out.html")) }
            : null;

        var (isError, text) = await _mcp.CallAsync(Tool + "get_list", new { listId = OwnListId });

        Assert.False(isError, text);
        Assert.Equal("SID=fake-sid-2", Stored().Cookie);
        Assert.Equal(fetched, Stored().Lists!.FetchedAt);
        Assert.Equal(["Coffee Crawl", "Want to go"], Stored().Lists!.Lists!.Select(l => l.Name));
    }

    [Fact]
    public async Task AnotherAccountsSession_IsNeverUsed_ForTheLists()
    {
        _app.Store.Data[(TestPeople.OwnerOf(), GoogleMapsServiceRegistration.SignedInSlug, Email)] =
            GoogleMapsSession.ToSnapshotJson("other@example.test", Cookie, DateTimeOffset.UnixEpoch, new GoogleMapsListsCache(Kept, Now));

        var (isError, text) = await _mcp.CallAsync(Tool + "list_lists");

        Assert.True(isError);
        Assert.Contains("Reconnect", text);
        Assert.DoesNotContain("Coffee Crawl", text);
        Assert.Equal(0, Refreshes);
    }

    [Fact]
    public async Task TheListsTool_HasARefreshParameter_AndSaysWhereTheListsComeFrom()
    {
        var tool = (await _mcp.ListToolsAsync()).Single(t => t.GetProperty("name").GetString() == Tool + "list_lists");

        Assert.True(tool.GetProperty("inputSchema").GetProperty("properties").TryGetProperty("refresh", out _));
        Assert.Contains("once a day", tool.GetProperty("description").GetString());
    }
}

/// <summary>The lists travel inside the session snapshot, so they are stored, encrypted and moved exactly as the session is.</summary>
public sealed class GoogleMapsSessionSnapshotTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TheKeptLists_RoundTripThroughTheSnapshot()
    {
        var cache = new GoogleMapsListsCache(
            [new GoogleMapsSavedList("1.1.fakeOwnListId000000001", "Coffee Crawl", "Places to try", 3, "private", true, null, At, At)],
            At, At.AddHours(1));

        var session = GoogleMapsSession.FromSnapshotJson(GoogleMapsSession.ToSnapshotJson("someone@example.test", "SID=fake", At, cache))!;

        Assert.Equal(At, session.Lists!.FetchedAt);
        Assert.Equal(At.AddHours(1), session.Lists.AttemptedAt);
        var list = Assert.Single(session.Lists.Lists!);
        Assert.Equal(cache.Lists![0], list);
        Assert.Equal("SID=fake", session.Cookie);
    }

    [Fact]
    public void ASnapshotFromBeforeTheLists_ReadsWithNoLists()
    {
        var session = GoogleMapsSession.FromSnapshotJson("""{"email":"someone@example.test","cookie":"SID=fake","captured_at":"2026-12-09T10:00:00Z"}""")!;

        Assert.Null(session.Lists);
        Assert.Equal("SID=fake", session.Cookie);
    }

    [Fact]
    public void AnUnreadableListsBlock_LeavesTheSessionUsable()
    {
        var session = GoogleMapsSession.FromSnapshotJson("""{"email":"someone@example.test","cookie":"SID=fake","lists":{"items":"oops"}}""");

        Assert.NotNull(session);
        Assert.Null(session!.Lists?.Lists);
    }

    [Fact]
    public void ToString_NeverPrintsTheListsOrTheCookie()
    {
        var session = GoogleMapsSession.FromSnapshotJson(GoogleMapsSession.ToSnapshotJson("someone@example.test", "SID=fake-secret", At,
            new GoogleMapsListsCache([new GoogleMapsSavedList(null, "Secret list", null, 0, null, true, null, null, null)], At)))!;

        Assert.DoesNotContain("Secret list", session.ToString());
        Assert.DoesNotContain("fake-secret", session.ToString());
    }
}
