using System.Management.Automation;
using System.Net;
using Microsoft.Extensions.Time.Testing;
using Multiplex.PowerShell;
using Multiplex.Secrets;
using Multiplex.Sites.Trakt.PowerShell;
using PS = System.Management.Automation.PowerShell;

namespace Multiplex.Sites.Trakt.Tests;

/// <summary>The commands share one process-wide client and session holder, so they run one at a time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CmdletCollection
{
    public const string Name = "Trakt cmdlets";
}

/// <summary>
/// The PowerShell commands (#473), run in-process against the stand-in api.trakt.tv: the same client and the same
/// queries as the MCP tools, with the session in a holder the test can read.
/// </summary>
[Collection(CmdletCollection.Name)]
public sealed class TraktCmdletTests : IDisposable
{
    private readonly FakeTrakt _site = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
    private readonly InMemorySessionHolder _sessions = new();
    private int _looks;

    public TraktCmdletTests()
    {
        TraktCmdlet.ClientFactory = options => new TraktClient(_site.Client(), options, FakeTrakt.BaseAddress, _time);
        TraktCmdlet.Options = FakeTrakt.Options();
        TraktCmdlet.ResetClient();
        TraktCmdlet.Sessions = _sessions;
        TraktCmdlet.Apps = new InMemorySessionHolder();
        TraktCmdlet.Time = _time;
        // The person approves on Trakt after the second look.
        TraktCmdlet.Delay = (_, _) =>
        {
            if (++_looks == 2) _site.DeviceTokenStatus = HttpStatusCode.OK;
            return Task.CompletedTask;
        };
    }

    public void Dispose()
    {
        TraktCmdlet.Options = null;
        TraktCmdlet.ResetClient();
        TraktCmdlet.Sessions = new InMemorySessionHolder();
        TraktCmdlet.Apps = new InMemorySessionHolder();
    }

    /// <summary>Another PowerShell on another of the person's machines: nothing kept but what the vault holds.</summary>
    private static void OnAnotherMachine(ISecretVault vault)
    {
        TraktCmdlet.Options = null;
        TraktCmdlet.ResetClient();
        TraktCmdlet.Sessions = SessionHolders.ForSite("trakt", () => vault);
        TraktCmdlet.Apps = SessionHolders.ForApp("trakt", () => vault);
    }

    private static string SessionKey => SecretKeys.Session("trakt", "uuid-mark");

    [Fact]
    public async Task With_Bitwarden_access_a_sign_in_here_works_and_renews_on_another_machine_without_the_API_app()
    {
        var vault = new InMemorySecretVault();
        OnAnotherMachine(vault);
        TraktCmdlet.Options = FakeTrakt.Options();
        NoErrors(Run("Connect-Trakt").Errors);
        Assert.Equal([SecretKeys.App("trakt"), SessionKey], vault.Keys.Order());

        OnAnotherMachine(vault);
        var stored = TraktSession.FromJson(await vault.GetAsync(SessionKey, CancellationToken.None))!;
        await vault.SetAsync(SessionKey, (stored with { ExpiresAt = _time.GetUtcNow().AddHours(2) }).ToJson(), CancellationToken.None);
        var (output, errors, _) = Run("Get-TraktAccount");

        NoErrors(errors);
        Assert.Single(output);
        // Trakt's refresh tokens work once, so the renewed session is the stored one at once.
        Assert.Equal(FakeTrakt.NewRefreshToken, TraktSession.FromJson(await vault.GetAsync(SessionKey, CancellationToken.None))!.RefreshToken);
        Assert.Contains(_site.Requests, r => r.PathAndQuery.StartsWith("/oauth/token", StringComparison.Ordinal) && r.Body.Contains(FakeTrakt.ClientId));
    }

    [Fact]
    public async Task With_Bitwarden_access_a_refused_session_is_removed_and_the_API_app_stays()
    {
        var vault = new InMemorySecretVault();
        OnAnotherMachine(vault);
        TraktCmdlet.Options = FakeTrakt.Options();
        await vault.SetAsync(SecretKeys.App("trakt"), "{}", CancellationToken.None);
        await vault.SetAsync(SessionKey, new TraktSession(FakeTrakt.AccessToken, FakeTrakt.RefreshToken, _time.GetUtcNow().AddHours(-1), "uuid-mark", "mark").ToJson(), CancellationToken.None);
        _site.RefreshAccepted = false;

        var (_, errors, _) = Run("Get-TraktAccount");

        Assert.Contains("Run Connect-Trakt", Assert.Single(errors).ErrorDetails.Message);
        Assert.Equal([SecretKeys.App("trakt")], vault.Keys);
    }

    [Theory]
    [InlineData("the-servers-app")]
    [InlineData(null)] // stored before sessions named their app
    public async Task The_kept_API_app_never_renews_or_removes_a_session_another_app_made(string? issuer)
    {
        var vault = new InMemorySecretVault();
        OnAnotherMachine(vault);
        await vault.SetAsync(SecretKeys.App("trakt"), """{"client_id":"a-pcs-app","client_secret":null}""", CancellationToken.None);
        var servers = new TraktSession(FakeTrakt.AccessToken, FakeTrakt.RefreshToken, _time.GetUtcNow().AddHours(2), "uuid-mark", "mark", ClientId: issuer).ToJson();
        await vault.SetAsync(SessionKey, servers, CancellationToken.None);
        _site.RefreshAccepted = false;

        NoErrors(Run("Get-TraktAccount").Errors); // the access token still works
        _time.Advance(TimeSpan.FromHours(3));
        var (_, errors, _) = Run("Get-TraktAccount");

        Assert.StartsWith("Trakt.OtherApp", Assert.Single(errors).FullyQualifiedErrorId);
        Assert.Equal(servers, await vault.GetAsync(SessionKey, CancellationToken.None));
        Assert.DoesNotContain(_site.Requests, r => r.PathAndQuery.StartsWith("/oauth/token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refused_call_does_not_remove_a_session_another_app_made()
    {
        var vault = new InMemorySecretVault();
        OnAnotherMachine(vault);
        await vault.SetAsync(SecretKeys.App("trakt"), """{"client_id":"a-pcs-app","client_secret":null}""", CancellationToken.None);
        var servers = new TraktSession(FakeTrakt.AccessToken, FakeTrakt.RefreshToken, _time.GetUtcNow().AddDays(6), "uuid-mark", "mark", ClientId: "the-servers-app").ToJson();
        await vault.SetAsync(SessionKey, servers, CancellationToken.None);
        _site.Answer = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") };

        var (_, errors, _) = Run("Get-TraktAccount");

        Assert.StartsWith("Trakt.OtherApp", Assert.Single(errors).FullyQualifiedErrorId);
        Assert.Equal(servers, await vault.GetAsync(SessionKey, CancellationToken.None));
    }

    [Fact]
    public async Task A_session_refused_right_after_its_renewal_is_the_one_removed()
    {
        var vault = new InMemorySecretVault();
        OnAnotherMachine(vault);
        TraktCmdlet.Options = FakeTrakt.Options();
        await vault.SetAsync(SessionKey, new TraktSession(FakeTrakt.AccessToken, FakeTrakt.RefreshToken, _time.GetUtcNow().AddHours(2), "uuid-mark", "mark").ToJson(), CancellationToken.None);
        _site.Answer = path => path.Contains("users/settings", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") } : null;

        var (_, errors, _) = Run("Get-TraktAccount");

        Assert.StartsWith("Trakt.SignedOut", Assert.Single(errors).FullyQualifiedErrorId);
        Assert.Empty(vault.Keys);
    }

    [Fact]
    public async Task Without_Bitwarden_access_the_API_app_is_written_nowhere()
    {
        Run("Connect-Trakt");

        Assert.Null(await TraktCmdlet.Apps.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public void When_Bitwarden_does_not_answer_the_command_says_so_and_sends_nothing()
    {
        OnAnotherMachine(new InMemorySecretVault { Failure = new SecretVaultException("Bitwarden is down.") });

        var (output, errors, _) = Run("Get-TraktAccount");

        Assert.Empty(output);
        var error = Assert.Single(errors);
        Assert.StartsWith("Trakt.SharedSignIn", error.FullyQualifiedErrorId);
        Assert.Equal("Bitwarden is down.", error.Exception.Message);
        Assert.Empty(_site.Requests);
    }

    [Fact]
    public async Task When_Trakt_refuses_and_Bitwarden_then_fails_the_error_is_still_Trakts()
    {
        var vault = new InMemorySecretVault();
        OnAnotherMachine(vault);
        TraktCmdlet.Options = FakeTrakt.Options();
        await vault.SetAsync(SessionKey, new TraktSession(FakeTrakt.AccessToken, FakeTrakt.RefreshToken, _time.GetUtcNow().AddHours(-1), "uuid-mark", "mark").ToJson(), CancellationToken.None);
        _site.RefreshAccepted = false;
        _site.OnRefresh = () => vault.Failure = new SecretVaultException("Bitwarden is down.");

        var (_, errors, _) = Run("Get-TraktAccount");

        var error = Assert.Single(errors);
        Assert.StartsWith("Trakt.SignedOut", error.FullyQualifiedErrorId);
        Assert.Contains("Run Connect-Trakt", error.ErrorDetails.Message);
        Assert.Contains("Bitwarden is down.", error.ErrorDetails.Message);
    }

    private static (List<PSObject> Output, List<ErrorRecord> Errors, List<InformationRecord> Information) Run(string script)
    {
        using var ps = PS.Create();
        ps.AddScript($"Import-Module '{typeof(TraktCmdlet).Assembly.Location}'\n" + script);
        var output = ps.Invoke().ToList();
        return (output, ps.Streams.Error.ToList(), ps.Streams.Information.ToList());
    }

    private static void NoErrors(List<ErrorRecord> errors) =>
        Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => $"{e.FullyQualifiedErrorId}: {e.ErrorDetails?.Message ?? e.Exception.Message}")));

    private void SignedIn(DateTimeOffset? expires = null, string access = FakeTrakt.AccessToken) =>
        _sessions.SaveAsync(new TraktSession(access, FakeTrakt.RefreshToken, expires ?? _time.GetUtcNow().AddDays(6), "uuid-mark", "mark", "Mark").ToJson(),
            CancellationToken.None).GetAwaiter().GetResult();

    private TraktSession? Held => TraktSession.FromJson(_sessions.LoadAsync(CancellationToken.None).GetAwaiter().GetResult());

    [Fact]
    public void Connect_shows_the_code_waits_for_approval_and_returns_who_without_a_token()
    {
        var (output, errors, information) = Run("Connect-Trakt");

        NoErrors(errors);
        var said = Assert.Single(information).MessageData.ToString()!;
        Assert.Contains(FakeTrakt.UserCode, said);
        Assert.Contains("https://trakt.tv/activate", said);
        var who = Assert.IsType<TraktSignedIn>(Assert.Single(output).BaseObject);
        Assert.Equal("mark", who.Username);
        Assert.Equal("uuid-mark", who.AccountId);
        Assert.Equal(FakeTrakt.AccessToken, Held?.AccessToken);
        Assert.Equal(2, _looks);
    }

    [Fact]
    public void A_denied_sign_in_says_so_and_holds_no_session()
    {
        TraktCmdlet.Delay = (_, _) =>
        {
            _site.DeviceTokenStatus = (HttpStatusCode)418;
            return Task.CompletedTask;
        };

        var (output, errors, _) = Run("Connect-Trakt");

        Assert.Empty(output);
        NoErrors(errors.Where(e => !(e.ErrorDetails?.Message ?? "").Contains("denied")).ToList());
        Assert.Single(errors);
        Assert.Null(Held);
    }

    [Fact]
    public void Connect_without_an_api_app_fails_at_once_naming_what_to_pass_and_sends_nothing()
    {
        TraktCmdlet.Options = null;
        Assert.Null(Environment.GetEnvironmentVariable(TraktCmdlet.ClientIdVariable));

        var (_, errors, _) = Run("try { Connect-Trakt } catch { Write-Error -ErrorRecord $_ }");

        var message = Assert.Single(errors).ErrorDetails.Message;
        Assert.Contains("-ClientId", message);
        Assert.Contains(TraktCmdlet.ClientIdVariable, message);
        Assert.Empty(_site.Requests);
    }

    [Fact]
    public void Account_commands_before_Connect_say_to_run_it_and_send_nothing()
    {
        var (output, errors, _) = Run("Get-TraktWatched");

        Assert.Empty(output);
        Assert.Contains("Run Connect-Trakt first", Assert.Single(errors).ErrorDetails.Message);
        Assert.Empty(_site.Requests);
    }

    [Fact]
    public void Watched_sorted_by_own_rating_carries_the_persons_rating_on_each_title()
    {
        SignedIn();

        var (output, errors, _) = Run("Get-TraktWatched -Sort my_rating");

        NoErrors(errors);
        var titles = output.Select(o => Assert.IsType<TraktTitle>(o.BaseObject)).ToList();
        Assert.Equal(["Heat", "Airplane!"], titles.Select(t => t.Title));
        Assert.Equal([10, 4], titles.Select(t => t.MyRating));
    }

    [Fact]
    public void A_session_about_to_expire_is_renewed_and_the_new_tokens_kept_before_the_call()
    {
        SignedIn(_time.GetUtcNow().AddHours(2));

        var (output, errors, _) = Run("Get-TraktAccount");

        NoErrors(errors);
        Assert.Equal("mark", Assert.IsType<TraktAccount>(Assert.Single(output).BaseObject).Username);
        Assert.Equal(FakeTrakt.NewAccessToken, Held?.AccessToken);
        Assert.Equal(FakeTrakt.NewRefreshToken, Held?.RefreshToken);
    }

    [Fact]
    public void An_ended_sign_in_is_forgotten_and_says_to_connect_again()
    {
        SignedIn(_time.GetUtcNow().AddHours(2));
        _site.RefreshAccepted = false;
        _time.Advance(TimeSpan.FromHours(3));

        var (_, errors, _) = Run("Get-TraktAccount");

        Assert.Contains("Run Connect-Trakt", Assert.Single(errors).ErrorDetails.Message);
        Assert.Null(Held);
    }

    [Fact]
    public void Next_to_watch_leaves_out_what_was_watched_and_says_why_each_pick()
    {
        SignedIn();

        var (output, errors, _) = Run("Get-TraktNextToWatch");

        NoErrors(errors);
        var picks = output.Select(o => Assert.IsType<TraktPick>(o.BaseObject)).ToList();
        Assert.DoesNotContain(picks, p => p.Title.Title == "Heat");
        Assert.Contains(picks, p => p.Title.Title == "Ronin");
        Assert.All(picks, p => Assert.False(string.IsNullOrWhiteSpace(p.Why)));
    }

    [Fact]
    public void Catalog_hides_what_was_watched_unless_IncludeWatched_is_set()
    {
        SignedIn();

        var (hidden, hiddenErrors, _) = Run("Get-TraktCatalog popular");
        var (all, allErrors, _) = Run("Get-TraktCatalog popular -IncludeWatched");

        NoErrors([.. hiddenErrors, .. allErrors]);
        Assert.Equal(["Die Hard"], hidden.Select(o => ((TraktTitle)o.BaseObject).Title));
        Assert.Equal(["Heat", "Die Hard"], all.Select(o => ((TraktTitle)o.BaseObject).Title));
    }

    [Fact]
    public void Lists_pipe_into_their_items()
    {
        SignedIn();

        var (output, errors, _) = Run("Get-TraktList | Get-TraktListItem -Type movies");

        NoErrors(errors);
        Assert.Equal("Notting Hill", ((TraktTitle)Assert.Single(output).BaseObject).Title);
    }

    [Fact]
    public void Catalogue_reads_need_no_sign_in_and_pipe_into_the_full_title()
    {
        var (output, errors, _) = Run("Find-TraktTitle heat | Get-TraktTitle -Related 1");

        NoErrors(errors);
        var detail = Assert.IsType<TraktTitleDetail>(Assert.Single(output).BaseObject);
        Assert.Equal("Heat", detail.Title.Title);
        Assert.Equal("Ronin", Assert.Single(detail.Related).Title);
        Assert.All(_site.Requests, r => Assert.Null(r.Authorization));
    }

    [Fact]
    public void A_piped_show_is_read_as_a_show()
    {
        var (output, errors, _) = Run("[pscustomobject]@{ Slug = 'some-show'; Type = 'show' } | Get-TraktTitle -Related 0");

        NoErrors(errors);
        Assert.Equal("Some Show", Assert.IsType<TraktTitleDetail>(Assert.Single(output).BaseObject).Title.Title);
    }

    [Fact]
    public void A_failed_look_at_the_sign_in_keeps_waiting_for_the_approval()
    {
        TraktCmdlet.Delay = (_, _) =>
        {
            _site.DeviceTokenStatus = ++_looks == 1 ? HttpStatusCode.BadGateway : HttpStatusCode.OK;
            return Task.CompletedTask;
        };

        var (output, errors, _) = Run("Connect-Trakt");

        NoErrors(errors);
        Assert.IsType<TraktSignedIn>(Assert.Single(output).BaseObject);
        Assert.Equal(2, _looks);
    }

    [Fact]
    public void A_code_nobody_approves_ends_when_it_expires()
    {
        TraktCmdlet.Delay = (wait, _) =>
        {
            _time.Advance(wait);
            _looks++;
            return Task.CompletedTask;
        };

        var (output, errors, _) = Run("Connect-Trakt");

        Assert.Empty(output);
        Assert.Contains("expired", Assert.Single(errors).ErrorDetails.Message);
        Assert.Equal(600 / 5, _looks);
        Assert.Null(Held);
    }

    [Fact]
    public void A_code_that_never_could_be_read_says_why_when_it_expires()
    {
        _site.DeviceTokenStatus = HttpStatusCode.Forbidden;
        TraktCmdlet.Delay = (wait, _) =>
        {
            _time.Advance(wait);
            return Task.CompletedTask;
        };

        var (_, errors, _) = Run("Connect-Trakt");

        var message = Assert.Single(errors).ErrorDetails.Message;
        Assert.Contains("expired", message);
        Assert.Contains("403", message);
    }

    [Fact]
    public void A_failed_renewal_while_the_token_still_works_goes_on_with_it()
    {
        SignedIn(_time.GetUtcNow().AddHours(2));
        _site.RefreshAccepted = false;
        _site.RefreshStatus = HttpStatusCode.ServiceUnavailable;

        var (output, errors, _) = Run("Get-TraktAccount");

        NoErrors(errors);
        Assert.Single(output);
        Assert.Equal(FakeTrakt.AccessToken, Held?.AccessToken);
    }

    [Fact]
    public void A_found_title_pipes_into_watched_rated_and_the_watchlist()
    {
        SignedIn();

        var (output, errors, _) = Run("$t = Find-TraktTitle heat; $t | Add-TraktWatched; $t | Set-TraktRating -Rating 8; $t | Add-TraktWatchlistItem; $t | Remove-TraktWatchlistItem");

        NoErrors(errors);
        var changes = output.Select(o => Assert.IsType<TraktChange>(o.BaseObject)).ToList();
        Assert.Equal(["marked_watched", "rated", "added_to_watchlist", "removed_from_watchlist"], changes.Select(c => c.Action));
        Assert.Equal(8, changes[1].MyRating);
    }

    [Fact]
    public void WhatIf_changes_nothing()
    {
        SignedIn();

        var (output, errors, _) = Run("Add-TraktWatched heat-1995 -Type movies -WhatIf; Set-TraktRating heat-1995 8 -Type movies -WhatIf; Add-TraktWatchlistItem heat-1995 -Type movies -WhatIf; Remove-TraktWatchlistItem heat-1995 -Type movies -WhatIf");

        NoErrors(errors);
        Assert.Empty(output);
        Assert.Empty(_site.Requests);
    }

    [Fact]
    public void Disconnect_forgets_the_session()
    {
        SignedIn();

        Run("Disconnect-Trakt");

        Assert.Null(Held);
    }

    [Fact]
    public void Committed_help_is_what_the_module_generates()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Trakt.PowerShell", "en-US", TraktHelp.FileName);
        Assert.True(File.Exists(path), $"Generate the help first: {path}");
        Assert.Equal(TraktHelp.Generate(), File.ReadAllText(path));
    }

    [Fact]
    public void Every_command_has_a_description_every_parameter_help_and_the_manifest_exports_them_all()
    {
        var commands = MamlHelp.Commands(typeof(TraktCmdlet).Assembly).ToList();
        var manifestPath = Path.Combine(Path.GetDirectoryName(typeof(TraktCmdlet).Assembly.Location)!, "Trakt.psd1");
        var state = System.Management.Automation.Runspaces.InitialSessionState.CreateDefault2();
        // Windows runs the format file only under a policy that allows it; elsewhere there is no policy to set.
        if (OperatingSystem.IsWindows()) state.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;
        using var ps = PS.Create(state);
        ps.AddScript($"Import-Module '{manifestPath}' -PassThru | Out-Null; (Get-Command -Module Trakt).Name");
        var output = ps.Invoke().ToList();
        NoErrors(ps.Streams.Error.ToList());

        Assert.Equal(commands.Count, output.Count);
        Assert.All(commands, c => Assert.False(string.IsNullOrWhiteSpace(
            ((System.ComponentModel.DescriptionAttribute?)Attribute.GetCustomAttribute(c, typeof(System.ComponentModel.DescriptionAttribute)))?.Description)));
        var manifest = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Trakt.PowerShell", "Trakt.psd1"));
        Assert.All(output, name => Assert.Contains($"'{name}'", manifest));
    }
}
