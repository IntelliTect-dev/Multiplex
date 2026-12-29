using Microsoft.Extensions.Logging.Abstractions;
using Multiplex.Agents.Gemini;
using Multiplex.Agents.Gemini.Tests;
using Multiplex.Web.Agents;
using PuppeteerSharp;

namespace Multiplex.Tests.Agents;

/// <summary>Google's sign-in for Add to Gemini in a real browser: every request is answered here, so nothing reaches Google.</summary>
public sealed class GeminiSignInDefinitionTests : IAsyncLifetime
{
    private readonly GeminiSignInDefinition _definition = new(NullLogger<GeminiSignInDefinition>.Instance);
    private IBrowser? _browser;
    private IPage _page = null!;

    /// <summary>When set, Google's account site sends the browser away, as for a signed-out person.</summary>
    private bool _accountSiteLeaves;

    public async Task InitializeAsync()
    {
        if (ChromiumLocator.Path is null) return;
        _browser = await Puppeteer.LaunchAsync(new LaunchOptions
        {
            HeadlessMode = HeadlessMode.True,
            ExecutablePath = ChromiumLocator.Path,
            Args = ["--no-first-run", "--no-default-browser-check"],
        });
        _page = (await _browser.PagesAsync()).First();
        await _page.SetRequestInterceptionAsync(true);
        _page.Request += async (_, e) => await e.Request.RespondAsync(new Uri(e.Request.Url).Host switch
        {
            // Google's sign-in address sends a signed-in browser on, with the next site's own sign-in done.
            "accounts.google.com" when e.Request.Url.Contains("/ServiceLogin") => Onward(e.Request.Url),
            "gemini.google.com" when _geminiNotUsedYet => new ResponseData { ContentType = "text/html", Body = "<title>Google Gemini</title>Sign in" },
            "gemini.google.com" => new ResponseData { ContentType = "text/html", Body = FakeGemini.Page },
            "myaccount.google.com" when _accountSiteLeaves =>
                new ResponseData { ContentType = "text/html", Body = "<script>location.replace('https://www.google.com/account/about/')</script>" },
            "myaccount.google.com" => new ResponseData
            {
                ContentType = "text/html",
                Headers = new Dictionary<string, object> { ["Set-Cookie"] = "OSID=account-own; Path=/; Secure" },
                Body = "<p>Account</p>",
            },
            _ => new ResponseData { ContentType = "text/html", Body = "<p>Google</p>" },
        });
    }

    /// <summary>When set, Gemini shows its signed-out page until the browser comes through Google's sign-in address.</summary>
    private bool _geminiNotUsedYet;

    private ResponseData Onward(string url)
    {
        _geminiNotUsedYet = false;
        var to = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(url).Query)["continue"].ToString();
        return new ResponseData { ContentType = "text/html", Body = $"<script>setTimeout(() => location.replace({System.Text.Json.JsonSerializer.Serialize(to)}), 700)</script>" };
    }

    public async Task DisposeAsync()
    {
        if (_browser is not null) await _browser.DisposeAsync();
    }

    private Task SignInAsync() => _page.SetCookieAsync(
        new CookieParam { Name = "SID", Value = "sid-1", Domain = ".google.com", Path = "/", Secure = true },
        new CookieParam { Name = "SAPISID", Value = "sap-1", Domain = ".google.com", Path = "/", Secure = true });

    [ChromiumFact]
    public async Task A_signed_in_page_gives_the_account_and_the_cookies_of_both_Google_sites()
    {
        await SignInAsync();
        await _page.GoToAsync("https://gemini.google.com/app");

        Assert.Equal(FakeGemini.Email, (await _definition.TryGetSignedInAccountAsync(_page, CancellationToken.None))?.AccountId);
        Assert.False(await _definition.IsSignedOutAsync(_page));
        var session = GeminiSession.FromJson(await _definition.CaptureSnapshotAsync(_page, CancellationToken.None))!;

        Assert.Equal(FakeGemini.Email, session.Email);
        Assert.Contains("SAPISID=sap-1", session.Cookie);
        Assert.DoesNotContain("OSID", session.Cookie);
        Assert.Contains("OSID=account-own", session.AccountCookie);
    }

    [ChromiumFact]
    public async Task A_browser_another_Google_service_signed_in_is_signed_in_to_Gemini_by_a_renewal()
    {
        _geminiNotUsedYet = true;
        await SignInAsync();

        await _page.GoToAsync(_definition.RefreshUrl.AbsoluteUri);
        await _page.WaitForFunctionAsync("() => location.host === 'gemini.google.com'");

        Assert.Equal(FakeGemini.Email, (await _definition.TryGetSignedInAccountAsync(_page, CancellationToken.None))?.AccountId);
    }

    [ChromiumFact]
    public async Task Without_Googles_cookie_the_page_is_signed_out()
    {
        await _page.GoToAsync("https://gemini.google.com/app");

        Assert.Null(await _definition.TryGetSignedInAccountAsync(_page, CancellationToken.None));
        Assert.True(await _definition.IsSignedOutAsync(_page));
    }

    [ChromiumFact]
    public async Task A_sign_in_page_with_the_cookie_still_there_signs_no_Google_service_out()
    {
        await SignInAsync();
        await _page.GoToAsync("https://accounts.google.com/v3/signin/identifier");

        Assert.False(await _definition.IsSignedOutAsync(_page));
        Assert.Null(await _definition.TryGetSignedInAccountAsync(_page, CancellationToken.None));
    }

    [ChromiumFact]
    public async Task An_account_site_that_sends_the_browser_away_leaves_its_cookies_out()
    {
        _accountSiteLeaves = true;
        await SignInAsync();
        await _page.GoToAsync("https://gemini.google.com/app");

        var session = GeminiSession.FromJson(await _definition.CaptureSnapshotAsync(_page, CancellationToken.None))!;

        Assert.Contains("SAPISID=sap-1", session.Cookie);
        Assert.Null(session.AccountCookie);
    }
}
