using Microsoft.AspNetCore.DataProtection;
using Multiplex.Secrets;

namespace Multiplex.Server.SignIn;

/// <summary>What a <see cref="PersonalSecretStore"/> keeps: an assistant's sign-in, such as ChatGPT's.</summary>
/// <param name="Agent">The assistant, lower case, e.g. <c>chatgpt</c>; it names the secret in Bitwarden (<see cref="SecretKeys.Agent"/>).</param>
/// <param name="Purpose">The Data Protection purpose its file is encrypted for. Changing it makes every stored file unreadable.</param>
/// <param name="FileName">Its file under the person's folder, e.g. <c>agents/chatgpt/session.bin</c>.</param>
public sealed record PersonalSecret(string Agent, string Purpose, string FileName);

/// <summary>
/// One secret per person that is not a site session, kept where their site sessions are (#550): in their own Bitwarden
/// Secrets Manager project when they linked one, else in an encrypted file on this server, bound to its owner. Linking and
/// unlinking Bitwarden move it with the sessions. Register one with <c>AddPersonalSecret</c>. The value is never logged.
/// </summary>
/// <remarks>A linked project that cannot be reached is a <see cref="SecretVaultException"/>, not a missing secret.</remarks>
public sealed class PersonalSecretStore(PersonalSecret secret, IDataProtectionProvider provider, SignInPaths paths, BitwardenLinks links,
    ILogger<PersonalSecretStore> logger)
{
    private readonly IDataProtector _protector = provider.CreateProtector(secret.Purpose);
    private readonly LinkedSecrets _secrets = new(links, logger);

    internal string Key { get; } = SecretKeys.Agent(secret.Agent);

    public Task<string?> GetAsync(string owner, CancellationToken ct) => _secrets.GetAsync(owner, Key, FileOf(owner), ct);

    public Task SetAsync(string owner, string value, CancellationToken ct) => _secrets.SetAsync(owner, Key, FileOf(owner), value, ct);

    public Task RemoveAsync(string owner, CancellationToken ct) => _secrets.RemoveAsync(owner, Key, FileOf(owner), ct);

    internal SecretFile FileOf(string owner) => new($"{secret.Agent} sign-in", Path.Combine(paths.UserDirectory(owner), secret.FileName),
        _protector.CreateProtector(SignInPaths.CheckOwner(owner)), logger);
}
