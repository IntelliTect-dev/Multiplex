using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Multiplex.Server.SignIn;

namespace Multiplex.Web.Agents;

/// <summary>
/// The connector sign-ins Add to ChatGPT started, per person (#360): the <c>state</c> of each authorize address it
/// handed out, for 15 minutes. ChatGPT's own return page cannot finish such a sign-in (it needs browser state that only
/// ChatGPT's UI sets), so when one completes, <see cref="ChatGptSignInCompleter"/> finishes it with ChatGPT instead.
/// Kept as a file per person at <c>DataPath\users\{owner}\agents\chatgpt\pending.json</c>, holding hashes of the
/// states only, so the server stays stateless across restarts and instances.
/// </summary>
public sealed class ChatGptPendingSignIns(SignInPaths paths, TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    private static readonly SemaphoreSlim Gate = new(1, 1);

    private sealed record Entry(string StateHash, string Slug, DateTimeOffset ExpiresAt);

    private string FileOf(string owner) => Path.Combine(paths.UserDirectory(owner), "agents", "chatgpt", "pending.json");

    /// <summary>Remembers that <paramref name="owner"/> was handed an authorize address with <paramref name="state"/> for <paramref name="slug"/>.</summary>
    public Task AddAsync(string owner, string state, string slug, CancellationToken ct) =>
        UpdateAsync(owner, list =>
        {
            list.RemoveAll(e => e.StateHash == Hash(state));
            list.Add(new Entry(Hash(state), slug, time.GetUtcNow() + Lifetime));
            return ((string?)null, true);
        }, ct);

    /// <summary>The service slug of <paramref name="owner"/>'s pending sign-in with <paramref name="state"/>, removing it; null when there is none.</summary>
    public Task<string?> TakeAsync(string owner, string state, CancellationToken ct) =>
        UpdateAsync(owner, list =>
        {
            var match = list.FirstOrDefault(e => e.StateHash == Hash(state));
            if (match is not null) list.Remove(match);
            return (match?.Slug, match is not null);
        }, ct);

    /// <summary>Reads the person's list, applies <paramref name="change"/>, and writes it back only when it changed.</summary>
    private async Task<T> UpdateAsync<T>(string owner, Func<List<Entry>, (T Result, bool Changed)> change, CancellationToken ct)
    {
        var file = FileOf(owner);
        await Gate.WaitAsync(ct);
        try
        {
            var list = File.Exists(file) ? Read(await File.ReadAllTextAsync(file, ct)) : [];
            var expired = list.RemoveAll(e => e.ExpiresAt <= time.GetUtcNow()) > 0;
            var (result, changed) = change(list);
            if (changed || expired)
            {
                // Written beside the file and moved over it, so a reader never sees half a list.
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(list), ct);
                File.Move(temp, file, overwrite: true);
            }
            return result;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static List<Entry> Read(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<Entry>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string Hash(string state) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(state)));
}
