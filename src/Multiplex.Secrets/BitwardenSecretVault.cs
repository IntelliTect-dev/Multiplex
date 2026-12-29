using System.Reflection;
using System.Runtime.InteropServices;
using Bitwarden.Sdk;

namespace Multiplex.Secrets;

/// <summary>
/// <see cref="ISecretVault"/> on one Bitwarden Secrets Manager project, through Bitwarden's .NET SDK. It signs in with the
/// machine account's access token on first use. Every key is looked up by name across the projects the machine account
/// can see; new keys are created in <see cref="BitwardenAccess.ProjectId"/>, or in the only project it can see.
/// </summary>
/// <remarks>
/// The SDK is synchronous and not documented as thread-safe, so calls run one at a time on the thread pool. An SDK
/// failure becomes a <see cref="SecretVaultException"/> that names what was being done, never a value or the token.
/// </remarks>
public sealed class BitwardenSecretVault : ISecretVault, IDisposable
{
    private readonly BitwardenAccess _access;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private BitwardenClient? _client;
    private Guid? _project;
    private bool _disposed;

    static BitwardenSecretVault() => NativeBitwarden.EnsureResolver();

    public BitwardenSecretVault(BitwardenAccess access)
    {
        ArgumentNullException.ThrowIfNull(access);
        _access = access;
    }

    public Task<string?> GetAsync(string key, CancellationToken ct) => RunAsync("read a secret", client =>
    {
        var id = Newest(client, key);
        return id is null ? null : SecretValueCodec.Decode(client.Secrets.Get(id.Value).Value);
    }, ct);

    public Task SetAsync(string key, string value, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var stored = SecretValueCodec.Encode(value);
        return RunAsync<object?>("write a secret", client =>
        {
            var id = Newest(client, key);
            var project = Project(client);
            if (id is { } existing)
                client.Secrets.Update(_access.OrganizationId, existing, key, stored, "", [project]);
            else
                client.Secrets.Create(_access.OrganizationId, key, stored, "", [project]);
            return null;
        }, ct);
    }

    public Task<bool> RemoveAsync(string key, CancellationToken ct) => RunAsync("remove a secret", client =>
    {
        var ids = Identifiers(client).Where(s => s.Key == key).Select(s => s.Id).ToArray();
        if (ids.Length == 0) return false;
        client.Secrets.Delete(ids);
        return true;
    }, ct);

    public Task<IReadOnlyList<SecretEntry>> ListAsync(string keyPrefix, CancellationToken ct) => RunAsync("list secrets", client =>
    {
        var ids = Identifiers(client).Where(s => s.Key.StartsWith(keyPrefix, StringComparison.Ordinal)).Select(s => s.Id).ToArray();
        if (ids.Length == 0) return (IReadOnlyList<SecretEntry>)[];
        return [.. (client.Secrets.GetByIds(ids).Data ?? [])
            .GroupBy(s => s.Key, StringComparer.Ordinal)
            .Select(g => new SecretEntry(g.Key, g.Max(s => s.RevisionDate)))
            .OrderByDescending(e => e.RevisedAt)];
    }, ct);

    /// <summary>
    /// Signs in and finds the project new secrets go to, so a wrong token, organization or project fails here with a
    /// clear message instead of on the first write.
    /// </summary>
    public Task CheckAsync(CancellationToken ct) => RunAsync<object?>("check the access token", client =>
    {
        Project(client);
        Identifiers(client);
        return null;
    }, ct);

    /// <summary>
    /// Waits for a call in flight, then signs out. The gate is not disposed, so a call that was waiting fails with
    /// <see cref="ObjectDisposedException"/> instead of on a released semaphore.
    /// </summary>
    public void Dispose()
    {
        _gate.Wait();
        try
        {
            if (_disposed) return;
            _disposed = true;
            _client?.Dispose();
            _client = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<T> RunAsync<T>(string what, Func<BitwardenClient, T> work, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await Task.Run(() => work(Client()), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is BitwardenException or BitwardenAuthException)
        {
            // The SDK's message names the failure (a refused token, a missing project) but is neither shown nor kept as
            // the inner exception: it may quote the request. A failed sign-in is not kept, so the next call signs in again.
            DropClientIfSignInFailed(ex);
            throw new SecretVaultException($"Bitwarden Secrets Manager could not {what} ({Classify(ex)}; {ex.GetType().Name}).");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new SecretVaultException(
                $"Bitwarden Secrets Manager could not {what}: its native library ({NativeBitwarden.FileName}) is missing for this platform.", ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    private BitwardenClient Client()
    {
        if (_client is not null) return _client;
        var client = new BitwardenClient(new BitwardenSettings { ApiUrl = _access.ApiUrl, IdentityUrl = _access.IdentityUrl });
        try
        {
            // No state file: a holder keeps nothing on disk beyond its own DPAPI-protected access token.
            client.Auth.LoginAccessToken(_access.AccessToken, null!);
        }
        catch
        {
            client.Dispose();
            throw;
        }
        _client = client;
        return client;
    }

    private void DropClientIfSignInFailed(Exception ex)
    {
        if (Classify(ex) != "the access token was refused") return;
        _client?.Dispose();
        _client = null;
    }

    private static string Classify(Exception ex)
    {
        if (ex is BitwardenAuthException) return "the access token was refused";
        var message = ex.Message ?? "";
        if (HasStatus(message, 401) || message.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase)
            || message.Contains("access token", StringComparison.OrdinalIgnoreCase) || message.Contains("invalid_client", StringComparison.OrdinalIgnoreCase))
            return "the access token was refused";
        if (HasStatus(message, 404) || message.Contains("not found", StringComparison.OrdinalIgnoreCase))
            return "the organization, project or secret was not found";
        if (HasStatus(message, 403) || message.Contains("Forbidden", StringComparison.OrdinalIgnoreCase))
            return "the machine account may not do this; give it read and write access to the project";
        return "Bitwarden reported an error";
    }

    /// <summary>Whether the SDK message carries an HTTP status, written "[404 Not Found]"; a number inside an id does not count.</summary>
    internal static bool HasStatus(string message, int status) =>
        System.Text.RegularExpressions.Regex.IsMatch(message, $@"(^|[\[\s(]){status}(\s|\]|$)");

    private SecretIdentifierResponse[] Identifiers(BitwardenClient client) => client.Secrets.List(_access.OrganizationId).Data ?? [];

    /// <summary>The id of the newest secret named <paramref name="key"/>, or null.</summary>
    private Guid? Newest(BitwardenClient client, string key)
    {
        var ids = Identifiers(client).Where(s => s.Key == key).Select(s => s.Id).ToArray();
        return ids.Length switch
        {
            0 => null,
            1 => ids[0],
            _ => (client.Secrets.GetByIds(ids).Data ?? []).OrderByDescending(s => s.RevisionDate).FirstOrDefault()?.Id,
        };
    }

    private Guid Project(BitwardenClient client)
    {
        if (_project is { } known) return known;
        if (_access.ProjectId is { } configured)
        {
            client.Projects.Get(configured);
            return (_project = configured).Value;
        }
        var projects = client.Projects.List(_access.OrganizationId).Data ?? [];
        return projects.Length switch
        {
            1 => (_project = projects[0].Id).Value,
            0 => throw new SecretVaultException(
                "The machine account can see no Secrets Manager project. Give it read and write access to one project."),
            _ => throw new SecretVaultException(
                $"The machine account can see {projects.Length} Secrets Manager projects. Name the one to use as <organization id>/<project id>."),
        };
    }
}

/// <summary>
/// Finds Bitwarden's native library when the SDK is loaded from a folder the runtime does not probe, such as a
/// PowerShell module's folder: the package puts it under <c>runtimes/&lt;rid&gt;/native</c> beside the SDK.
/// </summary>
internal static class NativeBitwarden
{
    private const string LibraryName = "bitwarden_c";
    private static int s_registered;

    public static string FileName =>
        OperatingSystem.IsWindows() ? LibraryName + ".dll" : OperatingSystem.IsMacOS() ? "lib" + LibraryName + ".dylib" : "lib" + LibraryName + ".so";

    public static void EnsureResolver()
    {
        if (Interlocked.Exchange(ref s_registered, 1) == 1) return;
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(BitwardenClient).Assembly, Resolve);
        }
        catch (InvalidOperationException)
        {
            // The host already set a resolver for the SDK; it knows where the library is.
        }
    }

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != LibraryName) return IntPtr.Zero;
        if (NativeLibrary.TryLoad(name, assembly, searchPath, out var handle)) return handle;
        var folder = Path.GetDirectoryName(assembly.Location);
        if (string.IsNullOrEmpty(folder)) return IntPtr.Zero;
        foreach (var candidate in new[] { Path.Combine(folder, "runtimes", Rid(), "native", FileName), Path.Combine(folder, FileName) })
        {
            if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out handle)) return handle;
        }
        return IntPtr.Zero;
    }

    private static string Rid()
    {
        var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        var arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        return $"{os}-{arch}";
    }
}
