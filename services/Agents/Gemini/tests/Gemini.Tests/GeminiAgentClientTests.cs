using System.Net;
using System.Text.Json;
using Multiplex.Agents.Gemini;
using Multiplex.Sites.Google.Web;

namespace Multiplex.Agents.Gemini.Tests;

/// <summary>Gemini's custom-app calls against the recording's shapes (#316): what is sent, where the cookies go, and how each failure reads.</summary>
public sealed class GeminiAgentClientTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_796_873_942);
    private readonly FakeGemini _google = new();
    private readonly List<string> _steps = [];
    private readonly GeminiAgentClient _client;

    public GeminiAgentClientTests() => _client = Client(FakeGemini.Session);

    private GeminiAgentClient Client(GeminiSession session) =>
        new(new HttpClient(_google), new GeminiPageTokens(), new At(Now), session, (step, status) => _steps.Add($"{step} {status}"));

    private sealed class At(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly Uri Back = new(GeminiAgentClient.RedirectPrefix + FakeGemini.ServiceId + "?code=code-1&state=st-1");

    [Fact]
    public async Task An_app_is_linked_agreed_to_finished_saved_listed_and_deleted()
    {
        Assert.Empty(await _client.ListAppsAsync());
        var link = await _client.StartLinkAsync(FakeGemini.McpUrl);
        await _client.AgreeAsync(link);
        await _client.FinishLinkAsync(link, Back);
        var app = await _client.CreateAppAsync(link, "Amazon (Multiplex)");

        Assert.Equal(new GeminiApp("app-1", FakeGemini.McpUrl, "Amazon (Multiplex)", FakeGemini.ServiceId), app);
        Assert.Equal(app, Assert.Single(await _client.ListAppsAsync()));
        await _client.DeleteAppAsync(app.Id);
        Assert.Empty(await _client.ListAppsAsync());
        Assert.Equal(["page 200", "SFvMZb 200", "DGBTId 200", "StartLinkingSession 200", "notice 200", "DNLOOe 200", "redirect 302", "FinishOAuth 200",
            "zNDWgf 200", "wZoKRb 200", "SFvMZb 200", "CXdTEd 200", "SFvMZb 200"], _steps);
    }

    [Fact]
    public async Task The_link_is_started_as_Geminis_page_starts_it()
    {
        var link = await _client.StartLinkAsync(FakeGemini.McpUrl);

        Assert.Equal(FakeGemini.AuthorizeUrl, link.AuthorizeUrl);
        var returnUrl = "https://gemini.google.com/devmode?custom_mcp_action=auth_complete&mcp_url=https%3A%2F%2Fmx.example.test%2Famazon%2Fmcp&gal_service_id=" + FakeGemini.ServiceId;
        Assert.Equal($$"""[["user_bound_provider",2100854645,null,null,3],"{{FakeGemini.ServiceId}}",null,[1],["SCOPE_A","SCOPE_B"],"{{returnUrl}}",null,null,29,null,null,null,null,null,null,null,[null,[2]],[1796873942,450000000],["{{FakeGemini.McpUrl}}"]]""",
            _google.LinkingBody("StartLinkingSession").GetRawText());
        var sent = _google.Requests.Single(r => r.Url.AbsolutePath.EndsWith("/StartLinkingSession", StringComparison.Ordinal));
        Assert.Equal(GoogleCookies.Authorization(FakeGemini.Session.Cookie, GeminiAgentClient.WebOrigin, Now), sent.Headers["authorization"]);
        Assert.Equal("https://gemini.google.com", sent.Headers["origin"]);
        var rpc = _google.Requests.Single(r => r.Rpc == "DGBTId");
        Assert.Contains("at=page-at-token", rpc.Body);
        Assert.Contains("f.sid=-123456", rpc.Url.Query);
        Assert.Equal("1", rpc.Headers["x-same-domain"]);
    }

    [Fact]
    public async Task The_notice_is_read_as_Google_shows_it()
    {
        var notice = (await _client.StartLinkAsync(FakeGemini.McpUrl)).Notice;

        Assert.Equal([GeminiNoticeBlockKind.Title, GeminiNoticeBlockKind.Paragraph, GeminiNoticeBlockKind.Heading, GeminiNoticeBlockKind.Permission,
            GeminiNoticeBlockKind.Permission, GeminiNoticeBlockKind.Paragraph], notice.Blocks.Select(b => b.Kind));
        Assert.Equal("Link your Google Account and [Custom] Mx account", notice.Blocks[0].Text.Single().Text);
        Assert.Equal(["Trigger tools for you"], notice.Blocks[3].Details);
        Assert.Contains(notice.Blocks[5].Text, r => r is { Text: "Privacy Policy", Href: "https://policies.google.com/privacy" });
        Assert.Contains(notice.Blocks[5].Text, r => r is { Text: "Terms", Href: null }); // never a script link
    }

    [Fact]
    public async Task Agreeing_names_each_text_that_was_on_view_once()
    {
        await _client.AgreeAsync(await _client.StartLinkAsync(FakeGemini.McpUrl));

        Assert.Equal($$"""[[null,"key-1"],"{{FakeGemini.LinkToken}}",["consent-token-1=",["t1=","p1=","h1=","s1=","p2=","p3=","b1=","b2="],null,"[Custom] Mx",[["Execute server tools","Share data with [Custom] Mx"]],[]],1,[null,null,null,2,1,3]]""",
            _google.ArgumentsOf("DNLOOe").GetRawText());
        var sent = _google.Requests.Single(r => r.Rpc == "DNLOOe");
        Assert.Contains("at=notice-at-token", sent.Body);
        Assert.Contains("OSID=account-1", sent.Headers["cookie"]);
    }

    [Fact]
    public async Task Finishing_redeems_Googles_own_state_and_sends_the_code_no_cookie()
    {
        var link = await _client.StartLinkAsync(FakeGemini.McpUrl);

        await _client.FinishLinkAsync(link, Back);

        Assert.Equal($$"""[["user_bound_provider",2100854645,null,null,3],"{{FakeGemini.ServiceId}}",null,"redeemed-1","{{FakeGemini.LinkToken}}",[1796873942,450000000]]""",
            _google.LinkingBody("FinishOAuth").GetRawText());
        Assert.False(_google.Requests.Single(r => r.Url.Host == "oauth-redirect.googleusercontent.com").Headers.ContainsKey("cookie"));
    }

    [Fact]
    public async Task A_return_for_another_link_is_refused_before_any_call()
    {
        var link = await _client.StartLinkAsync(FakeGemini.McpUrl);
        var before = _google.Requests.Count;

        await Assert.ThrowsAsync<ArgumentException>(() => _client.FinishLinkAsync(link, new Uri(Back.AbsoluteUri.Replace("0123", "9999"))));

        Assert.Equal(before, _google.Requests.Count);
    }

    [Theory]
    [InlineData("https://chatgpt.com/connector_platform_oauth_redirect?code=c&state=s")]
    [InlineData("https://oauth-redirect.googleusercontent.com/r/some-other-project?code=c&state=s")]
    [InlineData("https://oauth-redirect.googleusercontent.com/r/user_bound_custom-mcp-0123456789abcdef01234567?code=c")]
    [InlineData("https://oauth-redirect.googleusercontent.com.example.test/r/user_bound_custom-mcp-0123456789abcdef01234567?state=s")]
    public void Another_return_address_is_not_Geminis(string url) => Assert.False(GeminiAgentClient.IsReturn(new Uri(url), out _, out _));

    [Fact]
    public async Task A_redirect_that_leaves_Gemini_does_not_finish_the_link()
    {
        var link = await _client.StartLinkAsync(FakeGemini.McpUrl);
        _google.Override = r => r.RequestUri!.Host.StartsWith("oauth-redirect", StringComparison.Ordinal) ? FakeGemini.Redirect("https://evil.example.test/#redirect_state=x") : null;

        var e = await Assert.ThrowsAsync<GeminiException>(() => _client.FinishLinkAsync(link, Back));

        Assert.Equal(GeminiFailure.Changed, e.Failure);
        Assert.DoesNotContain(_google.Requests, r => r.Url.AbsolutePath.EndsWith("/FinishOAuth", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_page_that_shows_no_account_is_a_signed_out_session()
    {
        _google.Override = r => r.RequestUri!.AbsolutePath == "/app" ? FakeGemini.Text("<html>Sign in</html>", "text/html") : null;

        Assert.Equal(GeminiFailure.SignedOut, (await Assert.ThrowsAsync<GeminiException>(() => _client.ListAppsAsync())).Failure);
    }

    [Theory]
    [InlineData("https://accounts.google.com/ServiceLogin?continue=x", GeminiFailure.SignedOut)]
    [InlineData("https://www.google.com/sorry/index?continue=x", GeminiFailure.Blocked)]
    [InlineData("https://gemini.google.com/elsewhere", GeminiFailure.Changed)]
    public async Task A_redirect_says_what_is_wrong_and_is_not_followed(string to, GeminiFailure expected)
    {
        _google.Override = _ => FakeGemini.Redirect(to);

        Assert.Equal(expected, (await Assert.ThrowsAsync<GeminiException>(() => _client.ListAppsAsync())).Failure);
        Assert.Single(_google.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, GeminiFailure.SignedOut)]
    [InlineData(HttpStatusCode.Forbidden, GeminiFailure.Refused)]
    [InlineData(HttpStatusCode.TooManyRequests, GeminiFailure.Blocked)]
    [InlineData(HttpStatusCode.BadGateway, GeminiFailure.Failed)]
    public async Task A_refused_call_says_why(HttpStatusCode status, GeminiFailure expected)
    {
        _google.Override = r => r.Method == HttpMethod.Post ? FakeGemini.Text("no", status: status) : null;

        Assert.Equal(expected, (await Assert.ThrowsAsync<GeminiException>(() => _client.ListAppsAsync())).Failure);
    }

    [Fact]
    public async Task An_error_frame_is_Gemini_refusing_and_the_page_is_read_again_next_time()
    {
        _google.Override = r => r.Method == HttpMethod.Post ? FakeGemini.Text(")]}'\n\n60\n[[\"wrb.fr\",\"SFvMZb\",null,null,null,[7],\"generic\"]]\n") : null;
        Assert.Equal(GeminiFailure.Refused, (await Assert.ThrowsAsync<GeminiException>(() => _client.ListAppsAsync())).Failure);
        _google.Override = null;

        await _client.ListAppsAsync();
        await _client.ListAppsAsync();

        Assert.Equal(2, _google.Requests.Count(r => r.Url.AbsolutePath == "/app")); // once more after the refusal, then kept
    }

    [Fact]
    public async Task A_notice_without_its_agree_button_is_not_shown_to_anyone()
    {
        _google.Override = r => r.RequestUri!.AbsolutePath.EndsWith("/usage/notice", StringComparison.Ordinal)
            ? FakeGemini.Text(FakeGemini.Notice.Replace("Agree and continue", "Next"), "text/html") : null;

        Assert.Equal(GeminiFailure.Changed, (await Assert.ThrowsAsync<GeminiException>(() => _client.StartLinkAsync(FakeGemini.McpUrl))).Failure);
    }

    [Fact]
    public void A_session_round_trips_and_prints_no_cookie()
    {
        var session = FakeGemini.Session with { CapturedAt = Now };

        Assert.Equal(session, GeminiSession.FromJson(session.ToJson()));
        Assert.DoesNotContain("sap-1", session.ToString());
        Assert.Null(GeminiSession.FromJson("""{"email":"a@example.com","cookie":"SID=only"}"""));
        Assert.Null(GeminiSession.FromJson("not json"));
    }

    [Fact]
    public async Task Printing_a_link_shows_none_of_its_tokens()
    {
        var link = await _client.StartLinkAsync(FakeGemini.McpUrl);

        Assert.DoesNotContain(FakeGemini.LinkToken, link.ToString());
        Assert.DoesNotContain("consent-token-1", link.Notice.ToString());
        Assert.Equal(link.AuthorizeUrl, JsonSerializer.Deserialize<GeminiLink>(JsonSerializer.Serialize(link))!.AuthorizeUrl);
    }
}
