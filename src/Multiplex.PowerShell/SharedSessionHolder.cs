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
/// <see cref="RemoveAsync"/> (sign-out) removes every stored session of the site: the server and every machine then
/// sign in again. A refused session is removed only while it is still the stored one.
/// </remarks>
public sealed class SharedSessionHolder(SharedSessionStore store) : ISessionHolder
{
    private readonly SharedSessionStore _store = store ?? throw new ArgumentNullException(nameof(store));

    /// <summary>Where the session lives, for messages; never a value.</summary>
    public string Description => _store.Description;

    public Task<string?> LoadAsync(CancellationToken ct) => _store.LoadAsync(ct);

    public Task SaveAsync(string session, CancellationToken ct) => _store.SaveAsync(session, null, ct);

    public bool IsShared => true;

    public Task SaveSignInAsync(string session, string accountId, CancellationToken ct) => _store.SaveSignInAsync(accountId, session, ct);

    public async Task RemoveAsync(CancellationToken ct)
    {
        // Every stored session of the site (an account's and the local one), newest first, so none is left to read.
        for (var i = 0; i < MaxSessionsPerSite && await _store.LoadAsync(ct).ConfigureAwait(false) is not null; i++)
            await _store.RemoveAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> ForgetRefusedAsync(string refused, CancellationToken ct)
    {
        // The load reads the key in use, so only that one goes, and only when it still holds the refused value.
        if (await _store.LoadAsync(ct).ConfigureAwait(false) != refused) return false;
        return await _store.RemoveAsync(ct).ConfigureAwait(false);
    }

    /// <summary>A bound on sign-out's loop, so a vault that keeps answering cannot spin it.</summary>
    private const int MaxSessionsPerSite = 32;
}

/// <summary>One secret under a fixed key of the person's Bitwarden Secrets Manager project.</summary>
internal sealed class SharedSecretHolder(ISecretVault vault, string key) : ISessionHolder
{
    public bool IsShared => true;

    public Task<string?> LoadAsync(CancellationToken ct) => vault.GetAsync(key, ct);

    public Task SaveAsync(string session, CancellationToken ct) => vault.SetAsync(key, session, ct);

    public Task RemoveAsync(CancellationToken ct) => vault.RemoveAsync(key, ct);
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
        return new ChosenOnFirstUse(vault => new SharedSessionHolder(new SharedSessionStore(site, vault)), readAccess);
    }

    /// <summary>
    /// The holder for the keys of the person's own API app for <paramref name="site"/> (<see cref="SecretKeys.App"/>): shared
    /// through Bitwarden when this machine has access, else this process only.
    /// </summary>
    public static ISessionHolder ForApp(string site) => ForApp(site, ReadMachineAccess);

    /// <summary>As <see cref="ForApp(string)"/>, with the access read by <paramref name="readAccess"/> (tests).</summary>
    public static ISessionHolder ForApp(string site, Func<ISecretVault?> readAccess)
    {
        var key = SecretKeys.App(site);
        ArgumentNullException.ThrowIfNull(readAccess);
        return new ChosenOnFirstUse(vault => new SharedSecretHolder(vault, key), readAccess);
    }

    private static ISecretVault? ReadMachineAccess()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return null;
        return MachineBitwardenAccess.Read() is { } access ? new BitwardenSecretVault(access) : null;
    }

    private sealed class ChosenOnFirstUse(Func<ISecretVault, ISessionHolder> shared, Func<ISecretVault?> readAccess) : ISessionHolder
    {
        // PublicationOnly: a bad Credential Manager entry, once fixed, works on the next command without a restart.
        private readonly Lazy<ISessionHolder> _holder = new(() =>
            readAccess() is { } vault ? shared(vault) : new InMemorySessionHolder(),
            LazyThreadSafetyMode.PublicationOnly);

        public Task<string?> LoadAsync(CancellationToken ct) => _holder.Value.LoadAsync(ct);

        public Task SaveAsync(string session, CancellationToken ct) => _holder.Value.SaveAsync(session, ct);

        public Task RemoveAsync(CancellationToken ct) => _holder.Value.RemoveAsync(ct);

        public bool IsShared => _holder.Value.IsShared;

        public Task SaveSignInAsync(string session, string accountId, CancellationToken ct) => _holder.Value.SaveSignInAsync(session, accountId, ct);

        public Task<bool> ForgetRefusedAsync(string refused, CancellationToken ct) => _holder.Value.ForgetRefusedAsync(refused, ct);
    }
}
