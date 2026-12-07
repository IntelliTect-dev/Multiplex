using System.Text;
using System.Text.Json;

namespace Multiplex.Agents.ChatGpt;

/// <summary>
/// What Multiplex keeps of a person's ChatGPT sign-in (#316): the access token ChatGPT's own pages use, the
/// account it acts in, and a device id Multiplex makes once and sends on every call, as the web app does.
/// </summary>
/// <remarks>
/// The person signs in to ChatGPT in their own browser, then opens <see cref="SessionPage"/> there and pastes
/// what it shows. Multiplex never signs in for them, so it never meets ChatGPT's bot checks (Sentinel,
/// Turnstile, email codes). Only these fields are kept: the session cookies are not needed by the connector
/// calls, and the token alone is enough to read the whole account, so nothing more is stored.
/// </remarks>
public sealed record ChatGptSession(string AccessToken, string? AccountId, string DeviceId, DateTimeOffset? ExpiresAt)
{
    /// <summary>ChatGPT's page that shows the signed-in person's session as JSON.</summary>
    public const string SessionPage = "https://chatgpt.com/api/auth/session";

    /// <summary>Whether the token has passed its expiry (a token with no known expiry is taken as current).</summary>
    public bool IsExpired(DateTimeOffset now) => ExpiresAt is { } at && at <= now;

    /// <summary>
    /// Reads what <see cref="SessionPage"/> shows: <c>accessToken</c> (required), <c>account.id</c> and
    /// <c>expires</c>. The token's own expiry, when it carries one, wins over <c>expires</c>, which is the
    /// cookie's. Throws <see cref="FormatException"/>, with a message a person can act on, for anything else.
    /// </summary>
    public static ChatGptSession Parse(string pasted, string? deviceId = null)
    {
        if (string.IsNullOrWhiteSpace(pasted))
            throw new FormatException("Nothing was pasted. Open " + SessionPage + " while signed in to ChatGPT and copy everything it shows.");
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(pasted.Trim());
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new FormatException("That is not what " + SessionPage + " shows. Copy the whole page: it starts with { and ends with }.");
        }
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("accessToken", out var token) || token.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(token.GetString()))
            throw new FormatException("The pasted text has no access token. Sign in to ChatGPT first, then open " + SessionPage + " again.");

        string? accountId = root.TryGetProperty("account", out var account) && account.ValueKind == JsonValueKind.Object
            && account.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
        DateTimeOffset? expires = root.TryGetProperty("expires", out var e) && e.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(e.GetString(), out var parsed) ? parsed : null;
        var accessToken = token.GetString()!.Trim();
        return new ChatGptSession(accessToken, accountId, deviceId ?? Guid.NewGuid().ToString(),
            TokenExpiry(accessToken) ?? expires);
    }

    /// <summary>The <c>exp</c> of a JWT access token, or null when the token is not a readable JWT.</summary>
    internal static DateTimeOffset? TokenExpiry(string token)
    {
        var parts = token.Split('.');
        if (parts.Length != 3) return null;
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
            return doc.RootElement.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The session as stored (JSON), and back.</summary>
    public string ToJson() => JsonSerializer.Serialize(this);

    public static ChatGptSession FromJson(string json) =>
        JsonSerializer.Deserialize<ChatGptSession>(json) ?? throw new FormatException("The stored ChatGPT session is empty.");

    /// <summary>Never prints the token.</summary>
    public override string ToString() => $"ChatGptSession {{ AccountId = {AccountId}, ExpiresAt = {ExpiresAt} }}";
}
