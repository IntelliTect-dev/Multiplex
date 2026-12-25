using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Multiplex.Sites.Google.Web;

namespace Multiplex.Sites.GoogleRecorder;

/// <summary>
/// One person's signed-in Google session for Google Recorder: the account's email, the Cookie header, and when it was
/// captured. The server, the PowerShell module and the shared Bitwarden copy all keep it as the same JSON.
/// <see cref="ToString"/> never prints the cookie.
/// </summary>
public sealed record GoogleRecorderSession(string Email, string Cookie, DateTimeOffset? CapturedAt = null)
{
    /// <summary>The cookie Google's API authorization is computed from.</summary>
    internal const string AuthorizationCookie = "SAPISID";

    public override string ToString() => $"GoogleRecorderSession {{ Email = {Email}, CapturedAt = {CapturedAt:O} }}";

    public string ToJson()
    {
        var root = new JsonObject { ["email"] = Email, ["cookie"] = Cookie };
        if (CapturedAt is { } at) root["captured_at"] = at.ToString("O", CultureInfo.InvariantCulture);
        return root.ToJsonString();
    }

    /// <summary>Reads a stored session; null when it is not one, or lacks the email or the cookie. Never throws.</summary>
    public static GoogleRecorderSession? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var (email, cookie) = (Text(root, "email"), Text(root, "cookie"));
            if (!email.Contains('@') || cookie.Length == 0 || cookie.Any(char.IsControl)) return null;
            return new GoogleRecorderSession(GoogleSignIn.AccountId(email), cookie,
                DateTimeOffset.TryParse(Text(root, "captured_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The value of one cookie of a Cookie header, or null.</summary>
    internal static string? CookieValue(string cookie, string name) =>
        cookie.Split(';', StringSplitOptions.TrimEntries)
            .Where(pair => pair.StartsWith(name + "=", StringComparison.Ordinal) && pair.Length > name.Length + 1)
            .Select(pair => pair[(name.Length + 1)..])
            .FirstOrDefault();

    private static string Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
}

/// <summary>Google did not show this session as signed in to its account: renew it, or sign in again.</summary>
public sealed class GoogleRecorderSignedOutException(string message) : SiteException(message);

/// <summary>An input the client refuses before any request, in words the caller can act on.</summary>
public sealed class GoogleRecorderInputException(string message) : SiteException(message);
