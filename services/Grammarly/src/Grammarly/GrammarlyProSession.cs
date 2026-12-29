using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Multiplex.Web.Services.Grammarly;

/// <summary>
/// One signed-in Grammarly account's session, as the sign-in captured it: the two cookies Grammarly's checker needs
/// (<c>grauth</c> and <c>csrf-token</c>; either alone, or neither, is refused) and the account they belong to. Nothing
/// else of the browser's session is kept.
/// </summary>
/// <remarks><see cref="ToString"/> never prints a cookie.</remarks>
public sealed record GrammarlyProSession(string Grauth, string CsrfToken, string AccountId, DateTimeOffset? CapturedAt)
{
    public const string GrauthCookie = "grauth";
    public const string CsrfCookie = "csrf-token";

    /// <summary>The handshake's Cookie header: the two cookies and nothing else.</summary>
    public string CookieHeader => $"{GrauthCookie}={Grauth}; {CsrfCookie}={CsrfToken}";

    public override string ToString() => $"GrammarlyProSession {{ AccountId = {AccountId}, CapturedAt = {CapturedAt:O} }}";

    /// <summary>The snapshot the host stores encrypted: <c>{ "grauth", "csrf_token", "account_id", "captured_at" }</c>.</summary>
    public string ToSnapshotJson() => new JsonObject
    {
        ["grauth"] = Grauth,
        ["csrf_token"] = CsrfToken,
        ["account_id"] = AccountId,
        ["captured_at"] = CapturedAt?.ToString("O", CultureInfo.InvariantCulture),
    }.ToJsonString();

    /// <summary>Reads a stored snapshot; null when it is missing a part or is not one. The error never holds a value.</summary>
    public static GrammarlyProSession? TryFromSnapshotJson(string? json, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "the snapshot is empty";
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "the snapshot is not a JSON object";
                return null;
            }
            string Str(string name) =>
                root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
            var (grauth, csrf, account) = (Str("grauth"), Str("csrf_token"), Str("account_id"));
            if (grauth.Length == 0 || csrf.Length == 0 || account.Length == 0)
            {
                error = "the snapshot lacks a cookie or the account id";
                return null;
            }
            // A cookie value that could end the header early, or start another one, is not Grammarly's.
            if (grauth.IndexOfAny([';', '\r', '\n']) >= 0 || csrf.IndexOfAny([';', '\r', '\n']) >= 0)
            {
                error = "a cookie in the snapshot is malformed";
                return null;
            }
            DateTimeOffset? capturedAt = DateTimeOffset.TryParse(Str("captured_at"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var at) ? at : null;
            return new GrammarlyProSession(grauth, csrf, account, capturedAt);
        }
        catch (JsonException)
        {
            error = "the snapshot is not valid JSON";
            return null;
        }
    }
}

/// <summary>The account's Grammarly session has ended and could not be renewed: the person must sign in again.</summary>
public sealed class GrammarlySignInNeededException() : SiteException(Text)
{
    public const string Text =
        "Your Grammarly session has ended (you are signed out of Grammarly). Reconnect the Grammarly Pro connector "
        + "(in Claude or ChatGPT, open the connector and choose Connect) to sign in again, then retry. "
        + "This connector never falls back to checking as a guest; the Grammarly connector checks as a guest.";
}
