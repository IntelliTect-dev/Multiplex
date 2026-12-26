using Microsoft.Extensions.DependencyInjection;
using Multiplex.Agents.Gemini.Tests;
using Multiplex.Server.Auth;
using Multiplex.Server.SignIn;
using Multiplex.Tests.Identity;
using Multiplex.Tests.SignIn;
using Multiplex.Web.Agents;
using PuppeteerSharp;

namespace Multiplex.Tests.Agents;

/// <summary>The home page's Add to Gemini in a real browser (#316): what a click opens, and what the row then says.</summary>
[Collection(SignInBrowserCollection.Name)]
public sealed class GeminiAddBrowserTests
{
    private const string Slug = "amazon";

    private static async Task<(SignInTestHost Host, IBrowser Browser, IPage Page, string Owner)> OpenHomeAsync(FakeGemini google, bool withGoogle = true,
        Func<SignInTestHost, string, Task>? seed = null)
    {
        var host = new SignInTestHost(new SignInTestOptions
        {
            Services = services => services.AddHttpClient(GeminiAccounts.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => google),
        });
        var baseUrl = host.StartKestrel();
        google.AuthorizeOrigin = new Uri(host.Get<AuthenticatedEndpoints>().All.First().Resource).GetLeftPart(UriPartial.Authority);
        var (person, cookie) = await TestPeople.SignInAsync(host.Services);
        if (withGoogle) await SignInToGoogleAsync(host, person.Owner);
        if (seed is not null) await seed(host, person.Owner);
        var browser = await Puppeteer.LaunchAsync(new LaunchOptions
        {
            HeadlessMode = HeadlessMode.True,
            ExecutablePath = ChromiumLocator.Path,
            Args = ["--no-first-run", "--no-default-browser-check"],
        });
        var page = (await browser.PagesAsync()).First();
        var separator = cookie.IndexOf('=');
        await page.SetCookieAsync(new CookieParam { Name = cookie[..separator], Value = cookie[(separator + 1)..], Url = baseUrl.AbsoluteUri, HttpOnly = true });
        await page.GoToAsync(baseUrl.AbsoluteUri);
        await page.WaitForSelectorAsync("body[data-gemini-ready]", new WaitForSelectorOptions { Timeout = 15_000 });
        return (host, browser, page, person.Owner);
    }

    private static async Task SignInToGoogleAsync(SignInTestHost host, string owner)
    {
        await host.Get<SiteAccountIndex>().UpsertAsync(owner, new SiteAccount(GeminiSignInDefinition.SiteSlug, FakeGemini.Email, [FakeGemini.Email], ""), CancellationToken.None);
        await host.Get<SiteSessionStore>().SetAsync(owner, GeminiSignInDefinition.SiteSlug, FakeGemini.Email, FakeGemini.Session.ToJson(), CancellationToken.None);
    }

    private static Task WaitForNoteAsync(IPage page, string text) =>
        // Polled on a timer: a new tab has the focus, and a background tab gets no animation frames.
        page.WaitForFunctionAsync($"(text) => document.querySelector('[data-gemini-status=\"{Slug}\"]').textContent.includes(text)",
            new WaitForFunctionOptions { Timeout = 15_000, PollingInterval = 200 }, text);

    private static Task<string> ConnectionsAsync(IPage page) =>
        page.EvaluateExpressionAsync<string>($"document.querySelector('[data-service=\"{Slug}\"] [data-connections]').textContent");

    [ChromiumFact]
    public async Task A_click_opens_Googles_notice_and_the_row_says_Connected_when_the_sign_in_is_done()
    {
        var google = new FakeGemini();
        var (host, browser, page, owner) = await OpenHomeAsync(google);
        await using var _ = host;
        await using var __ = browser;
        Assert.Equal("Not added", await ConnectionsAsync(page));

        var opened = browser.WaitForTargetAsync(t => t.Url.Contains(GeminiConnectorEndpoints.NoticePath), new WaitForOptions { Timeout = 15_000 });
        await page.ClickAsync($".actions a[data-gemini-slug=\"{Slug}\"]");
        var notice = await (await opened).PageAsync();
        await notice.WaitForSelectorAsync(".google-notice");
        Assert.Contains("Google may be able to", await notice.EvaluateExpressionAsync<string>("document.querySelector('.google-notice').textContent"));
        await WaitForNoteAsync(page, "read Google's notice");
        Assert.Equal("Not added", await ConnectionsAsync(page)); // nothing is in Gemini yet, so the row still says so

        // The person agrees and signs in on that tab.
        google.Apps.Add(("app-1", host.Get<AuthenticatedEndpoints>().All.Single(e => e.Slug == Slug).Resource, "Amazon (Multiplex)", FakeGemini.ServiceId));
        await ConnectedAgentsTests.GrantAsync(host, owner, Slug, "Google", "google-client");

        await page.WaitForFunctionAsync($"() => document.querySelector('[data-service=\"{Slug}\"] [data-connections]').textContent === 'Connected: Gemini'",
            new WaitForFunctionOptions { Timeout = 20_000, PollingInterval = 200 });
        Assert.Equal("Manage in Gemini", await page.EvaluateExpressionAsync<string>($"document.querySelector('.actions [data-gemini-slug=\"{Slug}\"]').textContent"));
    }

    [ChromiumFact]
    public async Task Without_a_Google_sign_in_a_click_opens_the_page_that_asks_for_it()
    {
        var (host, browser, page, _) = await OpenHomeAsync(new FakeGemini(), withGoogle: false);
        await using var __ = host;
        await using var ___ = browser;

        var opened = browser.WaitForTargetAsync(t => t.Url.EndsWith("/agents/gemini", StringComparison.Ordinal), new WaitForOptions { Timeout = 15_000 });
        await page.ClickAsync($".actions a[data-gemini-slug=\"{Slug}\"]");
        await opened;

        await WaitForNoteAsync(page, "Sign in to Google on the new tab first");
    }

    [ChromiumFact]
    public async Task A_refusal_opens_Geminis_own_page_and_the_row_says_why()
    {
        var google = new FakeGemini();
        var (host, browser, page, _) = await OpenHomeAsync(google);
        await using var __ = host;
        await using var ___ = browser;
        google.Override = r => r.RequestUri!.Query.Contains("rpcids=DGBTId") ? FakeGemini.Text("no", status: System.Net.HttpStatusCode.Forbidden) : null;

        await page.ClickAsync($".actions a[data-gemini-slug=\"{Slug}\"]");

        await WaitForNoteAsync(page, "by hand");
        await WaitForNoteAsync(page, "personal Google account");
    }

    [ChromiumFact]
    public async Task A_row_Gemini_no_longer_lists_says_so_and_offers_to_add_it_again()
    {
        var (host, browser, page, _) = await OpenHomeAsync(new FakeGemini(), seed: (h, owner) => ConnectedAgentsTests.GrantAsync(h, owner, Slug, "Google", "google-client"));
        await using var __ = host;
        await using var ___ = browser;

        await WaitForNoteAsync(page, "own list does not have it any more");
        Assert.False(await page.EvaluateExpressionAsync<bool>($"document.querySelector('[data-service=\"{Slug}\"] [data-add-again=\"Gemini\"]').hidden"));
    }
}
