using System.Text.RegularExpressions;

namespace Multiplex.Tests.Services.GoogleMaps;

/// <summary>
/// The saved Google Maps answers hold no real person's data: no reviewer's or owner's account id, no review id (plain
/// or inside a base64 token), no picture on Google's image host, and no per-session or per-page-load token. Real ids
/// were replaced with the fakes <c>1000000000000000000NN</c>, <c>fake-review-N</c> and <c>fake-photo-N</c>, pictures
/// with <c>https://example.invalid/...</c>.
/// </summary>
/// <remarks>
/// Each forbidden string is written so that it does not match itself (a character class in it), so that a grep of the
/// git history for the real values finds nothing in this file.
/// </remarks>
public partial class GoogleMapsFixtureScanTests
{
    private static string[] FixtureNames => [.. Directory.GetFiles(
        Path.Combine(AppContext.BaseDirectory, "Services", "GoogleMaps", "Fixtures")).Select(f => Path.GetFileName(f))];

    public static TheoryData<string> Fixtures => new(FixtureNames);

    /// <summary>What must never appear in a fixture, by what it is.</summary>
    public static TheoryData<string, string> Forbidden => new()
    {
        { "a review id", "Ci9DQUlRQUN[v]" },
        { "a review id", "ChdDSUh[N]" },
        { "a review id", "ChZDSUh[N]" },
        { "a review id, base64 inside a token", "Q2k5RFFVbFJRVU5[2]" },
        { "a review id, base64 inside a token", "Q2hkRFNVaE[5]" },
        { "a review id, base64 inside a token", "Q2haRFNVaE[5]" },
        { "a page load's ved", "0ahUK[E]" },
        { "a page load's ved", "2ahUK[E]" },
        { "a click signature (usg)", "AOvVa[w]" },
        { "a picture on Google's image host", @"googleusercontent\.co[m]" },
        { "a review photo's path", "gpms-c[s]" },
        { "a photo id", "CIHM0o[g]|CIABI[h][A-Za-z0-9_-]{10}" },
        { "a session token", "[A-Za-z0-9_-]{34}(?::|%3A)\\d{13}" },
    };

    [GeneratedRegex(@"^1000000000000000000\d\d$")]
    private static partial Regex FakeAccountId();

    [GeneratedRegex(@"maps/contrib/(\d+)")]
    private static partial Regex ContribId();

    [GeneratedRegex(@"(?<![\d.])\d{21}(?!\d)")]
    private static partial Regex AccountId();

    [Fact]
    public void ThereAreFixturesToScan() => Assert.NotEmpty(FixtureNames);

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void AFixture_HoldsOnlyFakeAccountIds(string name)
    {
        var text = GoogleMapsFixture.Read(name);

        Assert.All(ContribId().Matches(text), m => Assert.Matches(FakeAccountId(), m.Groups[1].Value));
        Assert.All(AccountId().Matches(text), m => Assert.Matches(FakeAccountId(), m.Value));
    }

    [Theory]
    [MemberData(nameof(Forbidden))]
    public void NoFixture_Holds(string what, string pattern)
    {
        var found = FixtureNames
            .Where(f => Regex.IsMatch(GoogleMapsFixture.Read(f), pattern, RegexOptions.Multiline)).ToList();

        Assert.True(found.Count == 0, $"{what} ({pattern}) is in {string.Join(", ", found)}");
    }

    // Samples of each real form, split so this file holds none of them whole; the suffixes are made up.
    [Theory]
    [InlineData("Ci9DQUlRQUN" + "vAAAAAAAAAAAAAAAA", "Ci9DQUlRQUN[v]")]
    [InlineData("[\"ChdDSUh" + "NAAAAAAAAAAAAAAAA\"]", "ChdDSUh[N]")]
    [InlineData("Chpjb2ZmZWUg" + "Q2k5RFFVbFJRVU5" + "2AAAA", "Q2k5RFFVbFJRVU5[2]")]
    [InlineData("https://lh3.googleusercontent" + ".com/p/x", @"googleusercontent\.co[m]")]
    [InlineData("[\"CIHM0o" + "gAAAAAAAAAAAAAAAA\",10]", "CIHM0o[g]|CIABI[h][A-Za-z0-9_-]{10}")]
    [InlineData("[\"CIABI" + "hAAAAAAAAAAAAAAAA\",10]", "CIHM0o[g]|CIABI[h][A-Za-z0-9_-]{10}")]
    public void TheScan_CatchesTheRealForms(string sample, string pattern) => Assert.Matches(pattern, sample);
}
