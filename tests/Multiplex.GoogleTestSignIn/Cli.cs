using System.ComponentModel;
using Multiplex.Web.Services.GoogleMaps;
using Multiplex.Web.Services.GoogleMaps.SignIn;

namespace Multiplex.GoogleTestSignIn;

/// <summary>What the command needs from the machine it runs on; tests replace each piece.</summary>
public sealed class CliHost
{
    public required Func<string, string?> Setting { get; init; }

    /// <summary>Whether a person is at the screen: a desktop session with standard input not redirected, and not CI.</summary>
    public required bool Interactive { get; init; }

    public required TextWriter Out { get; init; }
    public required TextWriter Error { get; init; }

    /// <summary>Signs in on this machine and returns the captured snapshot (the real one opens Chrome at Google).</summary>
    public required Func<string, CancellationToken, Task<TestSignInResult>> SignIn { get; init; }

    public required GhRunner Gh { get; init; }

    /// <summary>The real machine: Chrome at Google's sign-in with the (signed-in) Google Maps connector's sign-in definition, and the real gh.</summary>
    public static CliHost ForThisMachine() => new()
    {
        Setting = Environment.GetEnvironmentVariable,
        Interactive = IsInteractive(Environment.UserInteractive, Console.IsInputRedirected, Environment.GetEnvironmentVariable),
        Out = Console.Out,
        Error = Console.Error,
        Gh = GitHubSecrets.RunGhAsync,
        SignIn = async (account, ct) =>
        {
            var browser = Cli.FindBrowser(Environment.GetEnvironmentVariable, File.Exists)
                ?? throw new InvalidOperationException("No Chrome found. Set MULTIPLEX_CHROMIUM to chrome.exe's path.");
            return await new TestSignIn(Cli.Definition, browser, TestSessionFile.DefaultProfileRoot, Console.Out).RunAsync(account, ct);
        },
    };

    /// <summary>A person is at the screen only in a desktop session, with standard input from the console, outside CI.</summary>
    public static bool IsInteractive(bool userInteractive, bool inputRedirected, Func<string, string?> setting) =>
        userInteractive && !inputRedirected
        && !string.Equals(setting("CI"), "true", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(setting("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// <c>dotnet run --project tests/Multiplex.GoogleTestSignIn</c>: sign in to the Google test account locally and save its
/// session; with <c>--push-secret</c>: copy the saved session into the repository's GitHub Actions secrets.
/// </summary>
public static class Cli
{
    public const string PushSecretSwitch = "--push-secret";

    /// <summary>The server's own Google sign-in rules: what counts as signed in, and which cookies make the snapshot.</summary>
    public static ISiteSignInDefinition Definition { get; } = new GoogleMapsSignInDefinition();

    public const string Usage =
        """
        Signs in to the Google test account in a fresh browser profile and saves its session for the live tests.

          dotnet run --project tests/Multiplex.GoogleTestSignIn                  sign in (a person must be at the screen)
          dotnet run --project tests/Multiplex.GoogleTestSignIn -- --push-secret copy the saved session to GitHub secrets

        GOOGLEMAPS_TEST_ACCOUNT        the test account's email (required)
        GOOGLEMAPS_TEST_SESSION_FILE   where the session is saved (default: %LOCALAPPDATA%\Multiplex\test-sessions\googlemaps.json,
                                       or googlemaps-signedin.json there when only that one exists)
        """;

    public static async Task<int> RunAsync(string[] args, CliHost host, CancellationToken ct)
    {
        var push = args is [PushSecretSwitch];
        if (args.Length > 0 && !push)
        {
            await host.Error.WriteLineAsync(Usage);
            return 2;
        }
        if (host.Setting(TestSessionFile.AccountVariable)?.Trim() is not { Length: > 0 } account || !account.Contains('@'))
        {
            await host.Error.WriteLineAsync($"Set {TestSessionFile.AccountVariable} to the Google test account's email first.");
            return 2;
        }
        var path = TestSessionFile.Resolve(host.Setting);
        return push ? await PushAsync(host, path, account, ct) : await SignInAsync(host, path, account, ct);
    }

    private static async Task<int> SignInAsync(CliHost host, string path, string account, CancellationToken ct)
    {
        if (!host.Interactive)
        {
            await host.Error.WriteLineAsync(
                "This sign-in needs a person at the screen to sign in to the Google test account, and this is not an interactive " +
                $"session. Run it yourself in a terminal. To copy an already saved session to GitHub, use {PushSecretSwitch}.");
            return 3;
        }
        if (TestSessionFile.RepositoryContaining(path) is { } repo)
        {
            await host.Error.WriteLineAsync($"{TestSessionFile.SessionFileVariable} points inside a git working tree ({repo}). Choose a path outside any repository.");
            return 2;
        }

        TestSignInResult result;
        try
        {
            result = await host.SignIn(account, ct);
        }
        catch (InvalidOperationException ex)
        {
            await host.Error.WriteLineAsync(ex.Message);
            return 1;
        }
        if (result.Snapshot is not { } snapshot)
        {
            await host.Error.WriteLineAsync(result.Failure);
            return 1;
        }
        if (Check(snapshot, account) is { } problem)
        {
            await host.Error.WriteLineAsync(problem + " Nothing was saved.");
            return 1;
        }
        TestSessionFile.WriteOwnerOnly(path, snapshot);
        await host.Out.WriteLineAsync(
            $"Signed in as {TestSessionFile.AccountVariable}. Saved the session, readable only by you, to {path}. " +
            $"Point {TestSessionFile.SessionFileVariable} at it to run the live tests.");
        return 0;
    }

    private static async Task<int> PushAsync(CliHost host, string path, string account, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            await host.Error.WriteLineAsync($"No saved session at {path}. Sign in first: dotnet run --project tests/Multiplex.GoogleTestSignIn");
            return 1;
        }
        var snapshot = await File.ReadAllTextAsync(path, ct);
        if (Check(snapshot, account) is { } problem)
        {
            await host.Error.WriteLineAsync(problem + " Nothing was pushed.");
            return 1;
        }
        GitHubSecrets.PushResult result;
        try
        {
            result = await GitHubSecrets.PushAsync(host.Gh, snapshot, account, ct);
        }
        catch (Win32Exception)
        {
            result = new(null, "The GitHub CLI (gh) was not found on PATH. Install it from https://cli.github.com/ and sign in with gh auth login.");
        }
        if (result.Failure is { } failure)
        {
            await host.Error.WriteLineAsync(failure);
            return 1;
        }
        await host.Out.WriteLineAsync($"Set the {GitHubSecrets.AccountSecret} and {GitHubSecrets.SessionSecret} secrets of {result.Repository} with gh.");
        return 0;
    }

    /// <summary>Why <paramref name="snapshot"/> is not a signed-in Google Maps session of <paramref name="account"/>, or null. Never names the account found.</summary>
    internal static string? Check(string snapshot, string account) =>
        GoogleMapsSession.FromSnapshotJson(snapshot) is not { } session
            ? "The session is not a signed-in Google Maps session snapshot."
            : !string.Equals(session.Email, account.Trim(), StringComparison.OrdinalIgnoreCase)
                ? $"The session is not signed in as {TestSessionFile.AccountVariable}."
                : null;

    /// <summary><c>MULTIPLEX_CHROMIUM</c> (the browser tests' own setting), else Chrome where it installs itself.</summary>
    public static string? FindBrowser(Func<string, string?> setting, Func<string, bool> exists)
    {
        if (setting("MULTIPLEX_CHROMIUM") is { Length: > 0 } configured) return exists(configured) ? configured : null;
        string[] candidates = OperatingSystem.IsWindows()
            ? [.. new[] { setting("ProgramFiles"), setting("ProgramFiles(x86)"), setting("LOCALAPPDATA") }
                .Where(d => !string.IsNullOrEmpty(d)).Select(d => Path.Combine(d!, "Google", "Chrome", "Application", "chrome.exe"))]
            : OperatingSystem.IsMacOS()
                ? ["/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"]
                : ["/usr/bin/google-chrome", "/usr/bin/chromium", "/usr/bin/chromium-browser"];
        return candidates.FirstOrDefault(exists);
    }
}
