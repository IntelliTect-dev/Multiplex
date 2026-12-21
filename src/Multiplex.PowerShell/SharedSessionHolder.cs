using System.Runtime.InteropServices;
using Multiplex.Secrets;

namespace Multiplex.PowerShell;

/// <summary>
/// A site's session in the person's Bitwarden Secrets Manager project (#485): the one the Multiplex server keeps there
/// when the person linked Bitwarden, and every other machine's module reads. Signing in on one machine signs in all of
/// them.
/// </summary>
/// <remarks>
/// Every load reads the vault again, so a session another holder refreshed is the one this holder uses next.
/// <see cref="RemoveAsync"/> removes the shared session: the server and every machine then sign in again.
/// </remarks>
public sealed class SharedSessionHolder(SharedSessionStore store) : ISessionHolder
{
    private readonly SharedSessionStore _store = store ?? throw new ArgumentNullException(nameof(store));

    /// <summary>Where the session lives, for messages; never a value.</summary>
    public string Description => _store.Description;

    public Task<string?> LoadAsync(CancellationToken ct) => _store.LoadAsync(ct);

    public Task SaveAsync(string session, CancellationToken ct) => _store.SaveAsync(session, null, ct);

    public async Task RemoveAsync(CancellationToken ct)
    {
        // Nothing read yet in this process: find the stored session first, so a sign-out removes it.
        if (!await _store.RemoveAsync(ct).ConfigureAwait(false) && await _store.LoadAsync(ct).ConfigureAwait(false) is not null)
            await _store.RemoveAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>Picks where a module keeps its session.</summary>
public static class SessionHolders
{
    /// <summary>
    /// The holder for <paramref name="site"/> (the server's slug, such as <c>trakt</c>): the shared Bitwarden session
    /// when this machine has Bitwarden access in Windows Credential Manager, else this process only. It decides on first
    /// use, so loading a module never reads Credential Manager.
    /// </summary>
    public static ISessionHolder ForSite(string site) => ForSite(site, ReadMachineAccess);

    /// <summary>As <see cref="ForSite(string)"/>, with the access read by <paramref name="readAccess"/> (tests).</summary>
    public static ISessionHolder ForSite(string site, Func<ISecretVault?> readAccess)
    {
        _ = SecretKeys.SessionPrefix(site);
        ArgumentNullException.ThrowIfNull(readAccess);
        return new ChosenOnFirstUse(site, readAccess);
    }

    private static ISecretVault? ReadMachineAccess()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return null;
        return MachineBitwardenAccess.Read() is { } access ? new BitwardenSecretVault(access) : null;
    }

    private sealed class ChosenOnFirstUse(string site, Func<ISecretVault?> readAccess) : ISessionHolder
    {
        private readonly Lazy<ISessionHolder> _holder = new(() =>
            readAccess() is { } vault ? new SharedSessionHolder(new SharedSessionStore(site, vault)) : new InMemorySessionHolder());

        public Task<string?> LoadAsync(CancellationToken ct) => _holder.Value.LoadAsync(ct);

        public Task SaveAsync(string session, CancellationToken ct) => _holder.Value.SaveAsync(session, ct);

        public Task RemoveAsync(CancellationToken ct) => _holder.Value.RemoveAsync(ct);
    }
}
