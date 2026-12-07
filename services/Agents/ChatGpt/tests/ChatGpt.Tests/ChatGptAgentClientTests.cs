using System.Net;
using System.Text;
using System.Text.Json;

namespace Multiplex.Agents.ChatGpt.Tests;

/// <summary>
/// The ChatGPT connector client sends the calls the 2026-12-06 recording showed (#316), with the stored session's
/// token, and says why a call failed so the home page can fall back.
/// </summary>
public class ChatGptAgentClientTests
{
    private static readonly ChatGptSession Session = new("token-abc", "account-1", "device-1", null);
    private readonly FakeChatGpt _chatGpt = new();

    private ChatGptAgentClient Client() => new(_chatGpt.Client(), Session);

    private static JsonElement BodyOf(FakeChatGpt.Seen seen) => JsonDocument.Parse(seen.Body!).RootElement;

    [Fact]
    public async Task Every_call_carries_the_sessions_token_account_and_device()
    {
        _chatGpt.On("DELETE", "/backend-api/aip/connectors/asdk_app_1", "{}");

        await Client().DeleteConnectorAsync("asdk_app_1");

        var seen = Assert.Single(_chatGpt.Requests);
        Assert.Equal("Bearer token-abc", seen.Headers["authorization"]);
        Assert.Equal("account-1", seen.Headers["chatgpt-account-id"]);
        Assert.Equal("device-1", seen.Headers["oai-device-id"]);
        Assert.Contains("Multiplex-ChatGptAgent", seen.Headers["user-agent"]);
    }

    [Fact]
    public async Task Delete_is_the_DELETE_call_not_uninstall()
    {
        _chatGpt.On("DELETE", "/backend-api/aip/connectors/asdk_app_1", "{}");

        await Client().DeleteConnectorAsync("asdk_app_1");

        var seen = Assert.Single(_chatGpt.Requests);
        Assert.Equal(HttpMethod.Delete, seen.Method);
        Assert.Equal("/backend-api/aip/connectors/asdk_app_1", seen.PathAndQuery);
        Assert.DoesNotContain(_chatGpt.Requests, r => r.PathAndQuery.Contains("uninstall"));
    }

    [Fact]
    public async Task Create_reads_the_servers_OAuth_setup_then_creates_the_connector_with_it_and_the_icon_inline()
    {
        _chatGpt
            .On("POST", "/backend-api/aip/connectors/mcp/oauth_config", """{"oauth_config":{"type":"OAUTH","pkce_required":true}}""")
            .On("POST", "/backend-api/aip/connectors/mcp", """{"connector":{"id":"asdk_app_new","name":"Amazon (Multiplex)"}}""");
        byte[] icon = [0x89, 0x50, 0x4E, 0x47];

        var id = await Client().CreateConnectorAsync("Amazon (Multiplex)", "https://mx.example.test/amazon/mcp", icon);

        Assert.Equal("asdk_app_new", id);
        Assert.Equal(2, _chatGpt.Requests.Count);
        Assert.Equal("https://mx.example.test/amazon/mcp", BodyOf(_chatGpt.Requests[0]).GetProperty("mcp_url").GetString());
        var create = BodyOf(_chatGpt.Requests[1]);
        Assert.Equal("Amazon (Multiplex)", create.GetProperty("name").GetString());
        Assert.Equal("https://mx.example.test/amazon/mcp", create.GetProperty("mcp_url").GetString());
        Assert.Equal("data:image/png;base64," + Convert.ToBase64String(icon), create.GetProperty("logo_url").GetString());
        var auth = Assert.Single(create.GetProperty("auth_request").GetProperty("supported_auth").EnumerateArray());
        Assert.Equal("OAUTH", auth.GetProperty("type").GetString());
        Assert.True(auth.GetProperty("pkce_required").GetBoolean());
    }

    [Fact]
    public async Task The_authorize_URL_is_the_one_ChatGPT_returns_for_the_connector()
    {
        _chatGpt.On("POST", "/backend-api/aip/connectors/links/oauth",
            """{"oauth_state_id":"s1","redirect_url":"https://mx.example.test/oauth/authorize?client_id=c&state=x"}""");

        var url = await Client().GetAuthorizeUrlAsync("asdk_app_1", "Amazon (Multiplex)");

        Assert.Equal("https://mx.example.test/oauth/authorize?client_id=c&state=x", url.AbsoluteUri);
        var body = BodyOf(Assert.Single(_chatGpt.Requests));
        Assert.Equal("asdk_app_1", body.GetProperty("connector_id").GetString());
        Assert.Equal(ChatGptAgentClient.CallbackUrl, body.GetProperty("callback_url").GetString());
        Assert.True(Guid.TryParse(body.GetProperty("install_attempt_id").GetString(), out _));
    }

    [Fact]
    public async Task A_script_authorize_URL_is_refused_as_a_changed_API()
    {
        _chatGpt.On("POST", "/backend-api/aip/connectors/links/oauth", """{"redirect_url":"javascript:alert(1)"}""");

        var ex = await Assert.ThrowsAsync<ChatGptException>(() => Client().GetAuthorizeUrlAsync("asdk_app_1", "x"));

        Assert.Equal(ChatGptFailure.Changed, ex.Failure);
    }

    [Fact]
    public async Task The_callback_posts_the_full_return_address_and_reports_an_active_link()
    {
        _chatGpt.On("POST", "/backend-api/aip/connectors/links/oauth/callback", """{"link":{"connector_id":"asdk_app_1","auth_status":"ACTIVE"}}""");
        var returned = new Uri(ChatGptAgentClient.CallbackUrl + "?code=c1&state=s1&iss=https%3A%2F%2Fmx.example.test");

        var active = await Client().CompleteSignInAsync(returned);

        Assert.True(active);
        Assert.Equal(returned.AbsoluteUri, BodyOf(Assert.Single(_chatGpt.Requests)).GetProperty("full_redirect_url").GetString());
    }

    [Fact]
    public async Task The_callback_refuses_an_address_that_is_not_ChatGPTs_return_page()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Client().CompleteSignInAsync(new Uri("https://evil.example.test/?code=1")));
        await Assert.ThrowsAsync<ArgumentException>(() => Client().CompleteSignInAsync(new Uri(ChatGptAgentClient.CallbackUrl + "X?code=1")));
        Assert.Empty(_chatGpt.Requests);
    }

    [Fact]
    public async Task List_returns_the_personal_apps_marked_connected_where_a_link_is_active()
    {
        _chatGpt
            .On("GET", "/backend-api/ps/plugins/list", """
                {"plugins":[
                  {"connector_id":"asdk_app_1","release":{"display_name":"Amazon (Multiplex)"}},
                  {"connector_id":"asdk_app_2","release":{"display_name":"TripIt (Multiplex)"}}]}
                """)
            .On("POST", "/backend-api/aip/connectors/links/list_accessible", """
                {"links":[{"connector_id":"asdk_app_1","auth_status":"ACTIVE"},{"connector_id":"connector_gmail","auth_status":"ACTIVE"}]}
                """);

        var list = await Client().ListConnectorsAsync();

        Assert.Equal([new ChatGptConnector("asdk_app_1", "Amazon (Multiplex)", true), new ChatGptConnector("asdk_app_2", "TripIt (Multiplex)", false)], list);
        Assert.Contains("scope=USER", _chatGpt.Requests[0].PathAndQuery);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "application/json", ChatGptFailure.SignedOut)]
    [InlineData(HttpStatusCode.Forbidden, "application/json", ChatGptFailure.Blocked)]
    [InlineData(HttpStatusCode.OK, "text/html", ChatGptFailure.Blocked)]
    [InlineData(HttpStatusCode.InternalServerError, "application/json", ChatGptFailure.Failed)]
    public async Task A_failure_says_why(HttpStatusCode status, string mediaType, ChatGptFailure expected)
    {
        _chatGpt.On("DELETE", "/backend-api/aip/connectors/asdk_app_1", "<html>Just a moment...</html>", status, mediaType);

        var ex = await Assert.ThrowsAsync<ChatGptException>(() => Client().DeleteConnectorAsync("asdk_app_1"));

        Assert.Equal(expected, ex.Failure);
        Assert.DoesNotContain("token-abc", ex.Message);
    }

    [Fact]
    public async Task An_answer_that_is_not_JSON_is_a_changed_API()
    {
        _chatGpt.On("POST", "/backend-api/aip/connectors/mcp/oauth_config", "not json");

        var ex = await Assert.ThrowsAsync<ChatGptException>(() => Client().CreateConnectorAsync("n", "https://x.test/mcp", [1]));

        Assert.Equal(ChatGptFailure.Changed, ex.Failure);
    }
}

public class ChatGptSessionTests
{
    private static string Jwt(long exp) =>
        "eyJhbGciOiJub25lIn0." + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{{\"exp\":{exp}}}")).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".sig";

    [Fact]
    public void Parses_what_the_session_page_shows_keeping_only_token_account_and_expiry()
    {
        var token = Jwt(1_900_000_000);
        var pasted = $$"""
            {"user":{"id":"user-x","email":"a@example.test"},"expires":"2027-01-01T00:00:00.000Z",
             "account":{"id":"acct-9","planType":"pro"},"accessToken":"{{token}}","authProvider":"openai","sessionToken":"secret-cookie"}
            """;

        var session = ChatGptSession.Parse(pasted, deviceId: "d1");

        Assert.Equal(token, session.AccessToken);
        Assert.Equal("acct-9", session.AccountId);
        Assert.Equal("d1", session.DeviceId);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_900_000_000), session.ExpiresAt);
        Assert.DoesNotContain("secret-cookie", session.ToJson());
        Assert.DoesNotContain("a@example.test", session.ToJson());
    }

    [Fact]
    public void Without_a_readable_token_expiry_the_session_expiry_is_used()
    {
        var session = ChatGptSession.Parse("""{"accessToken":"opaque","expires":"2027-01-01T00:00:00Z"}""");

        Assert.Equal(DateTimeOffset.Parse("2027-01-01T00:00:00Z"), session.ExpiresAt);
        Assert.Null(session.AccountId);
        Assert.True(Guid.TryParse(session.DeviceId, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("{}")]
    [InlineData("""{"accessToken":""}""")]
    [InlineData("[1]")]
    public void Anything_else_is_refused_with_a_message_that_says_what_to_do(string pasted)
    {
        var ex = Assert.Throws<FormatException>(() => ChatGptSession.Parse(pasted));

        Assert.Contains(ChatGptSession.SessionPage, ex.Message);
    }

    [Fact]
    public void Round_trips_through_its_stored_form_and_never_prints_the_token()
    {
        var session = new ChatGptSession("tok", "a", "d", DateTimeOffset.FromUnixTimeSeconds(5));

        Assert.Equal(session, ChatGptSession.FromJson(session.ToJson()));
        Assert.DoesNotContain("tok", session.ToString());
        Assert.True(session.IsExpired(DateTimeOffset.FromUnixTimeSeconds(5)));
    }
}
