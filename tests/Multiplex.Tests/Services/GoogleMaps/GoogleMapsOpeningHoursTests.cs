using System.Text.Json;
using Multiplex.Web.Services.GoogleMaps;

namespace Multiplex.Tests.Services.GoogleMaps;

public sealed class GoogleMapsOpeningHoursTests
{
    private static GoogleMapsPlace Place(IReadOnlyList<GoogleMapsOpeningDay>? days, string? timeZone = "America/Los_Angeles", string? openNow = null) =>
        new("0x1:0x2", "Fake Place", null, [], 4.6, 10, null, null, null, null, null, openNow, [], timeZone, null) { OpeningDays = days };

    private static readonly IReadOnlyList<GoogleMapsOpeningDay> FourToNineDaily =
        [.. Enumerable.Range(1, 7).Select(d => new GoogleMapsOpeningDay(d, null, [new GoogleMapsOpening(16 * 60, 21 * 60)]))];

    [Theory]
    // 03:00 UTC on Dec 22 is 7 PM Dec 21 in Los Angeles: open. 06:00 UTC is 10 PM there: closed.
    [InlineData("2099-12-22T03:00:00Z", true)]
    [InlineData("2099-12-22T06:00:00Z", false)]
    public void OpenNow_IsTheClockTimeInThePlacesOwnTimeZone(string utcNow, bool open) =>
        Assert.Equal(open, GoogleMapsOpeningHours.IsOpenNow(Place(FourToNineDaily), DateTimeOffset.Parse(utcNow)));

    [Theory]
    [InlineData("Open · Closes 2 AM", true)]
    [InlineData("Closes soon · 9 PM", true)]
    [InlineData("Closed · Opens 4 PM", false)]
    [InlineData("Opens soon · 4 PM", false)]
    [InlineData(null, null)]
    public void OpenNow_WithoutATimeZone_TakesGooglesOwnWord(string? openNow, bool? open) =>
        Assert.Equal(open, GoogleMapsOpeningHours.IsOpenNow(Place(FourToNineDaily, timeZone: null, openNow: openNow), DateTimeOffset.UtcNow));

    [Fact]
    public void OpenNow_WithATimeZoneButNoHours_TakesGooglesOwnWord() =>
        Assert.True(GoogleMapsOpeningHours.IsOpenNow(Place(null, openNow: "Open · Closes 9 PM"), DateTimeOffset.UtcNow));

    [Fact]
    public void ADayWithNothingListed_IsUnknown_NotClosed() =>
        Assert.Null(GoogleMapsResponses.ReadOpeningDays(Hours("""[["Tuesday",2,[2099,12,22],[],0,1]]""")));

    [Fact]
    public void APlaceWithNoHours_IsNeitherOpenNorClosed() =>
        Assert.Null(GoogleMapsOpeningHours.IsOpenAt(Place(null), new DateTime(2099, 12, 22, 19, 0, 0)));

    [Fact]
    public void OpenTwentyFourHours_IsOpenAtMidnight()
    {
        var days = GoogleMapsResponses.ReadOpeningDays(Hours("""[["Monday",1,[2099,12,21],[["Open 24 hours"]],0,1]]"""));

        Assert.True(GoogleMapsOpeningHours.IsOpenAt(Place(days), new DateTime(2099, 12, 21, 0, 0, 0)));
    }

    [Fact]
    public void Hours_ReadMinutes_AndAMissingNumberAsZero()
    {
        var days = GoogleMapsResponses.ReadOpeningDays(Hours(
            """[["Tuesday",2,[2099,12,22],[["3 PM–12 AM",[[15],[]]],["12–11:30 PM",[[12],[23,30]]]],0,1],["Sunday",7,[2099,12,27],[["Closed"]],0,2]]"""));

        Assert.NotNull(days);
        Assert.Equal([new GoogleMapsOpening(15 * 60, 0), new GoogleMapsOpening(12 * 60, 23 * 60 + 30)], days[0].Openings);
        Assert.Equal(new DateOnly(2099, 12, 22), days[0].Date);
        Assert.Empty(days[1].Openings);
    }

    [Fact]
    public void Hours_WithAnOpeningThatCannotBeRead_AreUnknown_NotClosed() =>
        Assert.Null(GoogleMapsResponses.ReadOpeningDays(Hours("""[["Tuesday",2,[2099,12,22],[["By appointment"]],0,1]]""")));

    /// <summary>A place array whose [203][0] holds <paramref name="days"/>, the shape of Google's search answer.</summary>
    private static JsonElement Hours(string days)
    {
        var place = Enumerable.Repeat("null", 204).ToArray();
        place[203] = $"[{days},null,7]";
        return JsonDocument.Parse($"[{string.Join(",", place)}]").RootElement;
    }
}
