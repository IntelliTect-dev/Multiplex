using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Multiplex.Secrets;
using Multiplex.Server.SignIn;
using Multiplex.Tests.Identity;

namespace Multiplex.Tests.SignIn;

/// <summary>
/// <c>--sync-secrets</c> (#567), on the data folder of a real host whose owner linked Bitwarden on its page: the server's own
/// secrets go to the owner's Secrets Manager project, and the values there come back for the host's files.
/// </summary>
public sealed class ServerSecretsSyncTests : IAsyncLifetime
{
    private const string Token = "0.sync-token.secret:key";
    private static readonly string s_key = SecretKeys.Server("pushover", "PUSHOVER_APP_TOKEN");

    private readonly BitwardenStoreTests.FakeVaults _vaults = new();
    private SignInTestHost _host = null!;

    public Task InitializeAsync()
    {
        _host = new SignInTestHost(new SignInTestOptions
        {
            ExecutablePath = Path.Combine(Path.GetTempPath(), "no-such-chrome.exe"),
            Services = services => services.Replace(ServiceDescriptor.Singleton<ISecretVaultFactory>(_vaults)),
        });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private InMemorySecretVault Vault => _vaults.For(new BitwardenAccess(Token, Guid.NewGuid()));

    private string DataPath => _host.Get<SignInPaths>().DataPath;

    private async Task LinkAsync()
    {
        var client = _host.NewClient();
        await client.SignInAsync();
        var (_, page) = await client.GetAsync(BitwardenEndpoints.Path);
        await client.PostAsync(BitwardenEndpoints.Path + "/link", page, ("token", Token), ("scope", Guid.NewGuid().ToString()));
        Assert.True(_host.Get<BitwardenLinks>().IsLinked(TestPeople.OwnerOf()));
    }

    private async Task<(int Exit, string Output, string Error)> SyncAsync(string lines, string email = TestPeople.Owner, string set = "pushover")
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Multiplex:DataPath"] = DataPath }).Build();
        using var output = new StringWriter { NewLine = "\n" };
        using var error = new StringWriter { NewLine = "\n" };
        var exit = await ServerSecretsSync.RunAsync([ServerSecretsSync.Argument, email, set], configuration, new StringReader(lines), output, error,
            CancellationToken.None, _vaults);
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task A_secret_Bitwarden_does_not_have_is_stored_there_and_comes_back()
    {
        await LinkAsync();

        var (exit, output, error) = await SyncAsync("PUSHOVER_APP_TOKEN=app=1\nPUSHOVER_USER_KEY=user-1\n");

        Assert.Equal((0, "PUSHOVER_APP_TOKEN=app=1\nPUSHOVER_USER_KEY=user-1\n", ""), (exit, output, error));
        Assert.Equal("app=1", await Vault.GetAsync("multiplex/server/pushover/PUSHOVER_APP_TOKEN", CancellationToken.None));
    }

    [Fact]
    public async Task A_value_changed_in_Bitwarden_wins_over_the_files()
    {
        await LinkAsync();
        await Vault.SetAsync(s_key, "new", CancellationToken.None);

        Assert.Equal((0, "PUSHOVER_APP_TOKEN=new\n", ""), await SyncAsync("PUSHOVER_APP_TOKEN=old"));
        // An empty line of a new host's file is filled from Bitwarden.
        Assert.Equal((0, "PUSHOVER_APP_TOKEN=new\n", ""), await SyncAsync("PUSHOVER_APP_TOKEN="));
        Assert.Equal("new", await Vault.GetAsync(s_key, CancellationToken.None));
    }

    [Theory]
    [InlineData("two\nlines")]
    [InlineData("  ")]
    [InlineData("pasted ")]
    public async Task A_slip_in_Bitwarden_is_refused_and_not_shown(string slip)
    {
        await LinkAsync();
        await Vault.SetAsync(s_key, slip, CancellationToken.None);

        var (exit, output, error) = await SyncAsync("PUSHOVER_APP_TOKEN=old");

        Assert.Equal((1, ""), (exit, output));
        Assert.Contains("PUSHOVER_APP_TOKEN in Bitwarden is empty, has more than one line", error);
        Assert.StartsWith(ServerSecretsSync.MessagePrefix, error);
        Assert.DoesNotContain("lines\n", error);
        Assert.DoesNotContain("pasted", error);
    }

    [Fact]
    public async Task When_one_name_fails_nothing_is_printed()
    {
        await LinkAsync();

        var (exit, output, error) = await SyncAsync("PUSHOVER_APP_TOKEN=app-1\nPUSHOVER_USER_KEY=");

        Assert.Equal((1, ""), (exit, output));
        Assert.Contains("have a value for PUSHOVER_USER_KEY", error);
        Assert.DoesNotContain("app-1", error);
    }

    [Fact]
    public async Task When_Bitwarden_does_not_answer_nothing_is_printed()
    {
        await LinkAsync();
        Vault.Failure = new SecretVaultException("Bitwarden is down.");

        var (exit, output, error) = await SyncAsync("PUSHOVER_APP_TOKEN=app-1");

        Assert.Equal((1, "", "sync-secrets: Bitwarden is down.\n"), (exit, output, error));
    }

    [Fact]
    public async Task Without_the_named_persons_link_no_secret_goes_anywhere()
    {
        await LinkAsync();
        var friend = _host.NewClient();
        await friend.SignInAsync(TestPeople.Friend);

        var notLinked = await SyncAsync("PUSHOVER_APP_TOKEN=app-1", TestPeople.Friend);
        var unknown = await SyncAsync("PUSHOVER_APP_TOKEN=app-1", "nobody@example.test");

        Assert.Equal((1, ""), (notLinked.Exit, notLinked.Output));
        Assert.Contains("has not linked Bitwarden", notLinked.Error);
        Assert.Equal((1, ""), (unknown.Exit, unknown.Output));
        Assert.Contains("No one with that email address", unknown.Error);
        Assert.Null(await Vault.GetAsync(s_key, CancellationToken.None));
    }

    [Theory]
    [InlineData("", "pushover")]
    [InlineData("no-value-secret", "pushover")]
    [InlineData("bad name=secret", "pushover")]
    [InlineData("A=secret\nA=secret", "pushover")]
    [InlineData("A= secret", "pushover")]
    [InlineData("A=secret", "../pushover")]
    public async Task Wrong_lines_are_refused_without_showing_them(string lines, string set)
    {
        await LinkAsync();

        var (exit, output, error) = await SyncAsync(lines, set: set);

        Assert.Equal((1, ""), (exit, output));
        Assert.StartsWith(ServerSecretsSync.MessagePrefix, error);
        Assert.DoesNotContain("secret", error[ServerSecretsSync.MessagePrefix.Length..]);
    }

    [Fact]
    public async Task It_changes_nothing_in_the_servers_data_folder_even_when_it_cannot_read_it()
    {
        await LinkAsync();
        await File.WriteAllTextAsync(Path.Combine(DataPath, "auth.dat"), "damaged");
        var before = Directory.GetFiles(DataPath, "*", SearchOption.AllDirectories).Order().ToList();

        var (exit, output, error) = await SyncAsync("PUSHOVER_APP_TOKEN=app-1");

        Assert.Equal((1, ""), (exit, output));
        Assert.Contains("data folder could not be read", error);
        Assert.Equal(before, Directory.GetFiles(DataPath, "*", SearchOption.AllDirectories).Order());
        Assert.Equal("damaged", await File.ReadAllTextAsync(Path.Combine(DataPath, "auth.dat")));
    }

    /// <summary>The published server itself: the command answers on standard output and error, and does not serve.</summary>
    [Fact]
    public async Task The_server_runs_the_command_and_exits()
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[] { Path.Combine(AppContext.BaseDirectory, "Multiplex.Web.dll"), "--sync-secrets", TestPeople.Owner, "pushover" })
            start.ArgumentList.Add(argument);
        start.Environment["Multiplex__DataPath"] = Path.Combine(Path.GetTempPath(), "multiplex-sync-tests", Guid.NewGuid().ToString("N"));

        using var process = Process.Start(start)!;
        await process.StandardInput.WriteLineAsync("PUSHOVER_APP_TOKEN=app-1");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await process.WaitForExitAsync(timeout.Token);

        Assert.Equal((1, ""), (process.ExitCode, await output));
        Assert.Contains("No one with that email address", await error);
    }
}
