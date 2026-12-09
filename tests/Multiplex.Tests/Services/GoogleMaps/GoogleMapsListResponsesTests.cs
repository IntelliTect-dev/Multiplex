using Multiplex.Web.Services.GoogleMaps;

namespace Multiplex.Tests.Services.GoogleMaps;

/// <summary>The signed-in answers, read from hand-built fixtures in the recorded shapes (every value invented).</summary>
public sealed class GoogleMapsListResponsesTests
{
    private const string Email = "someone@example.test";

    [Fact]
    public void TheMapsPage_GivesItsKei_WriteTokens_AndAt()
    {
        var page = GoogleMapsResponses.ParseBootstrap(GoogleMapsFixture.Read("signedin-maps-page.html"), Email);

        Assert.Equal("fakeKeiValue0000000001", page.Kei);
        Assert.Equal("fake-at-value:1700000000000", page.At);
        Assert.Equal("fake-write-token-27:1700000000000", page.WriteToken(GoogleMapsRequests.WriteTokenIndex.Create));
        Assert.Equal("fake-write-token-25:1700000000000", page.WriteToken(GoogleMapsRequests.WriteTokenIndex.Delete));
    }

    [Fact]
    public void TheMapsPage_NamesTheAccount_WhateverTheCaseOfTheEmail()
    {
        var page = GoogleMapsResponses.ParseBootstrap(GoogleMapsFixture.Read("signedin-maps-page.html"), "Someone@Example.TEST");

        Assert.Equal("fakeKeiValue0000000001", page.Kei);
    }

    [Fact]
    public void AMapsPage_ThatDoesNotNameTheAccount_IsSignedOut()
    {
        Assert.Throws<GoogleMapsSignedOutException>(() =>
            GoogleMapsResponses.ParseBootstrap(GoogleMapsFixture.Read("signedin-maps-page-signed-out.html"), Email));
    }

    [Fact]
    public void AMapsPage_SignedInToAnotherAccount_IsNotThisAccount()
    {
        // Google falls back to whichever account is signed in: a list call must never act on that one.
        Assert.Throws<GoogleMapsSignedOutException>(() =>
            GoogleMapsResponses.ParseBootstrap(GoogleMapsFixture.Read("signedin-maps-page.html"), "other@example.test"));
    }

    [Fact]
    public void AMissingWriteToken_IsALayoutChange()
    {
        var page = new GoogleMapsBootstrap("fakeKeiValue0000000001", [null, "x"], null);

        Assert.Throws<SiteLayoutChangedException>(() => page.WriteToken(GoogleMapsRequests.WriteTokenIndex.Create));
    }

    [Fact]
    public void TheListOfLists_GivesOwnListsThenFollowedOnes_WithHandlesThatCarryTypeAndFlags()
    {
        var lists = GoogleMapsResponses.ParseLists(GoogleMapsFixture.Read("signedin-lists.json")).Lists;

        Assert.Equal(["Want to go", "Coffee Crawl", "Friends' picks"], lists.Select(l => l.Name));
        Assert.Equal("3.1-9.fakeWantToGoListId0000000000001", lists[0].ListId);
        Assert.Equal("1.1.fakeOwnListId000000001", lists[1].ListId);
        Assert.Equal([true, true, false], lists.Select(l => l.Owned));
        Assert.Equal(["shared", "private", "public"], lists.Select(l => l.Sharing));
        Assert.Equal(1234, lists[0].PlaceCount);
        Assert.Equal("Places to try", lists[1].Description);
        Assert.Null(lists[0].Description);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1690000000), lists[1].CreatedAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000500), lists[1].UpdatedAt);
    }

    [Fact]
    public void GooglesBuiltInListsThatHaveNoIdYet_AreListed_WithNoListId()
    {
        // The shape the test account's answer had on 2026-12-09 (#370): four built-in lists, no id, no places.
        static string Builtin(int type, string flags, string name) =>
            $"[[null,{type},[{flags}],1,1],1,[1,1],[\"\",\"\",\"fake-share-token-{type}\"],\"{name}\",\"\",null,null,null,[],null,null,0]";
        var blocks = Enumerable.Repeat("null", 44).ToArray();
        blocks[29] = $"[null,null,null,[{Builtin(6, "[1],[9],[15]", "Saved places")},{Builtin(3, "[1],[9]", "Want to go")}]]";
        blocks[30] = "[]";

        var lists = GoogleMapsResponses.ParseLists(")]}'\n[" + string.Join(",", blocks) + "]").Lists;

        Assert.Equal(["Saved places", "Want to go"], lists.Select(l => l.Name));
        Assert.All(lists, l => Assert.Null(l.ListId));
        Assert.All(lists, l => Assert.Equal(0, l.PlaceCount));
        Assert.All(lists, l => Assert.Equal(true, l.Owned));
    }

    [Fact]
    public void AListOfListsWithoutItsBlocks_IsALayoutChange()
    {
        Assert.Throws<SiteLayoutChangedException>(() => GoogleMapsResponses.ParseLists(")]}'\n[null,null]"));
    }

    [Fact]
    public void AListPage_GivesThePlaces_AndTheNextPageToken()
    {
        var page = GoogleMapsResponses.ParseListPage(GoogleMapsFixture.Read("signedin-list-page1.json"));

        Assert.Equal("Coffee Crawl", page.List.Name);
        Assert.Equal("ZmFrZS1saXN0LXBhZ2UtdG9rZW4tMX5+fj8+Pg==", page.NextPageToken);
        Assert.Equal(2, page.Places.Count);
        var first = page.Places[0];
        Assert.Equal("0x549e22816021bae3:0x9f2980aa46d621c1", first.PlaceId);
        Assert.Equal("Rockwood Bakery", first.Name);
        Assert.Equal("315 E 18th Ave, Spokane, WA 99203", first.Address);
        Assert.Equal("Try the scones", first.Note);
        Assert.Equal(47.6400001, first.Latitude);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1690000100), first.AddedAt);
    }

    [Fact]
    public void AFeatureIdHalf_WrittenAsANumber_KeepsEveryDigit()
    {
        var page = GoogleMapsResponses.ParseListPage(GoogleMapsFixture.Read("signedin-list-page1.json"));

        // 6097339321486522713 is past a double's precision: read through a double it would be another place.
        Assert.Equal("0x549e19cecc39b959:0xf769f4ca6f1ca531", page.Places[1].PlaceId);
        Assert.Null(page.Places[1].Note);
    }

    [Fact]
    public void AnEmptyList_HasNoPlacesAndNoNextPage()
    {
        var page = GoogleMapsResponses.ParseListPage(GoogleMapsFixture.Read("signedin-list-empty.json"));

        Assert.Empty(page.Places);
        Assert.Null(page.NextPageToken);
    }

    [Fact]
    public void AListAnswerWithoutTheList_IsNotFound()
    {
        Assert.Throws<SiteNotFoundException>(() => GoogleMapsResponses.ParseListPage(")]}'\n[null,\"\"]"));
    }

    [Fact]
    public void Create_GivesTheNewListsHandle()
    {
        var created = GoogleMapsResponses.ParseCreatedList(GoogleMapsFixture.Read("signedin-list-created.json"));

        Assert.Equal("1.1.fakeNewListId000000001", created.ToString());
    }

    [Fact]
    public void SignedInReviews_GiveTheContinuation_ForTheNextPage()
    {
        var page = GoogleMapsResponses.ParseReviews(GoogleMapsFixture.Read("signedin-reviews-page1.txt"));

        Assert.Equal("fake-review-continuation-1", page.Continuation);
        Assert.True(page.MoreExist);
        Assert.Equal(["Reviewer 11", "Reviewer 12"], page.Reviews.Select(r => r.Author));
        Assert.Null(GoogleMapsResponses.ParseReviews(GoogleMapsFixture.Read("signedin-reviews-last.txt")).Continuation);
    }

    [Theory]
    [InlineData("meone@example.test")]
    [InlineData("someone@example.te")]
    public void APageNamingALongerAddress_DoesNotNameThisAccount(string email)
    {
        // The page names someone@example.test: an address inside it, or that it extends, is another account.
        Assert.Throws<GoogleMapsSignedOutException>(() =>
            GoogleMapsResponses.ParseBootstrap(GoogleMapsFixture.Read("signedin-maps-page.html"), email));
    }

    [Theory]
    [InlineData("<a href=\"/maps?authuser=someone@example.test&hl=en\">")]
    [InlineData("<a href=\"/maps?authuser=SOMEONE@example.test\">")]
    [InlineData(@"""https://www.google.com/maps?authuser\u003dsomeone\u0040example.test""")]
    [InlineData(@"""https://www.google.com/maps?authuser\x3dsomeone\x40example.test""")]
    [InlineData("/maps?authuser%3Dsomeone@example.test")]
    public void TheRequestsOwnAuthuser_EchoedInAUrl_DoesNotNameTheAccount(string echo)
    {
        var page = GoogleMapsFixture.Read("signedin-maps-page-signed-out.html") + echo;

        Assert.Throws<GoogleMapsSignedOutException>(() => GoogleMapsResponses.ParseBootstrap(page, Email));
    }

    [Theory]
    [InlineData("(someone@example.test)")]
    [InlineData("Signed in as someone@example.test.")]
    [InlineData(@"[\x22someone\x40example.test\x22]")]
    [InlineData("<span>someone&#64;example.test</span>")]
    public void TheAccount_IsNamedAsAWholeAddress_HoweverThePageWritesIt(string naming)
    {
        Assert.True(GoogleMapsResponses.NamesAccount("<html>" + naming + "</html>", Email));
    }

    [Fact]
    public void WriteTokens_WithJavaScriptEscapes_AreReadAsTheirCharacters()
    {
        var page = "<script>kEI='fakeKeiValue0000000001';var who=\"someone@example.test\";APP_OPTIONS=["
                   + string.Join(",", Enumerable.Repeat("null", 28))
                   // A JS hex escape, an escaped backslash followed by "x3d" (not an escape), and a plain '='.
                   + @",[""fake-write-token-0\x3d:1700000000000"",""fake=token\\x3d"",""plain=token""]];</script>";

        var bootstrap = GoogleMapsResponses.ParseBootstrap(page, Email);

        Assert.Equal("fake-write-token-0=:1700000000000", bootstrap.WriteToken(0));
        Assert.Equal(@"fake=token\x3d", bootstrap.WriteToken(1));
        Assert.Equal("plain=token", bootstrap.WriteToken(2));
    }
}
