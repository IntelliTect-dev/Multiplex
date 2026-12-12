using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Multiplex.Sites.Pushover;

/// <summary>
/// A signed-in pushover.net session: the site's cookies, the account's e-mail, and an id derived from the account's user
/// key (a hash, so the key itself is never stored here). Replaying the cookies acts as the account: keep it encrypted.
/// </summary>
public sealed record PushoverSession(
    [property: JsonPropertyName("cookies")] IReadOnlyDictionary<string, string> Cookies,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("account_id")] string AccountId)
{
    private static readonly JsonSerializerOptions s_json = new();

    public string ToJson() => JsonSerializer.Serialize(this, s_json);

    /// <summary>The session in <paramref name="json"/>, or null when it is not one.</summary>
    public static PushoverSession? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var session = JsonSerializer.Deserialize<PushoverSession>(json, s_json);
            return session is { Cookies.Count: > 0, AccountId.Length: > 0 } ? session : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The account id for a user key: the first 16 bytes of its SHA-256, as hex. Stable, and not the key.</summary>
    public static string AccountIdOf(string userKey) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(userKey)), 0, 16);

    /// <summary>The cookies as a <c>Cookie</c> header value.</summary>
    internal string CookieHeader => string.Join("; ", Cookies.Select(c => $"{c.Key}={c.Value}"));

    /// <summary>Never the cookies: a session printed or logged by mistake gives nothing away.</summary>
    public override string ToString() => $"PushoverSession {{ Email = {Email}, AccountId = {AccountId} }}";
}
