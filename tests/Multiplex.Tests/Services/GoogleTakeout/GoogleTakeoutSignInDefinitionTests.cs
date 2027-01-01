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
        Assert.Equal(_definition.SignInStartUrl, _definition.RefreshUrl);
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
        await using var browser = await LaunchAsync();
        var page = (await browser.PagesAsync()).First();
        await page.SetRequestInterceptionAsync(true);
        page.Request += async (_, e) => await e.Request.RespondAsync(new ResponseData
        {
            ContentType = "text/html",
            Body = FakeGoogleTakeout.Page(signedIn ? "Someone@Example.test" : null),
        });
        if (signedIn) await SetGoogleCookiesAsync(page);
        await page.GoToAsync("https://takeout.google.com/");

        var account = await _definition.TryGetSignedInAccountAsync(page, CancellationToken.None);

        Assert.Equal(!signedIn, await _definition.IsSignedOutAsync(page));
        Assert.Equal(signedIn ? "someone@example.test" : null, account?.AccountId);
        if (!signedIn) return;
        var session = GoogleTakeoutSession.FromJson(await _definition.CaptureSnapshotAsync(page, CancellationToken.None))!;
        Assert.Equal("someone@example.test", session.Email);
        Assert.Equal(["SAPISID=fake-sapisid", "SID=fake-sid"], session.Cookie.Split("; ").Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// "Continue as" an account another Google service signed in (#555): the browser has Google's cookies, but Google Takeout
    /// names no account until the browser comes through Google's sign-in address.
    /// </summary>
    [ChromiumFact]
    public async Task A_browser_another_Google_service_signed_in_is_signed_in_here_by_a_renewal()
    {
        await using var browser = await LaunchAsync();
        var page = await SignedInElsewhereAsync(browser);

        await page.GoToAsync(_definition.RefreshUrl.AbsoluteUri);
        // On the way through Google's sign-in address the account is not signed out: that would end every Google service's sign-in.
        Assert.False(await _definition.IsSignedOutAsync(page));
        await page.WaitForFunctionAsync("() => location.host === 'takeout.google.com'");

        Assert.Equal("someone@example.test", (await _definition.TryGetSignedInAccountAsync(page, CancellationToken.None))?.AccountId);
    }

    [ChromiumFact]
    public async Task A_Google_check_with_the_cookie_still_there_signs_no_Google_service_out()
    {
        await using var browser = await LaunchAsync();
        var page = await SignedInElsewhereAsync(browser);

        await page.GoToAsync("https://accounts.google.com/v3/signin/challenge/pwd");

        Assert.Null(await _definition.TryGetSignedInAccountAsync(page, CancellationToken.None));
        Assert.False(await _definition.IsSignedOutAsync(page));
    }

    [ChromiumFact]
    public async Task Googles_sign_in_page_without_its_cookie_is_signed_out()
    {
        await using var browser = await LaunchAsync();
        var page = await SignedInElsewhereAsync(browser);
        await page.DeleteCookieAsync(await page.GetCookiesAsync("https://takeout.google.com/"));

        await page.GoToAsync("https://accounts.google.com/v3/signin/identifier");

        Assert.True(await _definition.IsSignedOutAsync(page));
    }

    /// <summary>A page with the cookies of a Google sign-in, whose browser has not used Google Takeout yet.</summary>
    private static async Task<IPage> SignedInElsewhereAsync(IBrowser browser)
    {
        var usedBefore = false;
        var page = (await browser.PagesAsync()).First();
        await page.SetRequestInterceptionAsync(true);
        page.Request += async (_, e) => await e.Request.RespondAsync(new Uri(e.Request.Url) switch
        {
            { Host: "accounts.google.com", AbsolutePath: "/ServiceLogin" } => Onward(e.Request.Url),
            { Host: "accounts.google.com" } => new ResponseData { ContentType = "text/html", Body = "<p>Verify it's you</p>" },
            _ => new ResponseData { ContentType = "text/html", Body = FakeGoogleTakeout.Page(usedBefore ? "Someone@Example.test" : null) },
        });
        await SetGoogleCookiesAsync(page);
        return page;

        ResponseData Onward(string url)
        {
            usedBefore = true;
            var to = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(url).Query)["continue"].ToString();
            return new ResponseData { ContentType = "text/html", Body = $"<script>setTimeout(() => location.replace({System.Text.Json.JsonSerializer.Serialize(to)}), 700)</script>" };
        }
    }

    private static Task<IBrowser> LaunchAsync() => Puppeteer.LaunchAsync(new LaunchOptions
    {
        HeadlessMode = HeadlessMode.True,
        ExecutablePath = ChromiumLocator.Path,
        Args = ["--no-first-run", "--no-default-browser-check"],
    });

    private static Task SetGoogleCookiesAsync(IPage page) => page.SetCookieAsync(
        new CookieParam { Name = "SID", Value = "fake-sid", Domain = ".google.com", Path = "/", Secure = true },
        new CookieParam { Name = "SAPISID", Value = "fake-sapisid", Domain = ".google.com", Path = "/", Secure = true });
}
