using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Multiplex.Server.Mcp;
using Multiplex.Tests.Identity;

namespace Multiplex.Tests.Tools;

/// <summary>
/// The tools page (#410) runs any service's tools from a form built from each tool's schema, as the person signed in to
/// Multiplex, with that person's own site account; never another person's.
/// </summary>
public sealed class ToolsPageTests(ToolsTestApp app) : IClassFixture<ToolsTestApp>
{
    private sealed record Page(HttpClient Client, string Html, string Cookie);

    /// <summary>Signs <paramref name="email"/> in and opens <paramref name="path"/>, keeping the page's antiforgery cookie.</summary>
    private Task<Page> OpenAsync(string path, string email = TestPeople.Owner) => OpenAsync(app, path, email);

    private static async Task<Page> OpenAsync(ToolsTestApp host, string path, string email = TestPeople.Owner)
    {
        var (_, cookie) = await TestPeople.SignInAsync(host.Services, email);
        var client = host.Client().WithCookie(cookie);
        var response = await client.GetAsync(path);
        var html = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"GET {path}: {(int)response.StatusCode}\n{html}");
        var antiforgery = response.Headers.TryGetValues("Set-Cookie", out var set)
            ? set.Select(c => c.Split(';')[0]).Where(c => c.StartsWith(".AspNetCore.Antiforgery", StringComparison.Ordinal))
            : [];
        var all = string.Join("; ", new[] { cookie }.Concat(antiforgery));
        return new Page(client.WithCookie(all), html, all);
    }

    private static string Token(string html) =>
        WebUtility.HtmlDecode(Regex.Match(html, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value);

    private static async Task<string> PostAsync(Page page, string action, IEnumerable<KeyValuePair<string, string>> fields)
    {
        var form = new List<KeyValuePair<string, string>>(fields) { new("__RequestVerificationToken", Token(page.Html)) };
        var response = await page.Client.PostAsync(action, new FormUrlEncodedContent(form));
        var html = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"POST {action}: {(int)response.StatusCode}\n{html}");
        return html;
    }

    private static string RunAction(string slug, string tool) => $"/tools/{slug}?tool={tool}&handler=Run";

    /// <summary>The JSON a tool said back, from the page's result.</summary>
    private static JsonElement ResultJson(string html)
    {
        var text = Regex.Match(html, "(?s)<pre class=\"result-text\">(.*?)</pre>");
        Assert.True(text.Success, $"no result on the page:\n{html}");
        return JsonDocument.Parse(WebUtility.HtmlDecode(text.Groups[1].Value)).RootElement.Clone();
    }

    private static string Owner(string email = TestPeople.Owner) => TestPeople.OwnerOf(email);

    // ------------------------------------------------------------ sign-in

    [Fact]
    public async Task Opening_the_tools_page_without_a_web_sign_in_challenges_as_the_home_page_does()
    {
        using var microsoft = new MicrosoftTestApp();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/tools/echo");
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.7");

        var response = await microsoft.Client().SendAsync(request);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith(FakeMicrosoft.AuthorizationEndpoint, response.Headers.Location!.AbsoluteUri);
    }

    [Fact]
    public async Task Even_on_the_host_itself_the_tools_page_needs_a_person_because_a_tool_runs_as_one()
    {
        using var microsoft = new MicrosoftTestApp();

        var response = await microsoft.Client().GetAsync("/tools");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith(FakeMicrosoft.AuthorizationEndpoint, response.Headers.Location!.AbsoluteUri);
    }

    [Fact]
    public async Task The_home_page_links_to_the_tools_page()
    {
        var html = await app.Client().GetStringAsync("/");

        Assert.Matches("<a [^>]*href=\"/tools\"[^>]*>Tools</a>", html);
    }

    // ------------------------------------------------------------ what it lists

    [Fact]
    public async Task Lists_every_served_service()
    {
        var page = await OpenAsync("/tools");

        foreach (var service in app.Services.GetRequiredService<WebToolRunner>().Services)
        {
            Assert.Contains($"<li data-service=\"{service.Slug}\">", page.Html);
        }
        Assert.Contains("data-service=\"echo\"", page.Html);
        Assert.Contains("data-service=\"amazon\"", page.Html);
    }

    [Fact]
    public async Task Lists_a_services_tools_from_the_same_list_an_MCP_session_for_it_sees()
    {
        var page = await OpenAsync("/tools/echo");

        var shown = Regex.Matches(page.Html, "<li data-tool=\"([^\"]+)\">").Select(m => m.Groups[1].Value).ToList();
        var session = McpEndpointRouting.ToolsFor(app.Services.GetRequiredService<IOptions<McpServerOptions>>().Value.ToolCollection, "echo")
            .Select(t => t.ProtocolTool.Name).ToList();
        Assert.Equal(session.Order(), shown.Order());
        Assert.Equal(["echo_delete", "echo_ended", "echo_fail", "echo_session", "echo_shapes", "echo_whoami"], shown.Order());
        Assert.DoesNotContain("echo_open_whoami", page.Html);
    }

    [Fact]
    public async Task A_service_or_tool_that_is_not_served_is_not_found()
    {
        var (_, cookie) = await TestPeople.SignInAsync(app.Services);
        var client = app.Client().WithCookie(cookie);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/tools/nope")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/tools/echo?tool=echo_open_whoami")).StatusCode);
    }

    [Fact]
    public async Task Builds_the_form_from_the_tools_schema()
    {
        var page = await OpenAsync("/tools/echo?tool=echo_shapes");
        var html = page.Html;

        string Field(string name)
        {
            var field = Regex.Match(html, $"(?s)<div class=\"field\" data-field=\"{name}\" data-kind=\"([A-Za-z]+)\">(.*?)</div>");
            Assert.True(field.Success, $"no field {name}:\n{html}");
            return field.Groups[1].Value + "|" + field.Groups[2].Value;
        }

        Assert.Matches("(?s)^Text\\|.*<input type=\"text\" [^>]*name=\"arg.text\"[^>]*required", Field("text"));
        Assert.Contains("Some text.", Field("text"));
        Assert.Matches("(?s)^Integer\\|.*<input type=\"number\" step=\"1\"[^>]*name=\"arg.count\"", Field("count"));
        Assert.Matches("(?s)^Number\\|.*<input type=\"number\" step=\"any\"[^>]*name=\"arg.ratio\"", Field("ratio"));
        Assert.Matches("(?s)^Check\\|.*<input type=\"checkbox\"[^>]*name=\"arg.flag\"", Field("flag"));
        Assert.Matches("(?s)^Choice\\|.*<select [^>]*name=\"arg.shade\".*<option value=\"Red\">.*<option value=\"Blue\">", Field("shade"));
        Assert.Matches("(?s)^Choices\\|.*name=\"arg.shades\" value=\"Red\".*name=\"arg.shades\" value=\"Green\"", Field("shades"));
        Assert.Matches("(?s)^Lines\\|.*<textarea [^>]*name=\"arg.tags\"", Field("tags"));
        Assert.Matches("(?s)^YesNo\\|.*<select [^>]*name=\"arg.maybe\".*<option value=\"true\"", Field("maybe"));
        Assert.Matches("(?s)^Json\\|.*<textarea [^>]*name=\"arg.extra\"", Field("extra"));
    }

    [Fact]
    public async Task A_tool_with_a_confirm_step_does_not_ask_for_its_token()
    {
        var page = await OpenAsync("/tools/echo?tool=echo_delete");

        Assert.Contains("data-field=\"target\"", page.Html);
        Assert.DoesNotContain("arg.confirm_token", page.Html);
    }

    [Fact]
    public async Task Every_tool_of_every_served_service_opens_with_a_form()
    {
        // The page reads each tool's schema as it is, so a service that adds or changes a tool needs no change here;
        // this fails if a schema shape ever breaks the page.
        var runner = app.Services.GetRequiredService<WebToolRunner>();
        var (_, cookie) = await TestPeople.SignInAsync(app.Services);
        var client = app.Client().WithCookie(cookie);
        var opened = 0;

        foreach (var service in runner.Services)
        {
            foreach (var tool in runner.ToolsOf(service.Slug))
            {
                var response = await client.GetAsync($"/tools/{service.Slug}?tool={Uri.EscapeDataString(tool.Name)}");
                Assert.True(response.StatusCode == HttpStatusCode.OK, $"{service.Slug}/{tool.Name}: {(int)response.StatusCode}");
                Assert.Contains("<button type=\"submit\">Run</button>", await response.Content.ReadAsStringAsync());
                opened++;
            }
        }
        Assert.True(opened > 20, $"only {opened} tools opened");
    }

    // ------------------------------------------------------------ running

    [Fact]
    public async Task A_run_uses_the_signed_in_persons_own_account()
    {
        await app.AddAccountAsync(Owner(), "owner-acct");
        var page = await OpenAsync("/tools/echo?tool=echo_whoami");
        Assert.Contains("data-account=\"owner-acct\"", page.Html);

        var html = await PostAsync(page, RunAction("echo", "echo_whoami"), [new("arg.note", "hello")]);

        var said = ResultJson(html);
        Assert.Equal(Owner(), said.GetProperty("caller").GetProperty("owner").GetString());
        Assert.Equal("echo", said.GetProperty("caller").GetProperty("site").GetString());
        Assert.Equal("owner-acct", said.GetProperty("caller").GetProperty("account").GetString());
        Assert.Equal("hello", said.GetProperty("note").GetString());
    }

    [Fact]
    public async Task A_run_reads_every_kind_of_field_into_the_tools_arguments()
    {
        await app.AddAccountAsync(Owner(), "owner-acct");
        var page = await OpenAsync("/tools/echo?tool=echo_shapes");

        var html = await PostAsync(page, RunAction("echo", "echo_shapes"),
        [
            new("arg.text", "hi there"), new("arg.count", "3"), new("arg.ratio", "0.5"), new("arg.flag", "true"),
            new("arg.shade", "Green"), new("arg.shades", "Red"), new("arg.shades", "Blue"), new("arg.tags", "one\ntwo\n"),
            new("arg.maybe", "false"), new("arg.extra", "{\"a\": 1}"),
        ]);

        var said = ResultJson(html);
        Assert.Equal("hi there", said.GetProperty("text").GetString());
        Assert.Equal(3, said.GetProperty("count").GetInt32());
        Assert.Equal(0.5, said.GetProperty("ratio").GetDouble());
        Assert.True(said.GetProperty("flag").GetBoolean());
        Assert.Equal("Green", said.GetProperty("shade").GetString());
        Assert.Equal(["Red", "Blue"], said.GetProperty("shades").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["one", "two"], said.GetProperty("tags").EnumerateArray().Select(e => e.GetString()));
        Assert.False(said.GetProperty("maybe").GetBoolean());
        Assert.Equal(1, said.GetProperty("extra").GetProperty("a").GetInt32());
    }

    [Fact]
    public async Task A_form_missing_a_required_value_runs_nothing_and_says_what_is_missing()
    {
        var page = await OpenAsync("/tools/echo?tool=echo_whoami");

        var html = await PostAsync(page, RunAction("echo", "echo_whoami"), [new("arg.note", "  ")]);

        Assert.Contains("Fill in note.", html);
        Assert.DoesNotContain("data-result", html);
    }

    [Fact]
    public async Task Without_an_account_for_the_service_the_page_asks_to_sign_in_to_it_first_and_runs_nothing()
    {
        // Friend has no echo account; the owner's account is never borrowed. An app of its own, so no other test has
        // given Friend one.
        using var fresh = new ToolsTestApp();
        await fresh.AddAccountAsync(Owner(), "owner-acct");
        var page = await OpenAsync(fresh, "/tools/echo?tool=echo_whoami", TestPeople.Friend);
        Assert.Contains("data-signin-needed=\"echo\"", page.Html);
        Assert.Contains("Sign in to Echo first", page.Html);

        var html = await PostAsync(page, RunAction("echo", "echo_whoami"), [new("arg.note", "x")]);

        Assert.Contains("data-signin-needed=\"echo\"", html);
        Assert.DoesNotContain("data-result", html);
        Assert.DoesNotContain("owner-acct", html);
    }

    [Fact]
    public async Task A_run_never_uses_another_persons_account_whatever_the_form_says()
    {
        await app.AddAccountAsync(Owner(TestPeople.Friend), "friend-acct");
        await app.AddAccountAsync(Owner(), "owner-acct");
        var page = await OpenAsync("/tools/echo?tool=echo_whoami");

        var html = await PostAsync(page, RunAction("echo", "echo_whoami"),
        [
            new("arg.note", "x"), new("owner", Owner(TestPeople.Friend)), new("account", "friend-acct"),
            new("arg.owner", Owner(TestPeople.Friend)), new("arg.account", "friend-acct"),
        ]);

        var caller = ResultJson(html).GetProperty("caller");
        Assert.Equal(Owner(), caller.GetProperty("owner").GetString());
        Assert.Equal("owner-acct", caller.GetProperty("account").GetString());
    }

    [Fact]
    public async Task A_service_that_uses_no_site_account_runs_as_the_person_with_none()
    {
        var page = await OpenAsync("/tools/echo-open?tool=echo_open_whoami");
        Assert.DoesNotContain("data-signin-needed", page.Html);

        var said = ResultJson(await PostAsync(page, RunAction("echo-open", "echo_open_whoami"), []));

        Assert.Equal(Owner(), said.GetProperty("owner").GetString());
        Assert.Equal(JsonValueKind.Null, said.GetProperty("account").ValueKind);
    }

    [Fact]
    public async Task A_post_without_the_antiforgery_token_is_refused()
    {
        await app.AddAccountAsync(Owner(), "owner-acct");
        var page = await OpenAsync("/tools/echo?tool=echo_whoami");

        var response = await page.Client.PostAsync(RunAction("echo", "echo_whoami"),
            new FormUrlEncodedContent([new KeyValuePair<string, string>("arg.note", "x")]));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // ------------------------------------------------------------ confirm

    private static (string Arguments, string Token) ConfirmForm(string html)
    {
        var form = Regex.Match(html, "(?s)<form method=\"post\" action=\"([^\"]*handler=Confirm)\"[^>]*class=\"confirm\">(.*?)</form>");
        Assert.True(form.Success, $"no Confirm on the page:\n{html}");
        string Hidden(string name) => WebUtility.HtmlDecode(Regex.Match(form.Groups[2].Value, $"name=\"{name}\" value=\"([^\"]*)\"").Groups[1].Value);
        return (Hidden("arguments"), Hidden("confirm_token"));
    }

    [Fact]
    public async Task A_result_with_a_confirm_token_shows_Confirm_which_runs_again_with_the_same_arguments_and_the_token()
    {
        await app.AddAccountAsync(Owner(), "owner-acct");
        var page = await OpenAsync("/tools/echo?tool=echo_delete");

        var preview = await PostAsync(page, RunAction("echo", "echo_delete"), [new("arg.target", "trip-7")]);
        Assert.Contains("Would delete trip-7.", preview);
        Assert.Contains("Nothing has changed yet.", preview);
        var (arguments, token) = ConfirmForm(preview);
        Assert.Equal("trip-7", JsonDocument.Parse(arguments).RootElement.GetProperty("target").GetString());
        Assert.False(string.IsNullOrEmpty(token));

        var done = await PostAsync(page with { Html = preview }, "/tools/echo?tool=echo_delete&handler=Confirm",
            [new("arguments", arguments), new("confirm_token", token)]);

        Assert.Contains("Deleted trip-7 for owner-acct.", done);
        Assert.Matches("name=\"arg.target\" value=\"trip-7\"", done);
        Assert.Contains("data-result=\"ok\"", done);
        Assert.DoesNotContain("class=\"confirm\"", done);
    }

    [Fact]
    public async Task A_confirm_token_does_not_work_for_other_arguments()
    {
        await app.AddAccountAsync(Owner(), "owner-acct");
        var page = await OpenAsync("/tools/echo?tool=echo_delete");
        var preview = await PostAsync(page, RunAction("echo", "echo_delete"), [new("arg.target", "trip-7")]);
        var (_, token) = ConfirmForm(preview);

        var refused = await PostAsync(page with { Html = preview }, "/tools/echo?tool=echo_delete&handler=Confirm",
            [new("arguments", "{\"target\":\"trip-8\"}"), new("confirm_token", token)]);

        Assert.Contains("data-result=\"error\"", refused);
        Assert.DoesNotContain("Deleted", refused);
    }
}
