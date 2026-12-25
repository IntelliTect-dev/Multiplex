using System.Security.AccessControl;
using System.Security.Principal;
using Multiplex.GoogleTestSignIn;
using Multiplex.Tests.SignIn;
using Multiplex.Web.Services.GoogleMaps;
using Multiplex.Web.Services.GoogleMaps.SignIn;

namespace Multiplex.Tests.Services.GoogleMaps;

/// <summary>
/// The Google test account's local, test-only sign-in (#335): the command the owner runs, never against real Google
/// here. The browser itself is tested against the stub login site; the command around it with a fake sign-in and a fake gh.
/// </summary>
public sealed class GoogleTestSignInCommandTests : IDisposable
{
    private const string Account = "throwaway@example.test";
    private const string CookieValue = "fake-sid-value-0123456789";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "multiplex-tests", "google-test-signin-" + Guid.NewGuid().ToString("N"));
    private readonly StringWriter _out = new();
    private readonly StringWriter _error = new();
    private readonly List<(IReadOnlyList<string> Args, string Stdin)> _ghCalls = [];
    private int _signIns;

    private string SessionFile => Path.Combine(_dir, "session.json");

    private static string Snapshot(string email) =>
        GoogleMapsSession.ToSnapshotJson(email, $"SID={CookieValue}; HSID=fake-hsid", DateTimeOffset.UnixEpoch);

    private const string Repo = "example-owner/example-repo";
    private const string GhNotSignedIn = "You are not logged into any GitHub hosts. To log in, run: gh auth login";

    /// <summary>A fake gh: <c>repo view</c> names <see cref="Repo"/> unless <paramref name="signedOut"/>; <c>secret set</c> of <paramref name="failSecret"/> fails, echoing its input.</summary>
    private GhRunner FakeGh(bool signedOut, string? failSecret) => (args, stdin, _) =>
    {
        _ghCalls.Add((args, stdin));
        if (args is ["repo", "view", ..])
            return Task.FromResult(signedOut ? (4, "", GhNotSignedIn) : (0, Repo + "\n", ""));
        return Task.FromResult(args.Contains(failSecret) ? (1, "", $"refused {stdin}") : (0, "", ""));
    };

    private IEnumerable<(IReadOnlyList<string> Args, string Stdin)> SecretSets => _ghCalls.Where(c => c.Args is ["secret", "set", ..]);

    private CliHost Host(bool interactive = true, string? signedInAs = Account, string? account = Account,
        bool ghSignedOut = false, string? ghFailSecret = null) => new()
    {
        Setting = name => name switch
        {
            TestSessionFile.AccountVariable => account,
            TestSessionFile.SessionFileVariable => SessionFile,
            _ => null,
        },
        Interactive = interactive,
        Out = _out,
        Error = _error,
        SignIn = (_, _) =>
        {
            _signIns++;
            return Task.FromResult(signedInAs is null
                ? TestSignInResult.Failed("No sign-in finished.")
                : TestSignInResult.Captured(Snapshot(signedInAs)));
        },
        Gh = FakeGh(ghSignedOut, ghFailSecret),
    };

    private string Printed => _out.ToString() + _error.ToString();

    [Fact]
    public async Task InANonInteractiveHost_ItRefuses_SayingItNeedsAPerson_AndOpensNoBrowser()
    {
        var exit = await Cli.RunAsync([], Host(interactive: false), CancellationToken.None);

        Assert.Equal(3, exit);
        Assert.Equal(0, _signIns);
        Assert.Contains("needs a person at the screen", _error.ToString());
        Assert.Contains("--push-secret", _error.ToString());
        Assert.False(File.Exists(SessionFile));
    }

    [Theory]
    [InlineData(true, false, null, null, true)]
    [InlineData(false, false, null, null, false)]
    [InlineData(true, true, null, null, false)]
    [InlineData(true, false, "true", null, false)]
    [InlineData(true, false, null, "true", false)]
    public void APersonIsAtTheScreen_OnlyInADesktopSession_WithConsoleInput_OutsideCI(
        bool userInteractive, bool inputRedirected, string? ci, string? actions, bool expected) =>
        Assert.Equal(expected, CliHost.IsInteractive(userInteractive, inputRedirected,
            name => name switch { "CI" => ci, "GITHUB_ACTIONS" => actions, _ => null }));

    [Theory]
    [InlineData(null)]
    [InlineData("not-an-email")]
    public async Task WithoutTheTestAccount_NothingRuns(string? account)
    {
        Assert.Equal(2, await Cli.RunAsync([], Host(account: account), CancellationToken.None));
        Assert.Equal(0, _signIns);
        Assert.Contains("GOOGLEMAPS_TEST_ACCOUNT", _error.ToString());
    }

    [Fact]
    public async Task AnUnknownArgument_PrintsTheUsage()
    {
        Assert.Equal(2, await Cli.RunAsync(["--password", "x"], Host(), CancellationToken.None));
        Assert.Equal(0, _signIns);
        Assert.Contains("--push-secret", _error.ToString());
    }

    [Fact]
    public async Task TheSignedInSession_IsSavedAsCaptured_ReadableOnlyByMe_AndNeitherCookieNorEmailIsPrinted()
    {
        Assert.Equal(0, await Cli.RunAsync([], Host(), CancellationToken.None));

        Assert.Equal(Snapshot(Account), File.ReadAllText(SessionFile));
        Assert.Equal(Account, GoogleMapsSession.FromSnapshotJson(File.ReadAllText(SessionFile))!.Email);
        TestSessionFileTests.AssertOwnerOnly(SessionFile);
        Assert.Contains(SessionFile, _out.ToString());
        Assert.DoesNotContain(CookieValue, Printed);
        Assert.DoesNotContain(Account, Printed);
    }

    [Fact]
    public async Task AnotherAccountsSession_IsNeverSaved_NorNamed()
    {
        Assert.Equal(1, await Cli.RunAsync([], Host(signedInAs: "someone-else@example.test"), CancellationToken.None));

        Assert.False(File.Exists(SessionFile));
        Assert.Contains("not signed in as GOOGLEMAPS_TEST_ACCOUNT", _error.ToString());
        Assert.DoesNotContain("someone-else", Printed);
    }

    [Fact]
    public async Task ASignInThatDidNotFinish_SavesNothing()
    {
        Assert.Equal(1, await Cli.RunAsync([], Host(signedInAs: null), CancellationToken.None));
        Assert.False(File.Exists(SessionFile));
    }

    [Fact]
    public async Task ASessionFileInsideAGitWorkingTree_IsRefused_BeforeAnyBrowserOpens()
    {
        Directory.CreateDirectory(Path.Combine(_dir, ".git"));

        Assert.Equal(2, await Cli.RunAsync([], Host(), CancellationToken.None));

        Assert.Equal(0, _signIns);
        Assert.Contains("git working tree", _error.ToString());
        Assert.False(File.Exists(SessionFile));
    }

    [Fact]
    public void ItUsesTheServersOwnGoogleSignInRules() => Assert.IsType<GoogleMapsSignInDefinition>(Cli.Definition);

    [Fact]
    public void TheBrowser_IsTheBrowserTestsOwnSetting_WhenSet()
    {
        Assert.Equal("C:/chrome.exe", Cli.FindBrowser(n => n == "MULTIPLEX_CHROMIUM" ? "C:/chrome.exe" : null, _ => true));
        Assert.Null(Cli.FindBrowser(n => n == "MULTIPLEX_CHROMIUM" ? "C:/missing.exe" : null, _ => false));
    }

    [Fact]
    public async Task PushSecret_PipesTheSessionAndAccountOnStdin_NeverOnTheCommandLine_AndPrintsNeither()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(SessionFile, Snapshot(Account));

        // Copying a saved session needs nobody at the screen.
        Assert.Equal(0, await Cli.RunAsync(["--push-secret"], Host(interactive: false), CancellationToken.None));

        Assert.Equal(0, _signIns);
        var sets = SecretSets.ToList();
        Assert.Equal(2, sets.Count);
        Assert.Equal(["secret", "set", "GOOGLEMAPS_TEST_ACCOUNT", "--repo", Repo], sets[0].Args);
        Assert.Equal(Account, sets[0].Stdin);
        Assert.Equal(["secret", "set", "GOOGLEMAPS_TEST_SESSION", "--repo", Repo], sets[1].Args);
        Assert.Equal(Snapshot(Account), sets[1].Stdin);
        Assert.All(_ghCalls, c => Assert.DoesNotContain(c.Args, a => a.Contains(CookieValue) || a.Contains(Account)));
        Assert.Contains(Repo, _out.ToString());
        Assert.DoesNotContain(CookieValue, Printed);
        Assert.DoesNotContain(Account, Printed);
    }

    [Fact]
    public async Task PushSecret_ResolvesTheRepositoryOnce_BeforeSettingAnySecret()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(SessionFile, Snapshot(Account));

        Assert.Equal(0, await Cli.RunAsync(["--push-secret"], Host(), CancellationToken.None));

        Assert.Equal(["repo", "view", "--json", "nameWithOwner", "--jq", ".nameWithOwner"], _ghCalls[0].Args);
        Assert.Single(_ghCalls, c => c.Args is ["repo", "view", ..]);
    }

    [Fact]
    public async Task PushSecret_PushesTheAccountTrimmedAndLowerCased()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(SessionFile, Snapshot(Account));

        Assert.Equal(0, await Cli.RunAsync(["--push-secret"], Host(account: "  Throwaway@Example.TEST "), CancellationToken.None));

        Assert.Equal(Account, SecretSets.First().Stdin);
    }

    [Fact]
    public async Task PushSecret_WhenGhIsNotSignedIn_ShowsGhsOwnHint_AndSetsNothing()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(SessionFile, Snapshot(Account));

        Assert.Equal(1, await Cli.RunAsync(["--push-secret"], Host(ghSignedOut: true), CancellationToken.None));

        Assert.Empty(SecretSets);
        Assert.Contains("gh auth login", _error.ToString());
    }

    [Fact]
    public async Task PushSecret_WhenTheSecondSetFails_SaysWhichSecretWasAlreadySet()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(SessionFile, Snapshot(Account));

        Assert.Equal(1, await Cli.RunAsync(["--push-secret"], Host(ghFailSecret: "GOOGLEMAPS_TEST_SESSION"), CancellationToken.None));

        Assert.Equal(2, SecretSets.Count());
        Assert.Contains("gh secret set GOOGLEMAPS_TEST_SESSION failed", _error.ToString());
        Assert.Contains("GOOGLEMAPS_TEST_ACCOUNT was already set", _error.ToString());
        Assert.DoesNotContain(CookieValue, Printed);
        Assert.DoesNotContain(Account, Printed);
    }

    [Fact]
    public async Task TheRealGh_ThatExitsBeforeReadingItsInput_GivesItsOwnMessage_NotAStackTrace()
    {
        // A process that exits at once with a message, never reading standard input: as gh does when not signed in.
        string[] args = OperatingSystem.IsWindows()
            ? ["cmd.exe", "/c", "echo not signed in 1>&2 & exit 3"]
            : ["/bin/sh", "-c", "echo not signed in 1>&2; exit 3"];

        var (exit, _, error) = await GitHubSecrets.RunAsync(args[0], args[1..], new string('x', 1 << 20), CancellationToken.None);

        Assert.Equal(3, exit);
        Assert.Contains("not signed in", error);
    }

    [Fact]
    public async Task PushSecret_RefusesASessionOfAnotherAccount_AndCallsNoGh()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(SessionFile, Snapshot("someone-else@example.test"));

        Assert.Equal(1, await Cli.RunAsync(["--push-secret"], Host(), CancellationToken.None));
        Assert.Empty(_ghCalls);
        Assert.DoesNotContain("someone-else", Printed);
    }

    [Fact]
    public async Task PushSecret_WithNoSavedSession_SaysToSignInFirst()
    {
        Assert.Equal(1, await Cli.RunAsync(["--push-secret"], Host(), CancellationToken.None));
        Assert.Empty(_ghCalls);
        Assert.Contains("Sign in first", _error.ToString());
    }

    [Fact]
    public async Task PushSecret_WhenGhFails_StopsAndNeverEchoesTheValue()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(SessionFile, Snapshot(Account));

        Assert.Equal(1, await Cli.RunAsync(["--push-secret"], Host(ghFailSecret: "GOOGLEMAPS_TEST_ACCOUNT"), CancellationToken.None));
        Assert.Single(SecretSets);
        Assert.Contains("gh secret set GOOGLEMAPS_TEST_ACCOUNT failed", _error.ToString());
        Assert.Contains("gh auth status", _error.ToString());
        Assert.DoesNotContain("refused", Printed); // gh's error text could echo the input; it is never printed
        Assert.DoesNotContain(CookieValue, Printed);
        Assert.DoesNotContain(Account, Printed);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }
}

/// <summary>Where the session file goes and how it is written.</summary>
public sealed class TestSessionFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "multiplex-tests", "session-file-" + Guid.NewGuid().ToString("N"));

    /// <summary>Only the current user may read the file: one ACL rule, for them, nothing inherited; or mode 0600.</summary>
    internal static void AssertOwnerOnly(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var acl = new FileInfo(path).GetAccessControl();
            Assert.True(acl.AreAccessRulesProtected, "The file must not inherit its folder's permissions.");
            var rules = acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>().ToList();
            var rule = Assert.Single(rules);
            Assert.Equal(WindowsIdentity.GetCurrent().User, rule.IdentityReference);
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
    }

    [Fact]
    public void ItIsWrittenReadableOnlyByMe_AndReplacesAnOlderOne()
    {
        var path = Path.Combine(_dir, "nested", "session.json");
        TestSessionFile.WriteOwnerOnly(path, "old");
        TestSessionFile.WriteOwnerOnly(path, "new");

        Assert.Equal("new", File.ReadAllText(path));
        AssertOwnerOnly(path);
        Assert.Equal([path], Directory.GetFiles(Path.GetDirectoryName(path)!));
    }

    [Fact]
    public void ItIsNeverWrittenInsideAGitWorkingTree()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, ".git"), "gitdir: elsewhere"); // a worktree's .git is a file
        var path = Path.Combine(_dir, "sub", "session.json");

        Assert.Throws<InvalidOperationException>(() => TestSessionFile.WriteOwnerOnly(path, "x"));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void ItGoesWhereTheLiveTestsSettingSays_ElseUnderLocalAppData_OutsideTheRepository()
    {
        Assert.Equal(Path.GetFullPath(Path.Combine(_dir, "s.json")),
            TestSessionFile.Resolve(n => n == "GOOGLEMAPS_TEST_SESSION_FILE" ? Path.Combine(_dir, "s.json") : null));
        var fallback = TestSessionFile.Resolve(_ => null, exists: _ => false);
        Assert.Equal(TestSessionFile.DefaultPath, fallback);
        Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), fallback);
        Assert.Null(TestSessionFile.RepositoryContaining(fallback));
    }

    [Fact]
    public void TheDefaultFile_IsNamedForTheGoogleMapsSlug()
    {
        Assert.Equal("googlemaps.json", Path.GetFileName(TestSessionFile.DefaultPath));
        Assert.Equal(Path.GetDirectoryName(TestSessionFile.DefaultPath), Path.GetDirectoryName(TestSessionFile.FormerDefaultPath));
    }

    [Fact]
    public void WithoutTheSetting_AFileSavedUnderTheFormerName_IsStillUsed_UntilOneUnderTheNewNameExists()
    {
        Assert.Equal(TestSessionFile.FormerDefaultPath,
            TestSessionFile.Resolve(_ => null, exists: p => p == TestSessionFile.FormerDefaultPath));
        Assert.Equal(TestSessionFile.DefaultPath, TestSessionFile.Resolve(_ => null, exists: _ => true));
        Assert.Equal(Path.GetFullPath(Path.Combine(_dir, "s.json")),
            TestSessionFile.Resolve(n => n == "GOOGLEMAPS_TEST_SESSION_FILE" ? Path.Combine(_dir, "s.json") : null, exists: _ => true));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }
}

/// <summary>
/// The sign-in browser itself, against the stub login site (never Google): the test plays the person at the screen.
/// </summary>
[Collection(SignInBrowserCollection.Name)]
public sealed class GoogleTestSignInBrowserTests : IAsyncLifetime
{
    private readonly string _profiles = Path.Combine(Path.GetTempPath(), "multiplex-tests", "test-signin-profiles-" + Guid.NewGuid().ToString("N"));
    private readonly StringWriter _log = new();
    private StubLoginSite _site = null!;

    public async Task InitializeAsync() => _site = await StubLoginSite.StartAsync();

    private TestSignIn SignIn(Func<PuppeteerSharp.IPage, Task>? person, TimeSpan? timeout = null) =>
        new(new StubSignInDefinition(_site.BaseUrl), ChromiumLocator.Path!, _profiles, _log)
        {
            Headless = true,
            Person = person,
            Timeout = timeout ?? TimeSpan.FromMinutes(1),
            PollInterval = TimeSpan.FromMilliseconds(200),
        };

    /// <summary>The person types their own email and password into the site's page; the sign-in never does.</summary>
    private static Func<PuppeteerSharp.IPage, Task> PersonSigningInAs(string email, string password) => async page =>
    {
        await page.WaitForSelectorAsync("#email");
        await page.TypeAsync("#email", email);
        await page.TypeAsync("#password", password);
        await page.ClickAsync("#submit");
    };

    private static void AssertExitedByItself(TestSignIn signIn) =>
        Assert.True(signIn.BrowserProcess!.HasExited, "Browser.close must end Chrome; it is never killed.");

    [ChromiumFact]
    public async Task ThePersonSignsIn_AndTheSessionIsCaptured_ThenTheBrowserClosesItself_AndItsFreshProfileIsGone()
    {
        var signIn = SignIn(PersonSigningInAs(StubLoginSite.Email, StubLoginSite.Password));

        var result = await signIn.RunAsync(StubLoginSite.Email, CancellationToken.None);

        Assert.Null(result.Failure);
        Assert.Contains(StubLoginSite.CookieName + "=", result.Snapshot);
        Assert.StartsWith(_profiles, signIn.ProfileDirectory);
        AssertExitedByItself(signIn);
        Assert.False(Directory.Exists(signIn.ProfileDirectory), "The fresh profile is deleted after the browser closed.");
        Assert.DoesNotContain(StubLoginSite.Email, _log.ToString());
        Assert.DoesNotContain(StubLoginSite.CookieName, _log.ToString());
    }

    [ChromiumFact]
    public async Task SignedInAsAnotherAccount_NothingIsCaptured_AndTheBrowserStillCloses()
    {
        var signIn = SignIn(PersonSigningInAs(StubLoginSite.OtherEmail, StubLoginSite.OtherPassword));

        var result = await signIn.RunAsync(StubLoginSite.Email, CancellationToken.None);

        Assert.Null(result.Snapshot);
        Assert.Contains("other than GOOGLEMAPS_TEST_ACCOUNT", result.Failure);
        Assert.DoesNotContain(StubLoginSite.OtherEmail, result.Failure);
        AssertExitedByItself(signIn);
    }

    [ChromiumFact]
    public async Task WhenNobodySignsIn_ItGivesUp_AndTheBrowserStillCloses()
    {
        var signIn = SignIn(person: null, timeout: TimeSpan.FromSeconds(3));

        var result = await signIn.RunAsync(StubLoginSite.Email, CancellationToken.None);

        Assert.Null(result.Snapshot);
        Assert.Contains("No sign-in finished", result.Failure);
        AssertExitedByItself(signIn);
    }

    [ChromiumFact]
    public async Task WhenThePersonClosesTheBrowser_ItSaysSo_AtOnce_AndSavesNothing()
    {
        var signIn = SignIn(page => page.Browser.CloseAsync(), timeout: TimeSpan.FromMinutes(1));
        var started = DateTimeOffset.UtcNow;

        var result = await signIn.RunAsync(StubLoginSite.Email, CancellationToken.None);

        Assert.Null(result.Snapshot);
        Assert.Equal("The browser was closed before sign-in finished. Nothing was saved.", result.Failure);
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(45), "It must not wait out the whole timeout.");
        Assert.False(Directory.Exists(signIn.ProfileDirectory));
    }

    /// <summary>
    /// Chrome can leave the process that started it: run elevated on Windows, it relaunches itself without admin
    /// rights and the first process exits (#358). That exit is not the person closing the browser.
    /// </summary>
    [ChromiumFact]
    public async Task WhenTheStartedProcessHandsOffAndExits_TheSignInStillFinishes_AndTheBrowserStillCloses()
    {
        System.Diagnostics.Process? chrome = null;
        var signIn = new TestSignIn(new StubSignInDefinition(_site.BaseUrl), ChromiumLocator.Path!, _profiles, _log)
        {
            Headless = true,
            Person = PersonSigningInAs(StubLoginSite.Email, StubLoginSite.Password),
            Timeout = TimeSpan.FromMinutes(1),
            PollInterval = TimeSpan.FromMilliseconds(200),
            StartBrowser = start =>
            {
                chrome = System.Diagnostics.Process.Start(start);
                var launcher = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("dotnet", "--version")
                    { UseShellExecute = false })!;
                launcher.WaitForExit();
                return launcher;
            },
        };

        var result = await signIn.RunAsync(StubLoginSite.Email, CancellationToken.None);

        Assert.Null(result.Failure);
        Assert.Contains(StubLoginSite.CookieName + "=", result.Snapshot);
        Assert.Equal(chrome!.Id, signIn.BrowserProcess!.Id); // it waited for Chrome's own process, not the launcher
        Assert.True(chrome.HasExited, "Browser.close must end Chrome, and it waits for that; it is never killed.");
        chrome.Dispose();
        Assert.False(Directory.Exists(signIn.ProfileDirectory), "The fresh profile is deleted after the browser closed.");
    }

    /// <summary>
    /// On Linux, .NET notices that a program it started has exited only while the <c>Process</c> that started it is
    /// still held: once that is garbage-collected, a second one looked up by id never sees the exit (#531).
    /// </summary>
    [ChromiumFact]
    public async Task WhenGarbageIsCollectedDuringTheSignIn_ItStillSeesTheBrowserExit()
    {
        var person = PersonSigningInAs(StubLoginSite.Email, StubLoginSite.Password);
        var signIn = SignIn(async page =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await person(page);
        });

        var result = await signIn.RunAsync(StubLoginSite.Email, CancellationToken.None);

        Assert.Null(result.Failure);
        AssertExitedByItself(signIn);
        Assert.DoesNotContain("has not exited yet", _log.ToString());
    }

    [ChromiumFact]
    public async Task WhenThePersonStepFails_ItsErrorSurfaces_AndTheBrowserStillCloses()
    {
        var signIn = SignIn(_ => Task.FromException(new InvalidOperationException("the person step failed")));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => signIn.RunAsync(StubLoginSite.Email, CancellationToken.None));

        Assert.Equal("the person step failed", ex.Message);
        AssertExitedByItself(signIn);
    }

    public async Task DisposeAsync()
    {
        await _site.DisposeAsync();
        if (Directory.Exists(_profiles))
            try { Directory.Delete(_profiles, recursive: true); } catch (IOException) { }
    }
}

/// <summary>The live-test workflow: started by hand only, never by a pull request, and read-only.</summary>
public sealed class GoogleMapsLiveWorkflowTests
{
    private static readonly string[] s_lines = File.ReadAllLines(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        "..", "..", "..", "..", "..", ".github", "workflows", "googlemaps-live.yml")));

    /// <summary>The top-level keys under <c>on:</c>, the events that start it.</summary>
    private static List<string> Triggers()
    {
        var start = Array.FindIndex(s_lines, l => l.TrimEnd() == "on:");
        Assert.True(start >= 0, "The workflow has no on: block.");
        return [.. s_lines.Skip(start + 1)
            .TakeWhile(l => l.Length == 0 || l.StartsWith(' ') || l.StartsWith('#'))
            .Where(l => l.StartsWith("  ") && !l.StartsWith("   ") && !l.TrimStart().StartsWith('#'))
            .Select(l => l.Trim().TrimEnd(':'))];
    }

    [Fact]
    public void ItRunsOnlyWhenStartedByHand_NeverOnAPullRequest() => Assert.Equal(["workflow_dispatch"], Triggers());

    [Fact]
    public void EveryActionIsPinnedToACommit()
    {
        var uses = s_lines.Where(l => l.TrimStart().StartsWith("uses:") || l.TrimStart().StartsWith("- uses:")).ToList();
        Assert.NotEmpty(uses);
        Assert.All(uses, l => Assert.Matches(@"@[0-9a-f]{40}(\s|$)", l));
    }

    [Fact]
    public void ItRunsOnlyFromMain() =>
        Assert.Contains(s_lines, l => l.Trim() == "if: github.ref == 'refs/heads/main'");

    [Fact]
    public void ARunWhereNoLiveTestPassed_Fails()
    {
        var text = string.Join('\n', s_lines);
        Assert.Contains("LogFileName=googlemaps-live.trx", text);
        Assert.Contains("for name in googlemaps-live; do", text);
        Assert.Contains("No $name test passed", text);
    }

    [Fact]
    public void ItTakesNoInputs_AndNeverTurnsWritesOn_LikeTripItsFunctionalTests()
    {
        Assert.DoesNotContain(s_lines, l => l.Trim() == "inputs:");
        Assert.DoesNotContain(s_lines, l => !l.TrimStart().StartsWith('#') && l.Contains("GOOGLEMAPS_ALLOW_WRITES"));
    }

    [Fact]
    public void TheSessionReachesTheTests_AsAFile_FromTheSecret_NeverOnACommandLine()
    {
        var text = string.Join('\n', s_lines);
        Assert.Contains("GOOGLEMAPS_TEST_SESSION: ${{ secrets.GOOGLEMAPS_TEST_SESSION }}", text);
        Assert.Contains("GOOGLEMAPS_TEST_SESSION_FILE=", text);
        Assert.DoesNotContain(s_lines, l => l.Contains("run:") && l.Contains("secrets."));
    }
}