using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Multiplex.Tests.Auth;
using Multiplex.Tests.Services.TripIt;
using Multiplex.Web.Services.GoogleMaps;

namespace Multiplex.Tests.Services.GoogleMaps;

/// <summary>
/// Google Maps (Signed In) through its MCP address, on the real host with its real OAuth protection, the real session
/// renewal rules, and a fake Google behind the one client both connectors share. Every value is invented.
/// </summary>
public sealed class GoogleMapsSignedInMcpTests : IDisposable
{
    private const string Email = "someone@example.test";
    private const string Cookie = "SID=fake-sid-1; HSID=fake-hsid-1";
    private const string Tool = GoogleMapsServiceRegistration.SignedInSlug + "_";

    private readonly GoogleMapsSignedInTestApp _app = new();
    private readonly McpTestClient _mcp;

    public GoogleMapsSignedInMcpTests()
    {
        _app.SignIn(Email, Cookie);
        _mcp = _app.McpFor(Email);
    }

    public void Dispose() => _app.Dispose();

    private IReadOnlyList<FakeGoogleMaps.Request> Requests => _app.Google.Requests;

    private static string? Query(FakeGoogleMaps.Request r, string name) => HttpUtility.ParseQueryString(r.Url.Query)[name];

    private static string Pb(FakeGoogleMaps.Request r) => Query(r, "pb") ?? "";

    [Fact]
    public async Task TheSignedInAddress_ListsEveryMapsToolAndTheListTools_UnderItsOwnPrefix()
    {
        var tools = await _mcp.ListToolsAsync();

        Assert.Equal(
            ["add_place", "create_list", "delete_list", "get_directions", "get_list", "get_place", "get_reviews", "list_lists",
             "remove_place", "rename_list", "search"],
            tools.Select(t => t.GetProperty("name").GetString()!).Select(n => n[Tool.Length..]).Order());
        Assert.All(tools, t => Assert.StartsWith(Tool, t.GetProperty("name").GetString()));
    }

    [Theory]
    [InlineData("search", true, false)]
    [InlineData("list_lists", true, false)]
    [InlineData("get_list", true, false)]
    [InlineData("create_list", false, false)]
    [InlineData("rename_list", false, false)]
    [InlineData("add_place", false, false)]
    [InlineData("remove_place", false, true)]
    [InlineData("delete_list", false, true)]
    public async Task EveryChange_IsMarkedNotReadOnly_AndEveryRemoval_Destructive(string tool, bool readOnly, bool destructive)
    {
        var annotations = (await _mcp.ListToolsAsync()).Single(t => t.GetProperty("name").GetString() == Tool + tool).GetProperty("annotations");

        Assert.Equal(readOnly, annotations.GetProperty("readOnlyHint").GetBoolean());
        Assert.Equal(destructive, annotations.GetProperty("destructiveHint").GetBoolean());
    }

    [Theory]
    [InlineData("get_reviews")]
    [InlineData("list_lists")]
    [InlineData("get_list")]
    [InlineData("create_list")]
    [InlineData("rename_list")]
    [InlineData("add_place")]
    [InlineData("remove_place")]
    [InlineData("delete_list")]
    public async Task EverySignedInOnlyTool_SaysItIsUnproven(string tool)
    {
        var description = (await _mcp.ListToolsAsync()).Single(t => t.GetProperty("name").GetString() == Tool + tool)
            .GetProperty("description").GetString();

        Assert.Contains("unproven until the owner signs in once and the live test passes", description);
    }

    [Theory]
    [InlineData("search")]
    [InlineData("get_place")]
    [InlineData("get_directions")]
    public async Task ASharedTool_IsDescribedAsTheSignedOutOneIs(string tool)
    {
        var signedOut = new McpTestClient(_app.CreateClient(), token: null, path: "/googlemaps/mcp");
        var plain = (await signedOut.ListToolsAsync()).Single(t => t.GetProperty("name").GetString() == "googlemaps_" + tool);
        var signedIn = (await _mcp.ListToolsAsync()).Single(t => t.GetProperty("name").GetString() == Tool + tool);

        static string Normal(JsonElement t) => t.GetProperty("description").GetString()!
            .Replace("(signed in to your Google account)", "(signed out)").Replace(Tool, "googlemaps_")
            .Replace(", googlemaps_get_reviews or googlemaps_add_place", " or googlemaps_get_reviews");
        Assert.Equal(Normal(plain), Normal(signedIn));
        Assert.Equal(plain.GetProperty("inputSchema").GetRawText(), signedIn.GetProperty("inputSchema").GetRawText().Replace(Tool, "googlemaps_"));
    }

    [Fact]
    public async Task WithoutAToken_TheSignedInAddressIsChallenged()
    {
        var response = await new OAuthDriver(_app).InitializeAsync("/googlemaps-signedin/mcp", accessToken: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("scope=\"googlemaps-signedin\"", response.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task BothConnectors_CoexistInOneHost_EachServingItsOwnTools_AndOnlyTheSignedInOneSendsTheCookie()
    {
        var signedOut = new McpTestClient(_app.CreateClient(), token: null, path: "/googlemaps/mcp");

        var plainTools = (await signedOut.ListToolsAsync()).Select(t => t.GetProperty("name").GetString()!).ToList();
        var signedInTools = (await _mcp.ListToolsAsync()).Select(t => t.GetProperty("name").GetString()!).ToList();
        Assert.Equal(["googlemaps_get_directions", "googlemaps_get_place", "googlemaps_get_reviews", "googlemaps_search"], plainTools.Order());
        Assert.Empty(plainTools.Intersect(signedInTools));
        Assert.Equal(11, signedInTools.Count);

        var (plainError, plainText) = await signedOut.CallAsync("googlemaps_search", new { query = "coffee", limit = 2 });
        var (signedInError, signedInText) = await _mcp.CallAsync(Tool + "search", new { query = "coffee", limit = 2 });

        Assert.False(plainError, plainText);
        Assert.False(signedInError, signedInText);
        Assert.Equal(2, Requests.Count);
        Assert.False(Requests[0].Headers.ContainsKey("Cookie"));
        Assert.Equal("0", Query(Requests[0], "authuser"));
        Assert.Equal(Cookie, Requests[1].Headers["Cookie"]);
        Assert.Equal(Email, Query(Requests[1], "authuser"));
    }

    [Fact]
    public async Task BothConnectors_ShareOnePause()
    {
        var signedOut = new McpTestClient(_app.CreateClient(), token: null, path: "/googlemaps/mcp");
        _app.Google.Next = () => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("") };
        await signedOut.CallAsync("googlemaps_search", new { query = "coffee" });
        _app.Google.Next = null;

        var (isError, text) = await _mcp.CallAsync(Tool + "list_lists");

        Assert.True(isError);
        Assert.Contains("paused until", text);
        Assert.Single(Requests);
    }

    [Fact]
    public async Task ListLists_LoadsTheSignedInPage_ThenAsksForTheListsWithItsKei()
    {
        var (isError, text) = await _mcp.CallAsync(Tool + "list_lists");

        Assert.False(isError, text);
        var lists = JsonDocument.Parse(text).RootElement.GetProperty("lists");
        Assert.Equal("3.1-9.fakeWantToGoListId0000000000001", lists[0].GetProperty("listId").GetString());
        Assert.Equal(["/maps", "/locationhistory/preview/mas"], Requests.Select(r => r.Url.AbsolutePath));
        Assert.All(Requests, r => Assert.Equal(Email, Query(r, "authuser")));
        Assert.All(Requests, r => Assert.Equal(Cookie, r.Headers["Cookie"]));
        Assert.StartsWith("!2m2!1sfakeKeiValue0000000001!7e81", Pb(Requests[1]));
    }

    [Fact]
    public async Task GetList_PagesWithGooglesToken()
    {
        var (_, first) = await _mcp.CallAsync(Tool + "get_list", new { listId = "1.1.fakeOwnListId000000001" });
        var token = JsonDocument.Parse(first).RootElement.GetProperty("nextPageToken").GetString();

        var (isError, second) = await _mcp.CallAsync(Tool + "get_list", new { listId = "1.1.fakeOwnListId000000001", pageToken = token });

        Assert.False(isError, second);
        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(second).RootElement.GetProperty("nextPageToken").ValueKind);
        Assert.Contains("!4i500!5BZmFrZS1saXN0LXBhZ2UtdG9rZW4tMX5-fj8-Pg==!6m3", Pb(Requests[^1]));
    }

    [Fact]
    public async Task CreateList_SendsTheCreateToken_Once_AndReturnsTheNewListId()
    {
        var (isError, text) = await _mcp.CallAsync(Tool + "create_list", new { name = "Coffee Crawl" });

        Assert.False(isError, text);
        Assert.Equal("1.1.fakeNewListId000000001", JsonDocument.Parse(text).RootElement.GetProperty("listId").GetString());
        var create = Assert.Single(Requests, r => r.Url.AbsolutePath == "/maps/preview/entitylist/create");
        Assert.EndsWith("!9sfake-write-token-27:1700000000000", Pb(create));
    }

    [Fact]
    public async Task AddPlace_ReadsThePlace_ThenSavesIt_WithTheCreateItemToken()
    {
        var (isError, text) = await _mcp.CallAsync(Tool + "add_place",
            new { listId = "1.1.fakeOwnListId000000001", placeId = "0x549e22816021bae3:0x9f2980aa46d621c1" });

        Assert.False(isError, text);
        Assert.Contains("Rockwood Bakery", text);
        Assert.Equal(["/maps", "/maps/preview/place", "/maps/preview/entitylist/createitem"], Requests.Select(r => r.Url.AbsolutePath));
        var pb = Pb(Requests[2]);
        Assert.Contains("!7m2!1y6097348884565179107!2y-6977904678812638783!3sRockwood Bakery", pb);
        Assert.EndsWith("!4sfake-write-token-28:1700000000000", pb);
    }

    [Fact]
    public async Task RemovePlace_UsesTheDeleteItemCall_AndItsToken()
    {
        var (isError, text) = await _mcp.CallAsync(Tool + "remove_place",
            new { listId = "1.1.fakeOwnListId000000001", placeId = "0x549e22816021bae3:0x9f2980aa46d621c1" });

        Assert.False(isError, text);
        Assert.EndsWith("!4sfake-write-token-26:1700000000000", Pb(Assert.Single(Requests, r => r.Url.AbsolutePath == "/maps/preview/entitylist/deleteitem")));
    }

    [Fact]
    public async Task AChangeWithNoAnswer_IsNotSentAgain_AndSaysItsOutcomeIsUnknown()
    {
        _app.Google.When = r => r.RequestUri!.AbsolutePath == "/maps/preview/entitylist/create" ? throw new HttpRequestException("cut off") : null;

        var (isError, text) = await _mcp.CallAsync(Tool + "create_list", new { name = "Coffee Crawl" });

        Assert.True(isError);
        Assert.Contains("may or may not have been made", text);
        Assert.Single(Requests, r => r.Url.AbsolutePath == "/maps/preview/entitylist/create");
    }

    [Fact]
    public async Task AChangeGoogleSendsToSignIn_IsNotSentAgain_EvenAfterARenewal()
    {
        _app.Refresher.Next[Email] = () => GoogleMapsSession.ToSnapshotJson(Email, "SID=fake-sid-2", DateTimeOffset.UnixEpoch);
        _app.Google.When = r => r.RequestUri!.AbsolutePath == "/maps/preview/entitylist/delete"
            ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://accounts.google.com/ServiceLogin") } }
            : null;
        var preview = JsonDocument.Parse((await _mcp.CallAsync(Tool + "delete_list", new { listId = "1.1.fakeOwnListId000000001" })).Text).RootElement;

        var (isError, text) = await _mcp.CallAsync(Tool + "delete_list",
            new { listId = "1.1.fakeOwnListId000000001", confirm_token = preview.GetProperty("confirm_token").GetString() });

        Assert.True(isError);
        Assert.Contains("not sent again", text);
        Assert.Single(Requests, r => r.Url.AbsolutePath == "/maps/preview/entitylist/delete");
    }

    [Fact]
    public async Task APageThatIsNotSignedIn_RenewsTheSession_AndRunsTheReadAgainWithTheNewOne()
    {
        _app.Refresher.Next[Email] = () => GoogleMapsSession.ToSnapshotJson(Email, "SID=fake-sid-2", DateTimeOffset.UnixEpoch);
        var pages = 0;
        _app.Google.When = r => r.RequestUri!.AbsolutePath == "/maps" && pages++ == 0
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(GoogleMapsFixture.Read("signedin-maps-page-signed-out.html")) }
            : null;

        var (isError, text) = await _mcp.CallAsync(Tool + "list_lists");

        Assert.False(isError, text);
        Assert.Equal(1, _app.Refresher.Calls[Email]);
        Assert.Equal(["/maps", "/maps", "/locationhistory/preview/mas"], Requests.Select(r => r.Url.AbsolutePath));
        Assert.Equal("SID=fake-sid-2", Requests[^1].Headers["Cookie"]);
    }

    [Fact]
    public async Task WhenTheRenewalFindsThePersonSignedOut_TheToolSaysReconnect_AndChangesNothing()
    {
        _app.Google.When = r => r.RequestUri!.AbsolutePath == "/maps"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(GoogleMapsFixture.Read("signedin-maps-page-signed-out.html")) }
            : null;

        var (isError, text) = await _mcp.CallAsync(Tool + "create_list", new { name = "Coffee Crawl" });

        Assert.True(isError);
        Assert.Contains("Reconnect", text);
        Assert.DoesNotContain(Requests, r => r.Url.AbsolutePath.StartsWith("/maps/preview/entitylist/"));
    }

    [Fact]
    public async Task AnUnusualTrafficMessage_InTheMapsPage_IsNotABlock()
    {
        // The signed-in page's text holds Google's own messages; only a redirect to the check or a refusal is a block.
        var (isError, text) = await _mcp.CallAsync(Tool + "list_lists");

        Assert.False(isError, text);
    }

    [Fact]
    public async Task DeleteList_FirstPreviews_ThenDeletesOnlyWithTheToken()
    {
        var (_, previewText) = await _mcp.CallAsync(Tool + "delete_list", new { listId = "1.1.fakeOwnListId000000001" });
        var preview = JsonDocument.Parse(previewText).RootElement;

        Assert.True(preview.GetProperty("nothingChanged").GetBoolean());
        Assert.Contains("Coffee Crawl", preview.GetProperty("preview").GetString());
        Assert.DoesNotContain(Requests, r => r.Url.AbsolutePath == "/maps/preview/entitylist/delete");

        var (isError, text) = await _mcp.CallAsync(Tool + "delete_list",
            new { listId = "1.1.fakeOwnListId000000001", confirm_token = preview.GetProperty("confirm_token").GetString() });

        Assert.False(isError, text);
        Assert.EndsWith("!3sfake-write-token-25:1700000000000", Pb(Assert.Single(Requests, r => r.Url.AbsolutePath == "/maps/preview/entitylist/delete")));
    }

    [Fact]
    public async Task DeleteList_RefusesATokenForAnotherList()
    {
        var (_, previewText) = await _mcp.CallAsync(Tool + "delete_list", new { listId = "1.1.fakeOwnListId000000001" });
        var token = JsonDocument.Parse(previewText).RootElement.GetProperty("confirm_token").GetString();

        var (isError, _) = await _mcp.CallAsync(Tool + "delete_list", new { listId = "1.1.fakeOtherListId0000001", confirm_token = token });

        Assert.True(isError);
        Assert.DoesNotContain(Requests, r => r.Url.AbsolutePath == "/maps/preview/entitylist/delete");
    }

    [Fact]
    public async Task GetReviews_SignedIn_PagesWithTheContinuation_AndSaysWhenItEnds()
    {
        var placeId = "0x549e22816021bae3:0x9f2980aa46d621c1";
        var (firstError, firstText) = await _mcp.CallAsync(Tool + "get_reviews", new { placeId, sort = "newest" });
        Assert.False(firstError, firstText);
        var first = JsonDocument.Parse(firstText).RootElement;
        Assert.Equal("fake-review-continuation-1", first.GetProperty("nextPageToken").GetString());
        Assert.Contains("nextPageToken", first.GetProperty("note").GetString());
        var rpc = Requests.Single(r => r.Method == HttpMethod.Post);
        Assert.Contains("&at=fake-at-value", Uri.UnescapeDataString(rpc.Body));
        Assert.Equal(Email, Query(rpc, "authuser"));

        var (_, lastText) = await _mcp.CallAsync(Tool + "get_reviews", new { placeId, sort = "newest", pageToken = "fake-review-continuation-1" });
        var last = JsonDocument.Parse(lastText).RootElement;

        Assert.False(last.TryGetProperty("nextPageToken", out _));
        Assert.Contains("last reviews", last.GetProperty("note").GetString());
        Assert.Contains("fake-review-continuation-1", Uri.UnescapeDataString(Requests.Where(r => r.Method == HttpMethod.Post).Last().Body));
    }

    [Fact]
    public async Task ASessionForAnotherAccount_IsNeverUsed()
    {
        _app.Store.Data[(GoogleMapsServiceRegistration.SignedInSlug, Email)] =
            GoogleMapsSession.ToSnapshotJson("other@example.test", "SID=fake-other", DateTimeOffset.UnixEpoch);

        var (isError, text) = await _mcp.CallAsync(Tool + "list_lists");

        Assert.True(isError);
        Assert.Contains("Reconnect", text);
        Assert.Empty(Requests);
    }
}

/// <summary>The real app with its OAuth protection, a fake Google, a session store and a scripted refresher.</summary>
internal sealed class GoogleMapsSignedInTestApp : AuthTestApp
{
    public const string Resource = BaseUrl + "/googlemaps-signedin/mcp";
    private readonly ConcurrentDictionary<string, Task<string>> _tokens = new();

    public FakeGoogleMaps Google { get; } = new();
    public SessionStore Store { get; } = new();
    public FakeRefresher Refresher { get; } = new();

    public void SignIn(string email, string cookie) =>
        Store.Data[(GoogleMapsServiceRegistration.SignedInSlug, email)] = GoogleMapsSession.ToSnapshotJson(email, cookie, DateTimeOffset.UnixEpoch);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient(GoogleMapsClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Google);
            services.AddSingleton(new GoogleMapsGate(new SiteGate(
                new SiteGateOptions { Site = "Google Maps", PageSpacing = TimeSpan.Zero, PageJitter = TimeSpan.Zero }, TimeProvider.System)));
            services.RemoveAll<ISiteSessionStore>();
            services.AddSingleton<ISiteSessionStore>(Store);
            services.RemoveAll<ISiteSessionRefresher>();
            services.AddSingleton<ISiteSessionRefresher>(Refresher);
        });
    }

    public McpTestClient McpFor(string email) =>
        new(CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }),
            () => _tokens.GetOrAdd(email, async e =>
                (await new OAuthDriver(this).ConnectAsync(OAuthDriver.Account(e, GoogleMapsServiceRegistration.SignedInSlug), Resource,
                    GoogleMapsServiceRegistration.SignedInSlug)).AccessToken),
            "/googlemaps-signedin/mcp");

    /// <summary>Sessions by site and account; the owner is the one test person.</summary>
    public sealed class SessionStore : ISiteSessionStore
    {
        public ConcurrentDictionary<(string Site, string Account), string> Data { get; } = new();

        public Task<string?> GetAsync(string owner, string site, string accountId, CancellationToken ct) =>
            Task.FromResult(Data.TryGetValue((site, accountId), out var json) ? json : null);

        public Task SetAsync(string owner, string site, string accountId, string snapshotJson, CancellationToken ct)
        {
            Data[(site, accountId)] = snapshotJson;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string owner, string site, string accountId, CancellationToken ct)
        {
            Data.TryRemove((site, accountId), out _);
            return Task.CompletedTask;
        }
    }
}
