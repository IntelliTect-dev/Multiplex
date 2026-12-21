using Multiplex.Secrets;

namespace Multiplex.Server.SignIn;

/// <summary>
/// Links and unlinks a person's Bitwarden Secrets Manager project (#472), moving their current sessions so they do not
/// sign in again. Linking copies every session file of theirs to the project and deletes the files only after the link
/// is saved. Unlinking copies the server's sessions back to files and keeps them in Bitwarden too, because the person's
/// own PCs may still use them. Nothing else of the person's (account lists, browser profiles) moves: those stay on the
/// server either way.
/// </summary>
public sealed class BitwardenLinking(BitwardenLinks links, SiteSessionStore store, SignInPaths paths, ISecretVaultFactory factory,
    ILogger<BitwardenLinking> logger)
{
    /// <summary>A secret written and removed again to prove the machine account may write to the project.</summary>
    internal const string WriteCheckKey = "multiplex/link-check";

    /// <summary>
    /// Checks <paramref name="access"/> (sign-in, project, a test write), copies the person's sessions to it, saves the link
    /// and deletes the copied files. Returns how many sessions moved.
    /// </summary>
    /// <exception cref="SecretVaultException">The access did not work, or a session could not be copied; nothing changed.</exception>
    /// <exception cref="InvalidOperationException">The person has already linked Bitwarden.</exception>
    public async Task<int> LinkAsync(string owner, BitwardenAccess access, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);
        var gate = links.GateFor(owner);
        await gate.WaitAsync(ct);
        try
        {
            if (links.IsLinked(owner)) throw new InvalidOperationException("Bitwarden is already linked. Unlink it first to use another token.");

            var vault = factory.Create(access);
            try
            {
                await factory.CheckAsync(vault, ct);
                await vault.SetAsync(WriteCheckKey, "Multiplex checks it may write here; this secret is removed at once.", ct);
                await vault.RemoveAsync(WriteCheckKey, ct);

                var moved = new List<(string Site, string Hash)>();
                foreach (var (site, hash) in paths.SessionFiles(owner).ToList())
                {
                    if (await store.ReadFileAsync(owner, site, hash, ct) is not { } json) continue;
                    await vault.SetAsync(SecretKeys.SessionForHash(site, hash), json, ct);
                    moved.Add((site, hash));
                }

                await links.SaveAsync(owner, access, ct);
                foreach (var (site, hash) in moved) store.DeleteFile(owner, site, hash);
                logger.LogInformation("A person linked Bitwarden; {Count} sessions moved to their Secrets Manager project.", moved.Count);
                return moved.Count;
            }
            finally
            {
                (vault as IDisposable)?.Dispose();
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Copies the person's server sessions from Bitwarden back to files, then removes the link. With
    /// <paramref name="copySessions"/> false (Bitwarden cannot be reached, the token was revoked) it only removes the
    /// link, and the person signs in to each site again. Returns how many sessions were copied.
    /// </summary>
    /// <exception cref="SecretVaultException">The sessions could not be read; the link is kept.</exception>
    public async Task<int> UnlinkAsync(string owner, bool copySessions, CancellationToken ct)
    {
        var gate = links.GateFor(owner);
        await gate.WaitAsync(ct);
        try
        {
            if (!links.IsLinked(owner)) return 0;
            var copied = 0;
            if (copySessions && await links.VaultForAsync(owner, ct) is { } vault)
            {
                var sessions = new List<(string Site, string Hash, string Json)>();
                foreach (var entry in await vault.ListAsync(SecretKeys.SessionsPrefix, ct))
                {
                    if (SecretKeys.ParseServerSession(entry.Key) is not var (site, hash)) continue;
                    if (await vault.GetAsync(entry.Key, ct) is { } json) sessions.Add((site, hash, json));
                }
                // Read everything first: a failure part way leaves the person linked and nothing half-moved.
                foreach (var (site, hash, json) in sessions) await store.WriteFileAsync(owner, site, hash, json, ct);
                copied = sessions.Count;
            }
            links.Remove(owner);
            logger.LogInformation("A person unlinked Bitwarden; {Count} sessions copied back to this server.", copied);
            return copied;
        }
        finally
        {
            gate.Release();
        }
    }
}
