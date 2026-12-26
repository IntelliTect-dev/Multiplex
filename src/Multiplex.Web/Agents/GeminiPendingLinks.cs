using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Multiplex.Agents.Gemini;
using Multiplex.Server.SignIn;

namespace Multiplex.Web.Agents;

/// <summary>One app that Add to Gemini is adding: it waits for the person to agree to Google's notice, then to sign in to the service.</summary>
/// <param name="Id">Names it in the notice page's address; unguessable.</param>
/// <param name="State">The <c>state</c> of the link's sign-in address, by which the finished sign-in is recognized.</param>
/// <param name="Account">The Google account it was started on; only that one may finish it.</param>
/// <param name="ExpiresAt">When its notice can no longer be agreed to.</param>
/// <param name="Outcome">How it ended (<c>connected</c>, or why not); null while it waits.</param>
public sealed record GeminiPendingLink(string Id, string Slug, string State, string Account, GeminiLink Link, bool Agreed, DateTimeOffset ExpiresAt,
    string? Outcome = null);

/// <summary>
/// The links Add to Gemini started, per person (#316), for the 8 minutes Google keeps one open. Each holds Google's link
/// tokens, so the list is a Data Protection-encrypted file bound to the person, at
/// <c>DataPath\users\{owner}\agents\gemini\pending.bin</c>; the server stays stateless across restarts and instances.
/// </summary>
public sealed class GeminiPendingLinks(IDataProtectionProvider provider, SignInPaths paths, TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(8);

    /// <summary>How long a link is remembered after that: a slow sign-in still lands on Multiplex's page, and the row learns the outcome.</summary>
    private static readonly TimeSpan Remembered = TimeSpan.FromHours(1);

    /// <summary>The <see cref="GeminiPendingLink.Outcome"/> while Multiplex finishes the link with Gemini.</summary>
    public const string Finishing = "finishing";

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly IDataProtector _protector = provider.CreateProtector("Multiplex.Agents.Gemini.PendingLinks.v1");

    private string FileOf(string owner) => Path.Combine(paths.UserDirectory(owner), "agents", "gemini", "pending.bin");

    /// <summary>Keeps <paramref name="link"/> for <paramref name="owner"/> and returns its id. An earlier one for the same
    /// service gives way, unless the person agreed to it: Google was told so, and its sign-in may be under way in another tab.</summary>
    public async Task<string> AddAsync(string owner, string slug, string state, string account, GeminiLink link, CancellationToken ct)
    {
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        await UpdateAsync(owner, list =>
        {
            list.RemoveAll(e => e.Slug == slug && (!e.Agreed || e.Outcome is not null));
            list.Add(new(id, slug, state, account, link, false, time.GetUtcNow() + Lifetime));
            return true;
        }, ct);
        return id;
    }

    /// <summary>The person's link with <paramref name="id"/>; null when there is none or it is too old.</summary>
    public async Task<GeminiPendingLink?> FindAsync(string owner, string? id, CancellationToken ct)
    {
        GeminiPendingLink? found = null;
        await UpdateAsync(owner, list =>
        {
            found = list.FirstOrDefault(e => e.Id == id && e.Outcome is null && e.ExpiresAt > time.GetUtcNow());
            return false;
        }, ct);
        return found;
    }

    /// <summary>The person's links for the service, the newest last.</summary>
    public async Task<IReadOnlyList<GeminiPendingLink>> ForServiceAsync(string owner, string slug, CancellationToken ct)
    {
        IReadOnlyList<GeminiPendingLink> found = [];
        await UpdateAsync(owner, list =>
        {
            found = [.. list.Where(e => e.Slug == slug)];
            return false;
        }, ct);
        return found;
    }

    /// <summary>Records how the link with <paramref name="id"/> ended, for the home page's row.</summary>
    public Task EndedAsync(string owner, string id, string outcome, CancellationToken ct) => UpdateAsync(owner, list =>
    {
        var i = list.FindIndex(e => e.Id == id);
        if (i >= 0) list[i] = list[i] with { Outcome = outcome };
        return i >= 0;
    }, ct);

    /// <summary>Records that the person agreed to the notice of the link with <paramref name="id"/>.</summary>
    public Task AgreedAsync(string owner, string id, CancellationToken ct) => UpdateAsync(owner, list =>
    {
        var i = list.FindIndex(e => e.Id == id);
        if (i >= 0) list[i] = list[i] with { Agreed = true };
        return i >= 0;
    }, ct);

    public Task RemoveAsync(string owner, string id, CancellationToken ct) => UpdateAsync(owner, list => list.RemoveAll(e => e.Id == id) > 0, ct);

    /// <summary>
    /// The person's agreed link whose sign-in has <paramref name="state"/>, marked as ended until
    /// <see cref="EndedAsync"/> says how, so it is finished once; null when there is none.
    /// </summary>
    public async Task<GeminiPendingLink?> TakeAsync(string owner, string state, CancellationToken ct)
    {
        GeminiPendingLink? taken = null;
        await UpdateAsync(owner, list =>
        {
            var i = list.FindIndex(e => e.Agreed && e.State == state && e.Outcome is null);
            if (i < 0) return false;
            taken = list[i];
            list[i] = taken with { Outcome = Finishing };
            return true;
        }, ct);
        return taken;
    }

    /// <summary>Reads the person's list, applies <paramref name="change"/>, and writes it back when it changed (or something expired).</summary>
    private async Task UpdateAsync(string owner, Func<List<GeminiPendingLink>, bool> change, CancellationToken ct)
    {
        var file = FileOf(owner);
        var protector = _protector.CreateProtector(SignInPaths.CheckOwner(owner));
        await Gate.WaitAsync(ct);
        try
        {
            var list = File.Exists(file) ? Read(protector, await File.ReadAllBytesAsync(file, ct)) : [];
            var expired = list.RemoveAll(e => e.ExpiresAt + Remembered <= time.GetUtcNow()) > 0;
            if (!change(list) && !expired) return;
            // Written beside the file and moved over it, so a reader never sees half a list.
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(temp, protector.Protect(JsonSerializer.SerializeToUtf8Bytes(list)), ct);
            File.Move(temp, file, overwrite: true);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static List<GeminiPendingLink> Read(IDataProtector protector, byte[] bytes)
    {
        try
        {
            return JsonSerializer.Deserialize<List<GeminiPendingLink>>(protector.Unprotect(bytes)) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or CryptographicException)
        {
            return [];
        }
    }
}
