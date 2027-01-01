using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Multiplex.Web.Services.Grammarly;

namespace Multiplex.Tests.Services.Grammarly;

/// <summary>
/// A stand-in for Grammarly: its guest-token service (an <see cref="HttpMessageHandler"/>) and its checker socket (an
/// <see cref="IGrammarlySocketFactory"/>). It answers in the shapes Grammarly's own messages have (the service README's Protocol section),
/// with invented text, ids and tokens only: nothing here was copied from a recording.
/// </summary>
public sealed class FakeGrammarly : HttpMessageHandler, IGrammarlySocketFactory
{
    private int _issued;

    /// <summary>Every guest-token request: its headers and body.</summary>
    public List<(Dictionary<string, string> Headers, string Body)> TokenRequests { get; } = [];

    /// <summary>Answers for the next token requests; OK once it is empty.</summary>
    public Queue<HttpStatusCode> TokenAnswers { get; } = new();

    public int ExpiresIn { get; set; } = 3600;

    /// <summary>Every request for who the signed-in account is or what its plan is.</summary>
    public List<(Uri Url, Dictionary<string, string> Headers)> AccountRequests { get; } = [];

    /// <summary>Grammarly's answers to those two; null for a refusal (HTTP 403).</summary>
    public string? User { get; set; } = """{"id":"invented","email":"invented@example.com","anonymous":false}""";
    public string? Subscription { get; set; } = """{"isPremium":true}""";

    /// <summary>Tokens the checker answers <c>not_authorized</c> to.</summary>
    public HashSet<string> RejectedTokens { get; } = [];

    /// <summary>Refusals for the next connections (an HTTP status, or null for no answer at all); none once it is empty.</summary>
    public Queue<HttpStatusCode?> ConnectRefusals { get; } = new();

    /// <summary>What the checker sends after it takes the text: alerts, removes, then a finished (or not).</summary>
    public Func<string, IEnumerable<string?>> Check { get; set; } = _ => [Finished()];

    public List<Connection> Connections { get; } = [];

    /// <summary>Every send fails as a dropped connection does.</summary>
    public bool FailSends { get; set; }

    /// <summary>Completes when a connection has been given the text.</summary>
    public TaskCompletionSource Submitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string LastToken => $"invented-guest-token-{_issued}";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
        if (request.RequestUri == GrammarlyClient.UserUrl || request.RequestUri == GrammarlyClient.SubscriptionUrl)
        {
            lock (AccountRequests) AccountRequests.Add((request.RequestUri, headers));
            return (request.RequestUri == GrammarlyClient.UserUrl ? User : Subscription) is { } json
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.Forbidden);
        }
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        lock (TokenRequests) TokenRequests.Add((headers, body));
        Assert.Equal(GrammarlyClient.TokenUrl, request.RequestUri);
        var status = TokenAnswers.TryDequeue(out var s) ? s : HttpStatusCode.OK;
        if (status != HttpStatusCode.OK) return new HttpResponseMessage(status);
        _issued++;
        var answer = new JsonObject { ["access_token"] = LastToken, ["token_type"] = "Bearer", ["expires_in"] = ExpiresIn };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(answer.ToJsonString(), Encoding.UTF8, "application/json"),
        };
    }

    public Task<IGrammarlySocket> ConnectAsync(Uri url, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var connection = new Connection(this, url, new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase));
        lock (Connections) Connections.Add(connection);
        if (ConnectRefusals.TryDequeue(out var refusal))
            throw new GrammarlyConnectException(refusal, "refused");
        return Task.FromResult<IGrammarlySocket>(connection);
    }

    /// <summary>One connection to the fake checker.</summary>
    public sealed class Connection(FakeGrammarly grammarly, Uri url, Dictionary<string, string> headers) : IGrammarlySocket
    {
        private readonly Channel<string?> _toClient = Channel.CreateUnbounded<string?>();

        public Uri Url { get; } = url;
        public Dictionary<string, string> Headers { get; } = headers;
        public List<JsonElement> Sent { get; } = [];
        public bool Disposed { get; private set; }

        /// <summary>What the connection was opened with: a guest's access token, or a signed-in account's <c>grauth</c> cookie.</summary>
        public string Token =>
            System.Web.HttpUtility.ParseQueryString(Url.Query)["accessToken"]
            ?? (Headers.TryGetValue("Cookie", out var cookie)
                ? cookie.Split("; ").FirstOrDefault(c => c.StartsWith("grauth=", StringComparison.Ordinal))?["grauth=".Length..] ?? ""
                : "");

        public Task SendAsync(string message, CancellationToken ct)
        {
            if (grammarly.FailSends) throw new System.Net.WebSockets.WebSocketException("dropped");
            var root = JsonDocument.Parse(message).RootElement.Clone();
            Sent.Add(root);
            switch (root.GetProperty("action").GetString())
            {
                case "start" when grammarly.RejectedTokens.Contains(Token):
                    Reply(new JsonObject { ["error"] = "not_authorized", ["action"] = "error", ["id"] = 0 }.ToJsonString());
                    _toClient.Writer.TryWrite(null);
                    break;
                case "start":
                    Reply(new JsonObject { ["sid"] = 1, ["action"] = "start", ["id"] = 0 }.ToJsonString());
                    break;
                case "submit_ot":
                    var text = root.GetProperty("deltas")[0].GetProperty("ops")[0].GetProperty("insert").GetString()!;
                    Assert.EndsWith("\n", text);
                    Reply(new JsonObject { ["rev"] = 0, ["action"] = "submit_ot", ["id"] = 1 }.ToJsonString());
                    foreach (var reply in grammarly.Check(text[..^1])) Reply(reply);
                    grammarly.Submitted.TrySetResult();
                    break;
            }
            return Task.CompletedTask;
        }

        private void Reply(string? message) => _toClient.Writer.TryWrite(message);

        public async Task<string?> ReceiveAsync(CancellationToken ct) => await _toClient.Reader.ReadAsync(ct);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// An alert, shaped as Grammarly sends one, for the <paramref name="occurrence"/>th <paramref name="span"/> in
    /// <paramref name="text"/>.
    /// </summary>
    public static string Alert(
        long id,
        string text,
        string span,
        string[] replacements,
        int occurrence = 1,
        bool free = true,
        bool fullSentence = false,
        string category = "Misspelled",
        string group = "Spelling",
        string outcome = "Correctness",
        string title = "Misspelled word",
        string minicardTitle = "Fix spelling",
        string explanation = "<p>The word <b>x</b> is not spelled right.\n",
        bool withOperations = true)
    {
        var begin = -1;
        for (var i = 0; i < occurrence; i++) begin = text.IndexOf(span, begin + 1, StringComparison.Ordinal);
        Assert.True(begin >= 0, $"'{span}' is not in the text");
        var end = begin + span.Length;
        var extra = new JsonObject { ["priority"] = "2", ["highlight_rendered"] = "always" };
        if (fullSentence) extra["full_sentence_rewrite"] = "true";
        return new JsonObject
        {
            ["point"] = "InventedPoint",
            ["explanation"] = explanation,
            ["free"] = free,
            ["category"] = category,
            ["title"] = title,
            ["minicardTitle"] = minicardTitle,
            ["begin"] = begin,
            ["end"] = end,
            ["text"] = span,
            ["group"] = group,
            ["rev"] = 0,
            ["highlightBegin"] = begin,
            ["highlightEnd"] = end,
            ["highlightText"] = span,
            ["replacements"] = new JsonArray([.. replacements.Select(r => (JsonNode)r)]),
            ["transformJson"] = withOperations ? Operations(begin, end, replacements) : null,
            ["impact"] = "critical",
            ["extra_properties"] = extra,
            ["cardLayout"] = new JsonObject { ["category"] = "General", ["group"] = group, ["outcome"] = outcome },
            ["action"] = "alert",
            ["id"] = id,
        }.ToJsonString();
    }

    /// <summary>Grammarly's own form of each replacement: Quill operations from a little before the span.</summary>
    private static JsonObject Operations(int begin, int end, string[] replacements)
    {
        var start = Math.Max(0, begin - 3);
        return new JsonObject
        {
            ["context"] = new JsonObject { ["s"] = start, ["e"] = end },
            ["highlights"] = new JsonArray(new JsonObject { ["s"] = begin - start, ["e"] = end - start, ["type"] = "main" }),
            ["alternatives"] = new JsonArray([.. replacements.Select(r => (JsonNode)new JsonObject
            {
                ["ops"] = new JsonArray(
                    new JsonObject { ["retain"] = begin - start },
                    new JsonObject { ["delete"] = end - begin, ["attributes"] = new JsonObject { ["type"] = "main" } },
                    new JsonObject { ["insert"] = r, ["attributes"] = new JsonObject { ["type"] = "main" } }),
            })]),
        };
    }

    /// <summary>
    /// A missing mark, as Grammarly sends one: it inserts <paramref name="mark"/> before <paramref name="word"/> and
    /// underlines the word, so the replacement is the mark alone and the highlight is not the edit.
    /// </summary>
    public static string MissingMark(long id, string text, string word, string mark)
    {
        var at = text.IndexOf(" " + word, StringComparison.Ordinal);
        Assert.True(at >= 0, $"' {word}' is not in the text");
        var start = Math.Max(0, at - 4);
        return new JsonObject
        {
            ["free"] = true,
            ["category"] = "Punctuation",
            ["title"] = "Missing comma",
            ["minicardTitle"] = "Fix punctuation",
            ["explanation"] = "<p>A comma is needed here.\n",
            ["begin"] = at,
            ["end"] = at,
            ["group"] = "Punctuation",
            ["highlightBegin"] = at + 1,
            ["highlightEnd"] = at + 1 + word.Length,
            ["highlightText"] = word,
            ["replacements"] = new JsonArray(mark),
            ["transformJson"] = new JsonObject
            {
                ["context"] = new JsonObject { ["s"] = start, ["e"] = at + 1 + word.Length },
                ["alternatives"] = new JsonArray(new JsonObject
                {
                    ["ops"] = new JsonArray(
                        new JsonObject { ["retain"] = at - start },
                        new JsonObject { ["insert"] = mark, ["attributes"] = new JsonObject { ["type"] = "main" } },
                        new JsonObject { ["retain"] = 1 },
                        new JsonObject { ["retain"] = word.Length, ["attributes"] = new JsonObject { ["type"] = "important" } }),
                }),
            },
            ["cardLayout"] = new JsonObject { ["group"] = "Punctuation", ["outcome"] = "Correctness" },
            ["action"] = "alert",
            ["id"] = id,
        }.ToJsonString();
    }

    /// <summary>A paid suggestion Grammarly withholds: where it is, but no replacement and no <c>free</c>.</summary>
    public static string Withheld(long id, string text, string span)
    {
        var alert = JsonNode.Parse(Alert(id, text, span, [], category: "Rewrite", group: "Clarity", outcome: "Clarity", minicardTitle: "Improve your text"))!.AsObject();
        alert.Remove("free");
        alert["hidden"] = true;
        return alert.ToJsonString();
    }

    public static string Remove(long id) => new JsonObject { ["action"] = "remove", ["id"] = id }.ToJsonString();

    public static string Warning(long id) =>
        new JsonObject { ["error"] = "bad_request", ["severity"] = "warn", ["action"] = "error", ["id"] = id }.ToJsonString();

    public static string Error(string error) => new JsonObject { ["error"] = error, ["action"] = "error" }.ToJsonString();

    public static string Finished(int generalScore = -1, int premium = 0, double? correctness = null)
    {
        var finished = new JsonObject
        {
            ["sid"] = 1,
            ["rev"] = 0,
            ["generalScore"] = generalScore,
            ["scoresStatus"] = generalScore < 0 ? "TOO_SMALL" : "OK",
            ["premiumAlertsCount"] = premium,
            ["removed"] = new JsonArray(),
            ["checksStatus"] = "all_checks_succeeded",
            ["action"] = "finished",
        };
        if (correctness is { } c)
            finished["outcomeScores"] = new JsonObject { ["GeneralScore"] = generalScore / 100.0, ["Correctness"] = c, ["Clarity"] = 1 };
        return finished.ToJsonString();
    }
}
