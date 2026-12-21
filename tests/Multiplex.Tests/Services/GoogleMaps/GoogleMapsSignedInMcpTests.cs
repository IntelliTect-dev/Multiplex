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
using Multiplex.Tests.Identity;
using Multiplex.Tests.Services.TripIt;
using Multiplex.Web.Services.GoogleMaps;

namespace Multiplex.Tests.Services.GoogleMaps;

/// <summary>
/// Google Maps (signed in) through its MCP address, on the real host with its real OAuth protection, the real session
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

    private static readonly object OwnList = new { listId = "1.1.fakeOwnListId000000001" };

    [Fact]
    public async Task TheSignedInAddress_ListsEveryMapsToolAndTheListTools_UnderItsOwnPrefix()
    {
        var tools = await _mcp.ListToolsAsync();

        Assert.Equal(
            ["add_place", "create_list", "delete_list", "get_directions", "get_hotel_prices", "get_list", "get_place", "get_reviews",
             "list_lists", "refresh_lists", "remove_place", "rename_list", "search", "search_hotels", "search_restaurants", "search_things_to_do"],
            tools.Select(t => t.GetProperty("name").GetString()!).Select(n => n[Tool.Length..]).Order());
        Assert.All(tools, t => Assert.StartsWith(Tool, t.GetProperty("name").GetString()));
    }

    [Theory]
    [InlineData("search", true, false)]
    [InlineData("list_lists", true, false)]
    [InlineData("refresh_lists", true, false)]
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
    [InlineData("refresh_lists")]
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
    [InlineData("search_hotels")]
    [InlineData("get_hotel_prices")]
    [InlineData("search_restaurants")]
    [InlineData("search_things_to_do")]
    public async Task ASharedTool_IsDescribedAsTheSignedOutOneIs(string tool)
    {
        var signedOut = new McpTestClient(_app.CreateClient(), token: null, path: "/googlemaps-noauth/mcp");
        var plain = (await signedOut.ListToolsAsync()).Single(t => t.GetProperty("name").GetString() == "googlemaps-noauth_" + tool);
        var signedIn = (await _mcp.ListToolsAsync()).Single(t => t.GetProperty("name").GetString() == Tool + tool);

        static string Normal(JsonElement t) => t.GetProperty("description").GetString()!
            .Replace("(signed in to your Google account)", "(signed out)").Replace(Tool, "googlemaps-noauth_")
            .Replace(", googlemaps-noauth_get_reviews or googlemaps-noauth_add_place", " or googlemaps-noauth_get_reviews");
        Assert.Equal(Normal(plain), Normal(signedIn));
        Assert.Equal(plain.GetProperty("inputSchema").GetRawText(), signedIn.GetProperty("inputSchema").GetRawText().Replace(Tool, "googlemaps-noauth_"));
    }

    [Fact]
    public async Task WithoutAToken_TheSignedInAddressIsChallenged()
    {
        var response = await new OAuthDriver(_app).InitializeAsync("/googlemaps/mcp", accessToken: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("scope=\"googlemaps\"", response.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task TheFormerSignedInAddress_IsNotFound_WithNoRedirect()
    {
        var response = await new OAuthDriver(_app).InitializeAsync("/" + GoogleMapsServiceRegistration.FormerSignedInSlug + "/mcp", accessToken: null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Null(response.Headers.Location);
    }

    [Fact]
    public async Task ATokenTheSignedOutConnectorGotAtThisAddress_IsRefused_SoTheClientConnectsAgainWithGoogleSignIn()
    {
        // Before #371 /googlemaps/mcp was the signed-out connector: its tokens name no site account, for the same audience.
        // The owner connects once first, so the person is admitted and only the missing account can refuse the token.
        Assert.NotEmpty(await _mcp.ListToolsAsync());
        var now = _app.Clock.GetUtcNow();
        var owner = TestPeople.OwnerOf();
        await _app.Services.GetRequiredService<Multiplex.Server.Auth.Store.IAuthStore>().WriteAsync(s =>
        {
            s.Grants["signed-out"] = new Multiplex.Server.Auth.Store.GrantRecord(
                "signed-out", "client", GoogleMapsServiceRegistration.SignedInSlug, null, GoogleMapsSignedInTestApp.Resource,
                GoogleMapsServiceRegistration.SignedInSlug, now, owner);
            s.AccessTokens[Multiplex.Server.Auth.OAuthCrypto.Hash("signed-out-token")] = new Multiplex.Server.Auth.Store.AccessTokenRecord(
                "signed-out", "client", GoogleMapsServiceRegistration.SignedInSlug, null, GoogleMapsSignedInTestApp.Resource,
                GoogleMapsServiceRegistration.SignedInSlug, now.AddHours(1), owner);
            return Multiplex.Server.Auth.Store.StoreWrite.Changed(0);
        }, CancellationToken.None);

        var response = await new OAuthDriver(_app).InitializeAsync("/googlemaps/mcp", accessToken: "signed-out-token");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("error=\"invalid_token\"", response.Headers.WwwAuthenticate.ToString());
        Assert.Empty(Requests);
    }

    [Fact]
    public async Task ARefreshTokenTheSignedOutConnectorGotAtThisAddress_IsRefused_AndItsGrantRevoked()
    {
        // Refreshing must not mint more account-less tokens, or a client would refresh, get 401 again, and never reconnect.
        // The owner connects once first, so the person is admitted and only the missing account can refuse the refresh.
        Assert.NotEmpty(await _mcp.ListToolsAsync());
        var now = _app.Clock.GetUtcNow();
        var owner = TestPeople.OwnerOf();
        var store = _app.Services.GetRequiredService<Multiplex.Server.Auth.Store.IAuthStore>();
        await store.WriteAsync(s =>
        {
            s.Grants["signed-out"] = new Multiplex.Server.Auth.Store.GrantRecord(
                "signed-out", "client", GoogleMapsServiceRegistration.SignedInSlug, null, GoogleMapsSignedInTestApp.Resource,
                GoogleMapsServiceRegistration.SignedInSlug, now, owner);
            s.RefreshTokens[Multiplex.Server.Auth.OAuthCrypto.Hash("signed-out-refresh")] =
                new Multiplex.Server.Auth.Store.RefreshTokenRecord("signed-out", "client", now.AddDays(30));
            return Multiplex.Server.Auth.Store.StoreWrite.Changed(0);
        }, CancellationToken.None);

        var response = await _app.Client().PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = "client",
            ["refresh_token"] = "signed-out-refresh",
        }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_grant", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
        Assert.False(await store.ReadAsync(s => s.Grants.ContainsKey("signed-out"), CancellationToken.None));
    }

    [Fact]
    public async Task SignedInHotelTools_RequireTheStayDates_AndRefuseWithoutAskingGoogle()
    {
        var tools = await _mcp.ListToolsAsync();
        foreach (var name in new[] { Tool + "search_hotels", Tool + "get_hotel_prices" })
        {
            var required = tools.Single(t => t.GetProperty("name").GetString() == name).GetProperty("inputSchema").GetProperty("required")
                .EnumerateArray().Select(r => r.GetString()).ToList();
            Assert.Contains("checkIn", required);
            Assert.Contains("checkOut", required);
        }

        var (isError, text) = await _mcp.CallAsync(Tool + "search_hotels", new { area = "Spokane, WA" });

        Assert.True(isError, text);
        Assert.Contains("checkIn is required", text);
        Assert.Empty(Requests);
    }

    [Theory]
    [InlineData("get_list")]
    [InlineData("rename_list")]
    [InlineData("delete_list")]
    [InlineData("add_place")]
    [InlineData("remove_place")]
    public async Task AListIdThatIsNotOne_SaysWhereToGetOne_WithoutAskingGoogle(string tool)
    {
        var (isError, text) = await _mcp.CallAsync(Tool + tool,
            new { listId = "not-a-list", name = "Trips", placeId = "0x549e22816021bae3:0x9f2980aa46d621c1" });

        Assert.True(isError, text);
        Assert.Contains("is not a list id from this service", text);
        Assert.Empty(Requests);
    }

    [Fact]
    public async Task SearchRestaurants_SignedIn_TakesOpenAt()
    {
        var (isError, text) = await _mcp.CallAsync(Tool + "search_restaurants", new { query = "restaurants in Spokane WA", openAt = "2099-12-22T19:00", minRating = 0 });

        Assert.False(isError, text);
        Assert.Equal("2099-12-22T19:00", JsonDocument.Parse(text).RootElement.GetProperty("openAt").GetString());
    }

    [Fact]
    public async Task SearchHotels_SignedIn_SendsTheSessionAndTheAccount()
    {
        var (isError, text) = await _mcp.CallAsync(Tool + "search_hotels", new { area = "Spokane, WA", checkIn = "2099-02-05", checkOut = "2099-02-08" });

        Assert.False(isError, text);
        Assert.Equal(2, JsonDocument.Parse(text).RootElement.GetProperty("hotels").GetArrayLength());
        var request = Assert.Single(Requests);
        Assert.Equal(Cookie, request.Headers["Cookie"]);
        Assert.Equal(Email, Query(request, "authuser"));
        Assert.Contains("!1u14", Pb(request));
    }

    [Fact]
    public async Task BothConnectors_CoexistInOneHost_EachServingItsOwnTools_AndOnlyTheSignedInOneSendsTheCookie()
    {
        var signedOut = new McpTestClient(_app.CreateClient(), token: null, path: "/googlemaps-noauth/mcp");

        var plainTools = (await signedOut.ListToolsAsync()).Select(t => t.GetProperty("name").GetString()!).ToList();
        var signedInTools = (await _mcp.ListToolsAsync()).Select(t => t.GetProperty("name").GetString()!).ToList();
        Assert.Equal(8, plainTools.Count);
        Assert.Empty(plainTools.Intersect(signedInTools));
        Assert.Equal(16, signedInTools.Count);

        var (plainError, plainText) = await signedOut.CallAsync("googlemaps-noauth_search", new { query = "coffee", limit = 2 });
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
        var signedOut = new McpTestClient(_app.CreateClient(), token: null, path: "/googlemaps-noauth/mcp");
        _app.Google.Next = () => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("") };
        await signedOut.CallAsync("googlemaps-noauth_search", new { query = "coffee" });
        _app.Google.Next = null;

        var (isError, text) = await _mcp.CallAsync(Tool + "get_list", OwnList);

        Assert.True(isError);
        Assert.Contains("paused until", text);
        Assert.Single(Requests);
    }

    [Fact]
    public async Task GetList_LoadsTheSignedInPage_ThenReadsTheListByIdOverPlainHttp()
    {
        var (isError, text) = await _mcp.CallAsync(Tool + "get_list", OwnList);

        Assert.False(isError, text);
        Assert.Equal(["/maps", "/maps/preview/entitylist/getlist"], Requests.Select(r => r.Url.AbsolutePath));
        Assert.All(Requests, r => Assert.Equal(Email, Query(r, "authuser")));
        Assert.All(Requests, r => Assert.Equal(Cookie, r.Headers["Cookie"]));
        Assert.Contains("!1sfakeKeiValue0000000001!7e81", Pb(Requests[1]));
        Assert.DoesNotContain(Requests, r => r.Url.AbsolutePath == "/locationhistory/preview/mas");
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

        var (isError, text) = await _mcp.CallAsync(Tool + "get_list", OwnList);

        Assert.False(isError, text);
        Assert.Equal(1, _app.Refresher.Calls[Email]);
        Assert.Equal(["/maps", "/maps", "/maps/preview/entitylist/getlist"], Requests.Select(r => r.Url.AbsolutePath));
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
        var (isError, text) = await _mcp.CallAsync(Tool + "get_list", OwnList);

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
        _app.Store.Data[(TestPeople.OwnerOf(), GoogleMapsServiceRegistration.SignedInSlug, Email)] =
            GoogleMapsSession.ToSnapshotJson("other@example.test", "SID=fake-other", DateTimeOffset.UnixEpoch);

        var (isError, text) = await _mcp.CallAsync(Tool + "get_list", OwnList);

        Assert.True(isError);
        Assert.Contains("Reconnect", text);
        Assert.Empty(Requests);
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string body = "") => new(status) { Content = new StringContent(body) };

    private static HttpResponseMessage SignedOutPage() => Answer(HttpStatusCode.OK, GoogleMapsFixture.Read("signedin-maps-page-signed-out.html"));

    [Fact]
    public async Task AChangeGoogleRefuses_SaysWhichStatus_AndThatItWasMostLikelyNotMade()
    {
        _app.Google.When = r => r.RequestUri!.AbsolutePath == "/maps/preview/entitylist/create" ? Answer(HttpStatusCode.BadRequest) : null;

        var (isError, text) = await _mcp.CallAsync(Tool + "create_list", new { name = "Coffee Crawl" });

        Assert.True(isError);
        Assert.Contains("HTTP 400", text);
        Assert.Contains("most likely not made", text);
        Assert.DoesNotContain("may or may not", text);
        Assert.Single(Requests, r => r.Url.AbsolutePath == "/maps/preview/entitylist/create");
    }

    [Fact]
    public async Task AChangeMeetingAServerError_SaysWhichStatus_AndThatItMayHaveBeenMade()
    {
        _app.Google.When = r => r.RequestUri!.AbsolutePath == "/maps/preview/entitylist/update" ? Answer(HttpStatusCode.ServiceUnavailable) : null;

        var (isError, text) = await _mcp.CallAsync(Tool + "rename_list", new { listId = "1.1.fakeOwnListId000000001", name = "Best coffee" });

        Assert.True(isError);
        Assert.Contains("HTTP 503", text);
        Assert.Contains("may or may not have been made", text);
        Assert.Single(Requests, r => r.Url.AbsolutePath == "/maps/preview/entitylist/update");
    }

    [Fact]
    public async Task ACreateWhoseAnswerHasNoListId_SaysTheListWasProbablyCreated_AndNotToCreateItAgain()
    {
        _app.Google.When = r => r.RequestUri!.AbsolutePath == "/maps/preview/entitylist/create" ? Answer(HttpStatusCode.OK, ")]}'\n[]") : null;

        var (isError, text) = await _mcp.CallAsync(Tool + "create_list", new { name = "Coffee Crawl" });

        Assert.True(isError);
        Assert.Contains("probably created", text);
        Assert.Contains("Do not create it again", text);
        Assert.Single(Requests, r => r.Url.AbsolutePath == "/maps/preview/entitylist/create");
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task AChangeRefusedWithA4xx_DoesNotPauseTheService(HttpStatusCode status)
    {
        _app.Google.When = r => r.RequestUri!.AbsolutePath == "/maps/preview/entitylist/create" ? Answer(status) : null;
        var (changeError, changeText) = await _mcp.CallAsync(Tool + "create_list", new { name = "Coffee Crawl" });
        Assert.True(changeError);
        Assert.Contains($"HTTP {(int)status}", changeText);

        var (isError, text) = await _mcp.CallAsync(Tool + "get_list", OwnList);

        Assert.False(isError, text);
    }

    [Fact]
    public async Task AChangeSentToGooglesCheck_StillPausesTheService()
    {
        _app.Google.When = r => r.RequestUri!.AbsolutePath == "/maps/preview/entitylist/create"
            ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://www.google.com/sorry/index?continue=x") } }
            : null;
        await _mcp.CallAsync(Tool + "create_list", new { name = "Coffee Crawl" });
        var before = Requests.Count;

        var (isError, text) = await _mcp.CallAsync(Tool + "get_list", OwnList);

        Assert.True(isError);
        Assert.Contains("paused", text);
        Assert.Equal(before, Requests.Count);
    }

    [Fact]
    public async Task ARedirectNamedInAnError_DoesNotEchoTheAccount()
    {
        _app.Google.When = r => r.RequestUri!.AbsolutePath == "/maps/preview/entitylist/getlist"
            ? new HttpResponseMessage(HttpStatusCode.Found)
            {
                Headers = { Location = new Uri("https://www.google.com/maps/elsewhere?hl=en&authuser=someone%40example.test&gl=us") },
            }
            : null;

        var (isError, text) = await _mcp.CallAsync(Tool + "get_list", OwnList);

        Assert.True(isError);
        Assert.Contains("/maps/elsewhere?hl=en&gl=us", text);
        Assert.DoesNotContain("someone", text);
        Assert.DoesNotContain("authuser", text);
    }

    [Fact]
    public async Task ARenewalWithinTheCooldown_SaysTryAgainShortly_NotThatTheSignInEnded()
    {
        _app.Refresher.Next[Email] = () => GoogleMapsSession.ToSnapshotJson(Email, "SID=fake-sid-2", DateTimeOffset.UnixEpoch);
        var pages = 0;
        // The first and third page loads show nobody signed in; the first is renewed, the third falls in the cooldown.
        _app.Google.When = r => r.RequestUri!.AbsolutePath == "/maps" && pages++ is 0 or 2 ? SignedOutPage() : null;
        var (firstError, firstText) = await _mcp.CallAsync(Tool + "get_list", OwnList);
        Assert.False(firstError, firstText);
        // Within the minute, the session stored now is one Google does not show signed in either.
        _app.SignIn(Email, "SID=fake-sid-3");

        var (isError, text) = await _mcp.CallAsync(Tool + "get_list", OwnList);

        Assert.True(isError);
        Assert.Contains("try again shortly", text);
        Assert.DoesNotContain("has ended", text);
        Assert.Equal(1, _app.Refresher.Calls[Email]);
    }

    [Fact]
    public async Task ARenewalThatFails_SaysTryAgainShortly_NotThatTheSignInEnded()
    {
        _app.Refresher.Next[Email] = () => throw new TimeoutException("the browser did not answer");
        _app.Google.When = r => r.RequestUri!.AbsolutePath == "/maps" ? SignedOutPage() : null;

        var (isError, text) = await _mcp.CallAsync(Tool + "get_list", OwnList);

        Assert.True(isError);
        Assert.Contains("try again shortly", text);
        Assert.DoesNotContain("has ended", text);
        Assert.Equal(1, _app.Refresher.Calls[Email]);
    }

    [Fact]
    public async Task TwoPeople_SignedInToTheSameGoogleAccount_EachUseOnlyTheirOwnSession()
    {
        _app.SignIn(Email, "SID=fake-friend-sid", TestPeople.Friend);
        var friend = _app.McpFor(Email, TestPeople.Friend);

        var (ownerError, ownerText) = await _mcp.CallAsync(Tool + "get_list", OwnList);
        var ownerCookies = Requests.Select(r => r.Headers["Cookie"]).Distinct().ToList();
        var seen = Requests.Count;
        var (friendError, friendText) = await friend.CallAsync(Tool + "get_list", OwnList);

        Assert.False(ownerError, ownerText);
        Assert.False(friendError, friendText);
        Assert.Equal([Cookie], ownerCookies);
        Assert.Equal(["SID=fake-friend-sid"], Requests.Skip(seen).Select(r => r.Headers["Cookie"]).Distinct());
    }

    [Fact]
    public async Task APersonWithoutTheirOwnSession_IsNeverGivenAnothersForTheSameAccount()
    {
        var friend = _app.McpFor(Email, TestPeople.Friend);

        var (isError, text) = await friend.CallAsync(Tool + "get_list", OwnList);

        Assert.True(isError);
        Assert.Contains("no Google sign-in", text);
        Assert.Empty(Requests);
    }

    [Fact]
    public async Task DeleteList_RefusesATokenAlreadyUsed()
    {
        var (_, previewText) = await _mcp.CallAsync(Tool + "delete_list", new { listId = "1.1.fakeOwnListId000000001" });
        var token = JsonDocument.Parse(previewText).RootElement.GetProperty("confirm_token").GetString();
        var (firstError, firstText) = await _mcp.CallAsync(Tool + "delete_list", new { listId = "1.1.fakeOwnListId000000001", confirm_token = token });
        Assert.False(firstError, firstText);

        var (isError, _) = await _mcp.CallAsync(Tool + "delete_list", new { listId = "1.1.fakeOwnListId000000001", confirm_token = token });

        Assert.True(isError);
        Assert.Single(Requests, r => r.Url.AbsolutePath == "/maps/preview/entitylist/delete");
    }

    [Fact]
    public async Task ReadsReuseTheMapsPage_ForAFewMinutes_WhileEveryChangeReadsItAgain()
    {
        await _mcp.CallAsync(Tool + "get_list", OwnList);
        await _mcp.CallAsync(Tool + "get_list", new { listId = "1.1.fakeOwnListId000000001" });
        await _mcp.CallAsync(Tool + "get_list", new { listId = "1.1.fakeOwnListId000000001", pageToken = "ZmFrZS1saXN0LXBhZ2UtdG9rZW4tMX5+fj8+Pg==" });
        Assert.Single(Requests, r => r.Url.AbsolutePath == "/maps");

        await _mcp.CallAsync(Tool + "create_list", new { name = "Coffee Crawl" });
        Assert.Equal(2, Requests.Count(r => r.Url.AbsolutePath == "/maps"));

        _app.Clock.Advance(GoogleMapsClient.BootstrapLifetime + TimeSpan.FromSeconds(1));
        await _mcp.CallAsync(Tool + "get_list", OwnList);
        Assert.Equal(3, Requests.Count(r => r.Url.AbsolutePath == "/maps"));
    }
}

/// <summary>The real app with its OAuth protection, a fake Google, a session store and a scripted refresher.</summary>
internal sealed class GoogleMapsSignedInTestApp : AuthTestApp
{
    public const string Resource = BaseUrl + "/googlemaps/mcp";
    private readonly ConcurrentDictionary<string, Task<string>> _tokens = new();

    public FakeGoogleMaps Google { get; } = new();
    public SessionStore Store { get; } = new();
    public HostLikeRefresher Refresher { get; }

    public GoogleMapsSignedInTestApp() => Refresher = new HostLikeRefresher(Store);

    /// <summary>Stores <paramref name="person"/>'s session for the Google account <paramref name="email"/>.</summary>
    public void SignIn(string email, string cookie, string person = TestPeople.Owner) =>
        Store.Data[(TestPeople.OwnerOf(person), GoogleMapsServiceRegistration.SignedInSlug, email)] =
            GoogleMapsSession.ToSnapshotJson(email, cookie, DateTimeOffset.UnixEpoch);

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

    /// <summary>An MCP client connected by <paramref name="person"/> to the Google account <paramref name="email"/>.</summary>
    public McpTestClient McpFor(string email, string person = TestPeople.Owner) =>
        new(CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }),
            () => _tokens.GetOrAdd(person + "/" + email, async _ =>
                (await new OAuthDriver(this, person).ConnectAsync(OAuthDriver.Account(email, GoogleMapsServiceRegistration.SignedInSlug), Resource,
                    GoogleMapsServiceRegistration.SignedInSlug)).AccessToken),
            "/googlemaps/mcp");

    /// <summary>
    /// The host's refresher as Google Maps sees it: the capture comes from <see cref="Next"/>, then, as the host does, is merged
    /// into the stored snapshot by Google Maps' own <see cref="ISiteSignInDefinition.MergeSnapshot"/>, stored and returned.
    /// Records each capture's kind. <see cref="Cooldown"/> answers as the host does within its one-minute cooldown: the
    /// stored snapshot, nothing captured. <see cref="Gate"/>, when set, holds every call until it completes.
    /// </summary>
    public sealed class HostLikeRefresher(SessionStore store) : ISiteSessionRefresher
    {
        private static readonly ISiteSignInDefinition s_definition = new Multiplex.Web.Services.GoogleMaps.SignIn.GoogleMapsSignInDefinition();

        public ConcurrentDictionary<string, Func<string?>> Next { get; } = new();
        public ConcurrentDictionary<string, int> Calls { get; } = new();
        public ConcurrentQueue<SiteCaptureKind> Kinds { get; } = new();
        public bool Cooldown { get; set; }
        public TaskCompletionSource? Gate { get; set; }

        public Task<string?> RefreshAsync(string owner, string site, string accountId, CancellationToken ct) =>
            RefreshAsync(owner, site, accountId, SiteCaptureKind.Renewal, ct);

        public async Task<string?> RefreshAsync(string owner, string site, string accountId, SiteCaptureKind kind, CancellationToken ct)
        {
            Calls.AddOrUpdate(accountId, 1, (_, n) => n + 1);
            if (Gate is { } gate) await gate.Task.WaitAsync(ct);
            var previous = await store.GetAsync(owner, site, accountId, ct);
            if (Cooldown) return previous;
            Kinds.Enqueue(kind);
            var captured = Next.TryGetValue(accountId, out var next) ? next() : null;
            if (captured is null) return null;
            var merged = previous is null ? captured : s_definition.MergeSnapshot(previous, captured);
            await store.SetAsync(owner, site, accountId, merged, ct);
            return merged;
        }
    }

    /// <summary>Sessions by person (owner), site and account, as the real store keeps them.</summary>
    public sealed class SessionStore : ISiteSessionStore
    {
        public ConcurrentDictionary<(string Owner, string Site, string Account), string> Data { get; } = new();

        public Task<string?> GetAsync(string owner, string site, string accountId, CancellationToken ct) =>
            Task.FromResult(Data.TryGetValue((owner, site, accountId), out var json) ? json : null);

        public Task SetAsync(string owner, string site, string accountId, string snapshotJson, CancellationToken ct)
        {
            Data[(owner, site, accountId)] = snapshotJson;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string owner, string site, string accountId, CancellationToken ct)
        {
            Data.TryRemove((owner, site, accountId), out _);
            return Task.CompletedTask;
        }
    }
}
