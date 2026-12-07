using System.Net;
using System.Text;

namespace Multiplex.Agents.ChatGpt.Tests;

/// <summary>Stands in for chatgpt.com: answers by method and path, and records every request with its body.</summary>
public sealed class FakeChatGpt : HttpMessageHandler
{
    public sealed record Seen(HttpMethod Method, string PathAndQuery, Dictionary<string, string> Headers, string? Body);

    private readonly Dictionary<string, Func<HttpResponseMessage>> _routes = new(StringComparer.Ordinal);

    public List<Seen> Requests { get; } = [];

    public FakeChatGpt On(string method, string path, string json, HttpStatusCode status = HttpStatusCode.OK, string mediaType = "application/json")
    {
        _routes[$"{method} {path}"] = () => new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, mediaType) };
        return this;
    }

    public HttpClient Client() => new(this);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var headers = request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(",", h.Value));
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        Requests.Add(new Seen(request.Method, request.RequestUri!.PathAndQuery, headers, body));
        return _routes.TryGetValue($"{request.Method} {request.RequestUri.AbsolutePath}", out var answer)
            ? answer()
            : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
    }
}
