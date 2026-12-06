using ModelContextProtocol;
using Multiplex.Web.Services.GoogleMaps;

namespace Multiplex.Tests.Services.GoogleMaps;

/// <summary>The signed-in requests, in the shapes the shape-only pass of 2026-12-06 recorded (values invented).</summary>
public sealed class GoogleMapsListRequestsTests
{
    private const string Email = "someone@example.test";
    private static readonly GoogleMapsListHandle OwnList = GoogleMapsListHandle.Parse("1.1.fakeOwnListId000000001");
    private static readonly GoogleMapsListHandle WantToGo = GoogleMapsListHandle.Parse("3.1-9.fakeWantToGoListId0000000000001");

    private static readonly GoogleMapsBootstrap Page = new("fakeKeiValue0000000001",
        [.. Enumerable.Range(0, 46).Select(i => (string?)$"fake-write-token-{i}:1700000000000")], "fake-at-value:1700000000000");

    private static string Pb(Uri url) =>
        Uri.UnescapeDataString(System.Web.HttpUtility.ParseQueryString(url.Query)["pb"] ?? "");

    private static string? Query(Uri url, string name) => System.Web.HttpUtility.ParseQueryString(url.Query)[name];

    [Fact]
    public void SignedIn_EveryCallNamesTheAccountByEmail()
    {
        Assert.Equal(Email, Query(GoogleMapsRequests.MapsPage(Email), "authuser"));
        Assert.Equal(Email, Query(GoogleMapsRequests.Lists(Email, Page.Kei), "authuser"));
        Assert.Equal(Email, Query(GoogleMapsRequests.Search("coffee", 5, null, Email), "authuser"));
        Assert.Equal(Email, Query(GoogleMapsRequests.Place("0x1:0x2", Email), "authuser"));
        Assert.Equal(Email, Query(GoogleMapsRequests.ReviewsUrlFor(Email), "authuser"));
    }

    [Fact]
    public void SignedOut_TheCallsStillSendAuthuserZero()
    {
        Assert.Equal("0", Query(GoogleMapsRequests.Search("coffee", 5, null), "authuser"));
        Assert.Equal("0", Query(GoogleMapsRequests.Place("0x1:0x2"), "authuser"));
        Assert.Null(Query(GoogleMapsRequests.ReviewsUrlFor(null), "authuser"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    public void ASignedInCall_NeverNamesTheAccountByIndex(string index)
    {
        Assert.Throws<ArgumentException>(() => GoogleMapsRequests.MapsPage(index));
        Assert.Throws<ArgumentException>(() => GoogleMapsRequests.Lists(index, Page.Kei));
    }

    [Fact]
    public void TheListOfLists_SendsThePagesKei_AndSectionsOf50()
    {
        var pb = Pb(GoogleMapsRequests.Lists(Email, Page.Kei));

        Assert.StartsWith("!2m2!1sfakeKeiValue0000000001!7e81!7m1!1i50!9m0!12m1!1i50!15m1!1i50", pb);
        Assert.EndsWith("!23m2!1i50!3b1!24m2!1i50!3b1!38m2!1i50!3b1", pb);
        Assert.Equal("/locationhistory/preview/mas", GoogleMapsRequests.Lists(Email, Page.Kei).AbsolutePath);
    }

    [Fact]
    public void GetList_ForWantToGo_SendsItsTypeAndBothFlags()
    {
        Assert.Equal("!1m6!1sfakeWantToGoListId0000000000001!2e3!3m1!1e1!3m1!1e9!2e2!3e2!4i500!6m3!1sfakeKeiValue0000000001!7e81!28e2!8i3!16b1",
            Pb(GoogleMapsRequests.GetList(Email, WantToGo, Page.Kei, null)));
    }

    [Fact]
    public void GetList_ForAnOwnList_SendsTheShortReference()
    {
        Assert.StartsWith("!1m4!1sfakeOwnListId000000001!2e1!3m1!1e1!2e2!3e2!4i500!6m3!1s",
            Pb(GoogleMapsRequests.GetList(Email, OwnList, Page.Kei, null)));
    }

    [Fact]
    public void GetList_SendsThePageToken_InBase64Url_RightAfterThePageSize()
    {
        var pb = Pb(GoogleMapsRequests.GetList(Email, OwnList, Page.Kei, "ab+cd/ef=="));

        Assert.Contains("!4i500!5Bab-cd_ef==!6m3", pb);
    }

    [Fact]
    public void Create_SendsTheNameAndTheCreateToken()
    {
        Assert.Equal("!3sCoffee Crawl!5m3!1sfakeKeiValue0000000001!7e81!28e2!9sfake-write-token-27:1700000000000",
            Pb(GoogleMapsRequests.CreateList(Email, "  Coffee Crawl ", Page)));
    }

    [Fact]
    public void TheWriteToken_GoesOnTheWire_WithItsColonEscaped()
    {
        Assert.Contains("!9sfake-write-token-27%3A1700000000000", GoogleMapsRequests.CreateList(Email, "x", Page).Query.Replace("%21", "!"));
    }

    [Fact]
    public void Rename_SendsTheListTheNameAndTheUpdateToken()
    {
        Assert.Equal("!1m4!1sfakeOwnListId000000001!2e1!3m1!1e1!2sBest *21 coffee!4m3!1sfakeKeiValue0000000001!7e81!28e2!6sfake-write-token-29:1700000000000",
            Pb(GoogleMapsRequests.RenameList(Email, OwnList, "Best ! coffee", Page)));
    }

    [Fact]
    public void Delete_SendsTheListAndTheDeleteToken()
    {
        Assert.Equal("!1m4!1sfakeOwnListId000000001!2e1!3m1!1e1!2m3!1sfakeKeiValue0000000001!7e81!28e2!3sfake-write-token-25:1700000000000",
            Pb(GoogleMapsRequests.DeleteList(Email, OwnList, Page)));
    }

    [Theory]
    [InlineData(true, "/maps/preview/entitylist/createitem")]
    [InlineData(false, "/maps/preview/entitylist/deleteitem")]
    public void AnItemChange_SendsTheItemBlock_TheEventIds_AndTheToken(bool add, string path)
    {
        var place = new GoogleMapsPlace("0x549e22816021bae3:0x9f2980aa46d621c1", "Rockwood Bakery", null, [], null, null, null, null, null,
            47.640001, -117.410002, null, [], null, null);
        var url = GoogleMapsRequests.ListItem(add, Email, OwnList, place, new GoogleMapsEventIds("_fakeTrail0000000000001-ab:cdef", "1:1,2:x", 12345),
            "fake-write-token-28:1700000000000");

        Assert.Equal(path, url.AbsolutePath);
        Assert.Equal(
            "!1m4!1sfakeOwnListId000000001!2e1!3m1!1e1"
            + "!2m14!2m6!6m2!3d47.640001!4d-117.410002!7m2!1y6097348884565179107!2y-6977904678812638783!3sRockwood Bakery"
            + "!9m5!1m1!1e1!2m2!1y6097348884565179107!2y-6977904678812638783"
            + "!3m6!1s_fakeTrail0000000000001-ab:cdef!2s1:1,2:x!4m1!2i12345!7e81!28e2!4sfake-write-token-28:1700000000000",
            Pb(url));
    }

    [Fact]
    public void MadeUpEventIds_HaveTheRecordedShapes()
    {
        var ids = GoogleMapsEventIds.New();

        Assert.Matches("^_[A-Za-z0-9_-]{19}-[A-Za-z0-9_-]{2}:[A-Za-z0-9_-]{4}$", ids.Trail);
        Assert.EndsWith(ids.Trail, ids.Context);
        Assert.Equal(4, ids.Context.Split(',').Length);
        Assert.InRange(ids.Code, 10000, 99999);
        Assert.NotEqual(ids.Trail, GoogleMapsEventIds.New().Trail);
    }

    [Theory]
    [InlineData("0x549e22816021bae3:0x9f2980aa46d621c1", "6097348884565179107", "-6977904678812638783")]
    [InlineData("0x1:0xffffffffffffffff", "1", "-1")]
    public void AFeatureId_IsSentAsTwoSigned64BitDecimals_AndReadBack(string placeId, string hi, string lo)
    {
        Assert.Equal((hi, lo), GoogleMapsRequests.FeatureHalves(placeId));
        Assert.Equal(placeId, GoogleMapsRequests.PlaceIdOf(hi, lo));
    }

    [Theory]
    [InlineData("3.1-9.fakeWantToGoListId0000000000001")]
    [InlineData("1.1.fakeOwnListId000000001")]
    public void AListId_RoundTrips(string listId) => Assert.Equal(listId, GoogleMapsListHandle.Parse(listId).ToString());

    [Theory]
    [InlineData("fakeOwnListId000000001")]
    [InlineData("1.1.has!bang000000000")]
    [InlineData("")]
    public void SomethingThatIsNotAListId_IsRefused(string listId) =>
        Assert.Throws<McpException>(() => GoogleMapsListHandle.Parse(listId));

    [Theory]
    [InlineData("!5Binjected")]
    [InlineData("short")]
    public void APageTokenThatIsNotOne_IsRefused(string token)
    {
        Assert.Throws<McpException>(() => GoogleMapsRequests.GetList(Email, OwnList, Page.Kei, token));
        Assert.Throws<McpException>(() => GoogleMapsRequests.RequireReviewsToken(token));
    }

    [Fact]
    public void AnEmptyListName_IsRefused() => Assert.Throws<McpException>(() => GoogleMapsRequests.CreateList(Email, " ", Page));

    /// <summary>The inner request of the reviews body (the outer JSON escapes its quotes), and the body's at, if any.</summary>
    private static (string Inner, string? At) Reviews(string body)
    {
        var form = System.Web.HttpUtility.ParseQueryString(body);
        using var freq = System.Text.Json.JsonDocument.Parse(form["f.req"]!);
        return (freq.RootElement[0][0][1].GetString()!, form["at"]);
    }

    [Fact]
    public void SignedInReviews_SendThePageKei_TheContinuation_AndAt()
    {
        var (inner, at) = Reviews(GoogleMapsRequests.ReviewsBody("0x1:0x2", GoogleMapsReviewSort.Newest,
            "fake-review-continuation-1", Page.Kei, Page.At));

        Assert.Contains("[10,\"fake-review-continuation-1\"]", inner);
        Assert.Contains("[\"fakeKeiValue0000000001\",null,null,null,null,null,81]", inner);
        Assert.Equal("fake-at-value:1700000000000", at);
    }

    [Fact]
    public void SignedOutReviews_StayAsTheyWere()
    {
        var (inner, at) = Reviews(GoogleMapsRequests.ReviewsBody("0x1:0x2", GoogleMapsReviewSort.Newest));

        Assert.Contains("[10,\"\"]", inner);
        Assert.Contains("[null,null,null,null,null,null,81]", inner);
        Assert.Null(at);
    }
}
