using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Multiplex.Secrets;
using Multiplex.Server.SignIn;
using Multiplex.Tests.Identity;

namespace Multiplex.Tests.SignIn;

/// <summary>
/// The Bitwarden settings page (#472): a signed-in person links their own Secrets Manager project, their sessions move
/// there, and the token never comes back in a page. Another person is not affected.
/// </summary>
public sealed class BitwardenPageTests : IAsyncLifetime
{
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

    private static readonly string s_owner = TestPeople.OwnerOf();
    private static readonly string s_friend = TestPeople.OwnerOf(TestPeople.Friend);
    private const string Token = "0.page-token.secret:key";

    [Fact]
    public async Task Linking_on_the_page_moves_the_persons_sessions_and_never_shows_the_token()
    {
        var store = _host.Get<SiteSessionStore>();
        await store.SetAsync(s_owner, "stub", "acct-1", """{"cookie":"mine"}""", CancellationToken.None);
        await store.SetAsync(s_friend, "stub", "acct-1", """{"cookie":"friend"}""", CancellationToken.None);
        var organization = Guid.NewGuid();
        var client = _host.NewClient();
        await client.SignInAsync();

        var (_, page) = await client.GetAsync(BitwardenEndpoints.Path);
        Assert.Contains("Link Bitwarden", page);
        var (linked, done) = await client.PostAsync(BitwardenEndpoints.Path + "/link", page, ("token", Token), ("scope", organization.ToString()));

        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        Assert.Contains("1 session moved", done);
        Assert.DoesNotContain(Token, done);
        var vault = _vaults.For(new BitwardenAccess(Token, organization));
        Assert.Equal("""{"cookie":"mine"}""", await vault.GetAsync(SecretKeys.Session("stub", "acct-1"), CancellationToken.None));
        Assert.Equal("""{"cookie":"friend"}""", await store.GetAsync(s_friend, "stub", "acct-1", CancellationToken.None));

        var (_, settings) = await client.GetAsync(BitwardenEndpoints.Path);
        Assert.Contains("Unlink Bitwarden", settings);
        Assert.Contains(organization.ToString(), settings);
        Assert.DoesNotContain(Token, settings);
    }

    [Fact]
    public async Task A_link_without_the_pages_form_token_is_refused()
    {
        var client = _host.NewClient();
        await client.SignInAsync();

        var (refused, _) = await client.PostAsync(BitwardenEndpoints.Path + "/link", "<html></html>", ("token", Token), ("scope", Guid.NewGuid().ToString()));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.False(_host.Get<BitwardenLinks>().IsLinked(s_owner));
    }

    [Fact]
    public async Task A_refused_token_shows_why_and_links_nothing()
    {
        var client = _host.NewClient();
        await client.SignInAsync();
        var (_, page) = await client.GetAsync(BitwardenEndpoints.Path);

        var (_, html) = await client.PostAsync(BitwardenEndpoints.Path + "/link", page,
            ("token", BitwardenStoreTests.FakeVaults.RefusedToken), ("scope", Guid.NewGuid().ToString()));

        Assert.Contains("the access token was refused", html);
        Assert.False(_host.Get<BitwardenLinks>().IsLinked(s_owner));
    }

    [Fact]
    public async Task Unlinking_on_the_page_brings_the_sessions_back_to_the_server()
    {
        var store = _host.Get<SiteSessionStore>();
        await store.SetAsync(s_owner, "stub", "acct-1", """{"cookie":"mine"}""", CancellationToken.None);
        var client = _host.NewClient();
        await client.SignInAsync();
        var (_, page) = await client.GetAsync(BitwardenEndpoints.Path);
        await client.PostAsync(BitwardenEndpoints.Path + "/link", page, ("token", Token), ("scope", Guid.NewGuid().ToString()));

        var (_, settings) = await client.GetAsync(BitwardenEndpoints.Path);
        var (_, done) = await client.PostAsync(BitwardenEndpoints.Path + "/unlink", settings);

        Assert.Contains("1 session copied back", done);
        Assert.False(_host.Get<BitwardenLinks>().IsLinked(s_owner));
        Assert.True(File.Exists(_host.Get<SignInPaths>().SessionFile(s_owner, "stub", "acct-1")));
    }
}
