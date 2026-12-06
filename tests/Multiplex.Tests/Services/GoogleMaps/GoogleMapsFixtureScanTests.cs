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
        { "an email address that is not a test one",
            @"[A-Za-z0-9._%+-]+(?:@|\\u0040|\\x40|&#64;|%40)(?!example\.(?:test|invalid)\b)[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}" },
        { "a client event id", "_[A-Za-z0-9_-]{19}-[A-Za-z0-9_-]{2}:[A-Za-z0-9_-]{4}" },
        { "a real list's share link", @"maps\.app\.goo\.g[l]/(?!fake-)" },
        { "a real list id", @"\[""(?!fake)[A-Za-z0-9_-]{22}"",[1-6]," },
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
    [InlineData("AbcDefGhiJklMnoPqrStuVwxYz" + "01234567" + "%3A1700000000000", "[A-Za-z0-9_-]{34}(?::|%3A)\\d{13}")]
    public void TheScan_CatchesTheRealForms(string sample, string pattern) => Assert.Matches(pattern, sample);

    // The new forbidden forms against made-up samples, split so this file holds none whole.
    [Theory]
    [InlineData("an email address that is not a test one", "\"sam" + "@gm" + "ail.com\"")]
    [InlineData("an email address that is not a test one", "sam\\u00" + "40corp.example" + ".com")]
    [InlineData("an email address that is not a test one", "authuser=sam%" + "40corp.example" + ".com")]
    [InlineData("a client event id", "!1s_" + "AbCdEfGhIjKlMnOpQrS-tu:vwxy")]
    [InlineData("a real list's share link", "https://maps.app.goo" + ".gl/AbCdEf")]
    [InlineData("a real list id", "[[\"AbCdEfGhIjKlMnOp" + "QrStUv\",1,null]]")]
    public void TheNewScans_CatchTheirForms(string what, string sample) =>
        Assert.Matches(Forbidden.Single(row => (string)row[0] == what)[1].ToString()!, sample);

    [Theory]
    [InlineData("an email address that is not a test one", "someone@example.test")]
    [InlineData("an email address that is not a test one", "authuser=someone%40example.test")]
    [InlineData("a real list's share link", "https://maps.app.goo.gl/fake-coffee-crawl")]
    [InlineData("a real list id", "[[\"fakeOwnListId000000001\",1,null]]")]
    public void TheNewScans_PassTheFakes(string what, string sample) =>
        Assert.DoesNotMatch(Forbidden.Single(row => (string)row[0] == what)[1].ToString()!, sample);
}
