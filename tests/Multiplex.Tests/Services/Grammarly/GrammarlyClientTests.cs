using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Multiplex.Web.Services.Grammarly;

namespace Multiplex.Tests.Services.Grammarly;

/// <summary>The Grammarly client over time: when a guest token is renewed, when a check gives up, when a pause ends.</summary>
public sealed class GrammarlyClientTests
{
    private const string Text = "She dont like rain.";

    private readonly FakeGrammarly _grammarly = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    private readonly GrammarlyClient _client;

    public GrammarlyClientTests()
    {
        _grammarly.Check = text => [FakeGrammarly.Alert(1, text, "dont", ["doesn't"]), FakeGrammarly.Finished()];
        var gate = new GrammarlyGate(new SiteGate(
            new SiteGateOptions { Site = "Grammarly", PageSpacing = TimeSpan.Zero, PageJitter = TimeSpan.Zero }, _time));
        _client = new GrammarlyClient(new Clients(_grammarly), _grammarly, gate, _time, NullLogger<GrammarlyClient>.Instance);
    }

    [Fact]
    public async Task AGuestToken_IsUsedUntilFiveMinutesBeforeItExpires_ThenRenewed()
    {
        await _client.CheckAsync(Text, CancellationToken.None);
        _time.Advance(TimeSpan.FromMinutes(54));
        await _client.CheckAsync(Text, CancellationToken.None);
        Assert.Single(_grammarly.TokenRequests);

        _time.Advance(TimeSpan.FromMinutes(2));
        await _client.CheckAsync(Text, CancellationToken.None);

        Assert.Equal(2, _grammarly.TokenRequests.Count);
        Assert.Equal(_grammarly.LastToken, _grammarly.Connections[^1].Token);
    }

    [Fact]
    public async Task ACheckThatNeverFinishes_GivesUpAfterSixtySeconds_AndClosesTheConnection()
    {
        _grammarly.Check = text => [FakeGrammarly.Alert(1, text, "dont", ["doesn't"])];

        var check = _client.CheckAsync(Text, CancellationToken.None);
        await _grammarly.Submitted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(check.IsCompleted);
        _time.Advance(GrammarlyClient.CheckTimeout);

        var error = await Assert.ThrowsAsync<SiteUnavailableException>(() => check);
        Assert.Contains("within 60 seconds", error.Message);
        Assert.True(Assert.Single(_grammarly.Connections).Disposed);
    }

    [Fact]
    public async Task APause_EndsAfterFifteenMinutes()
    {
        _grammarly.TokenAnswers.Enqueue(HttpStatusCode.Forbidden);
        await Assert.ThrowsAsync<SiteBlockedException>(() => _client.CheckAsync(Text, CancellationToken.None));

        _time.Advance(TimeSpan.FromMinutes(14));
        var still = await Assert.ThrowsAsync<SiteBlockedException>(() => _client.CheckAsync(Text, CancellationToken.None));
        Assert.Contains("paused until 12:15 UTC", still.Message);
        Assert.Single(_grammarly.TokenRequests);

        _time.Advance(TimeSpan.FromMinutes(2));
        var answer = await _client.CheckAsync(Text, CancellationToken.None);

        Assert.Single(answer.Corrections);
    }

    private Task<GrammarlyCheckAnswer> CheckSignedInAsync(string grauth) =>
        _client.CheckSignedInAsync(Text, new GrammarlyProSession(grauth, "invented-csrf", "invented-account", null),
            (_, _) => Task.FromResult<GrammarlyProSession?>(null), CancellationToken.None);

    [Fact]
    public async Task AnAccountsPlan_IsAskedAgain_AfterAnHour_AndAtOnceForANewSession()
    {
        Assert.Equal("paid", (await CheckSignedInAsync("invented-grauth-1")).Account!.Plan);
        _grammarly.Subscription = """{"isPremium":false}""";
        _time.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal("paid", (await CheckSignedInAsync("invented-grauth-1")).Account!.Plan);

        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal("free", (await CheckSignedInAsync("invented-grauth-1")).Account!.Plan);

        _grammarly.User = """{"email":"other@example.com"}""";
        // The gate keeps a second between two checks.
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("other@example.com", (await CheckSignedInAsync("invented-grauth-2")).Account!.Email);
    }

    [Fact]
    public async Task APlanGrammarlyDidNotGive_IsAskedAgainAfterTenMinutes()
    {
        var subscription = _grammarly.Subscription;
        _grammarly.Subscription = null;
        Assert.Equal(new GrammarlyAccount("invented@example.com", null), (await CheckSignedInAsync("invented-grauth-1")).Account);

        _grammarly.Subscription = subscription;
        _time.Advance(TimeSpan.FromMinutes(9));
        Assert.Null((await CheckSignedInAsync("invented-grauth-1")).Account!.Plan);
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal("paid", (await CheckSignedInAsync("invented-grauth-1")).Account!.Plan);
    }

    [Fact]
    public async Task ATokenAnswerWithoutAToken_IsReportedAsAChangedService()
    {
        var empty = new EmptyTokenService();
        var client = new GrammarlyClient(new Clients(empty), _grammarly,
            new GrammarlyGate(new SiteGate(new SiteGateOptions { Site = "Grammarly", PageSpacing = TimeSpan.Zero, PageJitter = TimeSpan.Zero }, _time)),
            _time, NullLogger<GrammarlyClient>.Instance);

        var error = await Assert.ThrowsAsync<SiteUnavailableException>(() => client.CheckAsync(Text, CancellationToken.None));

        Assert.Contains("no guest token", error.Message);
        Assert.Empty(_grammarly.Connections);
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class EmptyTokenService : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"token_type\":\"Bearer\"}") });
    }
}
