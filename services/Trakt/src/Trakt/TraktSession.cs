using System.Text.Json;
using System.Text.Json.Serialization;

namespace Multiplex.Sites.Trakt;

/// <summary>
/// A signed-in Trakt account: the OAuth access and refresh tokens Trakt issued to this server's API app, when the
/// access token expires, and who the account is. Replaying the access token acts as the account: keep it encrypted.
/// Trakt's refresh tokens are single-use, so a renewed session must replace the stored one at once.
/// </summary>
/// <param name="ClientId">
/// The public client ID of the API app the tokens were issued to, the only one that can renew them; null for a session
/// stored before this was kept. The server and a PC may use different apps and share one stored session (#550).
/// </param>
public sealed record TraktSession(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("refresh_token")] string RefreshToken,
    [property: JsonPropertyName("expires_at")] DateTimeOffset ExpiresAt,
    [property: JsonPropertyName("account_id")] string AccountId,
    [property: JsonPropertyName("username")] string Username,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("client_id")] string? ClientId = null)
{
    private static readonly JsonSerializerOptions s_json = new();

    public string ToJson() => JsonSerializer.Serialize(this, s_json);

    /// <summary>The session in <paramref name="json"/>, or null when it is not one.</summary>
    public static TraktSession? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var session = JsonSerializer.Deserialize<TraktSession>(json, s_json);
            return session is { AccessToken.Length: > 0, AccountId.Length: > 0 } ? session : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>True when the access token expires within <paramref name="margin"/> of <paramref name="now"/>.</summary>
    public bool ExpiresWithin(TimeSpan margin, DateTimeOffset now) => ExpiresAt - margin <= now;

    /// <summary>Never the tokens: a session printed or logged by mistake gives nothing away.</summary>
    public override string ToString() => $"TraktSession {{ Username = {Username}, AccountId = {AccountId}, ExpiresAt = {ExpiresAt:o} }}";
}
