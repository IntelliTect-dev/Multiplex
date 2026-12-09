using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Multiplex.Web.Services.GoogleMaps;

/// <summary>
/// One person's signed-in Google session, as the (signed-in) Google Maps connector's sign-in captured it: the Cookie header for
/// www.google.com, the account's email (sent as <c>authuser</c>, never an index: an index changes as accounts are
/// added and removed, and Google silently falls back to the first account for an index it does not know), and when it
/// was captured. The sign-in browser's user agent is not kept: the shared <see cref="GoogleMapsClient"/> sends the
/// session with its own user agent on every call of the signed-in connector.
/// </summary>
/// <remarks>
/// <see cref="Lists"/> is the person's saved lists as last read in the server's browser (#370). They travel inside the
/// snapshot, so the host stores, encrypts and moves them exactly as it does the session. <see cref="ToString"/> never
/// prints the cookie or the lists.
/// </remarks>
public sealed record GoogleMapsSession(string Email, string Cookie, DateTimeOffset? CapturedAt = null)
{
    /// <summary>The saved lists kept with this session; null when the snapshot has none (one stored before #370).</summary>
    public GoogleMapsListsCache? Lists { get; init; }

    public override string ToString() => $"GoogleMapsSession {{ Email = {Email}, CapturedAt = {CapturedAt:O} }}";

    /// <summary>This session as a snapshot, with its <see cref="Lists"/>.</summary>
    public string ToSnapshotJson() => Write(Email, Cookie, CapturedAt, Lists);

    /// <summary>
    /// The snapshot the sign-in stores: <c>{ "email", "cookie", "captured_at", "lists": { "fetched_at", "attempted_at",
    /// "items" } }</c>, the lists only when given.
    /// </summary>
    public static string ToSnapshotJson(string email, string cookie, DateTimeOffset capturedAt, GoogleMapsListsCache? lists = null) =>
        Write(email, cookie, capturedAt, lists);

    private static string Write(string email, string cookie, DateTimeOffset? capturedAt, GoogleMapsListsCache? lists)
    {
        var root = new JsonObject { ["email"] = email, ["cookie"] = cookie };
        if (capturedAt is { } at) root["captured_at"] = Time(at);
        if (lists is not null)
        {
            var block = new JsonObject();
            if (lists.FetchedAt is { } fetched) block["fetched_at"] = Time(fetched);
            if (lists.AttemptedAt is { } attempted) block["attempted_at"] = Time(attempted);
            if (lists.Lists is { } items) block["items"] = JsonSerializer.SerializeToNode(items, GoogleMapsJson.Options);
            root["lists"] = block;
        }
        return root.ToJsonString();
    }

    private static string Time(DateTimeOffset at) => at.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>
    /// Reads a stored snapshot; null when it is not one, or lacks the email or the cookie. Never throws. Lists that cannot
    /// be read leave the session usable, without them.
    /// </summary>
    public static GoogleMapsSession? FromSnapshotJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var email = Str(root, "email");
            var cookie = Str(root, "cookie");
            if (email.Length == 0 || !email.Contains('@') || cookie.Length == 0) return null;
            return new GoogleMapsSession(email.ToLowerInvariant(), cookie, At(root, "captured_at"))
            {
                Lists = root.TryGetProperty("lists", out var lists) && lists.ValueKind == JsonValueKind.Object ? ReadLists(lists) : null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static GoogleMapsListsCache ReadLists(JsonElement block)
    {
        IReadOnlyList<GoogleMapsSavedList>? items = null;
        if (block.TryGetProperty("items", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            try
            {
                items = array.Deserialize<List<GoogleMapsSavedList>>(GoogleMapsJson.Options);
            }
            catch (JsonException)
            {
                // Unreadable lists are dropped; the session itself still works.
            }
        }
        return new GoogleMapsListsCache(items, items is null ? null : At(block, "fetched_at"), At(block, "attempted_at"));
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";

    private static DateTimeOffset? At(JsonElement e, string name) =>
        DateTimeOffset.TryParse(Str(e, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
}

/// <summary>Google did not show this session as signed in to its account: renew the session, or reconnect.</summary>
public sealed class GoogleMapsSignedOutException(string message) : SiteException(message);
