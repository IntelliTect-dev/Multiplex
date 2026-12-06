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

    private CliHost Host(bool interactive = true, string? signedInAs = Account, string? account = Account, int ghExit = 0) => new()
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
        Gh = (args, stdin, _) =>
        {
            _ghCalls.Add((args, stdin));
            return Task.FromResult((ghExit, ghExit == 0 ? "" : $"refused {stdin}"));
        },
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
        Assert.Equal(2, _ghCalls.Count);
        Assert.Equal(["secret", "set", "GOOGLEMAPS_TEST_SESSION"], _ghCalls[0].Args);
        Assert.Equal(Snapshot(Account), _ghCalls[0].Stdin);
        Assert.Equal(["secret", "set", "GOOGLEMAPS_TEST_ACCOUNT"], _ghCalls[1].Args);
        Assert.Equal(Account, _ghCalls[1].Stdin);
        Assert.All(_ghCalls, c => Assert.DoesNotContain(c.Args, a => a.Contains(CookieValue) || a.Contains(Account)));
        Assert.DoesNotContain(CookieValue, Printed);
        Assert.DoesNotContain(Account, Printed);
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

        Assert.Equal(1, await Cli.RunAsync(["--push-secret"], Host(ghExit: 1), CancellationToken.None));
        Assert.Single(_ghCalls);
        Assert.Contains("gh secret set GOOGLEMAPS_TEST_SESSION failed", _error.ToString());
        Assert.DoesNotContain(CookieValue, Printed);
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
        var fallback = TestSessionFile.Resolve(_ => null);
        Assert.Equal(TestSessionFile.DefaultPath, fallback);
        Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), fallback);
        Assert.Null(TestSessionFile.RepositoryContaining(fallback));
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

    public async Task DisposeAsync()
    {
        await _site.DisposeAsync();
        if (Directory.Exists(_profiles))
            try { Directory.Delete(_profiles, recursive: true); } catch (IOException) { }
    }
}

/// <summary>The live-test workflow: started by hand only, never by a pull request, and read-only unless asked.</summary>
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
    public void WritesStayOff_UnlessTheirInputIsTicked()
    {
        var text = string.Join('\n', s_lines);
        Assert.Contains("allow_writes:", text);
        var input = Array.FindIndex(s_lines, l => l.Trim() == "allow_writes:");
        Assert.Contains(s_lines.Skip(input).Take(4), l => l.Trim() == "default: false");
        Assert.Contains("GOOGLEMAPS_ALLOW_WRITES: ${{ inputs.allow_writes && '1' || '0' }}", text);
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