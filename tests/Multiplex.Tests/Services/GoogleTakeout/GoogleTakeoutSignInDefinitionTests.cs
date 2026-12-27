using Multiplex.Sites.Google.Web;
using Multiplex.Sites.GoogleTakeout;
using Multiplex.Sites.GoogleTakeout.Tests;
using Multiplex.Web.Services.GoogleTakeout;
using PuppeteerSharp;

namespace Multiplex.Tests.Services.GoogleTakeout;

/// <summary>Google's sign-in for Google Takeout, as the connect machinery sees it.</summary>
public sealed class GoogleTakeoutSignInDefinitionTests
{
    private readonly GoogleTakeoutSignInDefinition _definition = new();

    [Fact]
    public void It_starts_on_Googles_own_page_and_returns_to_Google_Takeout()
    {
        Assert.Equal("accounts.google.com", _definition.SignInStartUrl.Host);
        Assert.Contains(Uri.EscapeDataString("https://takeout.google.com/"), _definition.SignInStartUrl.Query);
        Assert.Equal("https://takeout.google.com/", _definition.RefreshUrl.AbsoluteUri);
        Assert.Equal(["accounts.google.com", "takeout.google.com", "www.google.com", "google.com", "accounts.youtube.com"], _definition.AllowedNavigationHosts);
        Assert.Contains("whole Google account", _definition.SignInHint);
    }

    [Fact]
    public void It_shares_the_one_Google_sign_in() => Assert.Equal(GoogleSignIn.Group, _definition.SignInGroup);

    [Theory]
    [InlineData("https://takeout.google.com/about", true)]
    [InlineData("http://takeout.google.com/", false)]
    [InlineData("https://takeout.google.com.example.test/", false)]
    public void The_takeout_page_is_recognised(string url, bool takeout) => Assert.Equal(takeout, GoogleTakeoutSignInDefinition.IsTakeoutPage(url));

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
        page.Request += async (_, e) => await e.Request.RespondAsync(new ResponseData
        {
            ContentType = "text/html",
            Body = FakeGoogleTakeout.Page(signedIn ? "Someone@Example.test" : null),
        });
        if (signedIn)
        {
            await page.SetCookieAsync(
                new CookieParam { Name = "SID", Value = "fake-sid", Domain = ".google.com", Path = "/", Secure = true },
                new CookieParam { Name = "SAPISID", Value = "fake-sapisid", Domain = ".google.com", Path = "/", Secure = true });
        }
        await page.GoToAsync("https://takeout.google.com/");

        var account = await _definition.TryGetSignedInAccountAsync(page, CancellationToken.None);

        Assert.Equal(!signedIn, await _definition.IsSignedOutAsync(page));
        Assert.Equal(signedIn ? "someone@example.test" : null, account?.AccountId);
        if (!signedIn) return;
        var session = GoogleTakeoutSession.FromJson(await _definition.CaptureSnapshotAsync(page, CancellationToken.None))!;
        Assert.Equal("someone@example.test", session.Email);
        Assert.Equal(["SAPISID=fake-sapisid", "SID=fake-sid"], session.Cookie.Split("; ").Order(StringComparer.Ordinal));
    }
}
