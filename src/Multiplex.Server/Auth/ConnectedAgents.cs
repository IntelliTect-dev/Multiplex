using Multiplex.Server.Auth.Store;

namespace Multiplex.Server.Auth;

/// <summary>
/// One agent on one service for one person (#506). <paramref name="Connected"/> is whether it holds a sign-in that can
/// still act; false means it had one and must sign in again. The times are its last tool calls since it signed in.
/// </summary>
public sealed record AgentConnection(string Name, bool Connected, DateTimeOffset? LastSuccessAt = null, DateTimeOffset? LastFailureAt = null);

/// <summary>
/// The agents a person connected to each service (#398, #506), from this server's own records: the sign-ins (grants) it
/// issued and what it remembers of each connection. Read-only: no agent and no client document is asked. Never returns tokens.
/// </summary>
public sealed class ConnectedAgents(IAuthStore store, TimeProvider time)
{
    /// <summary>
    /// For each service slug the person connected an agent to, those agents, each name once, sorted. An agent is
    /// connected while any grant under its name can act (<see cref="AuthState.IsLive"/>).
    /// </summary>
    public Task<IReadOnlyDictionary<string, IReadOnlyList<AgentConnection>>> ForPersonAsync(string owner, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(owner);
        var now = time.GetUtcNow();
        return store.ReadAsync<IReadOnlyDictionary<string, IReadOnlyList<AgentConnection>>>(s =>
        {
            var live = s.Grants.Values
                .Where(g => string.Equals(g.Owner, owner, StringComparison.Ordinal) && s.IsLive(g, now))
                .Select(g => (g.Site, Name: NameOf(s, s.NameOf(g), g.ClientId), Live: true,
                    Known: s.Connections.GetValueOrDefault(AgentConnectionRecord.KeyOf(owner, g.Site, g.ClientId))));
            var remembered = s.Connections.Values
                .Where(c => string.Equals(c.Owner, owner, StringComparison.Ordinal) && !c.IsForgotten(now))
                .Select(c => (c.Site, Name: NameOf(s, c.ClientName, c.ClientId), Live: false, Known: (AgentConnectionRecord?)c));
            return live.Concat(remembered)
                .GroupBy(a => a.Site, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    site => site.Key,
                    site => (IReadOnlyList<AgentConnection>)[.. site
                        .GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                        .OrderBy(agent => agent.Key, StringComparer.OrdinalIgnoreCase)
                        .Select(Of)],
                    StringComparer.OrdinalIgnoreCase);
        }, ct);
    }

    private static AgentConnection Of(IGrouping<string, (string Site, string Name, bool Live, AgentConnectionRecord? Known)> agent)
    {
        // Only a connection that can act says how calls go: an ended one's calls went through a sign-in that is over.
        var live = agent.Where(a => a.Live).ToList();
        return live.Count == 0
            ? new AgentConnection(agent.Key, Connected: false)
            : new AgentConnection(live[0].Name, Connected: true, live.Max(a => a.Known?.LastSuccessAt), live.Max(a => a.Known?.LastFailureAt));
    }

    /// <summary>The name of Gemini's custom apps, which register as "Google".</summary>
    public const string Gemini = "Gemini";

    /// <summary>Where Google sends a person back to for a Gemini custom app, and for nothing else.</summary>
    private const string GeminiRedirect = "https://oauth-redirect.googleusercontent.com/r/user_bound_custom-mcp-";

    /// <summary>The name people know the agent by: the kept name; else the host of the client's metadata document.</summary>
    private static string NameOf(AuthState state, string? name, string clientId) =>
        state.Clients.GetValueOrDefault(clientId) is { RedirectUris.Count: > 0 } client
            && client.RedirectUris.All(u => u.StartsWith(GeminiRedirect, StringComparison.Ordinal)) ? Gemini
        : Clients.OAuthClient.DisplayNameOr(name, Uri.TryCreate(clientId, UriKind.Absolute, out var uri) ? uri.Host : "An unnamed client");
}
