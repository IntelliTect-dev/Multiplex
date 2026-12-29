namespace Multiplex.Secrets;

/// <summary>
/// A store of named secrets that several holders share: the Multiplex server and the PowerShell modules on each of a
/// person's machines (#472). Keys are plain strings (<see cref="SecretKeys"/>); values are stored as given, except that
/// a value too long for the backing store is compressed (<see cref="SecretValueCodec"/>), which callers never see.
/// </summary>
/// <remarks>Implementations never log or put a value in an exception message.</remarks>
public interface ISecretVault
{
    /// <summary>The value stored under <paramref name="key"/>, or null when there is none.</summary>
    /// <exception cref="SecretVaultException">The vault could not be reached or refused the access token.</exception>
    Task<string?> GetAsync(string key, CancellationToken ct);

    /// <summary>Stores <paramref name="value"/> under <paramref name="key"/>, replacing any value there.</summary>
    /// <exception cref="SecretVaultException">The vault could not be reached, refused the write, or the value is too large.</exception>
    Task SetAsync(string key, string value, CancellationToken ct);

    /// <summary>Removes the value under <paramref name="key"/>; true when there was one.</summary>
    Task<bool> RemoveAsync(string key, CancellationToken ct);

    /// <summary>Every key that starts with <paramref name="keyPrefix"/>, newest change first.</summary>
    Task<IReadOnlyList<SecretEntry>> ListAsync(string keyPrefix, CancellationToken ct);
}

/// <summary>A key in a vault and when its value last changed.</summary>
public sealed record SecretEntry(string Key, DateTimeOffset RevisedAt);

/// <summary>
/// A vault could not do what was asked. The message says what went wrong in words a person can act on, and never holds
/// a secret value or an access token.
/// </summary>
public class SecretVaultException : Exception
{
    public SecretVaultException(string message) : base(message) { }

    public SecretVaultException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>A value too large for the backing store even compressed. Nothing was written.</summary>
public sealed class SecretValueTooLargeException(string message) : SecretVaultException(message);
