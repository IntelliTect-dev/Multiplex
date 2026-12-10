using Multiplex.Server.Auth.Store;

namespace Multiplex.Server.Auth;

/// <summary>
/// Which agents a person has connected to each service (#398): the still-valid sign-ins (grants) this server issued
/// to them, named by client. Read-only, from the store alone: no agent and no client document is asked. A grant counts
/// while it can still act (<see cref="AuthState.IsLive"/>); a revoked grant is gone from the store. Never returns tokens.
/// </summary>
public sealed class ConnectedAgents(IAuthStore store, TimeProvider time)
{
    /// <summary>For each service slug the person has a valid grant on, the client names, each once, sorted.</summary>
    public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> ForPersonAsync(string owner, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(owner);
        var now = time.GetUtcNow();
        return store.ReadAsync<IReadOnlyDictionary<string, IReadOnlyList<string>>>(s => s.Grants.Values
            .Where(g => string.Equals(g.Owner, owner, StringComparison.Ordinal) && s.IsLive(g, now))
            .GroupBy(g => g.Site, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<string>)[.. group.Select(g => NameOf(s, g)).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.OrdinalIgnoreCase)],
                StringComparer.OrdinalIgnoreCase), ct);
    }

    /// <summary>The name kept on the grant; else the registered client's name; else the host of its metadata document.</summary>
    private static string NameOf(AuthState state, GrantRecord grant) =>
        Clients.OAuthClient.DisplayNameOr(grant.ClientName,
            Clients.OAuthClient.DisplayNameOr(state.Clients.GetValueOrDefault(grant.ClientId)?.ClientName,
                Uri.TryCreate(grant.ClientId, UriKind.Absolute, out var uri) ? uri.Host : "An unnamed client"));
}
