using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Multiplex.Secrets;
using Multiplex.Server.Auth;
using Multiplex.Server.Auth.Store;
using Multiplex.Server.Identity;

namespace Multiplex.Server.SignIn;

/// <summary>
/// The server command <c>--sync-secrets &lt;owner's email&gt; &lt;set&gt;</c> (#567): keeps secrets of the server itself, such as
/// the Microsoft sign-in secret, in the owner's Bitwarden Secrets Manager project, while the host's files stay the working
/// copy. It reads <c>NAME=value</c> lines on standard input. For each name it prints the value Bitwarden has; when Bitwarden
/// has none, it stores the given value there, reads it back and prints it. It prints nothing unless every name worked, so the
/// caller's file is never half right. A host that never runs it keeps its secrets in its files alone.
/// </summary>
/// <remarks>
/// It runs beside the running server, on the same data folder, and only reads there. The owner is always named: were a person
/// picked here, the server's secrets would go to whoever linked Bitwarden.
/// </remarks>
public sealed class ServerSecretsSync(BitwardenLinks links, Func<string, CancellationToken, Task<string?>> ownerOf)
{
    public const string Argument = "--sync-secrets";

    /// <summary>
    /// Starts each line this command itself writes to standard error, so a caller can tell those, which never hold a value, from
    /// what Docker or the runtime writes there.
    /// </summary>
    public const string MessagePrefix = "sync-secrets: ";

    /// <summary>The exit codes: everything worked; something failed and nothing was printed; the command was called wrongly.</summary>
    public const int Done = 0, Failed = 1, Usage = 2;

    /// <summary>Whether the server was started for this command instead of to serve.</summary>
    public static bool IsRequested(string[] args) => args is [Argument, ..];

    /// <summary>Runs the command on the configured data folder. Nothing it writes to <paramref name="error"/> holds a value.</summary>
    public static async Task<int> RunAsync(string[] args, IConfiguration configuration, TextReader input, TextWriter output, TextWriter error,
        CancellationToken ct, ISecretVaultFactory? vaults = null)
    {
        var services = new ServiceCollection().AddSingleton(configuration).AddMultiplexDataProtection()
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance).AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        // The running server makes the keys; this command only reads them.
        services.Configure<KeyManagementOptions>(o => o.AutoGenerateKeys = false);
        services.TryAddSingleton(vaults ?? new BitwardenSecretVaultFactory());
        services.AddOptions<SignInOptions>();
        services.AddSingleton<SignInPaths>().AddSingleton<BitwardenLinks>();
        await using var provider = services.BuildServiceProvider();
        var dataPath = provider.GetRequiredService<SignInPaths>().DataPath;
        var sync = new ServerSecretsSync(provider.GetRequiredService<BitwardenLinks>(), async (email, token) =>
            (await FileAuthStore.PeekAsync(dataPath, token)).People.GetValueOrDefault(AllowedPeople.Normalize(email))?.Owner);
        return await sync.RunAsync(args, input, output, error, ct);
    }

    internal async Task<int> RunAsync(string[] args, TextReader input, TextWriter output, TextWriter error, CancellationToken ct)
    {
        if (args is not [Argument, var email, var set])
        {
            await error.WriteLineAsync($"{MessagePrefix}Usage: {Argument} <owner's email> <set>, with NAME=value lines on standard input.");
            return Usage;
        }
        try
        {
            var given = await ReadAsync(input, set, ct);
            if (await ownerOf(email, ct) is not { } owner)
                throw new ServerSecretsException("No one with that email address has signed in to this server.");
            if (await links.VaultForAsync(owner, ct) is not { } vault)
                throw new ServerSecretsException($"That person has not linked Bitwarden. They can link it at {BitwardenEndpoints.Path}.");

            var lines = new List<string>();
            foreach (var (name, value) in given)
                lines.Add($"{name}={await SyncAsync(vault, SecretKeys.Server(set, name), name, value, ct)}");
            foreach (var line in lines) await output.WriteLineAsync(line);
            await output.FlushAsync(ct);
            return Done;
        }
        catch (Exception ex) when (ex is ServerSecretsException or SecretVaultException)
        {
            // Both are written for a person and hold no value.
            await error.WriteLineAsync(MessagePrefix + ex.Message);
            return Failed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            await error.WriteLineAsync($"{MessagePrefix}The server's data folder could not be read ({ex.GetType().Name}).");
            return Failed;
        }
    }

    private static async Task<string> SyncAsync(ISecretVault vault, string key, string name, string value, CancellationToken ct)
    {
        if (await vault.GetAsync(key, ct) is { } kept)
        {
            // A person can edit it in Bitwarden; a slip there must not reach the file.
            return IsUsable(kept) ? kept : throw new ServerSecretsException($"The value of {name} in Bitwarden is empty, has more than one line, or starts or ends with a space.");
        }
        if (value.Length == 0) throw new ServerSecretsException($"Neither Bitwarden nor the given lines have a value for {name}.");
        // What the next run would refuse is not stored.
        if (!IsUsable(value)) throw new ServerSecretsException($"The given value of {name} starts or ends with a space.");
        await vault.SetAsync(key, value, ct);
        return await vault.GetAsync(key, ct) == value ? value
            : throw new ServerSecretsException($"Bitwarden did not give back the value of {name} that was just stored.");
    }

    private static bool IsUsable(string value) => value.Length > 0 && value.Trim() == value && !value.Any(char.IsControl);

    private static async Task<IReadOnlyList<(string Name, string Value)>> ReadAsync(TextReader input, string set, CancellationToken ct)
    {
        var given = new List<(string Name, string Value)>();
        while (await input.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0) continue;
            var at = line.IndexOf('=');
            var name = at > 0 ? line[..at] : "";
            // The line is not quoted back: it may hold a value.
            if (!SecretKeys.IsServerKey(set, name) || given.Any(g => g.Name == name) || line[(at + 1)..].Any(char.IsControl))
                throw new ServerSecretsException($"Line {given.Count + 1} is not a new NAME=value, or the set's name is not lower-case letters, digits and dashes.");
            given.Add((name, line[(at + 1)..]));
        }
        return given.Count > 0 ? given : throw new ServerSecretsException("No NAME=value line was given on standard input.");
    }

    private sealed class ServerSecretsException(string message) : Exception(message);
}
