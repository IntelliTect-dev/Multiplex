using System.Text.Json;
using Multiplex.Sites.GooglePhotos;

namespace Multiplex.Tests.Services.GooglePhotos;

public class GooglePhotosRequestsTests
{
    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void MonthSearch_PutsTheYearAndMonthWhereTheWebAppDoes_AndAsksForAFullPage()
    {
        var args = Parse(GooglePhotosRequests.MonthSearch(2024, 6));

        Assert.Equal("[[2024,6,0]]", args[7][1][0][0][3].GetRawText());
        Assert.Equal(JsonValueKind.Null, args[2].ValueKind);
        Assert.Equal(GooglePhotosRequests.MaxPageSize, args[4].GetInt32());
    }

    [Fact]
    public void AContinuation_CarriesThePageToken_AndNoPageSize()
    {
        var args = Parse(GooglePhotosRequests.MonthSearch(2024, 6, "tok"));

        Assert.Equal("tok", args[2].GetString());
        Assert.Equal(JsonValueKind.Null, args[4].ValueKind);
    }

    [Fact]
    public void TextSearch_IsTheTextWithForm3()
    {
        var args = Parse(GooglePhotosRequests.TextSearch("dog on a beach"));

        Assert.Equal("[\"dog on a beach\"]", args[7].GetRawText());
        Assert.Equal(3, args[8].GetInt32());
        Assert.Equal("[1,1]", args[9].GetRawText());
    }

    [Fact]
    public void PersonAndMediaTypeSearches_PutTheirKeyAndTypeWhereTheWebAppDoes()
    {
        Assert.Equal("person-key", Parse(GooglePhotosRequests.PersonSearch("person-key"))[7][1][0][0][0][0][1].GetString());
        Assert.Equal("[1]", Parse(GooglePhotosRequests.MediaTypeSearch(GooglePhotosMediaType.Videos))[7][1][0][0][4].GetRawText());
    }

    [Theory]
    [InlineData(2024, 0)]
    [InlineData(2024, 13)]
    [InlineData(1700, 1)]
    public void MonthSearch_RejectsAMonthThatIsNotOne(int year, int month) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => GooglePhotosRequests.MonthSearch(year, month));

    [Fact]
    public void DetailInfoAndDateIndex_AreTheRecordedShapes()
    {
        Assert.Equal("[\"KEY\",null,null,1]", GooglePhotosRequests.Detail(" KEY "));
        Assert.Equal("[\"KEY\"]", GooglePhotosRequests.Info("KEY"));
        Assert.Equal("[null,null,1]", GooglePhotosRequests.DateIndex());
        Assert.Equal("[\"t\",null,1]", GooglePhotosRequests.DateIndex("t"));
        Assert.Throws<ArgumentException>(() => GooglePhotosRequests.Info(" "));
    }

    [Fact]
    public void BatchUrl_NamesTheRpc_AndCarriesThePageTokens()
    {
        var url = GooglePhotosRequests.BatchUrl("EzkLib", "-123", "boq_x", 4711, authUser: "1");

        Assert.Equal("https://photos.google.com/_/PhotosUi/data/batchexecute", url.GetLeftPart(UriPartial.Path));
        Assert.Equal("?rpcids=EzkLib&source-path=%2F&f.sid=-123&bl=boq_x&hl=en&authuser=1&_reqid=4711&rt=c", url.Query);
    }

    [Fact]
    public void Urls_ReplaceAnyOptionsOnTheBaseUrl()
    {
        const string url = "https://photos.fife.usercontent.google.com/pw/AP1GczTOKEN=w100-h100-no";

        Assert.Equal("https://photos.fife.usercontent.google.com/pw/AP1GczTOKEN=w400-h300-no", GooglePhotosUrls.Thumbnail(url, 400, 300));
        Assert.Equal("https://photos.fife.usercontent.google.com/pw/AP1GczTOKEN=s0-d-I", GooglePhotosUrls.Original(url));
    }
}
