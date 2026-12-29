using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using Multiplex.Secrets;

namespace TripIt.Auth;

/// <summary>
/// The TripIt session in the person's Bitwarden Secrets Manager project (#472): the same snapshot the Multiplex server
/// keeps there when the person linked Bitwarden, and every other machine's TripIt module reads. A save keeps what the
/// stored snapshot holds beyond the cookie and CSRF token (the server's browser headers).
/// </summary>
/// <remarks>
/// A vault that cannot be reached throws <see cref="SecretVaultException"/> instead of reading as "no session", so a
/// person sees why rather than being asked to sign in again.
/// </remarks>
public sealed class BitwardenSessionStore : ISessionStore
{
    /// <summary>The server's slug for TripIt, which names the session in Bitwarden.</summary>
    public const string Site = "tripit";

    private readonly SharedSessionStore _shared;
    private readonly TimeProvider _time;

    public BitwardenSessionStore(SharedSessionStore shared, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(shared);
        _shared = shared;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The store with this machine's Bitwarden access (Windows Credential Manager).</summary>
    [SupportedOSPlatform("windows")]
    public static BitwardenSessionStore ForMachine() => new(SharedSessionStore.ForMachine(Site));

    public string Description => _shared.Description;

    public bool TryLoad(out SessionCredentials credentials)
    {
        credentials = new SessionCredentials("", "");
        if (!TryLoadSession(out var session)) return false;
        credentials = new SessionCredentials(session.Cookie, session.CsrfToken);
        return true;
    }

    public bool TryLoadSession(out TripItSession session)
    {
        session = TripItSession.Empty;
        var json = _shared.LoadAsync().GetAwaiter().GetResult();
        return json is not null && TripItSession.TryFromSnapshotJson(json, Description, out session, out _);
    }

    public void Save(SessionCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        var update = new JsonObject
        {
            ["cookie"] = credentials.Cookie,
            ["csrf_token"] = credentials.CsrfToken,
            ["captured_at"] = _time.GetUtcNow().ToString("o"),
        };
        _shared.SaveAsync(update.ToJsonString(), Merge).GetAwaiter().GetResult();
    }

    /// <summary>Removes the shared session: every machine, and the server, then sign in to TripIt again.</summary>
    public void Clear() => _shared.RemoveAsync().GetAwaiter().GetResult();

    /// <summary>The stored snapshot with the new cookie, CSRF token and capture time; the new one alone when none is readable.</summary>
    internal static string Merge(string? stored, string update)
    {
        if (stored is null) return update;
        JsonObject? current;
        try
        {
            current = JsonNode.Parse(stored) as JsonObject;
        }
        catch (JsonException)
        {
            current = null;
        }
        if (current is null) return update;
        foreach (var (name, value) in JsonNode.Parse(update)!.AsObject())
            current[name] = value?.DeepClone();
        return current.ToJsonString();
    }
}
