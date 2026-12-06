using System.Diagnostics;

namespace Multiplex.GoogleTestSignIn;

/// <summary>Runs <c>gh</c> with these arguments, writing <c>stdin</c> to its standard input; returns its exit code and error text.</summary>
public delegate Task<(int ExitCode, string Error)> GhRunner(IReadOnlyList<string> arguments, string stdin, CancellationToken ct);

/// <summary>
/// Copies the test session into the repository's GitHub Actions secrets with <c>gh secret set</c>, the value always
/// piped on standard input, never on the command line, and never printed. Mirrors TripIt's Sync-TripItSecretToGitHub.
/// </summary>
public static class GitHubSecrets
{
    /// <summary>The secret the live-test workflow writes back to a file for <c>GOOGLEMAPS_TEST_SESSION_FILE</c>.</summary>
    public const string SessionSecret = "GOOGLEMAPS_TEST_SESSION";

    /// <summary>The secret the live-test workflow passes as <c>GOOGLEMAPS_TEST_ACCOUNT</c>.</summary>
    public const string AccountSecret = "GOOGLEMAPS_TEST_ACCOUNT";

    /// <summary>Sets both secrets; the first failure stops it and is returned (without any secret value), else null.</summary>
    public static async Task<string?> PushAsync(GhRunner gh, string snapshot, string account, CancellationToken ct)
    {
        foreach (var (name, value) in new[] { (SessionSecret, snapshot), (AccountSecret, account.Trim()) })
        {
            var (exit, error) = await gh(["secret", "set", name], value, ct);
            if (exit != 0)
                return $"gh secret set {name} failed (exit {exit}): {Redact(error, snapshot, account)}";
        }
        return null;
    }

    private static string Redact(string text, params string[] secrets) =>
        secrets.Where(s => s.Length > 0).Aggregate(text.Trim(), (t, s) => t.Replace(s, "***", StringComparison.Ordinal));

    /// <summary>The real <c>gh</c> on PATH.</summary>
    public static async Task<(int ExitCode, string Error)> RunGhAsync(IReadOnlyList<string> arguments, string stdin, CancellationToken ct)
    {
        var start = new ProcessStartInfo("gh")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["GH_PROMPT_DISABLED"] = "1";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("gh did not start.");
        await process.StandardInput.WriteAsync(stdin.AsMemory(), ct);
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEndAsync(ct);
        _ = process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return (process.ExitCode, await error);
    }
}
