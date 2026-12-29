using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Multiplex.Sites.Google.Web;

namespace Multiplex.Sites.GoogleTakeout;

/// <summary>
/// One person's signed-in Google session for Google Takeout: the account's email, the Cookie header, and when it was
/// captured.
/// <see cref="ToString"/> never prints the cookie.
/// </summary>
public sealed record GoogleTakeoutSession(string Email, string Cookie, DateTimeOffset? CapturedAt = null)
{
    /// <summary>A cookie Google sets only for a signed-in account.</summary>
    internal const string SignedInCookie = GoogleCookies.Sapisid;

    public override string ToString() => $"GoogleTakeoutSession {{ Email = {Email}, CapturedAt = {CapturedAt:O} }}";

    public string ToJson()
    {
        var root = new JsonObject { ["email"] = Email, ["cookie"] = Cookie };
        if (CapturedAt is { } at) root["captured_at"] = at.ToString("O", CultureInfo.InvariantCulture);
        return root.ToJsonString();
    }

    /// <summary>Reads a stored session; null when it is not one, or lacks the email or the cookie. Never throws.</summary>
    public static GoogleTakeoutSession? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var (email, cookie) = (Text(root, "email"), Text(root, "cookie"));
            if (!email.Contains('@') || cookie.Length == 0 || cookie.Any(char.IsControl)) return null;
            return new GoogleTakeoutSession(GoogleSignIn.AccountId(email), cookie,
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

/// <summary>Google did not show this session as signed in to its account: renew it, or sign in again.</summary>
public sealed class GoogleTakeoutSignedOutException(string message) : SiteException(message);

/// <summary>A cancellation may have reached Google, and whether the export is canceled could not be read. It must not be sent again unread.</summary>
public sealed class GoogleTakeoutCancelUncheckedException(bool accepted) : SiteException(
    (accepted
        ? "Google accepted the cancellation, but the export could not be read afterwards."
        : "The cancellation may have reached Google, but it gave no usable answer, so the export may or may not be canceled.")
    + " Read the export again to see its status before you cancel it again.");

/// <summary>An input the client refuses before any request, in words the caller can act on.</summary>
public sealed class GoogleTakeoutInputException(string message) : SiteException(message);
