using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Multiplex.Agents.ChatGpt;
using Multiplex.Server.Auth.Store;
using Multiplex.Tests.Identity;
using Multiplex.Tests.SignIn;
using Multiplex.Web.Agents;
using PuppeteerSharp;

namespace Multiplex.Tests.Agents;

/// <summary>
/// The home page's Add to ChatGPT in a real browser (#316): a click adds the service and opens its sign-in in a new
/// tab, and the row then says Connected; when ChatGPT refuses, the tab opens ChatGPT's own page instead and the row
/// says why.
/// </summary>
[Collection(SignInBrowserCollection.Name)]
public sealed class ChatGptAddBrowserTests
{
    private const string Slug = "amazon";

    private static async Task<(SignInTestHost Host, IBrowser Browser, IPage Page)> OpenHomeAsync(FakeChatGptSite chatGpt,
        Func<SignInTestHost, string, Task>? seed = null)
    {
        var host = new SignInTestHost(new SignInTestOptions
        {
            Services = services => services.AddHttpClient(ChatGptConnectorEndpoints.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => chatGpt),
        });
        var baseUrl = host.StartKestrel();
        var (person, cookie) = await TestPeople.SignInAsync(host.Services);
        await host.Get<ChatGptSessions>().SetAsync(person.Owner, new ChatGptSession("token", "acct", "device", null), CancellationToken.None);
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
        // The script marks the page once its first list call answered.
        await page.WaitForSelectorAsync("body[data-chatgpt-ready]", new WaitForSelectorOptions { Timeout = 15_000 });
        return (host, browser, page);
    }

    private static Task<string> StatusAsync(IPage page) =>
        page.EvaluateExpressionAsync<string>($"document.querySelector('[data-chatgpt-status=\"{Slug}\"]').textContent");

    [ChromiumFact]
    public async Task A_click_adds_the_service_opens_its_sign_in_and_then_shows_Connected()
    {
        var chatGpt = new FakeChatGptSite()
            .On("GET", "/backend-api/ps/plugins/list", """{"plugins":[]}""")
            .On("POST", "/backend-api/aip/connectors/links/list_accessible", """{"links":[]}""")
            .On("POST", "/backend-api/aip/connectors/mcp/oauth_config", """{"oauth_config":{"type":"OAUTH"}}""")
            .On("POST", "/backend-api/aip/connectors/mcp", """{"connector":{"id":"asdk_app_new"}}""")
            .On("POST", "/backend-api/aip/connectors/links/oauth", "{}");
        var (host, browser, page) = await OpenHomeAsync(chatGpt);
        await using var _ = host;
        await using var __ = browser;
        var authorize = new Uri(new Uri(host.Get<Multiplex.Server.Auth.AuthenticatedEndpoints>().All.First().Resource), "/oauth/authorize?state=s").AbsoluteUri;
        chatGpt.On("POST", "/backend-api/aip/connectors/links/oauth", System.Text.Json.JsonSerializer.Serialize(new { redirect_url = authorize }));

        var signInTab = browser.WaitForTargetAsync(t => t.Url.StartsWith(authorize.Split('?')[0], StringComparison.Ordinal),
            new WaitForOptions { Timeout = 15_000 });
        await page.ClickAsync($"a[data-chatgpt-slug=\"{Slug}\"]");
        await signInTab;
        Assert.False(await ConnectionsShownAsync(page)); // only ChatGPT's "Added. Sign in..." note while it waits (N56)

        // The person finishes the sign-in on that tab; ChatGPT now lists the connector as connected.
        chatGpt
            .On("GET", "/backend-api/ps/plugins/list", """{"plugins":[{"connector_id":"asdk_app_new","release":{"display_name":"Amazon (Multiplex)"}}]}""")
            .On("POST", "/backend-api/aip/connectors/links/list_accessible", """{"links":[{"connector_id":"asdk_app_new","auth_status":"ACTIVE"}]}""");
        try
        {
            // Polled on a timer: the new tab has the focus, and a background tab gets no animation frames.
            // ChatGPT joins the row's list of connected agents (#398) instead of saying Connected a second time.
            await page.WaitForFunctionAsync($"() => document.querySelector('[data-service=\"{Slug}\"] [data-connections]').textContent === 'Connected: ChatGPT'",
                new WaitForFunctionOptions { Timeout = 20_000, PollingInterval = 200 });
        }
        catch (WaitTaskTimeoutException)
        {
            Assert.Fail($"row says \"{await StatusAsync(page)}\" / \"{await page.EvaluateExpressionAsync<string>($"document.querySelector('[data-service=\"{Slug}\"] [data-connections]').textContent")}\"; ChatGPT saw: {string.Join(", ", chatGpt.Requests.Select(r => r.Method + " " + r.Path))}");
        }
        Assert.Equal("", await StatusAsync(page)); // ChatGPT is named once on the row, not twice
        Assert.True(await ConnectionsShownAsync(page));
    }

    private static Task<bool> AddAgainHiddenAsync(IPage page) =>
        page.EvaluateExpressionAsync<bool>($"document.querySelector('[data-service=\"{Slug}\"] [data-add-again=\"Claude\"]').hidden");

    [ChromiumFact]
    public async Task ChatGPTs_note_clears_when_Multiplex_sees_the_sign_in_before_ChatGPT_reports_it()
    {
        var chatGpt = new FakeChatGptSite()
            .On("GET", "/backend-api/ps/plugins/list", """{"plugins":[]}""")
            .On("POST", "/backend-api/aip/connectors/links/list_accessible", """{"links":[]}""")
            .On("POST", "/backend-api/aip/connectors/mcp/oauth_config", """{"oauth_config":{"type":"OAUTH"}}""")
            .On("POST", "/backend-api/aip/connectors/mcp", """{"connector":{"id":"asdk_app_new"}}""");
        var (host, browser, page) = await OpenHomeAsync(chatGpt);
        await using var _ = host;
        await using var __ = browser;
        var authorize = new Uri(new Uri(host.Get<Multiplex.Server.Auth.AuthenticatedEndpoints>().All.First().Resource), "/oauth/authorize?state=s").AbsoluteUri;
        chatGpt.On("POST", "/backend-api/aip/connectors/links/oauth", System.Text.Json.JsonSerializer.Serialize(new { redirect_url = authorize }));

        await page.ClickAsync($"a[data-chatgpt-slug=\"{Slug}\"]");
        await page.WaitForFunctionAsync($"() => document.querySelector('[data-chatgpt-status=\"{Slug}\"]').textContent.startsWith('Added.')",
            new WaitForFunctionOptions { Timeout = 15_000, PollingInterval = 200 });
        await ConnectedAgentsTests.GrantAsync(host, TestPeople.OwnerOf(), Slug, "ChatGPT", "https://chatgpt.com/oauth/client.json");

        // ChatGPT never says it is connected.
        await page.WaitForFunctionAsync($"() => document.querySelector('[data-chatgpt-status=\"{Slug}\"]').textContent === ''",
            new WaitForFunctionOptions { Timeout = 20_000, PollingInterval = 200 });
        Assert.Equal("Connected: ChatGPT", await ConnectionsAsync(page));
        Assert.True(await ConnectionsShownAsync(page));
    }

    [ChromiumFact]
    public async Task When_ChatGPT_refuses_the_click_falls_back_to_ChatGPTs_page_and_says_why()
    {
        var chatGpt = new FakeChatGptSite()
            .On("GET", "/backend-api/ps/plugins/list", """{"plugins":[]}""")
            .On("POST", "/backend-api/aip/connectors/links/list_accessible", """{"links":[]}""");
        var (host, browser, page) = await OpenHomeAsync(chatGpt);
        await using var _ = host;
        await using var __ = browser;
        // Ready now; ChatGPT starts refusing.
        chatGpt.On("GET", "/backend-api/ps/plugins/list", "<html>bot check</html>", HttpStatusCode.Forbidden, "text/html");

        var fallbackTab = browser.WaitForTargetAsync(t => t.Url.StartsWith("https://chatgpt.com/plugins", StringComparison.Ordinal),
            new WaitForOptions { Timeout = 15_000 });
        await page.ClickAsync($"a[data-chatgpt-slug=\"{Slug}\"]");
        await fallbackTab;

        // Polled on a timer: the new tab has the focus, and a background tab gets no animation frames.
        await page.WaitForFunctionAsync($"() => document.querySelector('[data-chatgpt-status=\"{Slug}\"]').textContent.includes('by hand')",
            new WaitForFunctionOptions { Timeout = 20_000, PollingInterval = 200 });
        Assert.Contains("bot check", await StatusAsync(page));
    }

    private static FakeChatGptSite ChatGptReportsConnected() => new FakeChatGptSite()
        .On("GET", "/backend-api/ps/plugins/list", """{"plugins":[{"connector_id":"asdk_app_1","release":{"display_name":"Amazon (Multiplex)"}}]}""")
        .On("POST", "/backend-api/aip/connectors/links/list_accessible", """{"links":[{"connector_id":"asdk_app_1","auth_status":"ACTIVE"}]}""");

    private static Task<string> ConnectionsAsync(IPage page) =>
        page.EvaluateExpressionAsync<string>($"document.querySelector('[data-service=\"{Slug}\"] [data-connections]').textContent");

    [ChromiumFact]
    public async Task ChatGPT_joins_a_row_that_already_lists_another_agent_in_order()
    {
        var (host, browser, page) = await OpenHomeAsync(ChatGptReportsConnected(),
            (h, owner) => ConnectedAgentsTests.GrantAsync(h, owner, Slug, "Claude", "https://claude.ai/oauth/mcp-oauth-client-metadata"));
        await using var _ = host;
        await using var __ = browser;

        Assert.Equal("Connected: ChatGPT, Claude", await ConnectionsAsync(page));
        Assert.Equal("", await StatusAsync(page));
    }

    [ChromiumFact]
    public async Task ChatGPT_already_on_the_row_from_its_Multiplex_sign_in_is_not_added_twice()
    {
        var (host, browser, page) = await OpenHomeAsync(ChatGptReportsConnected(),
            (h, owner) => ConnectedAgentsTests.GrantAsync(h, owner, Slug, "chatgpt", "https://chatgpt.com/oauth/client.json"));
        await using var _ = host;
        await using var __ = browser;

        Assert.Equal("true", await page.EvaluateExpressionAsync<string>("document.body.dataset.chatgptReady"));
        Assert.Equal("Connected: chatgpt", await ConnectionsAsync(page));
        Assert.Equal("", await StatusAsync(page));
    }

    private static Task<bool> ConnectionsShownAsync(IPage page) =>
        page.EvaluateExpressionAsync<bool>($"!document.querySelector('[data-service=\"{Slug}\"] [data-connections]').hidden");

    [ChromiumFact]
    public async Task A_row_ChatGPT_has_added_but_not_signed_in_shows_only_ChatGPTs_note()
    {
        // The owner's N56: no "Not added" beside "Added, not signed in yet".
        var chatGpt = new FakeChatGptSite()
            .On("GET", "/backend-api/ps/plugins/list", """{"plugins":[{"connector_id":"asdk_app_1","release":{"display_name":"Amazon (Multiplex)"}}]}""")
            .On("POST", "/backend-api/aip/connectors/links/list_accessible", """{"links":[]}""");
        var (host, browser, page) = await OpenHomeAsync(chatGpt);
        await using var _ = host;
        await using var __ = browser;

        Assert.Equal("Added, not signed in yet", await StatusAsync(page));
        Assert.False(await ConnectionsShownAsync(page));
    }

    [ChromiumFact]
    public async Task A_row_with_no_sign_in_and_no_ChatGPT_note_still_says_Not_added()
    {
        var chatGpt = new FakeChatGptSite()
            .On("GET", "/backend-api/ps/plugins/list", """{"plugins":[]}""")
            .On("POST", "/backend-api/aip/connectors/links/list_accessible", """{"links":[]}""");
        var (host, browser, page) = await OpenHomeAsync(chatGpt);
        await using var _ = host;
        await using var __ = browser;

        Assert.Equal("", await StatusAsync(page));
        Assert.True(await ConnectionsShownAsync(page));
        Assert.Equal("Not added", await ConnectionsAsync(page));
    }

    [ChromiumFact]
    public async Task When_ChatGPT_refuses_after_saying_added_the_row_shows_its_list_again()
    {
        var chatGpt = new FakeChatGptSite()
            .On("GET", "/backend-api/ps/plugins/list", """{"plugins":[{"connector_id":"asdk_app_1","release":{"display_name":"Amazon (Multiplex)"}}]}""")
            .On("POST", "/backend-api/aip/connectors/links/list_accessible", """{"links":[]}""");
        var (host, browser, page) = await OpenHomeAsync(chatGpt);
        await using var _ = host;
        await using var __ = browser;
        Assert.False(await ConnectionsShownAsync(page));
        chatGpt.On("GET", "/backend-api/ps/plugins/list", "<html>bot check</html>", HttpStatusCode.Forbidden, "text/html");

        var fallbackTab = browser.WaitForTargetAsync(t => t.Url.StartsWith("https://chatgpt.com/plugins", StringComparison.Ordinal),
            new WaitForOptions { Timeout = 15_000 });
        await page.ClickAsync($"a[data-chatgpt-slug=\"{Slug}\"]");
        await fallbackTab;
        await page.WaitForFunctionAsync($"() => document.querySelector('[data-chatgpt-status=\"{Slug}\"]').textContent.includes('by hand')",
            new WaitForFunctionOptions { Timeout = 15_000, PollingInterval = 200 });

        Assert.True(await ConnectionsShownAsync(page));
        Assert.Equal("Not added", await ConnectionsAsync(page));
    }

    private static Task<string> ClaudeButtonAsync(IPage page) =>
        page.EvaluateExpressionAsync<string>($"document.querySelector('[data-service=\"{Slug}\"] [data-agent=\"Claude\"]').textContent");

    [ChromiumFact]
    public async Task After_Add_to_Claude_the_row_changes_to_Connected_by_itself_when_the_sign_in_finishes()
    {
        var chatGpt = new FakeChatGptSite()
            .On("GET", "/backend-api/ps/plugins/list", """{"plugins":[]}""")
            .On("POST", "/backend-api/aip/connectors/links/list_accessible", """{"links":[]}""");
        var (host, browser, page) = await OpenHomeAsync(chatGpt);
        await using var _ = host;
        await using var __ = browser;
        Assert.Equal("Add to Claude", await ClaudeButtonAsync(page));
        Assert.True(await AddAgainHiddenAsync(page));

        await page.ClickAsync($"[data-service=\"{Slug}\"] [data-agent=\"Claude\"]");
        await page.WaitForFunctionAsync($"() => document.querySelector('[data-claude-status=\"{Slug}\"]').textContent.includes('click Continue')",
            new WaitForFunctionOptions { Timeout = 5_000, PollingInterval = 200 });
        await ConnectedAgentsTests.GrantAsync(host, TestPeople.OwnerOf(), Slug, "Claude", "https://claude.ai/oauth/mcp-oauth-client-metadata");

        await page.WaitForFunctionAsync($"() => document.querySelector('[data-service=\"{Slug}\"] [data-connections]').textContent === 'Connected: Claude'",
            new WaitForFunctionOptions { Timeout = 15_000, PollingInterval = 200 });
        Assert.Equal("Manage in Claude", await ClaudeButtonAsync(page));
        Assert.False(await AddAgainHiddenAsync(page));
        await page.WaitForFunctionAsync($"() => document.querySelector('[data-claude-status=\"{Slug}\"]').textContent === ''",
            new WaitForFunctionOptions { Timeout = 5_000, PollingInterval = 200 });
    }

    [ChromiumFact]
    public async Task A_row_that_must_sign_in_again_changes_back_to_Connected_by_itself()
    {
        const string client = "https://claude.ai/oauth/mcp-oauth-client-metadata";
        var chatGpt = new FakeChatGptSite()
            .On("GET", "/backend-api/ps/plugins/list", """{"plugins":[]}""")
            .On("POST", "/backend-api/aip/connectors/links/list_accessible", """{"links":[]}""");
        var (host, browser, page) = await OpenHomeAsync(chatGpt, (h, owner) => h.Get<IAuthStore>().WriteAsync(s =>
        {
            s.Connections[AgentConnectionRecord.KeyOf(owner, Slug, client)] = new AgentConnectionRecord(owner, Slug, client, TimeProvider.System.GetUtcNow(), "Claude");
            return StoreWrite.Changed(0);
        }, CancellationToken.None));
        await using var _ = host;
        await using var __ = browser;
        Assert.Equal("Reconnect in Claude", await ClaudeButtonAsync(page));

        await page.ClickAsync($"[data-service=\"{Slug}\"] [data-agent=\"Claude\"]");
        await page.WaitForFunctionAsync($"() => document.querySelector('[data-claude-status=\"{Slug}\"]').textContent.includes('connect it again')",
            new WaitForFunctionOptions { Timeout = 5_000, PollingInterval = 200 });
        await ConnectedAgentsTests.GrantAsync(host, TestPeople.OwnerOf(), Slug, "Claude", client);

        await page.WaitForFunctionAsync($"() => document.querySelector('[data-service=\"{Slug}\"] [data-connections]').textContent === 'Connected: Claude'",
            new WaitForFunctionOptions { Timeout = 15_000, PollingInterval = 200 });
        Assert.Equal("Manage in Claude", await ClaudeButtonAsync(page));
    }
}
