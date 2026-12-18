using System.Text.Json.Nodes;
using Multiplex.Hosting;
using Multiplex.Sites.Google.Web;
using Multiplex.Sites.GooglePhotos;
using static Multiplex.Tests.Services.GooglePhotos.GooglePhotosAnswers;

namespace Multiplex.Tests.Services.GooglePhotos;

public class GooglePhotosResponsesTests
{
    [Fact]
    public void Search_ReadsEveryItem_AtItsOwnTimeZone_AndTheNextPageToken()
    {
        var page = GooglePhotosResponses.ParseSearch(Search("next-page-token", Item(Key1), Item(Key2, offsetMs: 2 * 3_600_000)));

        Assert.Equal("next-page-token", page.NextPageToken);
        Assert.Equal([Key1, Key2], page.Items.Select(i => i.MediaKey));
        var first = page.Items[0];
        Assert.Equal(new DateTimeOffset(2024, 6, 1, 10, 15, 32, TimeSpan.FromHours(-7)), first.TakenAt);
        Assert.Equal(TimeSpan.FromHours(-7), first.TakenAt!.Value.Offset);
        Assert.Equal(TimeSpan.FromHours(2), page.Items[1].TakenAt!.Value.Offset);
        Assert.Equal((4032, 3024), (first.Width, first.Height));
        Assert.Equal("dedupid0000000000000000001", first.DedupKey);
        Assert.StartsWith("https://photos.fife.usercontent.google.com/pw/", first.BaseUrl);
        Assert.Equal(first.TakenAt!.Value.AddMinutes(1).UtcDateTime, first.ChangedAt!.Value.UtcDateTime);
    }

    [Fact]
    public void Search_OnTheLastPage_HasNoNextToken_AndAnItemWithoutAKeyIsSkipped()
    {
        var page = GooglePhotosResponses.ParseSearch(Search(null, Item(Key1), new JsonArray(null, null)));

        Assert.Null(page.NextPageToken);
        Assert.Single(page.Items);
    }

    [Theory]
    [InlineData(345 * 60_000L, true)]        // UTC+5:45 (Nepal): whole minutes, kept
    [InlineData(1234L, false)]               // not whole minutes: given in UTC
    [InlineData(15 * 3_600_000L, false)]     // beyond 14 hours: given in UTC
    public void Time_KeepsAWholeMinuteOffset_AndGivesAnyOtherInUtc(long offsetMs, bool kept)
    {
        var time = GooglePhotosResponses.ParseSearch(Search(null, Item(Key1, offsetMs: offsetMs))).Items[0].TakenAt!.Value;

        Assert.Equal(TakenMs, time.ToUnixTimeMilliseconds());
        Assert.Equal(kept ? TimeSpan.FromMilliseconds(offsetMs) : TimeSpan.Zero, time.Offset);
    }

    [Fact]
    public void Detail_ReadsTheItem_TheOriginalsUrl_AndTheCamera()
    {
        var item = Item(Key1);
        ((JsonArray)item[1]!).Add(null); ((JsonArray)item[1]!).Add(null); ((JsonArray)item[1]!).Add(null);
        ((JsonArray)item[1]!).Add(null); ((JsonArray)item[1]!).Add(null);
        ((JsonArray)item[1]!).Add(new JsonArray(null, null, null, null, Camera())); // [1][8][4]
        var body = Frame("VrseUb", new JsonArray(item, "https://photos.fife.usercontent.google.com/pw/AP1GczORIGINAL=s0-d-I"));

        var detail = GooglePhotosResponses.ParseDetail(body);

        Assert.Equal(Key1, detail.Item.MediaKey);
        Assert.EndsWith("=s0-d-I", detail.OriginalUrl);
        Assert.Equal(new GooglePhotosCamera("Google", "Pixel 8", 1.68, 6.9, 49, 0.008), detail.Camera);
    }

    [Fact]
    public void Detail_OfAnUnknownKey_IsNotFound() =>
        Assert.Throws<SiteNotFoundException>(() => GooglePhotosResponses.ParseDetail(Frame("VrseUb", new JsonArray(null, null))));

    [Fact]
    public void Info_ReadsGooglesOwnValues()
    {
        var info = GooglePhotosResponses.ParseInfo(Info(Key1));

        Assert.Equal(Key1, info.MediaKey);
        Assert.Equal("Sunset at the lake", info.Description);
        Assert.Equal("PXL_20240601_101532.jpg", info.FileName);
        Assert.Equal(new DateTimeOffset(2024, 6, 1, 10, 15, 32, TimeSpan.FromHours(-7)), info.TakenAt);
        Assert.Equal(3_456_789, info.SizeBytes);
        Assert.Equal((4032, 3024), (info.Width, info.Height));
        Assert.Equal(new GooglePhotosLocation(10.0, 20.0), info.Location);
        Assert.Equal("Pixel 8", info.Camera?.Model);
        Assert.Equal("dedupid0000000000000000001", info.DedupKey);
    }

    [Fact]
    public void Info_WithAnEmptyDescription_AndALocationOutOfRange_ReadsThemAsNone()
    {
        var body = Frame("fDcn4b", new JsonArray(new JsonArray(Key1, "", "a.jpg", TakenMs, PacificMs, null, null, null, null,
            new JsonArray(new JsonArray(950_000_000, 0)))));

        var info = GooglePhotosResponses.ParseInfo(body);

        Assert.Null(info.Description);
        Assert.Null(info.Location);
        Assert.Null(info.Camera);
    }

    [Fact]
    public void Info_OfAnUnknownKey_IsNotFound() =>
        Assert.Throws<SiteNotFoundException>(() => GooglePhotosResponses.ParseInfo(Frame("fDcn4b", new JsonArray())));

    [Fact]
    public void DateIndex_ReadsEachRangeAndItsCount_AndTheNextToken()
    {
        var body = Frame("rJ0tlb", new JsonArray(7, new JsonArray(
            new JsonArray(1717200000000, 1719791999000, 412, 0),
            new JsonArray("bad", null)), "next-index"));

        var index = GooglePhotosResponses.ParseDateIndex(body);

        Assert.Equal("next-index", index.NextToken);
        var range = Assert.Single(index.Ranges);
        Assert.Equal((1717200000000, 1719791999000, 412), (range.Start.ToUnixTimeMilliseconds(), range.End.ToUnixTimeMilliseconds(), range.Count));
    }

    [Fact]
    public void AnAnswerForAnotherRpc_IsALayoutChange() =>
        Assert.Throws<SiteLayoutChangedException>(() => GooglePhotosResponses.ParseSearch(Info(Key1)));

    [Fact]
    public void ARefusedCall_IsARefusal() =>
        Assert.Throws<SiteRpcException>(() => GooglePhotosResponses.ParseSearch(")]}'\n\n30\n[[\"er\",null,null,null,null,401]]\n"));

    [Fact]
    public void ATakenTimeOutOfRange_ReadsAsNull_NotAnError() =>
        Assert.Null(GooglePhotosResponses.ParseSearch(Search(null, Item(Key1, long.MaxValue, 0))).Items[0].TakenAt);

    [Fact]
    public void ATakenTimeAtTheLimit_WithAnOffsetPastIt_IsGivenInUtc()
    {
        var max = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

        var time = GooglePhotosResponses.ParseSearch(Search(null, Item(Key1, max, 3_600_000))).Items[0].TakenAt!.Value;

        Assert.Equal(TimeSpan.Zero, time.Offset);
    }
}
