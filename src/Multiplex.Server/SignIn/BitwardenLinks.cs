using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Multiplex.Secrets;

namespace Multiplex.Server.SignIn;

/// <summary>Makes the vault for a person's Bitwarden access; tests put an in-memory vault in its place.</summary>
public interface ISecretVaultFactory
{
    ISecretVault Create(BitwardenAccess access);

    /// <summary>Signs in and finds the project, so a wrong token fails before anything is moved.</summary>
    Task CheckAsync(ISecretVault vault, CancellationToken ct);
}

/// <summary>Bitwarden Secrets Manager through Bitwarden's SDK.</summary>
public sealed class BitwardenSecretVaultFactory : ISecretVaultFactory
{
    public ISecretVault Create(BitwardenAccess access) => new BitwardenSecretVault(access);

    public Task CheckAsync(ISecretVault vault, CancellationToken ct) =>
        vault is BitwardenSecretVault bitwarden ? bitwarden.CheckAsync(ct) : Task.CompletedTask;
}

/// <summary>
/// Which people keep their site sessions in their own Bitwarden Secrets Manager project instead of on this server (#472).
/// A person links Bitwarden by giving a machine account's access token from their own Bitwarden organization. The link
/// is kept like the sessions are: Data Protection-encrypted and bound to the person, at
/// <c>DataPath\users\{owner}\bitwarden.bin</c>. A person with no link keeps the server's own store. The access token is
/// never logged or shown again.
/// </summary>
public sealed class BitwardenLinks(IDataProtectionProvider provider, SignInPaths paths, ISecretVaultFactory factory, ILogger<BitwardenLinks> logger)
{
    private readonly IDataProtector _protector = provider.CreateProtector("Multiplex.SignIn.BitwardenLink.v1");
    private readonly ConcurrentDictionary<string, (string Fingerprint, ISecretVault Vault)> _vaults = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    private IDataProtector ProtectorFor(string owner) => _protector.CreateProtector(SignInPaths.CheckOwner(owner));

    /// <summary>Whether the person has linked Bitwarden, without decrypting the link.</summary>
    public bool IsLinked(string owner) => File.Exists(paths.BitwardenLinkFile(owner));

    /// <summary>The person's Bitwarden access, or null when they have not linked Bitwarden.</summary>
    /// <exception cref="SecretVaultException">The link exists but cannot be read (the server's keys changed).</exception>
    public async Task<BitwardenAccess?> GetAccessAsync(string owner, CancellationToken ct)
    {
        var path = paths.BitwardenLinkFile(owner);
        if (!File.Exists(path)) return null;
        try
        {
            var link = JsonSerializer.Deserialize<Link>(ProtectorFor(owner).Unprotect(await File.ReadAllBytesAsync(path, ct)))
                       ?? throw new JsonException("empty");
            return new BitwardenAccess(link.AccessToken, link.OrganizationId, link.ProjectId);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or ArgumentException)
        {
            // Not treated as "not linked": the person's sessions are in Bitwarden, and the server's store would look empty.
            logger.LogError("A person's Bitwarden link could not be read ({Error}).", ex.GetType().Name);
            throw new SecretVaultException("Your Bitwarden link on this server cannot be read. Unlink Bitwarden and link it again.", ex);
        }
    }

    /// <summary>The vault the person's sessions are in, or null when they keep them on this server.</summary>
    public async Task<ISecretVault?> VaultForAsync(string owner, CancellationToken ct)
    {
        if (await GetAccessAsync(owner, ct) is not { } access)
        {
            Forget(owner);
            return null;
        }
        var fingerprint = Fingerprint(access);
        if (_vaults.TryGetValue(owner, out var cached) && cached.Fingerprint == fingerprint) return cached.Vault;
        var vault = factory.Create(access);
        _vaults[owner] = (fingerprint, vault);
        Retire(cached.Vault);
        return vault;
    }

    /// <summary>
    /// Held while a person's sessions move to or from Bitwarden, and by every write of a session of theirs, so no write
    /// lands in the store being emptied.
    /// </summary>
    internal SemaphoreSlim GateFor(string owner) => _gates.GetOrAdd(SignInPaths.CheckOwner(owner), _ => new SemaphoreSlim(1, 1));

    internal async Task SaveAsync(string owner, BitwardenAccess access, CancellationToken ct)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new Link(access.AccessToken, access.OrganizationId, access.ProjectId));
        await AtomicFile.WriteAsync(paths.BitwardenLinkFile(owner), ProtectorFor(owner).Protect(json), ct);
        Forget(owner);
    }

    internal void Remove(string owner)
    {
        var path = paths.BitwardenLinkFile(owner);
        if (File.Exists(path)) File.Delete(path);
        Forget(owner);
    }

    private void Forget(string owner)
    {
        if (_vaults.TryRemove(owner, out var cached)) Retire(cached.Vault);
    }

    /// <summary>Signs a vault out in the background: it first waits for a Bitwarden call in flight, which no request should.</summary>
    private void Retire(ISecretVault? vault)
    {
        if (vault is not IDisposable old) return;
        _ = Task.Run(() =>
        {
            try
            {
                old.Dispose();
            }
            catch (Exception ex)
            {
                logger.LogWarning("A Bitwarden client did not close cleanly ({Error}).", ex.GetType().Name);
            }
        });
    }

    private static string Fingerprint(BitwardenAccess access) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(access.AccessToken + "\n" + access.Scope)));

    private sealed record Link(string AccessToken, Guid OrganizationId, Guid? ProjectId);
}
