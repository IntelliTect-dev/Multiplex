using System.Text.Json;
using System.Text.Json.Nodes;

namespace Multiplex.Sites.Delta.SkyMiles;

/// <summary>
/// A signed-in delta.com session, as the mirrored browser sign-in captured it: delta.com's cookies as one Cookie header,
/// and the sign-in tokens Delta's own pages sent, by the host they sent each to. Delta's pages get a token per app
/// (account pages, shopping), so a call uses the token its host last saw, else the account pages' token. A session
/// lasts about 30 minutes and has no refresh token: only a browser renews it (PingOne Protect), issue #343.
/// </summary>
/// <param name="AccountId">The SkyMiles number: the account the session belongs to.</param>
/// <param name="Cookie">delta.com's cookies, <c>name=value; ...</c>.</param>
/// <param name="Tokens">The bearer token last seen per host, such as <c>www.delta.com</c> or <c>offer-api-prd.delta.com</c>.</param>
public sealed record DeltaSession(string AccountId, string Cookie, IReadOnlyDictionary<string, string> Tokens, DateTimeOffset CapturedAt)
{
    public const string AccountHost = "www.delta.com";

    /// <summary>The token to send to <paramref name="host"/>: its own, else the account pages' token, else any.</summary>
    public string? TokenFor(string host) =>
        Tokens.TryGetValue(host, out var own) ? own
        : Tokens.TryGetValue(AccountHost, out var account) ? account
        : Tokens.Values.FirstOrDefault();

    public string ToJson() => new JsonObject
    {
        ["accountId"] = AccountId,
        ["cookie"] = Cookie,
        ["tokens"] = new JsonObject(Tokens.Select(t => KeyValuePair.Create(t.Key, (JsonNode?)JsonValue.Create(t.Value)))),
        ["capturedAt"] = CapturedAt.ToString("O"),
    }.ToJsonString();

    /// <summary>A stored session, or null when it is missing or not one of these.</summary>
    public static DeltaSession? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var account = root.TryGetProperty("accountId", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            var cookie = root.TryGetProperty("cookie", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            if (string.IsNullOrEmpty(account) || string.IsNullOrEmpty(cookie)) return null;
            var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("tokens", out var t) && t.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in t.EnumerateObject())
                {
                    if (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { Length: > 0 } v) tokens[p.Name] = v;
                }
            }
            var at = root.TryGetProperty("capturedAt", out var when) && when.ValueKind == JsonValueKind.String
                     && DateTimeOffset.TryParse(when.GetString(), out var parsed) ? parsed : DateTimeOffset.MinValue;
            return new DeltaSession(account, cookie, tokens, at);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
