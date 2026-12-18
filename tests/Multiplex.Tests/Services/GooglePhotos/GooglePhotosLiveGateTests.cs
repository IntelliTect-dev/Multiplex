using Multiplex.Sites.GooglePhotos;

namespace Multiplex.Tests.Services.GooglePhotos;

/// <summary>When the Google Photos live test runs, and why it skips: it never runs on part of its settings.</summary>
public class GooglePhotosLiveGateTests
{
    private static readonly Dictionary<string, string?> All = new()
    {
        ["MULTIPLEX_LIVE_TESTS"] = "1",
        ["GOOGLEMAPS_TEST_ACCOUNT"] = "throwaway@example.com",
        ["GOOGLEMAPS_TEST_SESSION_FILE"] = "/tmp/session.json",
    };

    private static string? Reason(Dictionary<string, string?> settings, bool fileExists = true) =>
        GooglePhotosLiveFactAttribute.SkipReason(name => settings.GetValueOrDefault(name), _ => fileExists);

    [Fact]
    public void WithEverySetting_AndTheFile_ItRuns() => Assert.Null(Reason(All));

    [Theory]
    [InlineData("MULTIPLEX_LIVE_TESTS", "MULTIPLEX_LIVE_TESTS=1")]
    [InlineData("GOOGLEMAPS_TEST_ACCOUNT", "GOOGLEMAPS_TEST_ACCOUNT")]
    [InlineData("GOOGLEMAPS_TEST_SESSION_FILE", "GOOGLEMAPS_TEST_SESSION_FILE")]
    public void WithASettingMissing_ItSkips_NamingIt(string missing, string named)
    {
        var settings = new Dictionary<string, string?>(All) { [missing] = null };

        Assert.Contains(named, Reason(settings));
    }

    [Fact]
    public void AnAccountThatIsNotAnEmail_Skips() =>
        Assert.Contains("GOOGLEMAPS_TEST_ACCOUNT", Reason(new Dictionary<string, string?>(All) { ["GOOGLEMAPS_TEST_ACCOUNT"] = "test" }));

    [Fact]
    public void AMissingSessionFile_Skips_SayingToSignInAgain() => Assert.Contains("Sign in to the test account again", Reason(All, fileExists: false));
}
