using Xunit;
using System.Text.Json.Nodes;
using Multiplex.Secrets;
using TripIt.Auth;

namespace TripIt.UnitTests;

/// <summary>
/// <c>-StoreLocation Bitwarden</c> (#485): the TripIt session in the person's Bitwarden Secrets Manager project, the same
/// one the Multiplex server signs in when the person linked Bitwarden there.
/// </summary>
public sealed class BitwardenSessionStoreTests
{
    private static CancellationToken Ct => CancellationToken.None;

    private const string ServerSnapshot =
        "{\"cookie\":\"server-cookie\",\"csrf_token\":\"server-csrf\",\"spa_headers\":{\"x-client\":\"multiplex\"},\"captured_at\":\"2026-12-01T00:00:00Z\"}";

    [Fact]
    public async Task The_module_reads_the_session_the_server_signed_in_headers_included()
    {
        var vault = new InMemorySecretVault();
        await vault.SetAsync(SecretKeys.Session("tripit", "account-1"), ServerSnapshot, Ct);
        var store = new BitwardenSessionStore(new SharedSessionStore("tripit", vault));

        Assert.True(store.TryLoadSession(out var session));

        Assert.Equal("server-cookie", session.Cookie);
        Assert.Equal("server-csrf", session.CsrfToken);
        Assert.Equal("multiplex", session.SpaHeaders["x-client"]);
    }

    [Fact]
    public async Task A_new_cookie_from_the_module_keeps_the_servers_browser_headers()
    {
        var vault = new InMemorySecretVault();
        var key = SecretKeys.Session("tripit", "account-1");
        await vault.SetAsync(key, ServerSnapshot, Ct);
        var store = new BitwardenSessionStore(new SharedSessionStore("tripit", vault));
        Assert.True(store.TryLoad(out _));

        store.Save(new SessionCredentials("new-cookie", "new-csrf"));

        var stored = JsonNode.Parse((await vault.GetAsync(key, Ct))!)!;
        Assert.Equal("new-cookie", (string?)stored["cookie"]);
        Assert.Equal("new-csrf", (string?)stored["csrf_token"]);
        Assert.Equal("multiplex", (string?)stored["spa_headers"]!["x-client"]);
        Assert.Equal([key], vault.Keys);
    }

    [Fact]
    public void With_nothing_stored_there_is_no_session_and_a_sign_in_goes_to_the_local_key()
    {
        var vault = new InMemorySecretVault();
        var store = new BitwardenSessionStore(new SharedSessionStore("tripit", vault));

        Assert.False(store.TryLoad(out _));
        store.Save(new SessionCredentials("cookie", "csrf"));

        Assert.Equal([SecretKeys.SessionForHash("tripit", SecretKeys.LocalAccount)], vault.Keys);
        Assert.True(new BitwardenSessionStore(new SharedSessionStore("tripit", vault)).TryLoad(out var read));
        Assert.Equal("cookie", read.Cookie);
    }

    [Fact]
    public async Task Clear_removes_the_shared_session()
    {
        var vault = new InMemorySecretVault();
        await vault.SetAsync(SecretKeys.Session("tripit", "account-1"), ServerSnapshot, Ct);
        var store = new BitwardenSessionStore(new SharedSessionStore("tripit", vault));
        Assert.True(store.TryLoad(out _));

        store.Clear();

        Assert.Empty(vault.Keys);
    }

    [Fact]
    public async Task The_local_session_source_uses_the_Bitwarden_session_before_the_environment()
    {
        var vault = new InMemorySecretVault();
        await vault.SetAsync(SecretKeys.Session("tripit", "account-1"), ServerSnapshot, Ct);

        var provider = new LocalSessionProvider(new BitwardenSessionStore(new SharedSessionStore("tripit", vault)));

        Assert.Equal("multiplex", provider.Current.SpaHeaders["x-client"]);
    }
}
