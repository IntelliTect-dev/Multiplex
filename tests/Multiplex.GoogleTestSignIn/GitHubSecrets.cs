using System.Diagnostics;
using System.Text;

namespace Multiplex.GoogleTestSignIn;

/// <summary>Runs <c>gh</c> with these arguments, writing <c>stdin</c> to its standard input; returns its exit code, output and error text.</summary>
public delegate Task<(int ExitCode, string Output, string Error)> GhRunner(IReadOnlyList<string> arguments, string stdin, CancellationToken ct);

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

    /// <summary>The outcome of a push: the repository the secrets went to, or why they did not.</summary>
    public sealed record PushResult(string? Repository, string? Failure);

    /// <summary>
    /// Resolves the repository once (<c>gh repo view</c>), then sets the account secret, then the session secret, each
    /// with <c>--repo</c>. The first failure stops it. A failed <c>gh secret set</c> is reported by exit code with a
    /// fixed hint, never with gh's error text, which could echo the value; gh's own text is shown only for
    /// <c>gh repo view</c>, which is sent no secret and is where a missing sign-in shows up.
    /// </summary>
    public static async Task<PushResult> PushAsync(GhRunner gh, string snapshot, string account, CancellationToken ct)
    {
        var (viewExit, viewOutput, viewError) = await gh(["repo", "view", "--json", "nameWithOwner", "--jq", ".nameWithOwner"], "", ct);
        var repo = viewOutput.Trim();
        if (viewExit != 0 || repo.Length == 0)
            return new(null, $"gh could not tell which repository this is (exit {viewExit}): {viewError.Trim()}");

        var secrets = new[] { (AccountSecret, account.Trim().ToLowerInvariant()), (SessionSecret, snapshot) };
        for (var i = 0; i < secrets.Length; i++)
        {
            var (name, value) = secrets[i];
            var (exit, _, _) = await gh(["secret", "set", name, "--repo", repo], value, ct);
            if (exit == 0) continue;
            var failure = $"gh secret set {name} failed (exit {exit}). Check `gh auth status` and that you may set secrets on {repo}.";
            if (i > 0)
                failure += $" {string.Join(", ", secrets[..i].Select(s => s.Item1))} was already set; {name} was not.";
            return new(null, failure);
        }
        return new(repo, null);
    }

    /// <summary>The real <c>gh</c> on PATH.</summary>
    public static Task<(int ExitCode, string Output, string Error)> RunGhAsync(IReadOnlyList<string> arguments, string stdin, CancellationToken ct) =>
        RunAsync("gh", arguments, stdin, ct);

    /// <summary>
    /// Runs <paramref name="program"/>, writing <paramref name="stdin"/> (UTF-8, no byte-order mark) to it. A program that
    /// exits without reading its input (gh when not signed in) still gives back its exit code and error text.
    /// </summary>
    public static async Task<(int ExitCode, string Output, string Error)> RunAsync(string program, IReadOnlyList<string> arguments, string stdin, CancellationToken ct)
    {
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["GH_PROMPT_DISABLED"] = "1";
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{program} did not start.");
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        // Written to the underlying stream, so the writer holds nothing that a later flush could fail on.
        var input = process.StandardInput.BaseStream;
        try
        {
            await input.WriteAsync(start.StandardInputEncoding.GetBytes(stdin), ct);
            await input.FlushAsync(ct);
        }
        catch (IOException)
        {
            // It exited without reading its input; its exit code and error text say why.
        }
        try { process.StandardInput.Close(); } catch (IOException) { }
        await process.WaitForExitAsync(ct);
        return (process.ExitCode, await output, await error);
    }
}
