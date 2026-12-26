using System.Net;
using System.Text;
using System.Text.Json;

namespace Multiplex.Agents.Gemini.Tests;

/// <summary>
/// Stands in for Google's hosts, with the recording's shapes and made-up values: one custom app's whole life, from its
/// start to its deletion. It keeps what it was sent.
/// </summary>
public sealed class FakeGemini : HttpMessageHandler
{
    public const string Email = "tester@example.com";
    public const string McpUrl = "https://mx.example.test/amazon/mcp";
    public const string ServiceId = "user_bound_custom-mcp-0123456789abcdef01234567";
    public const string AuthorizeUrl = "https://mx.example.test/oauth/authorize?response_type=code&redirect_uri=" + GeminiAgentClient.RedirectPrefix + ServiceId + "&state=st-1";
    public static readonly string LinkToken = new('L', 120);

    public static GeminiSession Session { get; } = new(Email, "SID=sid-1; SAPISID=sap-1; OSID=gemini-1", "SID=sid-1; SAPISID=sap-1; OSID=account-1");

    public sealed record Seen(string Method, Uri Url, IReadOnlyDictionary<string, string> Headers, string? Body)
    {
        public string? Rpc => System.Web.HttpUtility.ParseQueryString(Url.Query)["rpcids"];
    }

    public List<Seen> Requests { get; } = [];

    /// <summary>The apps on the account, as <c>[id, url, name, serviceId]</c>.</summary>
    public List<(string Id, string Url, string Name, string ServiceId)> Apps { get; } = [];

    /// <summary>The MCP server whose sign-in address Google returns.</summary>
    public string AuthorizeOrigin { get; set; } = "https://mx.example.test";

    /// <summary>When set, answers a request before the fake does.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Override { get; set; }

    public JsonElement ArgumentsOf(string rpc)
    {
        var form = System.Web.HttpUtility.ParseQueryString(Requests.Last(r => r.Rpc == rpc).Body!);
        using var outer = JsonDocument.Parse(form["f.req"]!);
        return JsonDocument.Parse(outer.RootElement[0][0][1].GetString()!).RootElement;
    }

    public JsonElement LinkingBody(string method) => JsonDocument.Parse(Requests.Last(r => r.Url.AbsolutePath.EndsWith("/" + method, StringComparison.Ordinal)).Body!).RootElement;

    public static HttpResponseMessage Text(string body, string type = "application/json", HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, type) };

    public static HttpResponseMessage Redirect(string to)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Redirect);
        response.Headers.TryAddWithoutValidation("Location", to);
        return response;
    }

    public static string Frame(string rpc, object? payload)
    {
        var line = JsonSerializer.Serialize(new object?[] { new object?[] { "wrb.fr", rpc, JsonSerializer.Serialize(payload), null, null, null, "generic" } });
        return $")]}}'\n\n{line.Length}\n{line}\n";
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var headers = request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(",", h.Value));
        var seen = new Seen(request.Method.Method, request.RequestUri!, headers, request.Content is null ? null : await request.Content.ReadAsStringAsync(ct));
        lock (Requests) Requests.Add(seen);
        if (Override?.Invoke(request) is { } answer) return answer;
        return (seen.Url.Host, seen.Url.AbsolutePath) switch
        {
            ("gemini.google.com", "/app") => Text(Page, "text/html"),
            ("gemini.google.com", _) => Text(Rpc(seen)),
            ("accountlinking-pa.clients6.google.com", var p) when p.EndsWith("/StartLinkingSession", StringComparison.Ordinal) => Text(Started.Replace("https://mx.example.test", AuthorizeOrigin)),
            ("accountlinking-pa.clients6.google.com", var p) when p.EndsWith("/FinishOAuth", StringComparison.Ordinal) =>
                Text(JsonSerializer.Serialize(new object?[] { new object?[] { ServiceId, new object?[] { null, null, new[] { "amazon" } } } })),
            ("myaccount.google.com", var p) when p.EndsWith("/usage/notice", StringComparison.Ordinal) => Text(Notice, "text/html"),
            ("myaccount.google.com", _) => Text(Frame("DNLOOe", Array.Empty<object>())),
            ("oauth-redirect.googleusercontent.com", _) => Redirect("https://gemini.google.com/devmode?custom_mcp_action=auth_complete#au=0&redirect_state=redeemed-1"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    private string Rpc(Seen seen)
    {
        switch (seen.Rpc)
        {
            case "DGBTId":
                return Frame("DGBTId", new object?[] { true, ServiceId, new[] { "SCOPE_A", "SCOPE_B" }, new[] { 1796873942L, 450250000L }, McpUrl });
            case "zNDWgf":
                return Frame("zNDWgf", new object?[] { new object?[] { "Amazon", "1.0" } });
            case "wZoKRb":
                var given = ArgumentsOf("wZoKRb")[0];
                Apps.Add(("app-1", given[1].GetString()!, given[2].GetString()!, ServiceId));
                return Frame("wZoKRb", new object?[] { Entry(Apps[^1]) });
            case "CXdTEd":
                Apps.RemoveAll(a => a.Id == ArgumentsOf("CXdTEd")[0].GetString());
                return Frame("CXdTEd", Array.Empty<object>());
            default:
                return Frame("SFvMZb", Apps.Count == 0 ? [] : new object?[] { Apps.Select(Entry).ToArray() });
        }
    }

    private static object?[] Entry((string Id, string Url, string Name, string ServiceId) a) =>
        [a.Id, a.Url, a.Name, null, null, null, new[] { 1, 0 }, new[] { 1796873942L, 0L }, "", "", a.ServiceId, new[] { "SCOPE_A" }, a.Url];

    public const string Page = $$"""<html><script>window.WIZ_global_data = {"SNlM0e":"page-at-token","FdrFJe":"-123456","cfb2h":"boq_gemini_1","oPEP7c":"{{Email}}"};</script></html>""";

    private const string NoticeAddress = "https://myaccount.google.com/u/0/accountlinking/usage/notice?session_key=key-1&hl=en&sv=sv-1";

    private static readonly string Started = JsonSerializer.Serialize(new object?[]
    {
        new[] { AuthorizeUrl }, null, null, null, Array.Empty<object>(), null,
        new object?[] { new object?[] { new object?[] { 1, "https://myaccount.google.com/u/0/accountlinking/usage/info?session_key=key-1" }, new object?[] { 2, NoticeAddress } } },
    });

    public static readonly string Notice = $$$"""
        <html><script>window.WIZ_global_data = {"SNlM0e":"notice-at-token","FdrFJe":"789","cfb2h":"boq_account_1","thykhd":"consent-token-1\u003d"};</script>
        <body><main>
        <h1><span>Link your Google Account and [Custom] Mx account<input type="hidden" name="__msgId__" value="t1="></span></h1>
        <section><div>This link will be available where you're signed in.<input type="hidden" name="__msgId__" value="p1="></div></section>
        <section><h2><span>Google may be able to<input type="hidden" name="__msgId__" value="h1="></span></h2></section>
        <section data-expand-type="1"><header><h3><button type="button"><span>Execute server tools<input type="hidden" name="__msgId__" value="s1="></span></button></h3></header>
          <div data-initially-hidden="true"><ul><li><div>Trigger tools for you<input type="hidden" name="__msgId__" value="d1="></div></li></ul></div></section>
        <section data-expand-type="1"><header><h3><button type="button"><span>Share data with [Custom] Mx<input type="hidden" name="__msgId__" value="s1="></span></button></h3></header>
          <div data-initially-hidden="true"><ul><li><div>Info from your prompts<input type="hidden" name="__msgId__" value="d1="></div></li></ul></div></section>
        <div>Review Google's <a href="https://policies.google.com/privacy">Privacy Policy</a> and <a href="javascript:alert(1)">Terms</a>.<input type="hidden" name="__msgId__" value="p2="><input type="hidden" name="__msgId__" value="p3="></div>
        <div><button type="button"><span>Cancel</span></button><button type="button"><span>Agree and continue</span></button><input type="hidden" name="__msgId__" value="b1="><input type="hidden" name="__msgId__" value="b2="></div>
        </main><script>AF_initDataCallback({key: 'ds:0', hash: '1', data:[[[1,2],["https://mx.example.test"]],["[Custom] Mx","https://x.example/i.png",null],[[65,"Execute server tools"]],"{{{LinkToken}}}"]], sideChannel: {}});</script></body></html>
        """;
}
