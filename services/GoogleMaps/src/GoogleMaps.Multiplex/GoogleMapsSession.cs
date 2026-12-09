using System.Globalization;
using System.Text.Json;

namespace Multiplex.Web.Services.GoogleMaps;

/// <summary>
/// One person's signed-in Google session, as the (signed-in) Google Maps connector's sign-in captured it: the Cookie header for
/// www.google.com, the account's email (sent as <c>authuser</c>, never an index: an index changes as accounts are
/// added and removed, and Google silently falls back to the first account for an index it does not know), and when it
/// was captured. The sign-in browser's user agent is not kept: the shared <see cref="GoogleMapsClient"/> sends the
/// session with its own user agent on every call of the signed-in connector.
/// </summary>
/// <remarks><see cref="ToString"/> never prints the cookie.</remarks>
public sealed record GoogleMapsSession(string Email, string Cookie, DateTimeOffset? CapturedAt = null)
{
    public override string ToString() => $"GoogleMapsSession {{ Email = {Email}, CapturedAt = {CapturedAt:O} }}";

    /// <summary>The snapshot the sign-in stores: <c>{ "email", "cookie", "captured_at" }</c>.</summary>
    public static string ToSnapshotJson(string email, string cookie, DateTimeOffset capturedAt) =>
        JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["email"] = email,
            ["cookie"] = cookie,
            ["captured_at"] = capturedAt.ToString("O", CultureInfo.InvariantCulture),
        });

    /// <summary>Reads a stored snapshot; null when it is not one, or lacks the email or the cookie. Never throws.</summary>
    public static GoogleMapsSession? FromSnapshotJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            string Str(string name) =>
                root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
            var email = Str("email");
            var cookie = Str("cookie");
            if (email.Length == 0 || !email.Contains('@') || cookie.Length == 0) return null;
            DateTimeOffset? capturedAt = DateTimeOffset.TryParse(Str("captured_at"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var at) ? at : null;
            return new GoogleMapsSession(email.ToLowerInvariant(), cookie, capturedAt);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Google did not show this session as signed in to its account: renew the session, or reconnect.</summary>
public sealed class GoogleMapsSignedOutException(string message) : SiteException(message);
