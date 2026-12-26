using Multiplex.Secrets;

namespace Multiplex.Server.SignIn;

/// <summary>
/// Links and unlinks a person's Bitwarden Secrets Manager project (#472), moving their current sessions so they do not
/// sign in again. Linking copies every session file of theirs to the project and deletes the files only after the link
/// is saved. Unlinking copies the server's sessions back to files and keeps them in Bitwarden too, because the person's
/// own PCs may still use them. Their sign-ins to assistants (<see cref="PersonalSecretStore"/>, #550) move the same way. Nothing else of the person's (account lists, browser profiles) moves: those stay on the
/// server either way.
/// </summary>
public sealed class BitwardenLinking(BitwardenLinks links, SiteSessionStore store, SignInPaths paths, ISecretVaultFactory factory,
    ILogger<BitwardenLinking> logger, IEnumerable<PersonalSecretStore>? personal = null)
{
    private readonly IReadOnlyList<PersonalSecretStore> _personal = [.. personal ?? []];

    /// <summary>A secret written and removed again to prove the machine account may write to the project.</summary>
    internal const string WriteCheckKey = "multiplex/link-check";

    /// <summary>
    /// Checks <paramref name="access"/> (sign-in, project, a test write), copies the person's sessions to it, saves the link
    /// and deletes the copied files. A session too large for Secrets Manager stays on this server. Returns the counts.
    /// </summary>
    /// <exception cref="SecretVaultException">
    /// The access did not work, or a session could not be copied. Nothing changed on this server; sessions already copied
    /// stay in the person's project.
    /// </exception>
    /// <exception cref="InvalidOperationException">The person has already linked Bitwarden.</exception>
    public async Task<LinkResult> LinkAsync(string owner, BitwardenAccess access, CancellationToken ct)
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

                var moved = new List<SecretFile>();
                var kept = 0;
                var files = paths.SessionFiles(owner).ToList()
                    .Select(s => (Key: SecretKeys.SessionForHash(s.Site, s.AccountHash), File: store.FileOf(owner, s.Site, s.AccountHash)))
                    .Concat(_personal.Select(p => (p.Key, File: p.FileOf(owner))));
                foreach (var (key, file) in files)
                {
                    if (await file.ReadAsync(ct) is not { } value) continue;
                    try
                    {
                        await vault.SetAsync(key, value, ct);
                        moved.Add(file);
                    }
                    catch (SecretValueTooLargeException)
                    {
                        // Too large for Secrets Manager: it stays on this server. A copy an earlier link left in Bitwarden
                        // goes, because reads prefer Bitwarden and it is older.
                        logger.LogWarning("A {What} is too large for Bitwarden Secrets Manager; it stays on this server.", file.What);
                        await vault.RemoveAsync(key, ct);
                        kept++;
                    }
                }

                // An assistant sign-in an earlier link left in Bitwarden, which this server has not held since, must not come back.
                foreach (var secret in _personal.Where(p => !p.FileOf(owner).Exists)) await vault.RemoveAsync(secret.Key, ct);

                await links.SaveAsync(owner, access, ct);
                var leftover = 0;
                foreach (var file in moved)
                {
                    try
                    {
                        file.Delete();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // The link holds and Bitwarden has the session; the store prefers Bitwarden's copy.
                        logger.LogError("The file of a moved {What} could not be deleted ({Error}).", file.What, ex.GetType().Name);
                        leftover++;
                    }
                }
                logger.LogInformation("A person linked Bitwarden; {Count} sessions moved, {Kept} too large stayed, {Leftover} files not deleted.",
                    moved.Count, kept, leftover);
                return new LinkResult(moved.Count, kept);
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
                var sessions = new List<(SecretFile File, string Value)>();
                foreach (var entry in await vault.ListAsync(SecretKeys.SessionsPrefix, ct))
                {
                    if (SecretKeys.ParseServerSession(entry.Key) is not var (site, hash)) continue;
                    if (await vault.GetAsync(entry.Key, ct) is { } json) sessions.Add((store.FileOf(owner, site, hash), json));
                }
                foreach (var secret in _personal)
                {
                    if (await vault.GetAsync(secret.Key, ct) is { } value) sessions.Add((secret.FileOf(owner), value));
                }
                // Read everything first: a failure part way leaves the person linked and nothing half-moved.
                foreach (var (file, value) in sessions) await file.WriteAsync(value, ct);
                copied = sessions.Count;
                foreach (var secret in _personal) await RemoveQuietlyAsync(vault, secret, ct);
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

    /// <summary>
    /// Only this server uses a sign-in to an assistant, so its copy does not stay in Bitwarden after an unlink: it would come
    /// back at the next link, also when the person has removed that sign-in here since.
    /// </summary>
    private async Task RemoveQuietlyAsync(ISecretVault vault, PersonalSecretStore secret, CancellationToken ct)
    {
        try
        {
            await vault.RemoveAsync(secret.Key, ct);
        }
        catch (SecretVaultException ex)
        {
            logger.LogWarning("An assistant sign-in stays in Bitwarden after the unlink ({Error}).", ex.GetType().Name);
        }
    }
}

/// <summary>What linking did: sessions moved to Bitwarden, and sessions too large for it that stayed on this server.</summary>
public sealed record LinkResult(int Moved, int KeptOnServer);
