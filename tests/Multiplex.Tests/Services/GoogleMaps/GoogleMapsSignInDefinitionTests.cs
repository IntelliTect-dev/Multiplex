using Multiplex.Web.Services.GoogleMaps;
using Multiplex.Web.Services.GoogleMaps.SignIn;
using PuppeteerSharp;

namespace Multiplex.Tests.Services.GoogleMaps;

/// <summary>Google's sign-in as the connect machinery sees it: where it starts, where it may go, and who is signed in.</summary>
public sealed class GoogleMapsSignInDefinitionTests
{
    private readonly GoogleMapsSignInDefinition _definition = new();

    [Fact]
    public void ItSignsIn_ToTheSignedInConnectorOnly_StartingOnGooglesOwnPage_AndReturningToMaps()
    {
        Assert.Equal("googlemaps", _definition.Slug);
        Assert.Equal("Google Maps", _definition.DisplayName);
        Assert.Equal("accounts.google.com", _definition.SignInStartUrl.Host);
        Assert.Contains(Uri.EscapeDataString("https://www.google.com/maps"), _definition.SignInStartUrl.Query);
        Assert.Equal("https://www.google.com/maps?hl=en", _definition.RefreshUrl.AbsoluteUri);
    }

    [Fact]
    public void ItSharesOneGoogleSignIn_WithEveryGoogleService_NamingTheAccountByItsLowerCaseEmail()
    {
        // #439: Google Maps is in the google sign-in group, so another Google service can use its sign-in.
        Assert.Equal("google", ((ISiteSignInDefinition)_definition).SignInGroup);
        Assert.Equal("someone@example.test", GoogleMapsSignInDefinition.ParseAccount(" Someone@Example.TEST ", null)!.AccountId);
    }

    [Fact]
    public void TheBrowser_MayGoOnlyToGooglesSignIn_AndMaps()
    {
        Assert.Equal(["accounts.google.com", "www.google.com", "google.com", "accounts.youtube.com"], _definition.AllowedNavigationHosts);
    }

    [Fact]
    public void TheHint_WarnsOfBothRisks()
    {
        Assert.Contains("automated", _definition.SignInHint);
        Assert.Contains("whole Google account", _definition.SignInHint);
    }

    [Theory]
    [InlineData("https://accounts.google.com/ServiceLogin?continue=x", true)]
    [InlineData("https://accounts.google.com/v3/signin/identifier?x=1", true)]
    [InlineData("https://accounts.google.com/signin/v2/challenge", true)]
    [InlineData("https://www.google.com/maps", false)]
    [InlineData("https://www.google.com/sorry/index", false)]
    [InlineData("https://accounts.google.com/CheckCookie", false)]
    public void OnlyGooglesSignInPages_AreSignedOut(string url, bool signIn) =>
        Assert.Equal(signIn, GoogleMapsSignInDefinition.IsSignInPage(url));

    [Theory]
    [InlineData("https://www.google.com/maps?hl=en", true)]
    [InlineData("https://www.google.com/maps/@47.6,-117.4,12z", true)]
    [InlineData("https://www.google.com/mapsfoo", false)]
    [InlineData("http://www.google.com/maps", false)]
    [InlineData("https://maps.example.test/maps", false)]
    public void TheMapsPage_IsRecognised(string url, bool maps) => Assert.Equal(maps, GoogleMapsSignInDefinition.IsMapsPage(url));

    [Fact]
    public void TheAccount_IsTheEmail_FromGooglesPageData()
    {
        var account = GoogleMapsSignInDefinition.ParseAccount("Someone@Example.test", "");

        Assert.NotNull(account);
        Assert.Equal("someone@example.test", account.AccountId);
        Assert.Equal(["someone@example.test"], account.Emails);
    }

    [Fact]
    public void TheAccount_ComesFromTheAccountButton_WhenThePageDataHasNone()
    {
        var account = GoogleMapsSignInDefinition.ParseAccount(null, "Google Account: Sam Example  \n(someone@example.test)");

        Assert.NotNull(account);
        Assert.Equal("someone@example.test", account.AccountId);
        Assert.Equal("Sam Example", account.DisplayName);
    }

    /// <summary>
    /// The button of an account with no name and a letter avatar names only the email, and may add a notice after it
    /// (seen on the Google test account, #358).
    /// </summary>
    [Theory]
    [InlineData("Google Account: Tester@Example.test, Important account alert")]
    [InlineData("Google Account: tester@example.test")]
    public void TheAccount_ComesFromAnAccountButton_ThatNamesOnlyTheEmail(string label)
    {
        var account = GoogleMapsSignInDefinition.ParseAccount(null, label);

        Assert.NotNull(account);
        Assert.Equal("tester@example.test", account.AccountId);
        Assert.Equal(["tester@example.test"], account.Emails);
        Assert.Equal("", account.DisplayName);
    }

    /// <summary>The script that reads the page finds every form of the account button (#358).</summary>
    [ChromiumTheory]
    [InlineData("Google Account: tester@example.test, Important account alert", "tester@example.test")]
    [InlineData("Google Account: Sam Example  \n(someone@example.test)", "someone@example.test")]
    [InlineData("Sign in", null)]
    public async Task ThePageScript_FindsTheAccountButton(string label, string? expected)
    {
        await using var browser = await Puppeteer.LaunchAsync(new LaunchOptions
        {
            HeadlessMode = HeadlessMode.True,
            ExecutablePath = ChromiumLocator.Path,
            Args = ["--no-first-run", "--no-default-browser-check"],
        });
        var page = (await browser.PagesAsync()).First();
        await page.SetContentAsync("<a id='account' href='#'>M</a>");
        await page.EvaluateFunctionAsync("l => document.getElementById('account').setAttribute('aria-label', l)", label);

        var account = await GoogleMapsSignInDefinition.ReadAccountAsync(page);

        Assert.Equal(expected, account?.AccountId);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "Sign in")]
    [InlineData("not an email", "Google Account: Sam")]
    public void NoEmail_IsNotSignedIn(string? wiz, string? label) => Assert.Null(GoogleMapsSignInDefinition.ParseAccount(wiz, label));

    [Fact]
    public void OnlyGooglesSessionCookie_MeansSignedIn()
    {
        Assert.True(GoogleMapsSignInDefinition.HasSessionCookie([new CookieParam { Name = "SID", Value = "fake" }]));
        Assert.False(GoogleMapsSignInDefinition.HasSessionCookie([new CookieParam { Name = "NID", Value = "fake" }]));
        Assert.False(GoogleMapsSignInDefinition.HasSessionCookie([new CookieParam { Name = "SID", Value = "" }]));
    }

    [Fact]
    public void TheSnapshot_RoundTrips_AndNeverPrintsTheCookie()
    {
        var json = GoogleMapsSession.ToSnapshotJson("someone@example.test", "SID=fake-sid; HSID=fake-hsid", DateTimeOffset.UnixEpoch);
        var session = GoogleMapsSession.FromSnapshotJson(json);

        Assert.NotNull(session);
        Assert.Equal("someone@example.test", session.Email);
        Assert.Equal("SID=fake-sid; HSID=fake-hsid", session.Cookie);
        Assert.DoesNotContain("fake-sid", session.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"email\":\"someone@example.test\"}")]
    [InlineData("{\"email\":\"0\",\"cookie\":\"SID=x\"}")]
    public void ASnapshotWithoutAnEmailAndCookie_IsUnusable(string json) => Assert.Null(GoogleMapsSession.FromSnapshotJson(json));
}
