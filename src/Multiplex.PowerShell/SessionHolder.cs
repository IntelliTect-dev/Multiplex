namespace Multiplex.PowerShell;

/// <summary>
/// Where a module keeps one site's signed-in session, as text (the site's own session JSON). The default keeps it in
/// the PowerShell process only. A saved store (such as the shared Bitwarden Secrets Manager store) fits the same three
/// calls, so a module changes where its session lives by swapping the holder, not its commands.
/// </summary>
public interface ISessionHolder
{
    /// <summary>The session, or null when there is none.</summary>
    Task<string?> LoadAsync(CancellationToken ct);

    /// <summary>Keeps <paramref name="session"/>, replacing the one there was.</summary>
    Task SaveAsync(string session, CancellationToken ct);

    /// <summary>Forgets the session.</summary>
    Task RemoveAsync(CancellationToken ct);

    /// <summary>
    /// Whether the session is shared beyond this process (the server, other machines). A failed sign-in then leaves
    /// it alone, since removing it would sign them all out.
    /// </summary>
    bool IsShared => false;

    /// <summary>Keeps a new sign-in of the site account <paramref name="accountId"/>.</summary>
    Task SaveSignInAsync(string session, string accountId, CancellationToken ct) => SaveAsync(session, ct);

    /// <summary>
    /// Forgets <paramref name="refused"/>, the session the site just refused, only while it is still the one held:
    /// another holder may already have replaced it with a working one. True when it was forgotten.
    /// </summary>
    async Task<bool> ForgetRefusedAsync(string refused, CancellationToken ct)
    {
        if (await LoadAsync(ct).ConfigureAwait(false) != refused) return false;
        await RemoveAsync(ct).ConfigureAwait(false);
        return true;
    }
}

/// <summary>A session kept only in this process: never written anywhere, gone when PowerShell exits.</summary>
public sealed class InMemorySessionHolder : ISessionHolder
{
    private string? _session;

    public Task<string?> LoadAsync(CancellationToken ct) => Task.FromResult(Volatile.Read(ref _session));

    public Task SaveAsync(string session, CancellationToken ct)
    {
        Volatile.Write(ref _session, session);
        return Task.CompletedTask;
    }

    public Task RemoveAsync(CancellationToken ct)
    {
        Volatile.Write(ref _session, null);
        return Task.CompletedTask;
    }
}
