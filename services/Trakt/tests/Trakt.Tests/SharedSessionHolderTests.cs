using Multiplex.PowerShell;
using Multiplex.Secrets;

namespace Multiplex.Sites.Trakt.Tests;

/// <summary>
/// Where a module keeps its session (#485): the person's Bitwarden Secrets Manager project when the machine has access,
/// shared with the server and every other machine; else this PowerShell process only.
/// </summary>
public sealed class SharedSessionHolderTests
{
    private static CancellationToken Ct => CancellationToken.None;

    [Fact]
    public async Task Without_Bitwarden_access_the_session_stays_in_this_process()
    {
        var first = SessionHolders.ForSite("trakt", () => null);
        var second = SessionHolders.ForSite("trakt", () => null);

        await first.SaveAsync("{\"session\":1}", Ct);

        Assert.Equal("{\"session\":1}", await first.LoadAsync(Ct));
        Assert.Null(await second.LoadAsync(Ct));
    }

    [Fact]
    public async Task With_Bitwarden_access_a_sign_in_on_one_machine_is_the_session_on_another()
    {
        var vault = new InMemorySecretVault();
        var laptop = SessionHolders.ForSite("trakt", () => vault);
        var desktop = SessionHolders.ForSite("trakt", () => vault);

        await laptop.SaveAsync("{\"session\":1}", Ct);

        Assert.Equal("{\"session\":1}", await desktop.LoadAsync(Ct));
        Assert.Equal([SecretKeys.SessionForHash("trakt", SecretKeys.LocalAccount)], vault.Keys);
    }

    [Fact]
    public async Task A_module_uses_and_refreshes_the_session_the_server_signed_in()
    {
        var vault = new InMemorySecretVault();
        var serverKey = SecretKeys.Session("trakt", "account-1");
        await vault.SetAsync(serverKey, "{\"session\":\"server\"}", Ct);
        var module = SessionHolders.ForSite("trakt", () => vault);

        Assert.Equal("{\"session\":\"server\"}", await module.LoadAsync(Ct));
        await module.SaveAsync("{\"session\":\"renewed\"}", Ct);

        Assert.Equal([serverKey], vault.Keys);
        Assert.Equal("{\"session\":\"renewed\"}", await vault.GetAsync(serverKey, Ct));
    }

    [Fact]
    public async Task Signing_out_removes_the_shared_session_even_before_anything_was_read()
    {
        var vault = new InMemorySecretVault();
        await vault.SetAsync(SecretKeys.Session("trakt", "account-1"), "{\"session\":1}", Ct);
        var module = SessionHolders.ForSite("trakt", () => vault);

        await module.RemoveAsync(Ct);

        Assert.Empty(vault.Keys);
        Assert.Null(await module.LoadAsync(Ct));
    }

    [Fact]
    public async Task Another_sites_session_is_never_read()
    {
        var vault = new InMemorySecretVault();
        await vault.SetAsync(SecretKeys.Session("pushover", "account-1"), "{\"session\":1}", Ct);

        Assert.Null(await SessionHolders.ForSite("trakt", () => vault).LoadAsync(Ct));
    }

    [Fact]
    public async Task Loading_a_module_reads_no_access_until_a_command_needs_the_session()
    {
        var reads = 0;
        var holder = SessionHolders.ForSite("trakt", () => { reads++; return null; });
        Assert.Equal(0, reads);

        await holder.LoadAsync(Ct);
        await holder.LoadAsync(Ct);

        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task A_vault_that_cannot_be_reached_says_so_instead_of_reading_as_signed_out()
    {
        var vault = new InMemorySecretVault { Failure = new SecretVaultException("Bitwarden could not list secrets (network).") };
        var holder = SessionHolders.ForSite("trakt", () => vault);

        var e = await Assert.ThrowsAsync<SecretVaultException>(() => holder.LoadAsync(Ct));
        Assert.Contains("Bitwarden", e.Message);
    }
}
