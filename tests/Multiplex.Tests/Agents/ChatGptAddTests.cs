using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Multiplex.Agents.ChatGpt;
using Multiplex.Secrets;
using Multiplex.Server.Auth.Store;
using Multiplex.Server.SignIn;
using Multiplex.Tests.Identity;
using Multiplex.Tests.SignIn;
using Multiplex.Web.Agents;

namespace Multiplex.Tests.Agents;

/// <summary>
/// "Add to ChatGPT" done for the person (#316): with their ChatGPT sign-in stored, the home page's button creates the
/// "&lt;Service&gt; (Multiplex)" connector with its icon and returns its sign-in address; every failure answers with a
/// fallback the page acts on. ChatGPT itself is faked: the calls and their shapes are the recording's.
/// </summary>
public sealed class ChatGptAddTests : IAsyncDisposable
{
    private const string Slug = "amazon";
    private const string Name = "Amazon (Multiplex)";
    private readonly FakeChatGptSite _chatGpt = new();
    private readonly BitwardenStoreTests.FakeVaults _vaults = new();
    private readonly SignInTestHost _host;

    public ChatGptAddTests()
    {
        _host = new SignInTestHost(new SignInTestOptions
        {
            Services = services =>
            {
                services.AddHttpClient(ChatGptConnectorEndpoints.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _chatGpt);
                services.Replace(ServiceDescriptor.Singleton<ISecretVaultFactory>(_vaults));
            },
        });
    }

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private async Task<ConnectClient> SignedInAsync(string email = TestPeople.Owner, bool withChatGpt = true)
    {
        var client = _host.NewClient();
        var person = await client.SignInAsync(email);
        if (withChatGpt)
            await _host.Get<ChatGptSessions>().SetAsync(person.Owner, new ChatGptSession("token-abc", "acct", "device", null), CancellationToken.None);
        return client;
    }

    /// <summary>Presses Add to ChatGPT the way the page script does: a POST with the home page's antiforgery token.</summary>
    private static async Task<(HttpStatusCode Status, JsonElement Body)> AddAsync(ConnectClient client, string slug = Slug, bool withToken = true)
    {
        var (_, home) = await client.GetAsync("/");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ChatGptConnectorEndpoints.Base}/{slug}");
        if (withToken) request.Headers.Add("RequestVerificationToken", TokenOf(home));
        var response = await client.Http.SendAsync(request);
        return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone());
    }

    private static string PluginListWith(string connectorId) =>
        JsonSerializer.Serialize(new { plugins = new[] { new { connector_id = connectorId, release = new { display_name = Name } } } });

    /// <summary>The page's antiforgery token, whatever order Razor writes the input's attributes in.</summary>
    private static string TokenOf(string html) => WebUtility.HtmlDecode(
        System.Text.RegularExpressions.Regex.Match(html, "<input[^>]*name=\"__RequestVerificationToken\"[^>]*>").Value is var input
        && System.Text.RegularExpressions.Regex.Match(input, "value=\"([^\"]+)\"") is { Success: true } m
            ? m.Groups[1].Value
            : throw new InvalidOperationException("no antiforgery token on the page"));

    /// <summary>Posts the connect page's form, with its token.</summary>
    private static async Task<(HttpResponseMessage Response, string Html)> PostFormAsync(ConnectClient client, string path, string page, params (string Name, string Value)[] fields)
    {
        var values = fields.Select(f => new KeyValuePair<string, string>(f.Name, f.Value)).Append(new("__RequestVerificationToken", TokenOf(page)));
        var response = await client.Http.PostAsync(path, new FormUrlEncodedContent(values));
        return (response, await response.Content.ReadAsStringAsync());
    }

    /// <summary>A sign-in address on this Multiplex's own host, as a real MCP server's authorize page is.</summary>
    private string AuthorizeUrl(string query = "") =>
        new Uri(new Uri(_host.Get<Multiplex.Server.Auth.AuthenticatedEndpoints>().All.First().Resource), "/oauth/authorize" + query).AbsoluteUri;

    private void NoConnectorsYet() => _chatGpt
        .On("GET", "/backend-api/ps/plugins/list", """{"plugins":[]}""")
        .On("POST", "/backend-api/aip/connectors/links/list_accessible", """{"links":[]}""");

    [Fact]
    public async Task Adds_the_service_named_with_Multiplex_with_its_icon_and_returns_its_sign_in_address()
    {
        NoConnectorsYet();
        _chatGpt
            .On("POST", "/backend-api/aip/connectors/mcp/oauth_config", """{"oauth_config":{"type":"OAUTH"}}""")
            .On("POST", "/backend-api/aip/connectors/mcp", """{"connector":{"id":"asdk_app_new"}}""")
            .On("POST", "/backend-api/aip/connectors/links/oauth", JsonSerializer.Serialize(new { redirect_url = AuthorizeUrl("?state=s") }));
        var client = await SignedInAsync();

        var (status, body) = await AddAsync(client);

        Assert.True(status == HttpStatusCode.OK, $"{status}: {body}; asked for {AuthorizeUrl()}");
        Assert.Equal(AuthorizeUrl("?state=s"), body.GetProperty("authorizeUrl").GetString());
        var create = _chatGpt.BodyOf("POST", "/backend-api/aip/connectors/mcp");
        Assert.Equal(Name, create.GetProperty("name").GetString());
        Assert.EndsWith($"/{Slug}/mcp", create.GetProperty("mcp_url").GetString());
        var icon = await File.ReadAllBytesAsync(Path.Combine(_host.Get<IWebHostEnvironment>().WebRootPath, "icons", $"{Slug}.png"));
        Assert.Equal("data:image/png;base64," + Convert.ToBase64String(icon), create.GetProperty("logo_url").GetString());
        Assert.Equal("asdk_app_new", _chatGpt.BodyOf("POST", "/backend-api/aip/connectors/links/oauth").GetProperty("connector_id").GetString());
        Assert.All(_chatGpt.Requests, r => Assert.Equal("Bearer token-abc", r.Authorization));
    }

    [Fact]
    public async Task A_connector_ChatGPT_calls_connected_is_signed_in_again_when_its_sign_in_here_has_ended()
    {
        // ChatGPT reports a connector as connected until it next calls it; Multiplex knows its sign-in is over (#506).
        _chatGpt
            .On("GET", "/backend-api/ps/plugins/list", PluginListWith("asdk_app_1"))
            .On("POST", "/backend-api/aip/connectors/links/list_accessible", """{"links":[{"connector_id":"asdk_app_1","auth_status":"ACTIVE"}]}""")
            .On("POST", "/backend-api/aip/connectors/links/oauth", JsonSerializer.Serialize(new { redirect_url = AuthorizeUrl("?state=s") }));
        var client = await SignedInAsync();
        await _host.Get<IAuthStore>().WriteAsync(s =>
        {
            const string chatGpt = "https://chatgpt.com/oauth/client.json";
            var ended = new AgentConnectionRecord(TestPeople.OwnerOf(), Slug, chatGpt, DateTimeOffset.UtcNow, "ChatGPT");
            s.Connections[AgentConnectionRecord.KeyOf(ended.Owner, Slug, chatGpt)] = ended;
            return StoreWrite.Changed(0);
        }, CancellationToken.None);

        var status = JsonDocument.Parse(await client.Http.GetStringAsync($"{ChatGptConnectorEndpoints.Base}/{Slug}")).RootElement;
        var (_, body) = await AddAsync(client);

        Assert.False(status.GetProperty("connected").GetBoolean());
        Assert.Equal(AuthorizeUrl("?state=s"), body.GetProperty("authorizeUrl").GetString());
    }

    [Fact]
    public async Task A_connected_connector_of_the_same_name_is_left_as_it_is()
    {
        _chatGpt
            .On("GET", "/backend-api/ps/plugins/list", PluginListWith("asdk_app_1"))
            .On("POST", "/backend-api/aip/connectors/links/list_accessible", """{"links":[{"connector_id":"asdk_app_1","auth_status":"ACTIVE"}]}""");
        var client = await SignedInAsync();

        var (status, body) = await AddAsync(client);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("connected").GetBoolean());
        Assert.DoesNotContain(_chatGpt.Requests, r => r.Path == "/backend-api/aip/connectors/mcp");
    }

    [Fact]
    public async Task An_added_but_unconnected_connector_is_reused_not_added_twice()
    {
        _chatGpt
            .On("GET", "/backend-api/ps/plugins/list", PluginListWith("asdk_app_1"))
            .On("POST", "/backend-api/aip/connectors/links/list_accessible", """{"links":[]}""")
            .On("POST", "/backend-api/aip/connectors/links/oauth", JsonSerializer.Serialize(new { redirect_url = AuthorizeUrl() }));
        var client = await SignedInAsync();

        var (_, body) = await AddAsync(client);

        Assert.Equal(AuthorizeUrl(), body.GetProperty("authorizeUrl").GetString());
        Assert.Equal("asdk_app_1", _chatGpt.BodyOf("POST", "/backend-api/aip/connectors/links/oauth").GetProperty("connector_id").GetString());
        Assert.DoesNotContain(_chatGpt.Requests, r => r.Path == "/backend-api/aip/connectors/mcp");
    }

    [Fact]
    public async Task Without_a_stored_ChatGPT_sign_in_the_answer_is_a_fallback_and_ChatGPT_is_not_called()
    {
        var client = await SignedInAsync(withChatGpt: false);

        var (status, body) = await AddAsync(client);

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.True(body.GetProperty("fallback").GetBoolean());
        Assert.Equal("no-session", body.GetProperty("reason").GetString());
        Assert.Empty(_chatGpt.Requests);
    }

    private static readonly BitwardenAccess Bitwarden = new("0.token.secret:key", Guid.NewGuid());

    [Fact]
    public async Task A_linked_persons_ChatGPT_sign_in_is_kept_in_their_Bitwarden_and_the_button_uses_it()
    {
        NoConnectorsYet();
        var client = await SignedInAsync(withChatGpt: false);
        await _host.Get<BitwardenLinking>().LinkAsync(TestPeople.OwnerOf(), Bitwarden, CancellationToken.None);
        var (_, page) = await client.GetAsync("/agents/chatgpt");

        await PostFormAsync(client, "/agents/chatgpt", page, ("session", """{"accessToken":"pasted-token-123","account":{"id":"acct-7"}}"""));
        var list = await client.Http.GetAsync(ChatGptConnectorEndpoints.Base);

        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.All(_chatGpt.Requests, r => Assert.Equal("Bearer pasted-token-123", r.Authorization));
        Assert.Contains("pasted-token-123", await _vaults.For(Bitwarden).GetAsync("multiplex/agents/chatgpt", CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(_host.DataPath, "users", TestPeople.OwnerOf(), "agents", "chatgpt", "session.bin")));
    }

    [Fact]
    public async Task When_Bitwarden_does_not_answer_the_button_and_the_page_say_so_and_the_sign_in_is_kept()
    {
        var client = await SignedInAsync();
        await _host.Get<BitwardenLinking>().LinkAsync(TestPeople.OwnerOf(), Bitwarden, CancellationToken.None);
        _vaults.For(Bitwarden).Failure = new SecretVaultException("Bitwarden is down.");

        var (status, body) = await AddAsync(client);
        var (page, html) = await client.GetAsync("/agents/chatgpt");

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("bitwarden", body.GetProperty("reason").GetString());
        Assert.Equal("Bitwarden is down.", body.GetProperty("message").GetString());
        Assert.Empty(_chatGpt.Requests);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("Bitwarden is down.", html);
        var (saved, saveHtml) = await PostFormAsync(client, "/agents/chatgpt", html, ("session", """{"accessToken":"new-token"}"""));
        var (forgot, forgetHtml) = await PostFormAsync(client, "/agents/chatgpt?handler=Forget", html);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Contains("Bitwarden is down.", saveHtml);
        Assert.Equal(HttpStatusCode.OK, forgot.StatusCode);
        Assert.Contains("Bitwarden is down.", forgetHtml);
        _vaults.For(Bitwarden).Failure = null;
        Assert.NotNull(await _host.Get<ChatGptSessions>().GetAsync(TestPeople.OwnerOf(), CancellationToken.None));
    }

    [Fact]
    public async Task One_persons_ChatGPT_sign_in_is_never_used_for_another()
    {
        await SignedInAsync(TestPeople.Owner);
        var friend = await SignedInAsync(TestPeople.Friend, withChatGpt: false);

        var (_, body) = await AddAsync(friend);

        Assert.Equal("no-session", body.GetProperty("reason").GetString());
        Assert.Empty(_chatGpt.Requests);
    }

    [Fact]
    public async Task A_sign_in_ChatGPT_refuses_is_forgotten_and_the_answer_says_to_connect_again()
    {
        _chatGpt.On("GET", "/backend-api/ps/plugins/list", "{}", HttpStatusCode.Unauthorized);
        var client = await SignedInAsync();

        var (status, body) = await AddAsync(client);

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("signed-out", body.GetProperty("reason").GetString());
        Assert.Null(await _host.Get<ChatGptSessions>().GetAsync(TestPeople.OwnerOf(), CancellationToken.None));
    }

    [Fact]
    public async Task A_bot_check_is_a_fallback_and_is_not_retried()
    {
        _chatGpt.On("GET", "/backend-api/ps/plugins/list", "<html>Just a moment...</html>", HttpStatusCode.Forbidden, "text/html");
        var client = await SignedInAsync();

        var (_, body) = await AddAsync(client);

        Assert.Equal("blocked", body.GetProperty("reason").GetString());
        Assert.Single(_chatGpt.Requests);
    }

    [Fact]
    public async Task A_post_without_the_pages_token_is_refused_before_ChatGPT_is_called()
    {
        var client = await SignedInAsync();

        var (status, body) = await AddAsync(client, withToken: false);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.True(body.GetProperty("fallback").GetBoolean());
        Assert.Empty(_chatGpt.Requests);
    }

    [Fact]
    public async Task A_sign_in_address_that_is_not_this_Multiplex_is_never_handed_to_the_browser()
    {
        NoConnectorsYet();
        _chatGpt
            .On("POST", "/backend-api/aip/connectors/mcp/oauth_config", """{"oauth_config":{"type":"OAUTH"}}""")
            .On("POST", "/backend-api/aip/connectors/mcp", """{"connector":{"id":"asdk_app_new"}}""")
            .On("POST", "/backend-api/aip/connectors/links/oauth", """{"redirect_url":"https://elsewhere.example.test/oauth/authorize"}""");
        var client = await SignedInAsync();

        var (status, body) = await AddAsync(client);

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("changed", body.GetProperty("reason").GetString());
        Assert.False(body.TryGetProperty("authorizeUrl", out _));
    }

    [Fact]
    public async Task An_expired_stored_sign_in_is_forgotten_and_ChatGPT_is_not_called()
    {
        var client = _host.NewClient();
        var person = await client.SignInAsync();
        await _host.Get<ChatGptSessions>().SetAsync(person.Owner,
            new ChatGptSession("old", "acct", "device", DateTimeOffset.UtcNow.AddMinutes(-1)), CancellationToken.None);

        var (_, body) = await AddAsync(client);

        Assert.Equal("signed-out", body.GetProperty("reason").GetString());
        Assert.Empty(_chatGpt.Requests);
        Assert.Null(await _host.Get<ChatGptSessions>().GetAsync(person.Owner, CancellationToken.None));
    }

    [Fact]
    public async Task Without_a_Multiplex_sign_in_the_list_answers_401_with_a_fallback()
    {
        var client = _host.NewClient();

        var response = await client.Http.GetAsync(ChatGptConnectorEndpoints.Base);

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(_chatGpt.Requests);
    }

    [Fact]
    public async Task An_unknown_service_is_not_found()
    {
        var client = await SignedInAsync();

        var (status, _) = await AddAsyncRaw(client, "no-such-service");

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Empty(_chatGpt.Requests);
    }

    private static async Task<(HttpStatusCode Status, string Body)> AddAsyncRaw(ConnectClient client, string slug)
    {
        var (_, home) = await client.GetAsync("/");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ChatGptConnectorEndpoints.Base}/{slug}");
        request.Headers.Add("RequestVerificationToken", TokenOf(home));
        var response = await client.Http.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_list_says_which_services_are_connected()
    {
        _chatGpt
            .On("GET", "/backend-api/ps/plugins/list", PluginListWith("asdk_app_1"))
            .On("POST", "/backend-api/aip/connectors/links/list_accessible", """{"links":[{"connector_id":"asdk_app_1","auth_status":"ACTIVE"}]}""");
        var client = await SignedInAsync();

        var body = JsonDocument.Parse(await client.Http.GetStringAsync(ChatGptConnectorEndpoints.Base)).RootElement;

        var services = body.GetProperty("services").EnumerateArray().ToList();
        Assert.True(services.Single(s => s.GetProperty("slug").GetString() == Slug).GetProperty("connected").GetBoolean());
        Assert.False(services.Single(s => s.GetProperty("slug").GetString() == "tripit").GetProperty("connected").GetBoolean());
    }

    [Fact]
    public async Task The_connect_page_stores_the_pasted_session_for_that_person_and_never_shows_the_token()
    {
        var client = await SignedInAsync(withChatGpt: false);
        var (_, page) = await client.GetAsync("/agents/chatgpt");

        var (response, html) = await PostFormAsync(client, "/agents/chatgpt", page,
            ("session", """{"accessToken":"pasted-token-123","account":{"id":"acct-7"},"expires":"2099-01-01T00:00:00Z"}"""));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("ChatGPT is connected", html);
        Assert.DoesNotContain("pasted-token-123", html);
        var stored = await _host.Get<ChatGptSessions>().GetAsync(TestPeople.OwnerOf(), CancellationToken.None);
        Assert.Equal("pasted-token-123", stored!.AccessToken);
        Assert.Equal("acct-7", stored.AccountId);
        Assert.Null(await _host.Get<ChatGptSessions>().GetAsync(TestPeople.OwnerOf(TestPeople.Friend), CancellationToken.None));
        var onDisk = Directory.GetFiles(Path.Combine(_host.DataPath, "users"), "*", SearchOption.AllDirectories)
            .Select(f => Encoding.UTF8.GetString(File.ReadAllBytes(f)));
        Assert.DoesNotContain(onDisk, text => text.Contains("pasted-token-123"));
    }

    [Fact]
    public async Task The_connect_page_explains_a_paste_it_cannot_use_and_stores_nothing()
    {
        var client = await SignedInAsync(withChatGpt: false);
        var (_, page) = await client.GetAsync("/agents/chatgpt");

        var (_, html) = await PostFormAsync(client, "/agents/chatgpt", page, ("session", "not the session page"));

        Assert.Contains(ChatGptSession.SessionPage, html);
        Assert.Null(await _host.Get<ChatGptSessions>().GetAsync(TestPeople.OwnerOf(), CancellationToken.None));
    }

    [Fact]
    public async Task Forget_removes_the_stored_session()
    {
        var client = await SignedInAsync();
        var (_, page) = await client.GetAsync("/agents/chatgpt");

        await PostFormAsync(client, "/agents/chatgpt?handler=Forget", page);

        Assert.Null(await _host.Get<ChatGptSessions>().GetAsync(TestPeople.OwnerOf(), CancellationToken.None));
    }

    [Fact]
    public async Task The_home_pages_Add_to_ChatGPT_keeps_the_old_link_for_the_fallback_and_names_its_service()
    {
        var client = await SignedInAsync();

        var (_, html) = await client.GetAsync("/");

        Assert.Matches($"<a[^>]*href=\"https://chatgpt.com/plugins\"[^>]*data-chatgpt-slug=\"{Slug}\"[^>]*>Add to ChatGPT</a>", html);
        Assert.Contains($"data-chatgpt-status=\"{Slug}\"", html);
        Assert.Contains("href=\"/agents/chatgpt\"", html);
    }
}

/// <summary>Stands in for chatgpt.com: answers by method and path, and records every request.</summary>
public sealed class FakeChatGptSite : HttpMessageHandler
{
    public sealed record Seen(string Method, string Path, string? Authorization, string? Body);

    private readonly Dictionary<string, (string Json, HttpStatusCode Status, string MediaType)> _routes = new(StringComparer.Ordinal);

    public List<Seen> Requests { get; } = [];

    /// <summary>When set, every request throws this instead of answering.</summary>
    public Exception? Throw { get; set; }

    public FakeChatGptSite On(string method, string path, string json, HttpStatusCode status = HttpStatusCode.OK, string mediaType = "application/json")
    {
        _routes[$"{method} {path}"] = (json, status, mediaType);
        return this;
    }

    public JsonElement BodyOf(string method, string path) =>
        JsonDocument.Parse(Requests.Last(r => r.Method == method && r.Path == path).Body!).RootElement;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        lock (Requests) Requests.Add(new Seen(request.Method.Method, request.RequestUri!.AbsolutePath, request.Headers.Authorization?.ToString(), body));
        if (Throw is not null) throw Throw;
        return _routes.TryGetValue($"{request.Method.Method} {request.RequestUri.AbsolutePath}", out var route)
            ? new HttpResponseMessage(route.Status) { Content = new StringContent(route.Json, Encoding.UTF8, route.MediaType) }
            : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
    }
}
