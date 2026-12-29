using System.Security.Claims;
using Multiplex.Server.Auth.Store;

namespace Multiplex.Server.Auth;

/// <summary>
/// Notes whether each agent's latest tool call succeeded (#506), so the home page can show that a connection works. Keeps
/// the time and the outcome only. A note that cannot be saved is logged and never fails the call.
/// </summary>
public sealed partial class AgentCallNotes(IAuthStore store, TimeProvider time, ILogger<AgentCallNotes> logger)
{
    /// <summary>Notes a call by the agent <paramref name="caller"/>'s token was issued to; does nothing for any other caller.</summary>
    public async Task NoteAsync(ClaimsPrincipal? caller, bool succeeded)
    {
        if (caller?.FindFirst(SiteClaims.Owner)?.Value is not { } owner
            || caller.FindFirst(SiteClaims.Site)?.Value is not { } site
            || caller.FindFirst(SiteClaims.ClientId)?.Value is not { } clientId) return;

        try
        {
            var now = time.GetUtcNow();
            var key = AgentConnectionRecord.KeyOf(owner, site, clientId);
            // Asked first, without a write: most calls of a busy agent change nothing.
            if (!await store.ReadAsync(s => Tells(s.Connections.GetValueOrDefault(key), succeeded, now), CancellationToken.None)) return;
            await store.WriteAsync(s =>
            {
                // Revoked while the call ran: noting it would bring back a connection that is over.
                var grant = s.Grants.Values.FirstOrDefault(g => g.Owner == owner && g.ClientId == clientId
                                                                && string.Equals(g.Site, site, StringComparison.OrdinalIgnoreCase));
                if (grant is null) return StoreWrite.Unchanged(0);
                // Asked again: a parallel call may have noted the same since.
                if (!Tells(s.Connections.GetValueOrDefault(key), succeeded, now)) return StoreWrite.Unchanged(0);
                var known = s.Connections.GetValueOrDefault(key) ?? s.Remember(grant, owner, now);
                s.Connections[key] = succeeded
                    ? known with { LastSeenAt = now, LastSuccessAt = now }
                    : known with { LastSeenAt = now, LastFailureAt = now };
                return StoreWrite.Changed(0);
            }, CancellationToken.None);
        }
        catch (Exception ex) // Whatever went wrong: the tool has already done its work, and an error would make the agent repeat it.
        {
            LogNotSaved(logger, site, ex.GetType().Name);
        }
    }

    /// <summary>Whether this outcome is worth saving: it differs from the last one noted, or that one is old enough.</summary>
    private static bool Tells(AgentConnectionRecord? known, bool succeeded, DateTimeOffset now)
    {
        var (same, other) = succeeded ? (known?.LastSuccessAt, known?.LastFailureAt) : (known?.LastFailureAt, known?.LastSuccessAt);
        return same is not { } last || other > last || now - last >= AuthLifetimes.CallNoteGranularity;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not note a tool call on {Site} for the home page ({Error}).")]
    private static partial void LogNotSaved(ILogger logger, string site, string error);
}
