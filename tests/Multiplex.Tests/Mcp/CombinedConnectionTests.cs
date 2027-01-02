using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Multiplex.Secrets;
using Multiplex.Server.Auth;
using Multiplex.Server.Mcp;
using Multiplex.Server.SignIn;
using Multiplex.Server.Sites;
using Multiplex.Tests.Auth;
using Multiplex.Tests.Identity;
using Multiplex.Tests.Services.TripIt;
using Multiplex.Tests.Tools;

namespace Multiplex.Tests.Mcp;

/// <summary>
/// One connection that holds every service (#580), driven as an agent would: added through the real OAuth endpoints, then
/// called over MCP. Each tool must run exactly as on its service's own connection, for the calling person only.
/// </summary>
public sealed class CombinedConnectionTests : IDisposable
{
    private const string Path = "/all/mcp";
    private const string Resource = AuthTestApp.BaseUrl + Path;

    private static readonly string s_owner = TestPeople.OwnerOf();
    private static readonly string s_friend = TestPeople.OwnerOf(TestPeople.Friend);

    private readonly ToolsTestApp _app = new();

    public void Dispose() => _app.Dispose();

    private CombinedConnection Combined => _app.Services.GetRequiredService<CombinedConnection>();

    /// <summary>Connects an agent to the combined connection for a person: a grant that names no site account.</summary>
    private async Task<McpTestClient> ConnectAsync(string person = TestPeople.Owner) => Client((await TokensAsync(person)).AccessToken, Path);

    private async Task<OAuthDriver.Tokens> TokensAsync(string person = TestPeople.Owner)
    {
        var driver = new OAuthDriver(_app, person);
        var clientId = await driver.RegisterAsync();
        var pkce = OAuthDriver.NewPkce();
        var code = await driver.CodeAsync(OAuthDriver.AuthorizeParameters(clientId, pkce, resource: Resource), account: null, "all");
        var exchange = OAuthDriver.CodeExchange(clientId, code, pkce);
        exchange["resource"] = Resource;
        var (status, body, _) = await driver.TokenAsync(exchange);
        Assert.Equal(HttpStatusCode.OK, status);
        return new OAuthDriver.Tokens(clientId, body.GetProperty("access_token").GetString()!, body.GetProperty("refresh_token").GetString()!);
    }

    private McpTestClient Client(string token, string path) => new(_app.Client(), () => Task.FromResult(token), path);

    private static async Task<HashSet<string>> ToolsAsync(McpTestClient agent) =>
        [.. (await agent.ListToolsAsync()).Select(t => t.GetProperty("name").GetString()!)];

    private static async Task<JsonElement> JsonAsync(McpTestClient agent, string tool, object? arguments = null)
    {
        var (isError, text) = await agent.CallAsync(tool, arguments);
        Assert.False(isError, text);
        return JsonDocument.Parse(text).RootElement;
    }

    // ------------------------------------------------------------ which tools

    [Fact]
    public async Task Untouched_it_lists_the_services_that_can_work_without_a_sign_in()
    {
        var tools = await ToolsAsync(await ConnectAsync());

        Assert.Contains("echo_open_whoami", tools);
        Assert.Contains("amazon_search", tools);
        Assert.Contains("search_flights", tools);
        Assert.DoesNotContain("echo_whoami", tools);
        Assert.DoesNotContain("tripit_list_trips", tools);
    }

    [Fact]
    public async Task Signing_in_to_a_site_adds_its_services_tools()
    {
        var agent = await ConnectAsync();
        await _app.AddAccountAsync(s_owner, "acct-1");

        Assert.Contains("echo_whoami", await ToolsAsync(agent));
    }

    [Fact]
    public async Task Another_persons_sign_in_and_switches_change_nothing()
    {
        await _app.AddAccountAsync(s_friend, "friend-1");
        await Combined.SwitchAsync(s_friend, "amazon", false, CancellationToken.None);

        var tools = await ToolsAsync(await ConnectAsync());

        Assert.DoesNotContain("echo_whoami", tools);
        Assert.Contains("amazon_search", tools);
        Assert.DoesNotContain("amazon_search", await ToolsAsync(await ConnectAsync(TestPeople.Friend)));
    }

    [Fact]
    public async Task A_service_turned_off_leaves_the_list_and_its_tools_do_not_run()
    {
        await _app.AddAccountAsync(s_owner, "acct-1");
        var agent = await ConnectAsync();
        await Combined.SwitchAsync(s_owner, ToolsTestApp.Slug, false, CancellationToken.None);

        Assert.DoesNotContain("echo_ended", await ToolsAsync(agent));
        // An agent with an old list still calls it.
        var (isError, text) = await agent.CallAsync("echo_ended");

        Assert.True(isError);
        Assert.Contains("Echo is turned off", text);
        Assert.Contains($"{AuthTestApp.BaseUrl}/#service-echo", text);
        Assert.Single(await _app.Services.GetRequiredService<SiteAccountIndex>().ListAsync(s_owner, ToolsTestApp.Slug, CancellationToken.None));
    }

    [Fact]
    public async Task It_tells_the_agent_which_services_it_holds_and_where_to_change_them()
    {
        var hello = await (await ConnectAsync()).InitializeAsync();

        Assert.Equal("All Services (Beta)", hello.GetProperty("serverInfo").GetProperty("title").GetString());
        var instructions = hello.GetProperty("instructions").GetString();
        Assert.Contains("Amazon", instructions);
        Assert.DoesNotContain("TripIt", instructions);
        Assert.Contains($"{AuthTestApp.BaseUrl}/", instructions);
    }

    // ------------------------------------------------------------ whom a tool runs for

    [Fact]
    public async Task A_tool_runs_as_the_callers_own_account_on_its_own_service()
    {
        await _app.AddAccountAsync(s_owner, "acct-1");
        await _app.AddAccountAsync(s_friend, "friend-1");
        var agent = await ConnectAsync();

        var caller = (await JsonAsync(agent, "echo_whoami", new { note = "hi" })).GetProperty("caller");

        Assert.Equal((s_owner, "echo", "acct-1"),
            (caller.GetProperty("owner").GetString(), caller.GetProperty("site").GetString(), caller.GetProperty("account").GetString()));
    }

    [Fact]
    public async Task A_service_that_uses_no_site_account_is_given_none()
    {
        await _app.AddAccountAsync(s_owner, "acct-1");

        var caller = await JsonAsync(await ConnectAsync(), "echo_open_whoami");

        Assert.Equal(s_owner, caller.GetProperty("owner").GetString());
        Assert.Equal(JsonValueKind.Null, caller.GetProperty("account").ValueKind);
    }

    [Fact]
    public async Task Calls_at_the_same_time_each_keep_their_own_person_and_account()
    {
        await _app.AddAccountAsync(s_owner, "acct-1");
        await _app.AddAccountAsync(s_friend, "friend-1");
        var (mine, theirs) = (await ConnectAsync(), await ConnectAsync(TestPeople.Friend));

        var results = await Task.WhenAll(Enumerable.Range(0, 40).Select(async i =>
        {
            var friend = i % 2 == 1;
            var answer = await JsonAsync(friend ? theirs : mine, "echo_whoami", new { note = $"{i}" });
            return (Expected: friend ? "friend-1" : "acct-1", Actual: answer.GetProperty("caller").GetProperty("account").GetString());
        }));

        Assert.All(results, r => Assert.Equal(r.Expected, r.Actual));
    }

    [Fact]
    public async Task With_several_accounts_it_acts_on_none_until_the_person_chooses()
    {
        await _app.AddAccountAsync(s_owner, "acct-1");
        await _app.AddAccountAsync(s_owner, "acct-2");
        var agent = await ConnectAsync();

        var (isError, text) = await agent.CallAsync("echo_whoami", new { note = "" });
        Assert.True(isError);
        Assert.Contains("cannot tell which Echo account", text);
        Assert.Contains($"{AuthTestApp.BaseUrl}/connect/echo?p=direct", text);

        await ChooseAsync("acct-1");
        Assert.Equal("acct-1", await AccountUsedAsync(agent));
    }

    [Fact]
    public async Task A_chosen_account_that_is_signed_out_is_never_replaced_by_another()
    {
        await _app.AddAccountAsync(s_owner, "acct-1");
        await _app.AddAccountAsync(s_owner, "acct-2");
        await ChooseAsync("acct-1");
        var agent = await ConnectAsync();
        await _app.Services.GetRequiredService<SiteAccountIndex>().RemoveAsync(s_owner, ToolsTestApp.Slug, "acct-1", CancellationToken.None);

        var (isError, text) = await agent.CallAsync("echo_whoami", new { note = "" });

        Assert.True(isError);
        Assert.Contains("/connect/echo?p=direct", text);
    }

    private Task ChooseAsync(string accountId) => _app.Services.GetRequiredService<PersonSiteAccounts>()
        .ChooseAsync(s_owner, new SiteAccount(ToolsTestApp.Slug, accountId, [], ""), CancellationToken.None);

    private static async Task<string?> AccountUsedAsync(McpTestClient agent) =>
        (await JsonAsync(agent, "echo_whoami", new { note = "" })).GetProperty("caller").GetProperty("account").GetString();

    // ------------------------------------------------------------ the site ends the sign-in

    [Fact]
    public async Task When_a_site_ends_the_sign_in_the_connection_stays_and_works_again_after_one_sign_in()
    {
        await _app.AddAccountAsync(s_owner, "acct-1");
        await ChooseAsync("acct-1");
        var agent = await ConnectAsync();
        var single = Client((await new OAuthDriver(_app).ConnectAsync(resource: $"{AuthTestApp.BaseUrl}/echo/mcp", slug: "echo")).AccessToken, "/echo/mcp");

        var (isError, text) = await agent.CallAsync("echo_ended");

        Assert.True(isError);
        Assert.Contains($"They sign in at {AuthTestApp.BaseUrl}/connect/echo?p=direct", text);
        Assert.DoesNotContain("Reconnect the Echo connector", text);
        // The service's own connection is revoked, as before; the combined one is not, and still lists the service.
        Assert.Equal(HttpStatusCode.Unauthorized, (await single.SendAsync("tools/list")).Status);
        Assert.Contains("echo_whoami", await ToolsAsync(agent));
        Assert.Contains("needs the person to sign in", (await agent.CallAsync("echo_whoami", new { note = "" })).Text);

        await _app.AddAccountAsync(s_owner, "acct-1");
        Assert.Equal("acct-1", await AccountUsedAsync(agent));
    }

    [Fact]
    public async Task A_tools_own_failure_is_passed_on_as_it_is()
    {
        await _app.AddAccountAsync(s_owner, "acct-1");
        await _app.Services.GetRequiredService<SiteSessionStore>().SetAsync(s_owner, ToolsTestApp.Slug, "acct-1", "my-session", CancellationToken.None);

        var (isError, text) = await (await ConnectAsync()).CallAsync("echo_fail");

        Assert.True(isError);
        Assert.DoesNotContain("sign in", text);
    }

    [Fact]
    public async Task A_call_that_fails_because_the_stored_session_is_gone_says_where_to_sign_in()
    {
        // Listed, but with no session, e.g. one deleted from the person's Bitwarden project.
        await _app.AddAccountAsync(s_owner, "acct-1");

        var (isError, text) = await (await ConnectAsync()).CallAsync("echo_fail");

        Assert.True(isError);
        Assert.Contains($"They sign in at {AuthTestApp.BaseUrl}/connect/echo?p=direct", text);
    }

    // ------------------------------------------------------------ with and without Bitwarden

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_tool_reads_the_persons_session_from_the_server_or_from_their_Bitwarden(bool inBitwarden)
    {
        var access = new BitwardenAccess("0.token.secret:key", Guid.NewGuid());
        await _app.AddAccountAsync(s_owner, "acct-1");
        await _app.Services.GetRequiredService<SiteSessionStore>().SetAsync(s_owner, ToolsTestApp.Slug, "acct-1", "my-session", CancellationToken.None);
        if (inBitwarden) await _app.Services.GetRequiredService<BitwardenLinking>().LinkAsync(s_owner, access, CancellationToken.None);

        var (isError, text) = await (await ConnectAsync()).CallAsync("echo_session");

        Assert.False(isError, text);
        Assert.Equal("my-session", text);
        Assert.Equal(inBitwarden ? "my-session" : null,
            await _app.Vaults.For(access).GetAsync(SecretKeys.Session(ToolsTestApp.Slug, "acct-1"), CancellationToken.None));
    }

    // ------------------------------------------------------------ who gets in

    [Fact]
    public async Task It_needs_a_token_even_from_the_host_itself()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await new McpTestClient(_app.Client(), null, Path).SendAsync("tools/list")).Status);
    }

    [Fact]
    public async Task A_token_for_one_service_does_not_open_it_and_its_token_opens_no_service()
    {
        await _app.AddAccountAsync(s_owner, "acct-1");
        var single = await new OAuthDriver(_app).ConnectAsync(resource: $"{AuthTestApp.BaseUrl}/echo/mcp", slug: "echo");
        var all = await TokensAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(single.AccessToken, Path).SendAsync("tools/list")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(all.AccessToken, "/echo/mcp").SendAsync("tools/list")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(all.AccessToken, "/echo-open/mcp").SendAsync("tools/list")).Status);
    }

    [Fact]
    public async Task The_consent_page_says_it_covers_every_service_that_is_on()
    {
        var driver = new OAuthDriver(_app);
        var clientId = await driver.RegisterAsync();
        var pending = await driver.StartAsync(OAuthDriver.AuthorizeParameters(clientId, OAuthDriver.NewPkce(), resource: Resource), "all");

        var html = await driver.Http.GetStringAsync($"/connect/all?p={pending}");

        Assert.Contains("every service you have on, now or later", html);
        Assert.Contains("<strong>Amazon</strong>", html);
        Assert.DoesNotContain("<strong>TripIt</strong>", html);
        // A Beta service that is on warns here too, as on its own consent page (#172).
        Assert.Contains("Filing a reimbursement request has not yet been tried", html);
    }

    // ------------------------------------------------------------ the home page

    private static string Row(string html, string slug) => Regex.Match(html, $"(?s)<li data-service=\"{slug}\">(.*?)</li>").Groups[1].Value;

    private static string Switch(string html, string slug) => Regex.Match(Row(html, slug), "aria-checked=\"(true|false)\"").Groups[1].Value;

    /// <summary>The antiforgery field of a Razor page's form.</summary>
    private static (string, string) Token(string html) => ("__RequestVerificationToken",
        WebUtility.HtmlDecode(Regex.Match(html, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value));

    [Fact]
    public async Task The_home_page_shows_it_first_and_switches_each_service()
    {
        var browser = new SignIn.ConnectClient(_app);
        await browser.SignInAsync();

        var (_, html) = await browser.GetAsync("/");
        Assert.Equal("all", Regex.Match(html, "<li data-service=\"([^\"]+)\"").Groups[1].Value);
        Assert.DoesNotContain("role=\"switch\"", Row(html, "all"));
        Assert.Equal(("true", "false"), (Switch(html, "amazon"), Switch(html, "echo")));
        Assert.Contains("href=\"/connect/echo?p=direct\"", Row(html, "echo"));

        var (switched, _) = await browser.PostAsync("/?handler=Switch", "", Token(html), ("slug", "amazon"), ("on", "false"));

        Assert.Equal("/#service-amazon", switched.Headers.Location!.OriginalString);
        Assert.Equal("false", Switch((await browser.GetAsync("/")).Html, "amazon"));
        Assert.DoesNotContain("amazon_search", await ToolsAsync(await ConnectAsync()));
    }

    [Fact]
    public async Task A_switch_needs_the_pages_token_a_person_and_a_real_service()
    {
        var browser = new SignIn.ConnectClient(_app);
        await browser.SignInAsync();
        var (_, html) = await browser.GetAsync("/");

        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsync("/?handler=Switch", "", ("slug", "amazon"), ("on", "false"))).Response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.PostAsync("/?handler=Switch", "", Token(html), ("slug", "nope"), ("on", "false"))).Response.StatusCode);

        var nobody = new SignIn.ConnectClient(_app);
        var (_, open) = await nobody.GetAsync("/");
        Assert.DoesNotContain("role=\"switch\"", open);
        Assert.Equal(HttpStatusCode.Unauthorized, (await nobody.PostAsync("/?handler=Switch", "", Token(open), ("slug", "amazon"), ("on", "false"))).Response.StatusCode);
    }

    [Fact]
    public async Task The_home_page_shows_the_agent_on_the_combined_row_once_it_calls()
    {
        await _app.AddAccountAsync(s_owner, "acct-1");
        await AccountUsedAsync(await ConnectAsync());

        var html = await (await _app.SignedInClientAsync()).GetStringAsync("/");

        Assert.Contains("Connected: Claude (working, last used just now)", Row(html, "all"));
        Assert.Contains("Not added", Row(html, "echo"));
        Assert.Contains("<strong>Echo Account</strong>", Row(html, "echo"));
    }

    [Fact]
    public async Task Choices_survive_a_restart()
    {
        var data = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "multiplex-tests", Guid.NewGuid().ToString("N"));
        using (var first = new FileStoreAuthTestApp(data))
            await first.Services.GetRequiredService<CombinedConnection>().SwitchAsync(s_owner, "amazon", false, CancellationToken.None);

        using var second = new FileStoreAuthTestApp(data);
        var services = await second.Services.GetRequiredService<CombinedConnection>().ServicesAsync(s_owner, CancellationToken.None);

        Assert.False(services.Single(s => s.Service.Slug == "amazon").On);
    }
}
