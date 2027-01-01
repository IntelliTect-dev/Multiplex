using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Multiplex.Tests.Services.TripIt;
using Multiplex.Web.Services.Grammarly;

namespace Multiplex.Tests.Services.Grammarly;

/// <summary>The Grammarly service through its MCP address, on the real host with a fake Grammarly behind it.</summary>
public sealed class GrammarlyMcpTests : IDisposable
{
    private const string Text = "She dont like the the rain becuase its cold.";

    private readonly FakeGrammarly _grammarly = new();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly McpTestClient _mcp;

    public GrammarlyMcpTests()
    {
        _grammarly.Check = text =>
        [
            FakeGrammarly.Alert(1000020, text, "dont", ["doesn't"]),
            FakeGrammarly.Alert(1000021, text, "the ", [""], occurrence: 2, category: "Repetition", group: "Grammar", minicardTitle: "Remove the repeated word"),
            FakeGrammarly.Alert(1000022, text, "becuase", ["because"]),
            FakeGrammarly.Alert(1000023, text, "its", ["it's", "it is"], category: "Confused"),
            FakeGrammarly.Alert(1000024, text, "rain", [], category: "Vague", group: "Clarity", outcome: "Clarity", minicardTitle: "Be more specific"),
            FakeGrammarly.Finished(54, premium: 2, correctness: 0.4),
        ];
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient(GrammarlyClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _grammarly);
            services.AddSingleton<IGrammarlySocketFactory>(_grammarly);
            // The same gate, without the real waits between checks.
            services.AddSingleton(new GrammarlyGate(new SiteGate(
                new SiteGateOptions { Site = "Grammarly", PageSpacing = TimeSpan.Zero, PageJitter = TimeSpan.Zero }, TimeProvider.System)));
        }));
        _mcp = new McpTestClient(_factory.CreateClient(), token: null, path: "/grammarly/mcp");
    }

    public void Dispose() => _factory.Dispose();

    private async Task<JsonElement> CheckAsync(string text = Text)
    {
        var (isError, answer) = await _mcp.CallAsync("grammarly_check", new { text });
        Assert.False(isError, answer);
        return JsonDocument.Parse(answer).RootElement.Clone();
    }

    [Fact]
    public async Task TheGrammarlyAddress_ListsExactlyItsTwoReadOnlyTools()
    {
        var tools = await _mcp.ListToolsAsync();

        Assert.Equal(["grammarly_apply", "grammarly_check"], tools.Select(t => t.GetProperty("name").GetString()).Order());
        Assert.All(tools, t => Assert.True(t.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean()));
    }

    [Fact]
    public async Task NoOtherAddress_ListsTheGrammarlyTools()
    {
        var maps = new McpTestClient(_factory.CreateClient(), token: null, path: "/googlemaps-noauth/mcp");

        Assert.DoesNotContain(await maps.ListToolsAsync(), t => t.GetProperty("name").GetString()!.StartsWith("grammarly_"));
    }

    [Fact]
    public async Task Check_ReturnsEveryCorrection_InTextOrder_WithTheScoresAndWhatOnlyPaidAccountsSee()
    {
        var answer = await CheckAsync();

        Assert.Equal("guest", answer.GetProperty("mode").GetString());
        var corrections = answer.GetProperty("corrections").EnumerateArray().ToList();
        Assert.Equal(["dont", "the ", "rain", "becuase", "its"], corrections.Select(c => c.GetProperty("original").GetString()));
        Assert.Equal("doesn't", corrections[0].GetProperty("replacement").GetString());
        Assert.Equal("Fix spelling", corrections[0].GetProperty("title").GetString());
        Assert.Equal("Correctness", corrections[0].GetProperty("outcome").GetString());
        Assert.Equal(JsonValueKind.Null, corrections[2].GetProperty("id").ValueKind);
        Assert.Equal("it is", corrections[4].GetProperty("alternatives")[0].GetProperty("replacement").GetString());
        Assert.Equal(54, answer.GetProperty("overallScore").GetInt32());
        Assert.Equal(0.4, answer.GetProperty("outcomeScores").GetProperty("Correctness").GetDouble());
        Assert.Equal(2, answer.GetProperty("hiddenPremiumCount").GetInt32());
        Assert.Contains("2 more suggestions", answer.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Check_CountsAWithheldSuggestionOnce_AndDoesNotListIt()
    {
        _grammarly.Check = text =>
        [
            FakeGrammarly.Alert(1, text, "dont", ["doesn't"]),
            FakeGrammarly.Withheld(2, text, "becuase its cold"),
            FakeGrammarly.Finished(54, premium: 1),
        ];

        var answer = await CheckAsync();

        Assert.Equal("dont", Assert.Single(answer.GetProperty("corrections").EnumerateArray()).GetProperty("original").GetString());
        Assert.Equal(1, answer.GetProperty("hiddenPremiumCount").GetInt32());
        Assert.Contains("1 more suggestion that it shows only to paid", answer.GetProperty("note").GetString());
        Assert.Equal(JsonValueKind.Null, answer.GetProperty("account").ValueKind);
        Assert.Empty(_grammarly.AccountRequests);
    }

    [Fact]
    public async Task Check_SaysHowManySuggestionsDidNotMatchTheText()
    {
        _grammarly.Check = text =>
        [
            FakeGrammarly.Alert(1, text, "dont", ["doesn't"]),
            FakeGrammarly.Alert(2, text + " More.", "More", ["Much more"]),
            FakeGrammarly.Finished(54),
        ];

        var answer = await CheckAsync();

        Assert.Single(answer.GetProperty("corrections").EnumerateArray());
        Assert.Equal(1, answer.GetProperty("unplacedCount").GetInt32());
        Assert.Contains("sent 1 suggestion that did not match the text", answer.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Check_AsksForAGuestToken_WithoutCookies_ThenConnectsWithIt_AsGrammarlysOwnPageDoes()
    {
        await CheckAsync();

        var (headers, body) = Assert.Single(_grammarly.TokenRequests);
        Assert.False(headers.ContainsKey("Cookie"));
        Assert.Equal("https://www.grammarly.com", headers["Origin"]);
        Assert.Contains("Multiplex-Grammarly", headers["User-Agent"]);
        var grant = JsonDocument.Parse(body).RootElement;
        Assert.Equal("funnel", grant.GetProperty("client_id").GetString());
        Assert.Equal("urn:ietf:params:oauth:grant-type:origin", grant.GetProperty("grant_type").GetString());

        var connection = Assert.Single(_grammarly.Connections);
        Assert.Equal("wss://capi.grammarly.com/fpws", connection.Url.GetLeftPart(UriPartial.Path));
        Assert.Equal(_grammarly.LastToken, connection.Token);
        Assert.Equal("https://www.grammarly.com", connection.Headers["Origin"]);
        Assert.False(connection.Headers.ContainsKey("Cookie"));
        Assert.Equal(["start", "submit_ot"], connection.Sent.Select(m => m.GetProperty("action").GetString()));
        Assert.True(connection.Disposed);
    }

    [Fact]
    public async Task TwoChecks_UseOneGuestToken()
    {
        await CheckAsync();
        await CheckAsync(Text + " It is still cold.");

        Assert.Single(_grammarly.TokenRequests);
        Assert.Equal(2, _grammarly.Connections.Count);
    }

    [Fact]
    public async Task Apply_WithIdsFromACheck_CorrectsTheText_WithoutAskingGrammarlyAgain()
    {
        var corrections = (await CheckAsync()).GetProperty("corrections");
        var ids = new[] { corrections[0].GetProperty("id").GetString(), corrections[4].GetProperty("alternatives")[0].GetProperty("id").GetString() };

        var (isError, text) = await _mcp.CallAsync("grammarly_apply", new { text = Text, ids });

        Assert.False(isError, text);
        var answer = JsonDocument.Parse(text).RootElement;
        Assert.Equal("She doesn't like the the rain becuase it is cold.", answer.GetProperty("text").GetString());
        Assert.Equal(2, answer.GetProperty("applied").GetArrayLength());
        Assert.Single(_grammarly.Connections);
    }

    [Fact]
    public async Task ApplyAll_ChecksTheText_AndAppliesEveryCorrectionWithAReplacement()
    {
        var (isError, text) = await _mcp.CallAsync("grammarly_apply", new { text = Text, all = true });

        Assert.False(isError, text);
        var answer = JsonDocument.Parse(text).RootElement;
        Assert.Equal("She doesn't like the rain because it's cold.", answer.GetProperty("text").GetString());
        Assert.Equal(4, answer.GetProperty("applied").GetArrayLength());
        var skipped = Assert.Single(answer.GetProperty("skipped").EnumerateArray());
        Assert.Contains("no replacement", skipped.GetProperty("reason").GetString());
        Assert.Single(_grammarly.Connections);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Apply_NeedsEitherIdsOrAll_ButNotBoth(bool giveIds, bool all)
    {
        var (isError, text) = await _mcp.CallAsync("grammarly_apply",
            giveIds ? new { text = Text, ids = new[] { "g1.x" }, all } : (object)new { text = Text, all });

        Assert.True(isError);
        Assert.Contains("either ids", text);
        Assert.Empty(_grammarly.Connections);
    }

    [Fact]
    public async Task Check_WithNoText_OrTooMuch_FailsWithoutAskingGrammarly()
    {
        var (emptyError, emptyText) = await _mcp.CallAsync("grammarly_check", new { text = "  " });
        var (longError, longText) = await _mcp.CallAsync("grammarly_check", new { text = new string('a', GrammarlyClient.MaxTextLength + 1) });

        Assert.True(emptyError);
        Assert.Contains("Give the text", emptyText);
        Assert.True(longError);
        Assert.Contains("in parts", longText);
        Assert.Empty(_grammarly.TokenRequests);
        Assert.Empty(_grammarly.Connections);
    }

    [Fact]
    public async Task Check_WhenGrammarlyWithdrawsTheGuestToken_GetsANewOneOnce_AndSucceeds()
    {
        await CheckAsync();
        _grammarly.RejectedTokens.Add(_grammarly.LastToken);

        var answer = await CheckAsync();

        Assert.Equal(5, answer.GetProperty("corrections").GetArrayLength());
        Assert.Equal(2, _grammarly.TokenRequests.Count);
        Assert.Equal(_grammarly.LastToken, _grammarly.Connections[^1].Token);
    }

    [Fact]
    public async Task Check_WhenGrammarlyRefusesTheNewTokenToo_SaysSo_WithoutAThirdTry()
    {
        _grammarly.RejectedTokens.UnionWith(["invented-guest-token-1", "invented-guest-token-2"]);

        var (isError, text) = await _mcp.CallAsync("grammarly_check", new { text = Text });

        Assert.True(isError);
        Assert.Contains("new guest token as well", text);
        Assert.Equal(2, _grammarly.TokenRequests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "403")]
    [InlineData(HttpStatusCode.TooManyRequests, "429")]
    public async Task ARefusedGuestToken_PausesEveryCheck_WithoutAskingGrammarlyAgain(HttpStatusCode status, string code)
    {
        _grammarly.TokenAnswers.Enqueue(status);

        var (isError, text) = await _mcp.CallAsync("grammarly_check", new { text = Text });
        var (againError, againText) = await _mcp.CallAsync("grammarly_apply", new { text = Text, all = true });

        Assert.True(isError);
        Assert.Contains(code, text);
        Assert.Contains("paused", text);
        Assert.True(againError);
        Assert.Contains("paused", againText);
        Assert.Single(_grammarly.TokenRequests);
        Assert.Empty(_grammarly.Connections);
    }

    [Fact]
    public async Task ARefusedConnection_PausesEveryCheck()
    {
        _grammarly.ConnectRefusals.Enqueue(HttpStatusCode.TooManyRequests);

        var (isError, text) = await _mcp.CallAsync("grammarly_check", new { text = Text });
        var (_, againText) = await _mcp.CallAsync("grammarly_check", new { text = Text });

        Assert.True(isError);
        Assert.Contains("429", text);
        Assert.Contains("paused", againText);
        Assert.Single(_grammarly.Connections);
    }

    [Fact]
    public async Task AConnectionThatCannotBeMade_IsReported_WithoutAPause()
    {
        _grammarly.ConnectRefusals.Enqueue(null);

        var (isError, text) = await _mcp.CallAsync("grammarly_check", new { text = Text });
        var answer = await CheckAsync();

        Assert.True(isError);
        Assert.Contains("could not be reached", text);
        Assert.DoesNotContain("paused", text);
        Assert.Equal(5, answer.GetProperty("corrections").GetArrayLength());
    }

    [Fact]
    public async Task Check_WhenGrammarlyClosesBeforeItFinishes_SaysSo()
    {
        _grammarly.Check = text => [FakeGrammarly.Alert(1, text, "dont", ["doesn't"]), null];

        var (isError, text) = await _mcp.CallAsync("grammarly_check", new { text = Text });

        Assert.True(isError);
        Assert.Contains("closed the connection", text);
    }

    [Fact]
    public async Task Check_WhenTheCheckerAnswersWithAnError_SaysSo()
    {
        _grammarly.Check = _ => [FakeGrammarly.Error("internal")];

        var (isError, text) = await _mcp.CallAsync("grammarly_check", new { text = Text });

        Assert.True(isError);
        Assert.Contains("(internal)", text);
    }

    [Fact]
    public async Task Check_SkipsAnAlertWithFieldsOfTheWrongKind_AndOneThatDoesNotLineUpWithTheText()
    {
        _grammarly.Check = text =>
        [
            """{"action":"alert","id":"not-a-number","begin":4,"end":8,"replacements":["x"]}""",
            """{"action":"alert","id":5,"begin":null,"end":{"a":1},"replacements":["x"]}""",
            """{"action":"alert","id":6,"begin":4,"end":8,"highlightBegin":4,"highlightEnd":8,"highlightText":"rain","replacements":["x"]}""",
            FakeGrammarly.Alert(1, text, "dont", ["doesn't"]),
            """{"action":"error","error":{"odd":true},"severity":"warn"}""",
            FakeGrammarly.Finished(),
        ];

        var answer = await CheckAsync();

        Assert.Equal("dont", Assert.Single(answer.GetProperty("corrections").EnumerateArray()).GetProperty("original").GetString());
    }

    [Fact]
    public async Task Check_WhenTheCheckerSendsALongError_ReportsOnlyAShortPlainName()
    {
        _grammarly.Check = _ => [FakeGrammarly.Error("server_busy <script>" + new string('x', 500))];

        var (isError, text) = await _mcp.CallAsync("grammarly_check", new { text = Text });

        Assert.True(isError);
        Assert.Contains("(server_busyscript", text);
        Assert.DoesNotContain("<", text);
        Assert.DoesNotContain(new string('x', 100), text);
    }

    [Fact]
    public async Task Check_WhenTheConnectionFailsWhileSending_SaysSo()
    {
        _grammarly.FailSends = true;

        var (isError, text) = await _mcp.CallAsync("grammarly_check", new { text = Text });

        Assert.True(isError);
        Assert.Contains("connection to Grammarly's checker failed", text);
    }

    [Fact]
    public async Task Apply_WithMoreIdsThanAnyCheckReturns_FailsAtOnce()
    {
        var ids = Enumerable.Range(0, GrammarlyTools.MaxIds + 1).Select(i => $"g1.{i}").ToArray();

        var (isError, text) = await _mcp.CallAsync("grammarly_apply", new { text = Text, ids });

        Assert.True(isError);
        Assert.Contains("at most", text);
    }

    [Fact]
    public async Task Apply_ThroughTheTool_SkipsACorrectionWhoseTextChanged()
    {
        var id = (await CheckAsync()).GetProperty("corrections")[0].GetProperty("id").GetString();

        var (isError, text) = await _mcp.CallAsync("grammarly_apply", new { text = "She does not like rain.", ids = new[] { id } });

        Assert.False(isError, text);
        var answer = JsonDocument.Parse(text).RootElement;
        Assert.Equal("She does not like rain.", answer.GetProperty("text").GetString());
        Assert.Contains("check the text again", answer.GetProperty("skipped")[0].GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Check_KeepsTheLatestVersionOfAnAlert_DropsARemovedOne_AndIgnoresAWarning()
    {
        _grammarly.Check = text =>
        [
            FakeGrammarly.Alert(1, text, "dont", ["don't"]),
            FakeGrammarly.Alert(2, text, "becuase", ["because"]),
            FakeGrammarly.Warning(9),
            FakeGrammarly.Alert(1, text, "dont", ["doesn't"]),
            FakeGrammarly.Remove(2),
            FakeGrammarly.Finished(),
        ];

        var answer = await CheckAsync();

        var correction = Assert.Single(answer.GetProperty("corrections").EnumerateArray());
        Assert.Equal("doesn't", correction.GetProperty("replacement").GetString());
        Assert.Equal(JsonValueKind.Null, answer.GetProperty("overallScore").ValueKind);
        Assert.Equal(JsonValueKind.Null, answer.GetProperty("note").ValueKind);
    }
}
