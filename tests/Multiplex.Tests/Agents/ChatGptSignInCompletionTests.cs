using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Multiplex.Agents.ChatGpt;
using Multiplex.Server.Sites;
using Multiplex.Tests.Identity;
using Multiplex.Tests.SignIn;
using Multiplex.Web.Agents;

namespace Multiplex.Tests.Agents;

/// <summary>
/// A connector sign-in that Add to ChatGPT started is finished with ChatGPT by Multiplex (#360). ChatGPT's own return
/// page only finishes sign-ins its UI started ("Missing OAuth callback data" otherwise), so when the authorization this
/// server granted carries a state the button handed out, Multiplex posts the return address to ChatGPT's callback with
/// the person's stored sign-in and shows its own result page. Every other sign-in returns to the client as before.
/// </summary>
public sealed class ChatGptSignInCompletionTests : IAsyncDisposable
{
    private const string Slug = "linkedin";
    private readonly FakeChatGptSite _chatGpt = new();
    private readonly SignInTestHost _host;

    public ChatGptSignInCompletionTests()
    {
        _host = new SignInTestHost(new SignInTestOptions
        {
            Services = services => services.AddHttpClient(ChatGptConnectorEndpoints.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _chatGpt),
        });
    }

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    /// <summary>Stands in for the authorization server: returns the client's return address, as a real grant does.</summary>
    private sealed class FakeInner(Uri back) : IAuthorizationCompleter
    {
        public int Completed { get; private set; }
        public Task<PendingAuthorization?> FindAsync(string pendingId, CancellationToken ct) => Task.FromResult<PendingAuthorization?>(null);
        public Task<Uri> CompleteAsync(string pendingId, string owner, SiteAccount? account, CancellationToken ct)
        {
            Completed++;
            return Task.FromResult(back);
        }
        public Task<Uri> FailAsync(string pendingId, string error, string description, CancellationToken ct) => Task.FromResult(back);
    }

    private static Uri ChatGptReturn(string state) =>
        new(ChatGptAgentClient.CallbackUrl + $"?code=c1&state={state}&iss=https%3A%2F%2Fmx.example.test");

    private async Task<string> OwnerWithSessionAsync(string email = TestPeople.Owner)
    {
        var (person, _) = await TestPeople.SignInAsync(_host.Services, email);
        await _host.Get<ChatGptSessions>().SetAsync(person.Owner, new ChatGptSession("token-abc", "acct", "device", null), CancellationToken.None);
        return person.Owner;
    }

    private ChatGptSignInCompleter Completer(FakeInner inner) => new(inner, _host.Get<ChatGptPendingSignIns>(), _host.Get<ChatGptSessions>(),
        _host.Get<IHttpClientFactory>(), _host.Get<IMultiplexAddress>(), NullLogger<ChatGptSignInCompleter>.Instance);

    [Fact]
    public void The_app_finishes_chatgpt_sign_ins_through_the_wrapping_completer()
    {
        // The real app, not the sign-in test host (which swaps in a fake completer).
        using var app = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>();

        Assert.IsType<ChatGptSignInCompleter>(app.Services.GetRequiredService<IAuthorizationCompleter>());
    }

    [Fact]
    public async Task A_sign_in_the_button_started_is_finished_with_ChatGPT_and_lands_on_Multiplexs_page()
    {
        var owner = await OwnerWithSessionAsync();
        await _host.Get<ChatGptPendingSignIns>().AddAsync(owner, "s1", Slug, CancellationToken.None);
        _chatGpt.On("POST", "/backend-api/aip/connectors/links/oauth/callback", """{"link":{"connector_id":"asdk_app_1","auth_status":"ACTIVE"}}""");

        var landing = await Completer(new FakeInner(ChatGptReturn("s1"))).CompleteAsync("p1", owner, null, CancellationToken.None);

        Assert.Equal(ChatGptReturn("s1").AbsoluteUri,
            _chatGpt.BodyOf("POST", "/backend-api/aip/connectors/links/oauth/callback").GetProperty("full_redirect_url").GetString());
        Assert.Equal("Bearer token-abc", _chatGpt.Requests.Single().Authorization);
        Assert.EndsWith(ChatGptSignInCompleter.DonePath, landing.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(landing.Query);
        Assert.Equal(Slug, query["service"].ToString());
        Assert.Equal("connected", query["outcome"].ToString());
        Assert.DoesNotContain("c1", landing.Query);
        Assert.Null(await _host.Get<ChatGptPendingSignIns>().TakeAsync(owner, "s1", CancellationToken.None));
    }

    [Fact]
    public async Task A_sign_in_ChatGPTs_own_UI_started_returns_to_ChatGPT_unchanged()
    {
        var owner = await OwnerWithSessionAsync();

        var landing = await Completer(new FakeInner(ChatGptReturn("not-ours"))).CompleteAsync("p1", owner, null, CancellationToken.None);

        Assert.Equal(ChatGptReturn("not-ours"), landing);
        Assert.Empty(_chatGpt.Requests);
    }

    [Fact]
    public async Task Another_persons_pending_sign_in_is_never_finished_for_them()
    {
        var owner = await OwnerWithSessionAsync(TestPeople.Owner);
        var friend = await OwnerWithSessionAsync(TestPeople.Friend);
        await _host.Get<ChatGptPendingSignIns>().AddAsync(owner, "s1", Slug, CancellationToken.None);

        var landing = await Completer(new FakeInner(ChatGptReturn("s1"))).CompleteAsync("p1", friend, null, CancellationToken.None);

        Assert.Equal(ChatGptReturn("s1"), landing);
        Assert.Empty(_chatGpt.Requests);
    }

    [Fact]
    public async Task Another_clients_return_address_is_passed_through()
    {
        var owner = await OwnerWithSessionAsync();
        await _host.Get<ChatGptPendingSignIns>().AddAsync(owner, "s1", Slug, CancellationToken.None);
        var claude = new Uri("https://claude.ai/api/mcp/auth_callback?code=c1&state=s1");

        var landing = await Completer(new FakeInner(claude)).CompleteAsync("p1", owner, null, CancellationToken.None);

        Assert.Equal(claude, landing);
        Assert.Empty(_chatGpt.Requests);
    }

    [Fact]
    public async Task When_ChatGPT_refuses_the_callback_the_page_says_why()
    {
        var owner = await OwnerWithSessionAsync();
        await _host.Get<ChatGptPendingSignIns>().AddAsync(owner, "s1", Slug, CancellationToken.None);
        _chatGpt.On("POST", "/backend-api/aip/connectors/links/oauth/callback", "{}", HttpStatusCode.Unauthorized);

        var landing = await Completer(new FakeInner(ChatGptReturn("s1"))).CompleteAsync("p1", owner, null, CancellationToken.None);

        Assert.Equal("signed-out", QueryHelpers.ParseQuery(landing.Query)["outcome"].ToString());
    }

    [Fact]
    public async Task A_refused_callback_forgets_the_stored_ChatGPT_sign_in()
    {
        var owner = await OwnerWithSessionAsync();
        await _host.Get<ChatGptPendingSignIns>().AddAsync(owner, "s1", Slug, CancellationToken.None);
        _chatGpt.On("POST", "/backend-api/aip/connectors/links/oauth/callback", "{}", HttpStatusCode.Unauthorized);

        await Completer(new FakeInner(ChatGptReturn("s1"))).CompleteAsync("p1", owner, null, CancellationToken.None);

        Assert.Null(await _host.Get<ChatGptSessions>().GetAsync(owner, CancellationToken.None));
    }

    [Fact]
    public async Task A_cancelled_request_or_a_ChatGPT_error_after_the_grant_still_lands_on_the_result_page()
    {
        var owner = await OwnerWithSessionAsync();
        await _host.Get<ChatGptPendingSignIns>().AddAsync(owner, "s1", Slug, CancellationToken.None);
        _chatGpt.Throw = new InvalidOperationException("socket closed");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var landing = await Completer(new FakeInner(ChatGptReturn("s1"))).CompleteAsync("p1", owner, null, cancelled.Token);

        Assert.EndsWith(ChatGptSignInCompleter.DonePath, landing.GetLeftPart(UriPartial.Path));
        Assert.Equal("failed", QueryHelpers.ParseQuery(landing.Query)["outcome"].ToString());
    }

    [Fact]
    public async Task An_unreadable_pending_list_returns_to_ChatGPT_as_before()
    {
        if (OperatingSystem.IsWindows()) return; // file modes below are POSIX
        var owner = await OwnerWithSessionAsync();
        await _host.Get<ChatGptPendingSignIns>().AddAsync(owner, "s1", Slug, CancellationToken.None);
        var file = Path.Combine(_host.DataPath, "users", owner, "agents", "chatgpt", "pending.json");
        File.SetUnixFileMode(file, UnixFileMode.None);
        try
        {
            var landing = await Completer(new FakeInner(ChatGptReturn("s1"))).CompleteAsync("p1", owner, null, CancellationToken.None);

            Assert.Equal(ChatGptReturn("s1"), landing);
        }
        finally
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public async Task A_sign_in_with_nothing_pending_writes_no_file()
    {
        var owner = await OwnerWithSessionAsync();

        await Completer(new FakeInner(ChatGptReturn("s1"))).CompleteAsync("p1", owner, null, CancellationToken.None);

        Assert.False(File.Exists(Path.Combine(_host.DataPath, "users", owner, "agents", "chatgpt", "pending.json")));
    }

    [Fact]
    public async Task Add_to_ChatGPT_remembers_the_state_it_handed_out_and_logs_one_line_without_secrets()
    {
        var client = _host.NewClient();
        var person = await client.SignInAsync();
        await _host.Get<ChatGptSessions>().SetAsync(person.Owner, new ChatGptSession("token-abc", "acct", "device", null), CancellationToken.None);
        var resource = _host.Get<Multiplex.Server.Auth.AuthenticatedEndpoints>().All.First(s => s.Slug == Slug).Resource;
        var authorize = new Uri(new Uri(resource), "/oauth/authorize?state=s9").AbsoluteUri;
        _chatGpt
            .On("GET", "/backend-api/ps/plugins/list", """{"plugins":[]}""")
            .On("POST", "/backend-api/aip/connectors/links/list_accessible", """{"links":[]}""")
            .On("POST", "/backend-api/aip/connectors/mcp/oauth_config", """{"oauth_config":{"type":"OAUTH"}}""")
            .On("POST", "/backend-api/aip/connectors/mcp", """{"connector":{"id":"asdk_app_new"}}""")
            .On("POST", "/backend-api/aip/connectors/links/oauth", JsonSerializer.Serialize(new { redirect_url = authorize }));
        var (_, home) = await client.GetAsync("/");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ChatGptConnectorEndpoints.Base}/{Slug}");
        request.Headers.Add("RequestVerificationToken", System.Text.RegularExpressions.Regex.Match(
            System.Text.RegularExpressions.Regex.Match(home, "<input[^>]*name=\"__RequestVerificationToken\"[^>]*>").Value,
            "value=\"([^\"]+)\"").Groups[1].Value);

        var response = await client.Http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Slug, await _host.Get<ChatGptPendingSignIns>().TakeAsync(person.Owner, "s9", CancellationToken.None));
        var line = Assert.Single(_host.Logs.Entries, e => e.AllText.Contains("Add to ChatGPT for linkedin")).AllText;
        Assert.Contains("POST /backend-api/aip/connectors/mcp 200", line);
        Assert.Contains("ended sign-in opened", line);
        Assert.DoesNotContain("token-abc", line);
        Assert.DoesNotContain("s9", line);
    }

    [Fact]
    public async Task The_result_page_names_the_connector_and_the_outcome()
    {
        var client = _host.NewClient();
        await client.SignInAsync();

        var (_, ok) = await client.GetAsync($"{ChatGptSignInCompleter.DonePath}?service={Slug}&outcome=connected");
        var (_, failed) = await client.GetAsync($"{ChatGptSignInCompleter.DonePath}?service={Slug}&outcome=failed");

        Assert.Contains("LinkedIn (Multiplex) is connected to your ChatGPT account", ok);
        Assert.Contains("Not connected", failed);
    }
}
