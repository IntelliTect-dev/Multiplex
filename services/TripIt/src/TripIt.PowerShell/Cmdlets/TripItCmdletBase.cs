using System.Management.Automation;
using System.Runtime.InteropServices;
using TripIt;
using TripIt.Auth;
using TripIt.Tools;

namespace TripIt.PowerShell;

/// <summary>
/// Base class for all TripIt cmdlets. Cmdlets reach TripIt only through
/// <see cref="TripItOperations"/>, the same operations (and checks) the MCP tools use. Provides a
/// <c>-StoreLocation</c> parameter for picking the session store.
/// </summary>
public abstract class TripItCmdletBase : PSCmdlet
{
    [Parameter]
    [ValidateSet("UserSecrets", "Dpapi", "Bitwarden")]
    public string? StoreLocation { get; set; }

    /// <summary>
    /// Builds the operations for a <c>-StoreLocation</c> value. Tests replace it to run the cmdlets
    /// against a scripted TripIt.
    /// </summary>
    internal static Func<string?, TripItOperations> OperationsFactory { get; set; } = TripItConnection.OperationsFor;

    private TripItOperations? _operations;

    /// <summary>The operations for this cmdlet's session store.</summary>
    protected TripItOperations Operations => _operations ??= OperationsFactory(StoreLocation);

    /// <summary>
    /// Returns the configured store, or null to fall back to env / file.
    /// </summary>
    protected ISessionStore? ResolveStore() => ResolveStore(StoreLocation);

    internal static ISessionStore? ResolveStore(string? storeLocation)
    {
        return storeLocation switch
        {
            "UserSecrets" => new UserSecretsSessionStore(),
            "Dpapi" => RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? new DpapiSessionStore()
                : throw new PlatformNotSupportedException(
                    "DPAPI is only available on Windows. Use -StoreLocation UserSecrets instead."),
            // The session every machine and the Multiplex server share, through Bitwarden Secrets Manager (#472).
            "Bitwarden" => RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? BitwardenSessionStore.ForMachine()
                : throw new PlatformNotSupportedException(
                    "The machine's Bitwarden access token is kept in Windows Credential Manager, so -StoreLocation Bitwarden needs Windows."),
            _ => null,
        };
    }

    /// <summary>
    /// Asks to go ahead with a change an operation has described, e.g. "Will permanently delete …".
    /// <c>-WhatIf</c> prints the description; a confirmation prompt shows it under
    /// <paramref name="caption"/>.
    /// </summary>
    protected bool ShouldProcessPreview(string preview, string caption)
        => ShouldProcess(preview, $"{preview}{Environment.NewLine}Do you want to continue?", caption);

    /// <summary>Writes a plan an operation added or changed, after TripIt's warnings about it.</summary>
    protected void WritePlan(PlanWriteResult result)
    {
        foreach (var warning in result.Warnings) WriteWarning(warning);
        WriteObject(PSJson.ToPSObject(this, result.Type, result.Object));
    }

    /// <summary>
    /// Synchronous wrapper for async work. Honors <see cref="PSCmdlet.Stopping"/> via a
    /// linked CancellationTokenSource.
    /// </summary>
    protected T RunSync<T>(Func<CancellationToken, Task<T>> work)
    {
        using var cts = new CancellationTokenSource();
        // Periodically check for stop; PowerShell 7+ surfaces it via PipelineStopped.
        try
        {
            return work(cts.Token).GetAwaiter().GetResult();
        }
        catch (PipelineStoppedException)
        {
            cts.Cancel();
            throw;
        }
    }

    protected void RunSync(Func<CancellationToken, Task> work)
    {
        using var cts = new CancellationTokenSource();
        try
        {
            work(cts.Token).GetAwaiter().GetResult();
        }
        catch (PipelineStoppedException)
        {
            cts.Cancel();
            throw;
        }
    }
}
