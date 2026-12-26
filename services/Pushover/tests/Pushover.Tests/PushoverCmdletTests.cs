using System.Management.Automation;
using System.Net;
using InMemorySessionHolder = Multiplex.PowerShell.InMemorySessionHolder;
using SessionHolders = Multiplex.PowerShell.SessionHolders;
using ISessionHolder = Multiplex.PowerShell.ISessionHolder;
using Multiplex.Secrets;
using Multiplex.Sites.Pushover.PowerShell;
using PS = System.Management.Automation.PowerShell;

namespace Multiplex.Sites.Pushover.Tests;

/// <summary>The commands share one process-wide client and session, so they run one at a time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CmdletCollection
{
    public const string Name = "Pushover cmdlets";
}

/// <summary>
/// The PowerShell commands (#406), run in-process against the stand-in pushover.net: the same client as the MCP tools,
/// with the session kept only in the process.
/// </summary>
[Collection(CmdletCollection.Name)]
public sealed class PushoverCmdletTests : IDisposable
{
    private readonly FakePushover _site = new();

    public PushoverCmdletTests()
    {
        var client = new PushoverClient(_site.Client(), new Uri("https://pushover.test/"));
        PushoverCmdlet.ClientFactory = () => client;
        PushoverCmdlet.Sessions = new InMemorySessionHolder();
    }

    public void Dispose() => PushoverCmdlet.Sessions = new InMemorySessionHolder();

    private static (List<PSObject> Output, List<ErrorRecord> Errors) Run(string script)
    {
        using var ps = PS.Create();
        ps.AddScript($"Import-Module '{typeof(PushoverCmdlet).Assembly.Location}'\n" +
                     "$credential = [pscredential]::new('" + FakePushover.Email + "', (ConvertTo-SecureString '" + FakePushover.Password + "' -AsPlainText -Force))\n" +
                     script);
        var output = ps.Invoke().ToList();
        return (output, ps.Streams.Error.ToList());
    }

    [Fact]
    public void Connect_signs_in_and_returns_who_without_any_secret()
    {
        var (output, errors) = Run("Connect-Pushover -Credential $credential");

        Assert.Empty(errors);
        var who = Assert.IsType<PushoverSignedIn>(Assert.Single(output).BaseObject);
        Assert.Equal(FakePushover.Email, who.Email);
        Assert.Equal(PushoverSession.AccountIdOf(FakePushover.UserKey), who.AccountId);
        Assert.NotNull(PushoverCmdlet.StoredSession());
    }

    [Fact]
    public void Connect_without_a_credential_where_it_cannot_ask_fails_fast_naming_Credential()
    {
        var (_, errors) = Run("try { Connect-Pushover } catch { Write-Error -ErrorRecord $_ }");

        var error = Assert.Single(errors);
        Assert.Contains("-Credential", error.ErrorDetails.Message);
        Assert.Empty(_site.Requests);
    }

    [Fact]
    public void Connect_with_only_a_user_name_fails_at_once_and_never_prompts()
    {
        var (_, errors) = Run("try { Connect-Pushover 'someone@example.test' } catch { Write-Error -ErrorRecord $_ }");

        Assert.NotEmpty(errors);
        Assert.Empty(_site.Requests);
    }

    [Fact]
    public void A_failed_sign_in_forgets_the_earlier_session()
    {
        Run("Connect-Pushover -Credential $credential | Out-Null");
        Assert.NotNull(PushoverCmdlet.StoredSession());

        Run("Connect-Pushover -Credential ([pscredential]::new('other@example.test', (ConvertTo-SecureString 'wrong' -AsPlainText -Force)))");

        Assert.Null(PushoverCmdlet.StoredSession());
    }

    [Fact]
    public void New_application_with_WhatIf_sends_nothing()
    {
        Run("Connect-Pushover -Credential $credential | Out-Null");
        var before = _site.Requests.Count;

        Run("New-PushoverApplication Codi -AcceptTerms -WhatIf");

        Assert.Equal(before, _site.Requests.Count);
        Assert.Empty(_site.Apps);
    }

    [Fact]
    public void Connect_with_two_factor_says_to_pass_the_code_then_signs_in_with_it()
    {
        _site.TwoFactor = true;

        var (_, asked) = Run("Connect-Pushover -Credential $credential");
        Assert.Contains("-TwoFactorCode", Assert.Single(asked).ErrorDetails.Message);
        Assert.Null(PushoverCmdlet.StoredSession());

        var (output, errors) = Run($"Connect-Pushover -Credential $credential -TwoFactorCode {FakePushover.TwoFactorCode}");
        Assert.Empty(errors);
        Assert.Single(output);
    }

    [Fact]
    public void Commands_before_Connect_say_to_run_it_and_send_nothing()
    {
        var (output, errors) = Run("Get-PushoverDevice");

        Assert.Empty(output);
        Assert.Contains("Run Connect-Pushover first", Assert.Single(errors).ErrorDetails.Message);
        Assert.Empty(_site.Requests);
    }

    [Fact]
    public void Get_commands_list_devices_and_applications()
    {
        _site.Apps.Add(("Multiplex", "q7z2k9-multiplex"));

        var (output, errors) = Run("Connect-Pushover -Credential $credential | Out-Null; Get-PushoverDevice; Get-PushoverApplication");

        Assert.Empty(errors);
        Assert.Equal("Pixel11", Assert.IsType<PushoverDevice>(output[0].BaseObject).Name);
        Assert.Equal("Multiplex", Assert.IsType<PushoverApplicationSummary>(output[1].BaseObject).Name);
    }

    [Fact]
    public void Register_device_returns_the_one_time_link()
    {
        var (output, errors) = Run("Connect-Pushover -Credential $credential | Out-Null; Register-PushoverDevice Globetrotter");

        Assert.Empty(errors);
        var device = Assert.IsType<PushoverDeviceRegistration>(Assert.Single(output).BaseObject);
        Assert.StartsWith("https://pushover.test/desktop_login/", device.DesktopLoginUrl.AbsoluteUri);
    }

    [Fact]
    public void Register_device_with_WhatIf_sends_nothing()
    {
        Run("Connect-Pushover -Credential $credential | Out-Null");
        var before = _site.Requests.Count;

        var (output, _) = Run("Register-PushoverDevice Globetrotter -WhatIf");

        Assert.Empty(output);
        Assert.Equal(before, _site.Requests.Count);
        Assert.DoesNotContain("Globetrotter", _site.Devices);
    }

    [Fact]
    public void New_application_without_AcceptTerms_creates_nothing_and_says_why()
    {
        Run("Connect-Pushover -Credential $credential | Out-Null");
        var before = _site.Requests.Count;

        var (output, errors) = Run("New-PushoverApplication Codi");

        Assert.Empty(output);
        var message = Assert.Single(errors).ErrorDetails.Message;
        Assert.Contains("Terms of Service", message);
        Assert.Contains("-AcceptTerms", message);
        Assert.Equal(before, _site.Requests.Count);
    }

    [Fact]
    public void New_application_with_AcceptTerms_returns_the_token_locally()
    {
        var (output, errors) = Run("Connect-Pushover -Credential $credential | Out-Null; New-PushoverApplication Codi -Description 'From Codi' -AcceptTerms");

        Assert.Empty(errors);
        Assert.Equal(FakePushover.NewToken, Assert.IsType<PushoverApplication>(Assert.Single(output).BaseObject).Token);
    }

    [Fact]
    public void An_ended_session_is_forgotten_so_the_next_command_asks_to_connect()
    {
        Run("Connect-Pushover -Credential $credential | Out-Null");
        _site.SessionEnded = true;

        var (_, errors) = Run("Get-PushoverDevice");

        Assert.Contains("Sign in to Pushover again", Assert.Single(errors).ErrorDetails.Message);
        Assert.Null(PushoverCmdlet.StoredSession());
    }

    [Fact]
    public void With_Bitwarden_access_a_sign_in_here_is_the_session_on_another_machine()
    {
        var vault = new InMemorySecretVault();
        PushoverCmdlet.Sessions = SessionHolders.ForSite("pushover", () => vault);
        Run("Connect-Pushover -Credential $credential | Out-Null");

        // Another machine: a new holder on the same Bitwarden project, no Connect-Pushover.
        PushoverCmdlet.Sessions = SessionHolders.ForSite("pushover", () => vault);
        var (output, errors) = Run("Get-PushoverDevice");

        Assert.Empty(errors);
        Assert.NotEmpty(output);
        // The account's own key, the one the server reads.
        Assert.Equal([SecretKeys.Session("pushover", PushoverSession.AccountIdOf(FakePushover.UserKey))], vault.Keys);
    }

    [Fact]
    public void When_Bitwarden_does_not_answer_the_command_says_so_in_one_error()
    {
        PushoverCmdlet.Sessions = SessionHolders.ForSite("pushover", () => new InMemorySecretVault { Failure = new SecretVaultException("Bitwarden is down.") });

        var (output, errors) = Run("Get-PushoverDevice");

        Assert.Empty(output);
        var error = Assert.Single(errors);
        Assert.StartsWith("Pushover.SharedSignIn", error.FullyQualifiedErrorId);
        Assert.Equal("Bitwarden is down.", error.Exception.Message);
    }

    [Fact]
    public void When_Pushover_refuses_and_Bitwarden_then_fails_the_error_is_still_Pushovers()
    {
        var vault = new InMemorySecretVault();
        PushoverCmdlet.Sessions = SessionHolders.ForSite("pushover", () => vault);
        Run("Connect-Pushover -Credential $credential | Out-Null");
        _site.SessionEnded = true;
        PushoverCmdlet.Sessions = new FailsAfterLoad(PushoverCmdlet.Sessions, vault);

        var (_, errors) = Run("Get-PushoverDevice");

        var error = Assert.Single(errors);
        Assert.StartsWith("Pushover.SignedOut", error.FullyQualifiedErrorId);
        Assert.Contains("Bitwarden is down.", error.ErrorDetails.Message);
    }

    /// <summary>Bitwarden answers the read of the session, and nothing after it.</summary>
    private sealed class FailsAfterLoad(ISessionHolder inner, InMemorySecretVault vault) : ISessionHolder
    {
        public bool IsShared => true;

        public async Task<string?> LoadAsync(CancellationToken ct)
        {
            var held = await inner.LoadAsync(ct);
            vault.Failure = new SecretVaultException("Bitwarden is down.");
            return held;
        }

        public Task SaveAsync(string session, CancellationToken ct) => inner.SaveAsync(session, ct);
        public Task RemoveAsync(CancellationToken ct) => inner.RemoveAsync(ct);
        public Task<bool> ForgetRefusedAsync(string refused, CancellationToken ct) => inner.ForgetRefusedAsync(refused, ct);
    }

    [Fact]
    public void With_Bitwarden_access_a_failed_sign_in_keeps_the_shared_session()
    {
        var vault = new InMemorySecretVault();
        PushoverCmdlet.Sessions = SessionHolders.ForSite("pushover", () => vault);
        Run("Connect-Pushover -Credential $credential | Out-Null");
        var stored = vault.Keys.Single();

        Run("Connect-Pushover -Credential ([pscredential]::new('other@example.test', (ConvertTo-SecureString 'wrong' -AsPlainText -Force)))");

        Assert.Equal([stored], vault.Keys);
        Assert.NotNull(PushoverCmdlet.StoredSession());
    }

    [Fact]
    public async Task With_Bitwarden_access_a_refused_session_is_kept_when_another_machine_already_replaced_it()
    {
        var vault = new InMemorySecretVault();
        PushoverCmdlet.Sessions = SessionHolders.ForSite("pushover", () => vault);
        Run("Connect-Pushover -Credential $credential | Out-Null");
        var key = vault.Keys.Single();
        _site.SessionEnded = true;
        // This machine reads the session, then another machine signs in again before Pushover refuses it here.
        var refused = PushoverCmdlet.StoredSession()!;
        var replacement = refused with { Email = "renewed@example.test" };
        PushoverCmdlet.Sessions = new ReplacedBeforeRefusal(PushoverCmdlet.Sessions, vault, key, replacement.ToJson());

        Run("Get-PushoverDevice");

        Assert.Equal(replacement.ToJson(), await vault.GetAsync(key, CancellationToken.None));
    }

    /// <summary>A holder whose first load hands out the session it holds, then lets another machine replace it.</summary>
    private sealed class ReplacedBeforeRefusal(ISessionHolder inner, InMemorySecretVault vault, string key, string replacement) : ISessionHolder
    {
        private bool _loaded;

        public async Task<string?> LoadAsync(CancellationToken ct)
        {
            var held = await inner.LoadAsync(ct);
            if (!_loaded)
            {
                _loaded = true;
                await vault.SetAsync(key, replacement, ct);
            }
            return held;
        }

        public Task SaveAsync(string session, CancellationToken ct) => inner.SaveAsync(session, ct);
        public Task RemoveAsync(CancellationToken ct) => inner.RemoveAsync(ct);
        public bool IsShared => inner.IsShared;
        public Task<bool> ForgetRefusedAsync(string refused, CancellationToken ct) => inner.ForgetRefusedAsync(refused, ct);
    }

    [Fact]
    public void Committed_help_is_what_MamlHelp_generates()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Pushover.PowerShell", "en-US", MamlHelp.FileName);
        Assert.True(File.Exists(path), $"Generate the help first: {path}");
        Assert.Equal(MamlHelp.Generate(), File.ReadAllText(path));
    }
}
