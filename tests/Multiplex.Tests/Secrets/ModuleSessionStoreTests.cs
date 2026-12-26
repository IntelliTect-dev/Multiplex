using Multiplex.Secrets;

namespace Multiplex.Tests.Secrets;

/// <summary>
/// The module side of the shared Bitwarden store (#472): the machine's Credential Manager entry, and the shared session
/// store any PowerShell module plugs into by naming its site.
/// </summary>
public sealed class ModuleSessionStoreTests
{
    private static CancellationToken Ct => CancellationToken.None;

    [Fact]
    public void The_machine_entry_round_trips_through_Credential_Manager()
    {
        if (!OperatingSystem.IsWindows()) return;
        var target = "Multiplex:BitwardenSecretsManager:test-" + Guid.NewGuid().ToString("N");
        var access = new BitwardenAccess("0.test.token:key", Guid.NewGuid(), Guid.NewGuid());
        try
        {
            Assert.Null(MachineBitwardenAccess.Read(target));

            MachineBitwardenAccess.Write(access, target);
            var read = MachineBitwardenAccess.Read(target)!;

            Assert.Equal(access.AccessToken, read.AccessToken);
            Assert.Equal(access.OrganizationId, read.OrganizationId);
            Assert.Equal(access.ProjectId, read.ProjectId);
        }
        finally
        {
            MachineBitwardenAccess.Delete(target);
        }
        Assert.Null(MachineBitwardenAccess.Read(target));
    }

    [Fact]
    public async Task A_module_reads_the_newest_session_of_its_site_and_writes_back_to_it()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var vault = new InMemorySecretVault(time);
        var older = SecretKeys.Session("tripit", "acct-old");
        var newer = SecretKeys.Session("tripit", "acct-server");
        await vault.SetAsync(older, """{"cookie":"old"}""", Ct);
        time.Advance(TimeSpan.FromMinutes(1));
        await vault.SetAsync(newer, """{"cookie":"server","spa_headers":{"user-agent":"x"}}""", Ct);
        await vault.SetAsync(SecretKeys.Session("pushover", "other"), """{"cookie":"not tripit"}""", Ct);
        var store = new SharedSessionStore("tripit", vault);

        Assert.Equal("""{"cookie":"server","spa_headers":{"user-agent":"x"}}""", await store.LoadAsync(Ct));
        await store.SaveAsync("""{"cookie":"refreshed"}""", ct: Ct);

        Assert.Equal("""{"cookie":"refreshed"}""", await vault.GetAsync(newer, Ct));
        Assert.Equal("""{"cookie":"old"}""", await vault.GetAsync(older, Ct));
    }

    [Fact]
    public async Task With_two_accounts_a_holder_stays_on_the_one_it_uses_when_the_other_is_renewed()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var vault = new InMemorySecretVault(time);
        var other = SecretKeys.Session("tripit", "acct-other");
        await vault.SetAsync(other, """{"cookie":"other"}""", Ct);
        var store = new SharedSessionStore("tripit", vault);
        time.Advance(TimeSpan.FromMinutes(1));
        await store.SaveSignInAsync("acct-mine", """{"cookie":"mine"}""", Ct);
        time.Advance(TimeSpan.FromMinutes(1));
        await vault.SetAsync(other, """{"cookie":"other, renewed by the server"}""", Ct);

        Assert.Equal("""{"cookie":"mine"}""", await store.LoadAsync(Ct));
        await store.RemoveAsync(Ct);
        Assert.Equal("""{"cookie":"other, renewed by the server"}""", await store.LoadAsync(Ct));
    }

    [Fact]
    public async Task A_module_that_signs_in_first_writes_the_local_session_that_other_machines_read()
    {
        var vault = new InMemorySecretVault();

        await new SharedSessionStore("tripit", vault).SaveAsync("""{"cookie":"first"}""", ct: Ct);

        Assert.Equal("""{"cookie":"first"}""", await vault.GetAsync(SecretKeys.SessionForHash("tripit", SecretKeys.LocalAccount), Ct));
        Assert.Equal("""{"cookie":"first"}""", await new SharedSessionStore("tripit", vault).LoadAsync(Ct));
    }

    [Fact]
    public async Task A_holder_whose_session_was_refused_re_reads_the_one_another_holder_refreshed()
    {
        var vault = new InMemorySecretVault();
        var machineA = new SharedSessionStore("tripit", vault);
        var machineB = new SharedSessionStore("tripit", vault);
        await machineA.SaveAsync("""{"cookie":"v1"}""", ct: Ct);
        Assert.Equal("""{"cookie":"v1"}""", await machineB.LoadAsync(Ct));

        await machineA.SaveAsync("""{"cookie":"v2"}""", ct: Ct);

        Assert.Equal("""{"cookie":"v2"}""", await machineB.LoadAsync(Ct));
    }
}