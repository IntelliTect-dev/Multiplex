using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Multiplex.Secrets;

namespace Multiplex.Server.SignIn;

/// <summary>
/// One secret of a person's in this server's own store: a Data Protection-encrypted file, written atomically.
/// <paramref name="What"/> names it in logs, e.g. "tripit session"; the value is never logged.
/// </summary>
internal sealed record SecretFile(string What, string Path, IDataProtector Protector, ILogger Logger)
{
    public bool Exists => File.Exists(Path);

    /// <summary>The secret, or null when there is none or it cannot be read.</summary>
    public async Task<string?> ReadAsync(CancellationToken ct)
    {
        if (!File.Exists(Path)) return null;
        try
        {
            return Encoding.UTF8.GetString(Protector.Unprotect(await File.ReadAllBytesAsync(Path, ct)));
        }
        catch (Exception ex) when (ex is CryptographicException or IOException)
        {
            // Logged without the value; one that cannot be read is treated as absent.
            Logger.LogError("A stored {What} could not be read ({Error}); treating it as missing.", What, ex.GetType().Name);
            return null;
        }
    }

    public Task WriteAsync(string value, CancellationToken ct) =>
        AtomicFile.WriteAsync(Path, Protector.Protect(Encoding.UTF8.GetBytes(value)), ct);

    public void Delete()
    {
        if (File.Exists(Path)) File.Delete(Path);
    }
}

/// <summary>
/// Where each secret of a person is, chosen on every call (#472, #550): their Bitwarden Secrets Manager project when they
/// linked one (<see cref="BitwardenLinks"/>), else this server's file. A linked person's file is still read when Bitwarden
/// has no copy: one from before the link, or one too large for Secrets Manager.
/// </summary>
internal sealed class LinkedSecrets(BitwardenLinks? links, ILogger logger)
{
    public async Task<string?> GetAsync(string owner, string key, SecretFile file, CancellationToken ct)
    {
        var (linked, value) = await VaultGetAsync(owner, key, ct);
        if (linked)
        {
            if (value is null) return await file.ReadAsync(ct);
            if (file.Exists) await DropLeftoverAsync(owner, key, file, ct);
            return value;
        }
        // Not linked when asked; a link that completed since has moved the file, so look in Bitwarden once more.
        return await file.ReadAsync(ct) ?? (await VaultGetAsync(owner, key, ct)).Value;
    }

    public async Task SetAsync(string owner, string key, SecretFile file, string value, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        using var _ = await GateAsync(owner, ct);
        if (await VaultForAsync(owner, ct) is not { } vault)
        {
            await file.WriteAsync(value, ct);
            return;
        }
        try
        {
            await vault.SetAsync(key, value, ct);
        }
        catch (SecretValueTooLargeException)
        {
            // Too large for Secrets Manager: this one stays on the server. The older copy in Bitwarden goes first, because
            // reads prefer Bitwarden: were it to stay, every holder would go on reading the old value.
            logger.LogWarning("A {What} of {Length:N0} characters is too large for Bitwarden Secrets Manager; it is kept on this server.",
                file.What, value.Length);
            await vault.RemoveAsync(key, ct);
            await file.WriteAsync(value, ct);
            return;
        }
        file.Delete();
    }

    public async Task RemoveAsync(string owner, string key, SecretFile file, CancellationToken ct)
    {
        using var _ = await GateAsync(owner, ct);
        if (await VaultForAsync(owner, ct) is { } vault) await vault.RemoveAsync(key, ct);
        file.Delete();
    }

    public async Task<bool> ExistsAsync(string owner, string key, SecretFile file, CancellationToken ct) =>
        file.Exists || (await VaultGetAsync(owner, key, ct)).Value is not null;

    /// <summary>
    /// Deletes a file Bitwarden has a newer copy of (it could not be deleted when it moved), so it never comes back once
    /// Bitwarden's copy is removed. Checked again under the gate: a save may have just put a value there that is too large
    /// for Bitwarden.
    /// </summary>
    private async Task DropLeftoverAsync(string owner, string key, SecretFile file, CancellationToken ct)
    {
        using var _ = await GateAsync(owner, ct);
        try
        {
            if ((await VaultGetAsync(owner, key, ct)).Value is not null) file.Delete();
        }
        // The caller already has the value: a clean-up that fails is tried again at the next read.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecretVaultException)
        {
            logger.LogWarning("A {What} that is in Bitwarden is still on this server too ({Error}).", file.What, ex.GetType().Name);
        }
    }

    /// <summary>
    /// Reads from the person's Bitwarden, when linked. An unlink that finishes during the read disposes the vault; the read
    /// then runs once more against whatever store the person has now.
    /// </summary>
    private async Task<(bool Linked, string? Value)> VaultGetAsync(string owner, string key, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            if (await VaultForAsync(owner, ct) is not { } vault) return (false, null);
            try
            {
                return (true, await vault.GetAsync(key, ct));
            }
            catch (ObjectDisposedException) when (attempt == 0)
            {
            }
        }
    }

    private Task<ISecretVault?> VaultForAsync(string owner, CancellationToken ct) =>
        links is null ? Task.FromResult<ISecretVault?>(null) : links.VaultForAsync(owner, ct);

    private async Task<Release> GateAsync(string owner, CancellationToken ct)
    {
        if (links is null) return new Release(null);
        var gate = links.GateFor(owner);
        await gate.WaitAsync(ct);
        return new Release(gate);
    }

    private sealed class Release(SemaphoreSlim? gate) : IDisposable
    {
        public void Dispose() => gate?.Release();
    }
}
