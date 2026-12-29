using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Multiplex.Server.Auth;
using Multiplex.Server.Auth.Store;
using Multiplex.Tests.Identity;
using Multiplex.Tests.SignIn;

namespace Multiplex.Tests.Agents;

/// <summary>
/// The home page shows, on each service row, which agents the signed-in person has connected to it (#398, owner's
/// N54): the still-valid sign-ins Multiplex itself issued, named by their client. A row with none says "Not added".
/// </summary>
public sealed class ConnectedAgentsTests : IAsyncDisposable
{
    private readonly SignInTestHost _host = new();

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    public enum Token { Access, Refresh, UsedRefresh, Expired, None }

    /// <summary>Puts a grant for <paramref name="owner"/> on <paramref name="site"/> in the real store, with one token of the given kind.</summary>
    internal static Task GrantAsync(SignInTestHost host, string owner, string site, string? clientName, string clientId)
    {
        var now = DateTimeOffset.UtcNow;
        var resource = host.Get<AuthenticatedEndpoints>().All.Single(e => e.Slug == site).Resource;
        return host.Get<IAuthStore>().WriteAsync(s =>
        {
            var id = Guid.NewGuid().ToString("N");
            s.Grants[id] = new GrantRecord(id, clientId, site, null, resource, site, now, owner, clientName);
            s.AccessTokens[Guid.NewGuid().ToString("N")] = new AccessTokenRecord(id, clientId, site, null, resource, site, now.AddHours(1), owner);
            return StoreWrite.Changed(0);
        }, CancellationToken.None);
    }

    private Task GrantAsync(string owner, string site, string? clientName, Token token, string clientId = "https://claude.ai/oauth/mcp-oauth-client-metadata")
    {
        var now = DateTimeOffset.UtcNow;
        var resource = _host.Get<AuthenticatedEndpoints>().All.Single(e => e.Slug == site).Resource;
        return _host.Get<IAuthStore>().WriteAsync(s =>
        {
            var id = Guid.NewGuid().ToString("N");
            s.Grants[id] = new GrantRecord(id, clientId, site, null, resource, site, now, owner, clientName);
            switch (token)
            {
                case Token.Access:
                    s.AccessTokens[Guid.NewGuid().ToString("N")] = new AccessTokenRecord(id, clientId, site, null, resource, site, now.AddHours(1), owner);
                    break;
                case Token.Refresh:
                    s.RefreshTokens[Guid.NewGuid().ToString("N")] = new RefreshTokenRecord(id, clientId, now.AddDays(30));
                    break;
                case Token.UsedRefresh:
                    s.RefreshTokens[Guid.NewGuid().ToString("N")] = new RefreshTokenRecord(id, clientId, now.AddDays(30), Used: true);
                    break;
                case Token.Expired:
                    s.AccessTokens[Guid.NewGuid().ToString("N")] = new AccessTokenRecord(id, clientId, site, null, resource, site, now.AddMinutes(-1), owner);
                    break;
            }
            return StoreWrite.Changed(0);
        }, CancellationToken.None);
    }

    /// <summary>The service row's connection status: its text, and the element's attributes.</summary>
    private static (string Text, string Tag) StatusOf(string html, string slug)
    {
        var item = Regex.Match(html, $"(?s)<li data-service=\"{Regex.Escape(slug)}\">(.*?)</li>").Groups[1].Value;
        var m = Regex.Match(item, "(?s)(<span[^>]*data-connections[^>]*>)(.*?)</span>");
        return m.Success ? (WebUtility.HtmlDecode(m.Groups[2].Value.Trim()), m.Groups[1].Value) : ("", "");
    }

    private async Task<string> HomeAsync(string email = TestPeople.Owner)
    {
        var client = _host.NewClient();
        await client.SignInAsync(email);
        return (await client.GetAsync("/")).Html;
    }

    [Fact]
    public async Task A_valid_sign_in_shows_the_agents_name_on_its_service()
    {
        await GrantAsync(TestPeople.OwnerOf(), "tripit", "Claude", Token.Access);
        await GrantAsync(TestPeople.OwnerOf(), "tripit", "ChatGPT", Token.Refresh, "https://chatgpt.com/oauth/client.json");
        await GrantAsync(TestPeople.OwnerOf(), "tripit", "Claude", Token.Refresh);

        var html = await HomeAsync();

        Assert.Equal("Connected: ChatGPT, Claude", StatusOf(html, "tripit").Text);
        var agents = JsonDocument.Parse(WebUtility.HtmlDecode(Regex.Match(StatusOf(html, "tripit").Tag, "data-connections=\"([^\"]*)\"").Groups[1].Value));
        Assert.Equal(["ChatGPT", "Claude"], agents.RootElement.EnumerateArray().Select(a => a.GetProperty("name").GetString()));
        Assert.Equal("Not added", StatusOf(html, "amazon").Text);
    }

    [Theory]
    [InlineData(Token.Expired)]
    [InlineData(Token.UsedRefresh)]
    [InlineData(Token.None)]
    public async Task An_expired_used_up_or_revoked_sign_in_shows_Not_added(Token token)
    {
        await GrantAsync(TestPeople.OwnerOf(), "tripit", "Claude", token);

        var html = await HomeAsync();

        Assert.Equal("Not added", StatusOf(html, "tripit").Text);
    }

    [Fact]
    public async Task Another_persons_sign_in_is_never_shown()
    {
        await TestPeople.SignInAsync(_host.Services, TestPeople.Friend);
        await GrantAsync(TestPeople.OwnerOf(TestPeople.Friend), "tripit", "Claude", Token.Access);

        var html = await HomeAsync(TestPeople.Owner);

        Assert.Equal("Not added", StatusOf(html, "tripit").Text);
    }

    [Fact]
    public async Task A_sign_in_saved_without_a_client_name_is_named_by_the_clients_host()
    {
        await GrantAsync(TestPeople.OwnerOf(), "tripit", null, Token.Access, "https://chatgpt.com/oauth/client.json");

        var html = await HomeAsync();

        Assert.Equal("Connected: chatgpt.com", StatusOf(html, "tripit").Text);
    }

    [Fact]
    public async Task The_status_is_tied_to_the_service_name_like_the_buttons()
    {
        var html = await HomeAsync();

        Assert.Contains("aria-describedby=\"service-tripit\"", StatusOf(html, "tripit").Tag);
        Assert.Contains("role=\"status\"", StatusOf(html, "tripit").Tag);
    }

    [Fact]
    public async Task On_the_host_itself_with_nobody_signed_in_no_status_is_shown()
    {
        using var factory = new WebApplicationFactory<Program>();

        var html = await factory.CreateClient().GetStringAsync("/");

        Assert.DoesNotContain("data-connections", html);
        Assert.DoesNotContain("Not added", html);
    }
}
