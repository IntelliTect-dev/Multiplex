using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Multiplex.Tests.Auth;
using Multiplex.Tests.Identity;
using Multiplex.Tests.Services.TripIt;
using Multiplex.Web.Services.Grammarly;

namespace Multiplex.Tests.Services.Grammarly;

/// <summary>
/// The Grammarly Pro connector through its MCP address, on the real host with its real sign-in protection, an
/// in-memory session store and a fake Grammarly. Every cookie and id here is invented.
/// </summary>
public sealed class GrammarlyProTests : IClassFixture<GrammarlyProTests.App>, IDisposable
{
    private const string Text = "She dont like the the rain becuase its cold.";
    // Each test has its own account: renewals keep a per-account cool-down across the shared host.
    private readonly string Member = "grammarly-user-" + Guid.NewGuid().ToString("N")[..8];

    private readonly App _app;
    private readonly McpTestClient _mcp;

    public GrammarlyProTests(App app)
    {
        _app = app;
        _app.Reset();
        _app.Store.Put(Member, new GrammarlyProSession("invented-grauth-1", "invented-csrf-1", Member, null));
        _mcp = _app.McpFor(Member);
    }

    public void Dispose() => _app.Reset();

    private FakeGrammarly Grammarly => _app.Grammarly;

    private async Task<JsonElement> CheckAsync()
    {
        var (isError, answer) = await _mcp.CallAsync("grammarly_pro_check", new { text = Text });
        Assert.False(isError, answer);
        return JsonDocument.Parse(answer).RootElement.Clone();
    }

    [Fact]
    public async Task TheProAddress_RefusesARequestWithoutAGrammarlySignIn()
    {
        var response = await new OAuthDriver(_app).InitializeAsync("/grammarly-pro/mcp", accessToken: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("scope=\"grammarly-pro\"", response.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheProAddress_ListsTheGuestToolsUnderItsOwnNames()
    {
        var tools = await _mcp.ListToolsAsync();

        Assert.Equal(["grammarly_pro_apply", "grammarly_pro_check"], tools.Select(t => t.GetProperty("name").GetString()).Order());
        Assert.All(tools, t => Assert.True(t.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean()));
    }

    [Fact]
    public async Task Check_UsesTheAccountsTwoCookiesOnTheSignedInChecker_AndNoGuestToken()
    {
        Grammarly.Check = text =>
        [
            FakeGrammarly.Alert(1, text, Text, ["She doesn't like the rain because it's cold."], free: false, fullSentence: true),
            FakeGrammarly.Finished(62, premium: 1),
        ];

        var answer = await CheckAsync();

        Assert.Equal("account", answer.GetProperty("mode").GetString());
        var correction = Assert.Single(answer.GetProperty("corrections").EnumerateArray());
        Assert.True(correction.GetProperty("premium").GetBoolean());
        Assert.True(correction.GetProperty("fullSentenceRewrite").GetBoolean());
        // Grammarly's count of paid suggestions includes the one it returned: nothing was withheld (#562).
        Assert.Equal(0, answer.GetProperty("hiddenPremiumCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, answer.GetProperty("note").ValueKind);
        Assert.Empty(Grammarly.TokenRequests);
        var connection = Assert.Single(Grammarly.Connections);
        Assert.Equal("wss://capi.grammarly.com/freews", connection.Url.AbsoluteUri);
        Assert.Equal("https://app.grammarly.com", connection.Headers["Origin"]);
        Assert.Equal("grauth=invented-grauth-1; csrf-token=invented-csrf-1", connection.Headers["Cookie"]);
        Assert.Equal("denali_editor", connection.Sent[0].GetProperty("client").GetString());
    }

    [Theory]
    [InlineData("""{"isPremium":false}""", "free", "has the free plan")]
    [InlineData("""{"isPremium":true}""", "paid", "although this Grammarly account has a paid plan")]
    [InlineData("""{"other":1}""", null, "Its plan may not include them")]
    public async Task Check_CountsOnlyWhatGrammarlyWithheld_AndTheNoteFitsTheAccountsPlan(string subscription, string? plan, string why)
    {
        Grammarly.Subscription = subscription;
        Grammarly.Check = text =>
        [
            FakeGrammarly.Alert(1, text, "dont like", ["doesn't like"], free: false, fullSentence: true),
            FakeGrammarly.Withheld(2, text, "becuase its cold"),
            FakeGrammarly.Finished(62, premium: 2),
        ];

        var answer = await CheckAsync();

        Assert.Equal("dont like", Assert.Single(answer.GetProperty("corrections").EnumerateArray()).GetProperty("original").GetString());
        Assert.Equal(1, answer.GetProperty("hiddenPremiumCount").GetInt32());
        var note = answer.GetProperty("note").GetString();
        Assert.Contains("1 more suggestion ", note);
        Assert.Contains(why, note);
        Assert.Equal(plan, answer.GetProperty("account").GetProperty("plan").GetString());
    }

    [Fact]
    public async Task Check_SaysWhichAccountAndPlanItUsed_AskingGrammarlyOnceForSeveralChecks()
    {
        var first = await CheckAsync();
        var second = await CheckAsync();

        foreach (var account in new[] { first.GetProperty("account"), second.GetProperty("account") })
        {
            Assert.Equal("invented@example.com", account.GetProperty("email").GetString());
            Assert.Equal("paid", account.GetProperty("plan").GetString());
        }
        Assert.Equal(2, Grammarly.AccountRequests.Count);
        Assert.All(Grammarly.AccountRequests, r =>
        {
            Assert.Equal("grauth=invented-grauth-1; csrf-token=invented-csrf-1", r.Headers["Cookie"]);
            Assert.Equal("invented-csrf-1", r.Headers["x-csrf-token"]);
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("<html>not json</html>")]
    [InlineData("[]")]
    public async Task Check_StillAnswers_WhenGrammarlyDoesNotSayWhoseAccountItIs(string? body)
    {
        Grammarly.User = Grammarly.Subscription = body;
        Grammarly.Check = text => [FakeGrammarly.Alert(1, text, "dont", ["doesn't"]), FakeGrammarly.Finished()];

        var answer = await CheckAsync();
        await CheckAsync();

        Assert.Single(answer.GetProperty("corrections").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, answer.GetProperty("account").ValueKind);
        // A refusal is not asked again at once.
        Assert.Equal(2, Grammarly.AccountRequests.Count);
    }

    [Fact]
    public async Task Apply_WithIds_AndWithAll_WorkAsTheGuestConnectorsDo()
    {
        Grammarly.Check = text => [FakeGrammarly.Alert(1, text, "dont", ["doesn't"]), FakeGrammarly.Alert(2, text, "becuase", ["because"]), FakeGrammarly.Finished()];
        var id = (await CheckAsync()).GetProperty("corrections")[1].GetProperty("id").GetString();

        var (idsError, idsText) = await _mcp.CallAsync("grammarly_pro_apply", new { text = Text, ids = new[] { id } });
        var (allError, allText) = await _mcp.CallAsync("grammarly_pro_apply", new { text = Text, all = true });

        Assert.False(idsError, idsText);
        Assert.Equal("She dont like the the rain because its cold.", JsonDocument.Parse(idsText).RootElement.GetProperty("text").GetString());
        Assert.False(allError, allText);
        Assert.Equal("She doesn't like the the rain because its cold.", JsonDocument.Parse(allText).RootElement.GetProperty("text").GetString());
        Assert.Equal(2, Grammarly.Connections.Count);
    }

    [Fact]
    public async Task ARefusedSession_IsRenewedOnce_AndTheCheckSucceedsWithTheNewCookies()
    {
        Grammarly.RejectedTokens.Add("invented-grauth-1");
        _app.Refresher.Next = () => new GrammarlyProSession("invented-grauth-2", "invented-csrf-2", Member, null).ToSnapshotJson();

        var answer = await CheckAsync();

        Assert.Equal("account", answer.GetProperty("mode").GetString());
        Assert.Equal(1, _app.Refresher.Calls);
        Assert.Equal(["invented-grauth-1", "invented-grauth-2"], Grammarly.Connections.Select(c => c.Token));
        Assert.Contains("invented-grauth-2", _app.Store.Get(Member));
    }

    [Fact]
    public async Task ASignedOutAccount_AsksToSignInAgain_AndNeverChecksAsAGuest()
    {
        Grammarly.RejectedTokens.Add("invented-grauth-1");
        _app.Refresher.Next = () => null;

        var (isError, text) = await _mcp.CallAsync("grammarly_pro_check", new { text = Text });

        Assert.True(isError);
        Assert.Contains("sign in again", text);
        Assert.Empty(Grammarly.TokenRequests);
        Assert.All(Grammarly.Connections, c => Assert.Equal("wss://capi.grammarly.com/freews", c.Url.AbsoluteUri));
    }

    [Fact]
    public async Task ARenewedSessionThatIsRefusedToo_AsksToSignInAgain()
    {
        Grammarly.RejectedTokens.UnionWith(["invented-grauth-1", "invented-grauth-2"]);
        _app.Refresher.Next = () => new GrammarlyProSession("invented-grauth-2", "invented-csrf-2", Member, null).ToSnapshotJson();

        var (isError, text) = await _mcp.CallAsync("grammarly_pro_check", new { text = Text });

        Assert.True(isError);
        Assert.Contains("sign in again", text);
        Assert.Equal(2, Grammarly.Connections.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ASessionRefusedAtTheHandshake_IsRenewed_NotTakenAsABlock(HttpStatusCode refusal)
    {
        Grammarly.ConnectRefusals.Enqueue(refusal);
        _app.Refresher.Next = () => new GrammarlyProSession("invented-grauth-2", "invented-csrf-2", Member, null).ToSnapshotJson();

        var answer = await CheckAsync();

        Assert.Equal("account", answer.GetProperty("mode").GetString());
        Assert.Equal(1, _app.Refresher.Calls);
        Assert.Equal(["invented-grauth-1", "invented-grauth-2"], Grammarly.Connections.Select(c => c.Token));
    }

    [Fact]
    public async Task ARenewalThatFails_SaysToTryAgain_NotToSignInAgain_AndNeverChecksAsAGuest()
    {
        Grammarly.RejectedTokens.Add("invented-grauth-1");
        _app.Refresher.Next = () => throw new InvalidOperationException("the site browser could not be started");

        var (isError, text) = await _mcp.CallAsync("grammarly_pro_check", new { text = Text });

        Assert.True(isError);
        Assert.Contains("try again", text);
        Assert.DoesNotContain("sign in again", text);
        Assert.Empty(Grammarly.TokenRequests);
    }

    [Fact]
    public async Task ASecondRefusalMomentsAfterARenewal_DoesNotRenewAgain()
    {
        Grammarly.RejectedTokens.UnionWith(["invented-grauth-1", "invented-grauth-2"]);
        _app.Refresher.Next = () => new GrammarlyProSession("invented-grauth-2", "invented-csrf-2", Member, null).ToSnapshotJson();

        await _mcp.CallAsync("grammarly_pro_check", new { text = Text });
        var (isError, text) = await _mcp.CallAsync("grammarly_pro_check", new { text = Text });

        Assert.True(isError);
        Assert.Contains("try again in a minute", text);
        Assert.Equal(1, _app.Refresher.Calls);
    }

    [Fact]
    public async Task ApplyingAll_ForASignedOutAccount_AsksToSignInAgain_AndNeverChecksAsAGuest()
    {
        Grammarly.RejectedTokens.Add("invented-grauth-1");

        var (isError, text) = await _mcp.CallAsync("grammarly_pro_apply", new { text = Text, all = true });

        Assert.True(isError);
        Assert.Contains("sign in again", text);
        Assert.Empty(Grammarly.TokenRequests);
    }

    [Fact]
    public async Task NoStoredSession_OrOneForAnotherAccount_AsksToSignInAgain_WithoutAskingGrammarly()
    {
        _app.Store.Clear();
        var (noneError, noneText) = await _mcp.CallAsync("grammarly_pro_check", new { text = Text });
        _app.Store.Put(Member, new GrammarlyProSession("invented-grauth-9", "invented-csrf-9", "someone-else", null));
        var (otherError, otherText) = await _mcp.CallAsync("grammarly_pro_check", new { text = Text });

        Assert.True(noneError);
        Assert.Contains("sign in again", noneText);
        Assert.True(otherError);
        Assert.Contains("sign in again", otherText);
        Assert.Empty(Grammarly.Connections);
    }

    /// <summary>The real app with its sign-in protection, an in-memory session store, a scripted refresher and a fake Grammarly.</summary>
    public sealed class App : AppBase;

    /// <summary>The host, open for a test class that needs a host of its own.</summary>
    public class AppBase : AuthTestApp
    {
        private readonly ConcurrentDictionary<string, Task<string>> _tokens = new();

        public FakeGrammarly Grammarly { get; private set; } = new();
        public MemoryStore Store { get; } = new();
        public ScriptedRefresher Refresher { get; } = new();

        public void Reset()
        {
            Grammarly = new FakeGrammarly();
            Store.Clear();
            Refresher.Next = () => null;
            Refresher.Calls = 0;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ISiteSessionStore>();
                services.AddSingleton<ISiteSessionStore>(Store);
                services.RemoveAll<ISiteSessionRefresher>();
                services.AddSingleton<ISiteSessionRefresher>(Refresher);
                services.AddSingleton<IGrammarlySocketFactory>(new Sockets(this));
                services.AddHttpClient(GrammarlyClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new Tokens(this));
                services.AddSingleton(new GrammarlyGate(new SiteGate(
                    new SiteGateOptions { Site = "Grammarly", PageSpacing = TimeSpan.Zero, PageJitter = TimeSpan.Zero }, TimeProvider.System)));
            });
        }

        public McpTestClient McpFor(string account) =>
            new(CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }),
                () => _tokens.GetOrAdd(account, async a =>
                    (await new OAuthDriver(this).ConnectAsync(OAuthDriver.Account(a, "grammarly-pro"), BaseUrl + "/grammarly-pro/mcp", "grammarly-pro")).AccessToken),
                "/grammarly-pro/mcp");

        // The host holds one factory and one handler; each test gets a fresh fake behind them.
        private sealed class Sockets(AppBase app) : IGrammarlySocketFactory
        {
            public Task<IGrammarlySocket> ConnectAsync(Uri url, IReadOnlyDictionary<string, string> headers, CancellationToken ct) =>
                app.Grammarly.ConnectAsync(url, headers, ct);
        }

        private sealed class Tokens(AppBase app) : DelegatingHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                new HttpMessageInvoker(app.Grammarly, disposeHandler: false).SendAsync(request, ct);
        }
    }

    /// <summary>The default test person's Grammarly Pro sessions.</summary>
    public sealed class MemoryStore : ISiteSessionStore
    {
        private readonly ConcurrentDictionary<string, string> _data = new();

        public void Put(string accountId, GrammarlyProSession session) => _data[accountId] = session.ToSnapshotJson();

        public string Get(string accountId) => _data[accountId];

        public void Clear() => _data.Clear();

        public Task<string?> GetAsync(string owner, string site, string accountId, CancellationToken ct) =>
            Task.FromResult(owner == TestPeople.OwnerOf() && site == "grammarly-pro" && _data.TryGetValue(accountId, out var json) ? json : null);

        public Task SetAsync(string owner, string site, string accountId, string snapshotJson, CancellationToken ct)
        {
            _data[accountId] = snapshotJson;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string owner, string site, string accountId, CancellationToken ct)
        {
            _data.TryRemove(accountId, out _);
            return Task.CompletedTask;
        }
    }

    /// <summary>The next snapshot a renewal gives; null means the person is signed out.</summary>
    public sealed class ScriptedRefresher : ISiteSessionRefresher
    {
        public Func<string?> Next { get; set; } = () => null;
        public int Calls { get; set; }

        public Task<string?> RefreshAsync(string owner, string site, string accountId, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(Next());
        }
    }
}
