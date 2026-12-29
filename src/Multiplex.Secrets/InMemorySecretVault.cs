using System.Collections.Concurrent;

namespace Multiplex.Secrets;

/// <summary>
/// An <see cref="ISecretVault"/> in memory, for tests and for hosts that try the Bitwarden path without Bitwarden. It
/// encodes values like Bitwarden does (<see cref="SecretValueCodec"/>), so a value too large for Secrets Manager fails
/// here too.
/// </summary>
public sealed class InMemorySecretVault(TimeProvider? time = null) : ISecretVault
{
    private readonly ConcurrentDictionary<string, (string Stored, DateTimeOffset At)> _secrets = new(StringComparer.Ordinal);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>When set, every call throws it: a vault that cannot be reached.</summary>
    public SecretVaultException? Failure { get; set; }

    /// <summary>What is stored under <paramref name="key"/> as the backing store would see it (encoded), or null.</summary>
    public string? Raw(string key) => _secrets.TryGetValue(key, out var s) ? s.Stored : null;

    public IReadOnlyCollection<string> Keys => [.. _secrets.Keys];

    public Task<string?> GetAsync(string key, CancellationToken ct)
    {
        ThrowIfFailing();
        return Task.FromResult(_secrets.TryGetValue(key, out var s) ? SecretValueCodec.Decode(s.Stored) : null);
    }

    public Task SetAsync(string key, string value, CancellationToken ct)
    {
        ThrowIfFailing();
        _secrets[key] = (SecretValueCodec.Encode(value), _time.GetUtcNow());
        return Task.CompletedTask;
    }

    public Task<bool> RemoveAsync(string key, CancellationToken ct)
    {
        ThrowIfFailing();
        return Task.FromResult(_secrets.TryRemove(key, out _));
    }

    public Task<IReadOnlyList<SecretEntry>> ListAsync(string keyPrefix, CancellationToken ct)
    {
        ThrowIfFailing();
        return Task.FromResult<IReadOnlyList<SecretEntry>>([.. _secrets
            .Where(s => s.Key.StartsWith(keyPrefix, StringComparison.Ordinal))
            .Select(s => new SecretEntry(s.Key, s.Value.At))
            .OrderByDescending(e => e.RevisedAt)]);
    }

    private void ThrowIfFailing()
    {
        if (Failure is { } failure) throw failure;
    }
}
