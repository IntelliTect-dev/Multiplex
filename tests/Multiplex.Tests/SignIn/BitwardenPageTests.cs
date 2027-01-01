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

    [Fact]
    public async Task When_Bitwarden_cannot_be_reached_the_link_stays_until_the_person_unlinks_without_copying()
    {
        var store = _host.Get<SiteSessionStore>();
        await store.SetAsync(s_owner, "stub", "acct-1", """{"cookie":"mine"}""", CancellationToken.None);
        var client = await LinkedAsync();
        _vaults.For(new BitwardenAccess(Token, Guid.NewGuid())).Failure = new SecretVaultException("Bitwarden is down.");

        var (_, settings) = await client.GetAsync(BitwardenEndpoints.Path);
        var (failed, choice) = await client.PostAsync(BitwardenEndpoints.Path + "/unlink", settings);

        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        Assert.Contains("Bitwarden is down.", choice);
        Assert.True(_host.Get<BitwardenLinks>().IsLinked(s_owner));

        // The page's second button sends its own hidden field; the first button never does.
        Assert.DoesNotContain("name=\"force\"", settings);
        Assert.Contains("name=\"force\" value=\"1\"", choice);
        var (forced, done) = await client.PostAsync(BitwardenEndpoints.Path + "/unlink", choice, ("force", "1"));

        Assert.Equal(HttpStatusCode.OK, forced.StatusCode);
        Assert.Contains("Nothing was copied back", done);
        Assert.False(_host.Get<BitwardenLinks>().IsLinked(s_owner));
    }

    [Theory]
    [InlineData("", "11111111-2222-3333-4444-555555555555")]
    [InlineData(Token, "")]
    [InlineData(Token, "not-an-id")]
    [InlineData(Token, "00000000-0000-0000-0000-000000000000")]
    [InlineData(Token, "11111111-2222-3333-4444-555555555555/not-an-id")]
    public async Task A_missing_token_or_a_wrong_id_links_nothing(string token, string scope)
    {
        var client = _host.NewClient();
        await client.SignInAsync();
        var (_, page) = await client.GetAsync(BitwardenEndpoints.Path);

        var (refused, html) = await client.PostAsync(BitwardenEndpoints.Path + "/link", page, ("token", token), ("scope", scope));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("Enter the access token, and the organization id", html);
        Assert.DoesNotContain(Token, html);
        Assert.False(_host.Get<BitwardenLinks>().IsLinked(s_owner));
    }

    [Fact]
    public async Task Linking_again_is_refused_and_keeps_the_first_link()
    {
        var client = await LinkedAsync();
        var (_, settings) = await client.GetAsync(BitwardenEndpoints.Path);

        var (refused, html) = await client.PostAsync(BitwardenEndpoints.Path + "/link", settings,
            ("token", "0.other-token.secret:key"), ("scope", Guid.NewGuid().ToString()));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("Bitwarden is already linked", html);
        Assert.Equal(Token, (await _host.Get<BitwardenLinks>().GetAccessAsync(s_owner, CancellationToken.None))!.AccessToken);
    }

    [Fact]
    public async Task A_link_that_cannot_be_read_is_shown_as_linked_with_the_way_out()
    {
        var client = await LinkedAsync();
        await File.WriteAllTextAsync(_host.Get<SignInPaths>().BitwardenLinkFile(s_owner), "damaged");

        var (_, settings) = await client.GetAsync(BitwardenEndpoints.Path);

        Assert.Contains("Your Bitwarden link on this server cannot be read", settings);
        Assert.Contains("Unlink Bitwarden", settings);
        Assert.DoesNotContain("Link your own Bitwarden", settings);
    }

    [Fact]
    public async Task A_connect_page_says_that_Bitwarden_did_not_answer_instead_of_failing()
    {
        var account = new Multiplex.Hosting.SiteAccount(StubSignInDefinition.SiteSlug, StubLoginSite.AccountId, [StubLoginSite.Email], StubLoginSite.DisplayName);
        await _host.Get<SiteAccountIndex>().UpsertAsync(s_owner, account, CancellationToken.None);
        await _host.Get<SiteSessionStore>().SetAsync(s_owner, account.Site, account.AccountId, """{"cookie":"mine"}""", CancellationToken.None);
        Directory.CreateDirectory(_host.Get<SignInPaths>().AccountProfile(s_owner, account.Site, account.AccountId));
        var client = await LinkedAsync();
        _host.Completer.Add("p1", "stub");
        _vaults.For(new BitwardenAccess(Token, Guid.NewGuid())).Failure = new SecretVaultException("Bitwarden is down.");

        var (response, html) = await client.GetAsync("/connect/stub?p=p1");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("Bitwarden is down.", html);
        Assert.Contains("Your saved sign-ins are kept there", html);
        Assert.Contains($"href=\"{BitwardenEndpoints.Path}\"", html);
    }

    [Fact]
    public async Task A_connect_page_says_where_the_session_is_kept_and_offers_Bitwarden()
    {
        _host.Completer.Add("p1", "stub");
        var client = _host.NewClient();
        await client.SignInAsync();

        var (_, before) = await client.GetAsync("/connect/stub?p=p1");
        Assert.Contains("keeps the saved session encrypted on this server", before);
        Assert.Contains($"href=\"{BitwardenEndpoints.Path}\" target=\"_blank\"", before);
        Assert.Contains("Keep it in Bitwarden instead", before);
        Assert.Contains("</a>: off.", (await client.GetAsync("/")).Html);

        client = await LinkedAsync();
        var (_, after) = await client.GetAsync("/connect/stub?p=p1");
        Assert.Contains("keeps the saved session in your Bitwarden Secrets Manager project. The data of the sign-in's browser stays on this server.", after);
        Assert.Contains($"href=\"{BitwardenEndpoints.Path}\" target=\"_blank\"", after);
        Assert.DoesNotContain("encrypted on this server", after);
        Assert.Contains("</a>: on.", (await client.GetAsync("/")).Html);
    }

    private async Task<ConnectClient> LinkedAsync()
    {
        var client = _host.NewClient();
        await client.SignInAsync();
        var (_, page) = await client.GetAsync(BitwardenEndpoints.Path);
        var (linked, _) = await client.PostAsync(BitwardenEndpoints.Path + "/link", page, ("token", Token), ("scope", Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        return client;
    }
}
