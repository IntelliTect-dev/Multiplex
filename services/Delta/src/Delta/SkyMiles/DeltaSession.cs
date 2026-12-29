using System.Text.Json;
using System.Text.Json.Nodes;

namespace Multiplex.Sites.Delta.SkyMiles;

/// <summary>
/// A signed-in delta.com session, as the mirrored browser sign-in captured it: the Cookie header each Delta host gets,
/// and the sign-in tokens Delta's own pages sent, by the host they sent each to. Delta's pages get a token per app
/// (account pages, shopping), so a call uses the token its host last saw, else the account pages' token. A session
/// lasts about 30 minutes and has no refresh token: only a browser renews it (PingOne Protect), issue #343.
/// </summary>
/// <param name="AccountId">The SkyMiles number: the account the session belongs to.</param>
/// <param name="Cookies">The Cookie header (<c>name=value; ...</c>) per host, such as <c>www.delta.com</c>.</param>
/// <param name="Tokens">The bearer token last seen per host, such as <c>www.delta.com</c> or <c>offer-api-prd.delta.com</c>.</param>
public sealed record DeltaSession(
    string AccountId,
    IReadOnlyDictionary<string, string> Cookies,
    IReadOnlyDictionary<string, string> Tokens,
    DateTimeOffset CapturedAt)
{
    public const string AccountHost = "www.delta.com";

    public const string ShopHost = "offer-api-prd.delta.com";

    /// <summary>The only hosts a session's cookies and tokens are ever sent to.</summary>
    public static bool IsSessionHost(string host) =>
        host.Equals(AccountHost, StringComparison.OrdinalIgnoreCase) || host.Equals(ShopHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>The Cookie header for <paramref name="host"/>: its own, else the account pages'; none for another host.</summary>
    public string? CookieFor(string host) =>
        !IsSessionHost(host) ? null
        : Cookies.TryGetValue(host, out var own) ? own
        : Cookies.TryGetValue(AccountHost, out var account) ? account
        : null;

    /// <summary>Whether the sign-in captured a token minted for <paramref name="host"/> itself.</summary>
    public bool HasOwnToken(string host) => Tokens.ContainsKey(host);

    /// <summary>The token to send to <paramref name="host"/>: its own, else the account pages'; none for another host.</summary>
    public string? TokenFor(string host) =>
        !IsSessionHost(host) ? null
        : Tokens.TryGetValue(host, out var own) ? own
        : Tokens.TryGetValue(AccountHost, out var account) ? account
        : null;

    public string ToJson() => new JsonObject
    {
        ["accountId"] = AccountId,
        ["cookies"] = Map(Cookies),
        ["tokens"] = Map(Tokens),
        ["capturedAt"] = CapturedAt.ToString("O"),
    }.ToJsonString();

    private static JsonObject Map(IReadOnlyDictionary<string, string> map) =>
        new(map.Select(t => KeyValuePair.Create(t.Key, (JsonNode?)JsonValue.Create(t.Value))));

    private static Dictionary<string, string> ReadMap(JsonElement root, string name)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty(name, out var t) && t.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in t.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { Length: > 0 } v) map[p.Name] = v;
            }
        }
        return map;
    }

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
            if (string.IsNullOrEmpty(account)) return null;
            var cookies = ReadMap(root, "cookies");
            if (!cookies.ContainsKey(AccountHost)) return null;
            var tokens = ReadMap(root, "tokens");
            var at = root.TryGetProperty("capturedAt", out var when) && when.ValueKind == JsonValueKind.String
                     && DateTimeOffset.TryParse(when.GetString(), out var parsed) ? parsed : DateTimeOffset.MinValue;
            return new DeltaSession(account, cookies, tokens, at);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
