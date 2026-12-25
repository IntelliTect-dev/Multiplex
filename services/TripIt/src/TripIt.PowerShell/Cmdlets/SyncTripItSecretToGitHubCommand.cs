using System.ComponentModel;
using System.Diagnostics;
using System.Management.Automation;
using TripIt.Auth;

namespace TripIt.PowerShell;

[Description(TripItDocs.SyncSecretCommand)]
[Cmdlet(VerbsData.Sync, "TripItSecretToGitHub", SupportsShouldProcess = true)]
[OutputType(typeof(string))]
public sealed class SyncTripItSecretToGitHubCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0, HelpMessage = TripItDocs.RepositoryParameter)]
    [ValidateNotNullOrEmpty]
    public string Repository { get; set; } = "";

    /// <summary>Runs <c>gh</c> with these arguments and standard input; returns its exit code and error text. Tests replace it.</summary>
    internal static Func<IReadOnlyList<string>, string, (int ExitCode, string Error)> Gh { get; set; } = RunGh;

    /// <summary>The store read when <c>-StoreLocation</c> is not given. Tests replace it.</summary>
    internal static Func<ISessionStore> DefaultStore { get; set; } = () => new UserSecretsSessionStore();

    protected override void ProcessRecord()
    {
        var store = ResolveStore() ?? DefaultStore();
        if (!store.TryLoad(out var creds))
        {
            ThrowTerminatingError(new ErrorRecord(
                new InvalidOperationException(
                    "No TripIt session is stored. Run Connect-TripIt first."),
                "NoStoredSession",
                ErrorCategory.ObjectNotFound,
                targetObject: null));
            return;
        }

        EnsureGhAvailable();

        if (!ShouldProcess(Repository, "Set TRIPIT_COOKIE and TRIPIT_CSRF secrets"))
        {
            return;
        }

        SetSecret("TRIPIT_COOKIE", creds.Cookie);
        SetSecret("TRIPIT_CSRF", creds.CsrfToken);
        WriteObject($"Secrets pushed to {Repository}.");
    }

    private void EnsureGhAvailable()
    {
        try
        {
            if (Gh(["--version"], "").ExitCode != 0)
            {
                throw new InvalidOperationException("gh --version returned non-zero.");
            }
        }
        catch (Exception ex)
        {
            ThrowTerminatingError(new ErrorRecord(
                new InvalidOperationException(
                    "GitHub CLI (gh) is required and was not found on PATH. " +
                    "Install from https://cli.github.com/. Underlying error: " + ex.Message),
                "GhMissing",
                ErrorCategory.NotInstalled,
                targetObject: null));
        }
    }

    private void SetSecret(string name, string value)
    {
        // No --body: gh reads the value from standard input only without it, and would store "--body -" as the text "-" (#528).
        var (exitCode, error) = Gh(["secret", "set", name, "--repo", Repository], value);
        if (exitCode != 0) throw new InvalidOperationException($"gh secret set {name} failed (exit {exitCode}): {error}");
        WriteVerbose($"Set {name} on {Repository}.");
    }

    private static (int ExitCode, string Error) RunGh(IReadOnlyList<string> arguments, string stdin)
    {
        // A list, not one string: a repository name with a space must not add options to the call.
        var psi = new ProcessStartInfo("gh", arguments)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi)!;
        // Both read while gh runs, so a full pipe never stops it.
        var output = proc.StandardOutput.ReadToEndAsync();
        var error = proc.StandardError.ReadToEndAsync();
        try
        {
            proc.StandardInput.Write(stdin);
            proc.StandardInput.Close();
        }
        catch (IOException)
        {
            // gh stopped without reading; its exit code and error text say why.
        }
        proc.WaitForExit();
        output.GetAwaiter().GetResult();
        return (proc.ExitCode, error.GetAwaiter().GetResult());
    }
}
