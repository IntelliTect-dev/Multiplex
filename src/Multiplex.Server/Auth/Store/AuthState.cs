using System.Text.Json.Serialization;

namespace Multiplex.Server.Auth.Store;

/// <summary>
/// Everything the authorization server persists. Mutated only inside <see cref="IAuthStore.WriteAsync{T}"/>.
/// Tokens and codes are keyed by their SHA-256 hash; the values themselves are never stored.
/// </summary>
public sealed class AuthState
{
    /// <summary>Dynamically registered clients, by client id.</summary>
    public Dictionary<string, RegisteredClient> Clients { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Authorizations waiting for the connect pages, by pending id.</summary>
    public Dictionary<string, PendingAuthorizationRecord> PendingAuthorizations { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Issued authorization codes, by code hash.</summary>
    public Dictionary<string, AuthorizationCodeRecord> AuthorizationCodes { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Grant families (one per code redemption; refresh rotation stays in the family), by grant id.</summary>
    public Dictionary<string, GrantRecord> Grants { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Access tokens, by token hash.</summary>
    public Dictionary<string, AccessTokenRecord> AccessTokens { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Refresh tokens (used ones are kept until expiry to detect reuse), by token hash.</summary>
    public Dictionary<string, RefreshTokenRecord> RefreshTokens { get; init; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The people who may sign in, by their email address in lower case: each allowlisted address,
    /// once its first sign-in bound it to that sign-in's immutable account identifiers.
    /// </summary>
    public Dictionary<string, PersonBinding> People { get; init; } = new(StringComparer.Ordinal);

    /// <summary>
    /// What is remembered of each agent a person connected to a service, by <see cref="AgentConnectionRecord.KeyOf"/>. It
    /// outlives the grant, so a sign-in that ended is told apart from a service never added (#506).
    /// </summary>
    public Dictionary<string, AgentConnectionRecord> Connections { get; init; } = new(StringComparer.Ordinal);

    /// <summary>What each person chose for each service (#580), by <see cref="PersonChoice.KeyOf"/>.</summary>
    public Dictionary<string, PersonChoice> Choices { get; init; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Remembers that tokens were just issued in <paramref name="grant"/>. A new sign-in (<paramref name="signedIn"/>)
    /// forgets how earlier calls went: they say nothing about this one.
    /// </summary>
    public void NoteIssued(GrantRecord grant, bool signedIn, DateTimeOffset now)
    {
        if (grant.Owner is not { } owner) return;
        var key = AgentConnectionRecord.KeyOf(owner, grant.Site, grant.ClientId);
        var fresh = Remember(grant, owner, now);
        Connections[key] = signedIn || !Connections.TryGetValue(key, out var known) ? fresh : known with { LastSeenAt = now, EndsAt = fresh.EndsAt };
    }

    /// <summary>What to remember of <paramref name="grant"/>'s agent when nothing is known of its calls.</summary>
    public AgentConnectionRecord Remember(GrantRecord grant, string owner, DateTimeOffset now) =>
        new(owner, grant.Site, grant.ClientId, now, NameOf(grant),
            EndsAt: RefreshTokens.Values.Where(t => t.GrantId == grant.Id && !t.Used).Max(t => (DateTimeOffset?)t.ExpiresAt));

    /// <summary>
    /// Forgets the agent of <paramref name="grant"/>, a grant just revoked because it was disconnected on purpose, and its earlier ended connections
    /// to the same service under the same name: an agent may register as a new client each time it is added.
    /// </summary>
    public void ForgetConnection(GrantRecord grant, string owner, DateTimeOffset now)
    {
        var name = NameOf(grant);
        // A connection another sign-in still uses stays: every Claude account of a person is the same client here.
        foreach (var (key, known) in Connections.Where(c => c.Value.Owner == owner
                     && string.Equals(c.Value.Site, grant.Site, StringComparison.OrdinalIgnoreCase)
                     && (c.Value.ClientId == grant.ClientId || name is not null && string.Equals(c.Value.ClientName, name, StringComparison.OrdinalIgnoreCase))).ToList())
            if (!IsConnected(known, now)) Connections.Remove(key);
    }

    /// <summary>
    /// The name kept on the grant, else the registered client's; null when neither has one. Kept on the connection
    /// because both can be gone by the time it is shown.
    /// </summary>
    public string? NameOf(GrantRecord grant) => grant.ClientName ?? Clients.GetValueOrDefault(grant.ClientId)?.ClientName;

    /// <summary>Whether any grant of this agent on this service can still act.</summary>
    private bool IsConnected(AgentConnectionRecord known, DateTimeOffset now) => Grants.Values.Any(g => g.Owner == known.Owner
        && g.ClientId == known.ClientId && string.Equals(g.Site, known.Site, StringComparison.OrdinalIgnoreCase) && IsLive(g, now));

    /// <summary>Removes a grant family and every token issued in it; the agent's connection, if this was its last grant, ends now.</summary>
    public void RevokeGrant(string grantId, DateTimeOffset now)
    {
        var grant = Grants.GetValueOrDefault(grantId);
        RemoveGrant(grantId);
        if (grant?.Owner is not { } owner) return;
        var key = AgentConnectionRecord.KeyOf(owner, grant.Site, grant.ClientId);
        if (Connections.TryGetValue(key, out var known) && !IsConnected(known, now)) Connections[key] = known with { EndsAt = now };
    }

    private void RemoveGrant(string grantId)
    {
        Grants.Remove(grantId);
        RemoveWhere(AccessTokens, t => t.GrantId == grantId);
        RemoveWhere(RefreshTokens, t => t.GrantId == grantId);
    }

    /// <summary>
    /// Drops every authorization, code, grant and token that belongs to no Multiplex user: those
    /// saved before people signed in to Multiplex. Nothing adopts them; their clients reconnect.
    /// Returns how many entries were dropped.
    /// </summary>
    public int DropUnowned()
    {
        var grants = Grants.Values.Where(g => g.Owner is null).Select(g => g.Id).ToList();
        foreach (var id in grants) RemoveGrant(id);
        return grants.Count
               + RemoveWhere(AccessTokens, t => t.Owner is null)
               + RemoveWhere(AuthorizationCodes, c => c.Owner is null)
               + RemoveWhere(PendingAuthorizations, p => p.Owner is null);
    }

    /// <summary>Drops expired entries, empty grants and clients unused for <see cref="AuthLifetimes.UnusedClient"/>.</summary>
    public void Prune(DateTimeOffset now)
    {
        RemoveWhere(PendingAuthorizations, p => p.ExpiresAt + AuthLifetimes.PendingAuthorization <= now);
        RemoveWhere(AuthorizationCodes, c => c.ExpiresAt <= now);
        RemoveWhere(AccessTokens, t => t.ExpiresAt <= now);
        RemoveWhere(RefreshTokens, t => t.ExpiresAt <= now);

        var live = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in AccessTokens.Values) live.Add(t.GrantId);
        foreach (var t in RefreshTokens.Values) if (!t.Used) live.Add(t.GrantId);
        RemoveWhere(Grants, g => !live.Contains(g.Id));

        var connected = Grants.Values.Where(g => g.Owner is not null)
            .Select(g => AgentConnectionRecord.KeyOf(g.Owner!, g.Site, g.ClientId)).ToHashSet(StringComparer.Ordinal);
        foreach (var key in Connections.Where(c => c.Value.IsForgotten(now) && !connected.Contains(c.Key))
                     .Select(c => c.Key).ToList())
            Connections.Remove(key);

        var clientsInUse = Grants.Values.Select(g => g.ClientId).ToHashSet(StringComparer.Ordinal);
        RemoveWhere(Clients, c => c.LastUsedAt + AuthLifetimes.UnusedClient <= now && !clientsInUse.Contains(c.ClientId));
    }

    /// <summary>
    /// Whether a grant can still act: it has an access token that has not expired, or a refresh token that is unused and has
    /// not expired. The same test <see cref="Prune"/> keeps a grant by.
    /// </summary>
    public bool IsLive(GrantRecord grant, DateTimeOffset now) =>
        AccessTokens.Values.Any(t => t.GrantId == grant.Id && t.ExpiresAt > now)
        || RefreshTokens.Values.Any(t => t.GrantId == grant.Id && !t.Used && t.ExpiresAt > now);

    /// <summary>The registered client, unless it has gone unused long enough to be pruned.</summary>
    public RegisteredClient? FindClient(string clientId, DateTimeOffset now) =>
        Clients.TryGetValue(clientId, out var client)
        && (client.LastUsedAt + AuthLifetimes.UnusedClient > now || Grants.Values.Any(g => g.ClientId == clientId))
            ? client
            : null;

    /// <summary>
    /// Removes the oldest registered client that was never used, and returns whether there was one. Only a signed-in person
    /// can use a client, so callers who have not signed in can push out nothing but such registrations (#577).
    /// </summary>
    public bool RemoveOldestUnusedClient()
    {
        var granted = Grants.Values.Select(g => g.ClientId).ToHashSet(StringComparer.Ordinal);
        return Clients.Values.Where(c => !c.WasUsed && !granted.Contains(c.ClientId)).MinBy(c => c.CreatedAt) is { } oldest
               && Clients.Remove(oldest.ClientId);
    }

    private static int RemoveWhere<T>(Dictionary<string, T> items, Func<T, bool> predicate)
    {
        var keys = items.Where(kv => predicate(kv.Value)).Select(kv => kv.Key).ToList();
        foreach (var key in keys)
        {
            items.Remove(key);
        }
        return keys.Count;
    }
}

public sealed record RegisteredClient(
    string ClientId,
    string? ClientName,
    IReadOnlyList<string> RedirectUris,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastUsedAt)
{
    /// <summary>Whether a signed-in person ever started a connection with it.</summary>
    [JsonIgnore]
    public bool WasUsed => LastUsedAt > CreatedAt;
}

/// <summary>
/// An allowlisted email address bound, on its first sign-in, to that sign-in's immutable account
/// identifiers. After that, only the same account gets in with that address, so an address that
/// changes hands at the email provider admits no one new.
/// </summary>
/// <param name="Email">The allowlisted address, lower case.</param>
/// <param name="Provider">Who vouched for the address, e.g. <c>microsoft</c>.</param>
/// <param name="Subject">The provider's immutable account key; for Microsoft <c>{tid}/{oid}</c>.</param>
/// <param name="Owner">The Multiplex user id derived from provider and subject; grants and site sessions are kept under it.</param>
/// <param name="PersonalAccount">Whether the account is a personal one, which a domain entry never admits. A binding saved
/// without it counts as personal, so a domain entry admits it only after its next sign-in records what it is.</param>
public sealed record PersonBinding(string Email, string Provider, string Subject, string Owner, DateTimeOffset BoundAt, bool PersonalAccount = true);

// Owner (on the records below) is the Multiplex user the entry belongs to. It is null only in
// entries saved before people signed in to Multiplex; AuthState.DropUnowned removes those.

/// <param name="CallerKey">A short keyed hash of the caller's rate-limit key, never the address itself; null for records saved before it existed.</param>
public sealed record PendingAuthorizationRecord(
    string Id,
    string Site,
    string ClientId,
    string ClientName,
    string RedirectUri,
    string State,
    string CodeChallenge,
    string Resource,
    string Scope,
    DateTimeOffset ExpiresAt,
    string? CallerKey = null,
    string? Owner = null);

/// <param name="AccountId">The site account the code is for; null for a service that uses no site account.</param>
public sealed record AuthorizationCodeRecord(
    string ClientId,
    string RedirectUri,
    string CodeChallenge,
    string Resource,
    string Scope,
    string Site,
    string? AccountId,
    DateTimeOffset ExpiresAt,
    string? RedeemedGrantId = null,
    string? Owner = null,
    string? ClientName = null);

/// <param name="ClientName">The client's display name when it was authorized (e.g. "Claude"), kept so the home page can name
/// the agent without fetching its metadata document (#398); null in grants saved before it existed.</param>
public sealed record GrantRecord(
    string Id,
    string ClientId,
    string Site,
    string? AccountId,
    string Resource,
    string Scope,
    DateTimeOffset CreatedAt,
    string? Owner = null,
    string? ClientName = null);

/// <summary>
/// One agent (OAuth client) a person connected to a service, and how its latest tool calls went (#506). Holds no tool
/// name, argument, result or token.
/// </summary>
/// <param name="LastSeenAt">When tokens were last issued to it or it last called a tool.</param>
/// <param name="LastSuccessAt">Its last tool call that succeeded since it signed in; null when none was seen.</param>
/// <param name="LastFailureAt">Its last tool call that failed since it signed in; null when none was seen.</param>
/// <param name="EndsAt">When its sign-in runs out by itself, or when it was revoked.</param>
public sealed record AgentConnectionRecord(
    string Owner,
    string Site,
    string ClientId,
    DateTimeOffset LastSeenAt,
    string? ClientName = null,
    DateTimeOffset? LastSuccessAt = null,
    DateTimeOffset? LastFailureAt = null,
    DateTimeOffset? EndsAt = null)
{
    /// <summary>
    /// Whether it ended too long ago to show. Counted from when its sign-in ran out or was revoked, so one that lapses from
    /// disuse is still shown as needing a sign-in.
    /// </summary>
    public bool IsForgotten(DateTimeOffset now) => (EndsAt > LastSeenAt ? EndsAt.Value : LastSeenAt) + AuthLifetimes.EndedConnection <= now;

    public static string KeyOf(string owner, string site, string clientId) => $"{owner}\n{site.ToLowerInvariant()}\n{clientId}";
}

public sealed record AccessTokenRecord(
    string GrantId,
    string ClientId,
    string Site,
    string? AccountId,
    string Audience,
    string Scope,
    DateTimeOffset ExpiresAt,
    string? Owner = null);

public sealed record RefreshTokenRecord(
    string GrantId,
    string ClientId,
    DateTimeOffset ExpiresAt,
    bool Used = false);

/// <summary>What a person chose for one service (#580); null is no choice yet.</summary>
/// <param name="On">Whether the service is in the combined connection.</param>
/// <param name="AccountId">The site account it acts on when a connection names none.</param>
public sealed record PersonChoice(string Owner, string Slug, bool? On = null, string? AccountId = null)
{
    public static string KeyOf(string owner, string slug) => $"{owner}\n{slug}";
}
