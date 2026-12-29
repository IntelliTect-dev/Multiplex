using Multiplex.Sites.Google.Web;
using Multiplex.Web.Services.GoogleRecorder;
using PuppeteerSharp;

namespace Multiplex.Tests.Services.GoogleRecorder;

/// <summary>Google's sign-in for Google Recorder, as the connect machinery sees it.</summary>
public sealed class GoogleRecorderSignInDefinitionTests
{
    private readonly GoogleRecorderSignInDefinition _definition = new();

    [Fact]
    public void It_starts_on_Googles_own_page_and_returns_to_Google_Recorder()
    {
        Assert.Equal("accounts.google.com", _definition.SignInStartUrl.Host);
        Assert.Contains(Uri.EscapeDataString("https://recorder.google.com/"), _definition.SignInStartUrl.Query);
        Assert.Equal("https://recorder.google.com/", _definition.RefreshUrl.AbsoluteUri);
        Assert.Equal(["accounts.google.com", "recorder.google.com", "www.google.com", "google.com", "accounts.youtube.com"], _definition.AllowedNavigationHosts);
        Assert.Contains("whole Google account", _definition.SignInHint);
    }

    [Fact]
    public void It_shares_the_one_Google_sign_in() => Assert.Equal(GoogleSignIn.Group, _definition.SignInGroup);

    [Fact]
    public void The_account_is_the_email_in_the_sites_configuration()
    {
        var account = GoogleRecorderSignInDefinition.ParseAccount(
            ")]}'\n" + """{"apiKey":"fake","firstPartyApiUrl":"https://pixelrecorder-pa.clients6.google.com","email":"Someone@Example.test"}""");

        Assert.Equal(("googlerecorder", "someone@example.test"), (account!.Site, account.AccountId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("<html>")]
    [InlineData("""{"apiKey":"fake","firstPartyApiUrl":"https://pixelrecorder-pa.clients6.google.com"}""")]
    public void A_configuration_without_an_email_is_not_signed_in(string? config) => Assert.Null(GoogleRecorderSignInDefinition.ParseAccount(config));

    [Theory]
    [InlineData("https://recorder.google.com/about", true)]
    [InlineData("http://recorder.google.com/", false)]
    [InlineData("https://recorder.google.com.example.test/", false)]
    public void The_recorder_page_is_recognised(string url, bool recorder) => Assert.Equal(recorder, GoogleRecorderSignInDefinition.IsRecorderPage(url));

    /// <summary>The whole reading in a real browser: every request is answered here, so nothing reaches Google.</summary>
    [ChromiumTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_browsers_page_gives_the_account_and_its_cookies(bool signedIn)
    {
        await using var browser = await Puppeteer.LaunchAsync(new LaunchOptions
        {
            HeadlessMode = HeadlessMode.True,
            ExecutablePath = ChromiumLocator.Path,
            Args = ["--no-first-run", "--no-default-browser-check"],
        });
        var page = (await browser.PagesAsync()).First();
        await page.SetRequestInterceptionAsync(true);
        page.Request += async (_, e) => await e.Request.RespondAsync(e.Request.Url.EndsWith("/clientconfig", StringComparison.Ordinal)
            ? new ResponseData
            {
                ContentType = "application/json",
                Body = ")]}'\n" + """{"apiKey":"fake","firstPartyApiUrl":"https://pixelrecorder-pa.clients6.google.com" """ + (signedIn ? ""","email":"someone@example.test"}""" : "}"),
            }
            : new ResponseData { ContentType = "text/html", Body = "<p>Recorder</p>" });
        if (signedIn)
        {
            await page.SetCookieAsync(
                new CookieParam { Name = "SID", Value = "fake-sid", Domain = ".google.com", Path = "/", Secure = true },
                new CookieParam { Name = "SAPISID", Value = "fake-sapisid", Domain = ".google.com", Path = "/", Secure = true });
        }
        await page.GoToAsync("https://recorder.google.com/");

        var account = await _definition.TryGetSignedInAccountAsync(page, CancellationToken.None);

        Assert.Equal(!signedIn, await _definition.IsSignedOutAsync(page));
        Assert.Equal(signedIn ? "someone@example.test" : null, account?.AccountId);
        if (!signedIn) return;
        var session = Multiplex.Sites.GoogleRecorder.GoogleRecorderSession.FromJson(await _definition.CaptureSnapshotAsync(page, CancellationToken.None))!;
        Assert.Equal("someone@example.test", session.Email);
        Assert.Equal(["SAPISID=fake-sapisid", "SID=fake-sid"], session.Cookie.Split("; ").Order(StringComparer.Ordinal));
    }
}
