using System.Text.RegularExpressions;

namespace Multiplex.Tests.Services.GoogleMaps;

/// <summary>
/// The saved Google Maps answers hold no real person's data: no reviewer's or owner's account id, no profile picture,
/// no review photo, and no per-session <c>&lt;token&gt;:&lt;ms&gt;</c> value. Real ids were replaced with the fakes
/// <c>1000000000000000000NN</c>, pictures with <c>https://example.invalid/...</c>.
/// </summary>
public partial class GoogleMapsFixtureScanTests
{
    public static TheoryData<string> Fixtures => new(Directory.GetFiles(
        Path.Combine(AppContext.BaseDirectory, "Services", "GoogleMaps", "Fixtures")).Select(Path.GetFileName)!);

    [GeneratedRegex(@"^1000000000000000000\d\d$")]
    private static partial Regex FakeAccountId();

    [GeneratedRegex(@"maps/contrib/(\d+)")]
    private static partial Regex ContribId();

    [GeneratedRegex(@"(?<![\d.])\d{21}(?!\d)")]
    private static partial Regex AccountId();

    [GeneratedRegex(@"[A-Za-z0-9_-]{34}(?::|%3A)\d{13}")]
    private static partial Regex SessionToken();

    [Fact]
    public void ThereAreFixturesToScan() => Assert.NotEmpty(Fixtures);

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void AFixture_HoldsNoRealAccountPictureOrSessionToken(string name)
    {
        var text = GoogleMapsFixture.Read(name);

        Assert.All(ContribId().Matches(text), m => Assert.Matches(FakeAccountId(), m.Groups[1].Value));
        Assert.All(AccountId().Matches(text), m => Assert.Matches(FakeAccountId(), m.Value));
        Assert.DoesNotContain("googleusercontent.com/a", text);
        // A review photo's path (gpms then -cs); written as a pattern so a grep of the history for the literal stays empty.
        Assert.DoesNotMatch("gpms-c[s]", text);
        Assert.DoesNotMatch(SessionToken(), text);
    }
}
