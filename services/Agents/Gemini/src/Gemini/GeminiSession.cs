using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Multiplex.Sites.Google.Web;

namespace Multiplex.Agents.Gemini;

/// <summary>
/// One person's signed-in Google session as Add to Gemini needs it (#316): the account's email, the Cookie header for
/// gemini.google.com, and the one for myaccount.google.com, where Google keeps the notice a person agrees to before an app
/// is linked. <see cref="ToString"/> never prints a cookie.
/// </summary>
public sealed record GeminiSession(string Email, string Cookie, string? AccountCookie, DateTimeOffset? CapturedAt = null)
{
    public override string ToString() => $"GeminiSession {{ Email = {Email}, CapturedAt = {CapturedAt:O} }}";

    public string ToJson()
    {
        var root = new JsonObject { ["email"] = Email, ["cookie"] = Cookie };
        if (AccountCookie is not null) root["account_cookie"] = AccountCookie;
        if (CapturedAt is { } at) root["captured_at"] = at.ToString("O", CultureInfo.InvariantCulture);
        return root.ToJsonString();
    }

    /// <summary>Reads a stored session; null when it is not one, or lacks the email or Google's sign-in cookie. Never throws.</summary>
    public static GeminiSession? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var (email, cookie, account) = (Text(root, "email"), Text(root, "cookie"), Text(root, "account_cookie"));
            if (!email.Contains('@') || cookie.Any(char.IsControl) || account.Any(char.IsControl) || GoogleCookies.Value(cookie, GoogleCookies.Sapisid) is null)
                return null;
            return new GeminiSession(GoogleSignIn.AccountId(email), cookie, account.Length == 0 ? null : account,
                DateTimeOffset.TryParse(Text(root, "captured_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
}
