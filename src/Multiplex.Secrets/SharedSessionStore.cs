using System.Runtime.Versioning;

namespace Multiplex.Secrets;

/// <summary>
/// One site's session, shared through the person's Bitwarden Secrets Manager project by every PowerShell module on every
/// machine, and by the Multiplex server when the person linked Bitwarden there (#472). Any module uses it by naming its
/// site (the server's slug, e.g. <c>tripit</c>): <see cref="ForMachine"/> reads the machine's access token from Windows
/// Credential Manager.
/// </summary>
/// <remarks>
/// <para>
/// It first reads the session it last read or wrote, so with two accounts of one site it stays on the account it uses when
/// another holder renews the other one (#487). Else it reads the newest session of the site: one the server signed in (<see cref="SecretKeys.Session"/>) or one a module
/// signed in on its own (<see cref="SecretKeys.LocalAccount"/>). It writes back to the key it read, so a session a module
/// refreshes is the one the server and the other machines read next. With nothing read yet, it writes the local key.
/// </para>
/// <para>
/// A holder whose session is refused calls <see cref="LoadAsync"/> again before it asks for a new sign-in: another holder may
/// already have refreshed it. That stops two holders signing each other out.
/// </para>
/// </remarks>
public sealed class SharedSessionStore
{
    private readonly ISecretVault _vault;
    private readonly string _site;

    /// <summary>One call at a time: every runspace of a process shares this store and the key it uses.</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _key;

    public SharedSessionStore(string site, ISecretVault vault)
    {
        ArgumentNullException.ThrowIfNull(vault);
        _ = SecretKeys.SessionPrefix(site);
        _site = site.ToLowerInvariant();
        _vault = vault;
    }

    /// <summary>The store for <paramref name="site"/> with this machine's Bitwarden access (<see cref="MachineBitwardenAccess"/>).</summary>
    /// <exception cref="SecretVaultException">This machine has no Bitwarden access yet; the message says how to add it.</exception>
    [SupportedOSPlatform("windows")]
    public static SharedSessionStore ForMachine(string site) =>
        new(site, new BitwardenSecretVault(MachineBitwardenAccess.Read() ?? throw NoMachineAccess()));

    /// <summary>What a person sees in <c>-StoreLocation</c> descriptions; never a value.</summary>
    public string Description => $"Bitwarden:{_key ?? SecretKeys.SessionPrefix(_site)}";

    /// <summary>The session this store last read or wrote, else the newest one of the site; null when there is none.</summary>
    public Task<string?> LoadAsync(CancellationToken ct = default) => GatedAsync(() => LoadNowAsync(ct), ct);

    private async Task<string?> LoadNowAsync(CancellationToken ct)
    {
        if (_key is { } used && await _vault.GetAsync(used, ct) is { } mine) return mine;
        foreach (var entry in await _vault.ListAsync(SecretKeys.SessionPrefix(_site), ct))
        {
            if (await _vault.GetAsync(entry.Key, ct) is not { } value) continue;
            _key = entry.Key;
            return value;
        }
        return null;
    }

    /// <summary>
    /// Stores <paramref name="snapshotJson"/> under the key last read, or the local key when nothing was read.
    /// <paramref name="merge"/>, when given, combines the value stored there now with the new one, so fields this module
    /// does not know (another holder's) are kept.
    /// </summary>
    public async Task SaveAsync(string snapshotJson, Func<string?, string, string>? merge = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(snapshotJson);
        using var _ = await EnterAsync(ct);
        // With nothing read, the session is one this holder signed in on its own: it goes to the local key, never over
        // a key that belongs to another account.
        var key = _key ?? SecretKeys.SessionForHash(_site, SecretKeys.LocalAccount);
        var value = merge is null ? snapshotJson : merge(await _vault.GetAsync(key, ct), snapshotJson);
        await _vault.SetAsync(key, value, ct);
        _key = key;
    }

    /// <summary>
    /// Stores a new sign-in of the site account <paramref name="accountId"/> under that account's key, the one the
    /// server reads, and makes it the key this store writes to next.
    /// </summary>
    public async Task SaveSignInAsync(string accountId, string snapshotJson, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(snapshotJson);
        using var _ = await EnterAsync(ct);
        var key = SecretKeys.Session(_site, accountId);
        await _vault.SetAsync(key, snapshotJson, ct);
        _key = key;
    }

    /// <summary>
    /// Removes the session this store last read or wrote. Every holder of it, the server included, then has to sign in
    /// again. False when there was none.
    /// </summary>
    public async Task<bool> RemoveAsync(CancellationToken ct = default)
    {
        using var _ = await EnterAsync(ct);
        if (_key is null) return false;
        var removed = await _vault.RemoveAsync(_key, ct);
        _key = null;
        return removed;
    }

    /// <summary>
    /// Removes <paramref name="refused"/>, a session the site just refused, wherever it is still stored. A key that holds any
    /// other value stays: another holder renewed it, or it is another account's. False when it was stored nowhere.
    /// </summary>
    public async Task<bool> RemoveRefusedAsync(string refused, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(refused);
        using var _ = await EnterAsync(ct);
        var removed = false;
        foreach (var entry in await _vault.ListAsync(SecretKeys.SessionPrefix(_site), ct))
        {
            if (await _vault.GetAsync(entry.Key, ct) != refused) continue;
            removed |= await _vault.RemoveAsync(entry.Key, ct);
            if (_key == entry.Key) _key = null;
        }
        return removed;
    }

    private async Task<T> GatedAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        using var _ = await EnterAsync(ct);
        return await work();
    }

    private async Task<Turn> EnterAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        return new Turn(_gate);
    }

    private sealed class Turn(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    /// <summary>The message when the machine has no access token, with the command that adds one.</summary>
    public static SecretVaultException NoMachineAccess() => new(
        "This machine has no Bitwarden Secrets Manager access yet. Make an access token for a machine account in your " +
        "Bitwarden organization, then run: cmdkey /generic:" + MachineBitwardenAccess.DefaultTarget +
        " /user:<organization id> /pass   (cmdkey asks for the token).");
}
