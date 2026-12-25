using System.Management.Automation;
using System.Management.Automation.Runspaces;
using TripIt.Auth;
using TripIt.PowerShell;
using Xunit;

namespace TripIt.UnitTests;

/// <summary>
/// <c>Sync-TripItSecretToGitHub</c> against a fake <c>gh</c>, and the local file the session comes from. The seams and
/// the environment are static, so these tests run in the collection that runs alone.
/// </summary>
[Collection(CmdletCollection.Name)]
public sealed class SyncSecretCommandTests : IDisposable
{
    private readonly Func<IReadOnlyList<string>, string, (int, string)> _originalGh = SyncTripItSecretToGitHubCommand.Gh;
    private readonly Func<ISessionStore> _originalStore = SyncTripItSecretToGitHubCommand.DefaultStore;
    private readonly List<(IReadOnlyList<string> Arguments, string Stdin)> _calls = [];
    private readonly FileSessionStore _store = FileSessionStore.CreateTemp("session_id=abc");
    private string? _failing;

    public SyncSecretCommandTests()
    {
        SyncTripItSecretToGitHubCommand.DefaultStore = () => _store;
        SyncTripItSecretToGitHubCommand.Gh = (arguments, stdin) =>
        {
            _calls.Add((arguments, stdin));
            return arguments.Contains(_failing) ? (1, "HTTP 403") : (0, "");
        };
    }

    public void Dispose()
    {
        SyncTripItSecretToGitHubCommand.Gh = _originalGh;
        SyncTripItSecretToGitHubCommand.DefaultStore = _originalStore;
        File.Delete(_store.FilePath);
    }

    private static void Sync(string repository, bool whatIf = false)
    {
        var session = InitialSessionState.CreateDefault();
        session.ImportPSModule(typeof(TripItCmdletBase).Assembly.Location);
        using var ps = System.Management.Automation.PowerShell.Create(session);
        ps.AddCommand("Sync-TripItSecretToGitHub").AddParameter("Repository", repository);
        if (whatIf) ps.AddParameter("WhatIf");
        ps.Invoke();
    }

    private IEnumerable<(IReadOnlyList<string> Arguments, string Stdin)> SecretSets => _calls.Where(c => c.Arguments[0] == "secret");

    [Fact]
    public void Each_secret_goes_to_gh_on_standard_input_which_gh_reads_only_without_body()
    {
        Sync("example-owner/example-repo");

        Assert.Collection(SecretSets,
            c =>
            {
                Assert.Equal(["secret", "set", "TRIPIT_COOKIE", "--repo", "example-owner/example-repo"], c.Arguments);
                Assert.Equal("session_id=abc", c.Stdin);
            },
            c =>
            {
                Assert.Equal(["secret", "set", "TRIPIT_CSRF", "--repo", "example-owner/example-repo"], c.Arguments);
                Assert.Equal("csrf", c.Stdin);
            });
    }

    [Fact]
    public void A_repository_name_with_spaces_stays_one_argument()
    {
        Sync("example-owner/example-repo --body x");

        Assert.All(SecretSets, c => Assert.Equal("example-owner/example-repo --body x", c.Arguments[^1]));
        Assert.All(SecretSets, c => Assert.Equal(5, c.Arguments.Count));
    }

    [Fact]
    public void A_refused_secret_stops_the_command_with_ghs_reason()
    {
        _failing = "TRIPIT_COOKIE";

        var ex = Assert.ThrowsAny<RuntimeException>(() => Sync("example-owner/example-repo"));

        Assert.Contains("gh secret set TRIPIT_COOKIE failed (exit 1): HTTP 403", ex.Message, StringComparison.Ordinal);
        Assert.Single(SecretSets);
    }

    [Fact]
    public void WhatIf_sets_no_secret()
    {
        Sync("example-owner/example-repo", whatIf: true);

        Assert.Empty(SecretSets);
    }

    [Fact]
    public void Without_a_session_it_says_how_to_sign_in_and_never_calls_gh()
    {
        _store.Clear();

        var ex = Assert.ThrowsAny<RuntimeException>(() => Sync("example-owner/example-repo"));

        Assert.Contains("Connect-TripIt", ex.Message, StringComparison.Ordinal);
        Assert.Empty(_calls);
    }

    [Fact]
    public void The_user_secrets_file_round_trips_the_session_keeps_other_keys_and_is_the_owners_alone()
    {
        var appData = Environment.GetEnvironmentVariable("APPDATA");
        var root = Directory.CreateTempSubdirectory("tripit-test-").FullName;
        try
        {
            Environment.SetEnvironmentVariable("APPDATA", root);
            var file = Path.Combine(root, "Microsoft", "UserSecrets", "tripit-test", "secrets.json");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, """{"Other:Key":"kept"}""");
            var store = new UserSecretsSessionStore("tripit-test");
            Assert.False(store.TryLoad(out _));

            store.Save(new SessionCredentials("session_id=abc", "token"));

            Assert.True(store.TryLoad(out var loaded));
            Assert.Equal(new SessionCredentials("session_id=abc", "token"), loaded);
            Assert.Contains("\"Other:Key\": \"kept\"", File.ReadAllText(file), StringComparison.Ordinal);
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }
        finally
        {
            Environment.SetEnvironmentVariable("APPDATA", appData);
            Directory.Delete(root, recursive: true);
        }
    }
}
