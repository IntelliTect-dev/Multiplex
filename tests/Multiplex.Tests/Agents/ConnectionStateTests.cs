using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Multiplex.Server.Auth;
using Multiplex.Server.Auth.Store;
using Multiplex.Tests.Auth;
using Multiplex.Tests.Identity;
using Multiplex.Tests.Services.TripIt;
using Multiplex.Tests.Tools;
using Multiplex.Web.Agents;

namespace Multiplex.Tests.Agents;

/// <summary>
/// The home page tells a service never added from one connected, one whose calls work or fail, and one that must sign in
/// again (#506). Agents connect through the real OAuth endpoints and call real tools over MCP.
/// </summary>
public sealed class ConnectionStateTests : IDisposable
{
    private const string Slug = ToolsTestApp.Slug;
    private const string Resource = AuthTestApp.BaseUrl + "/" + Slug + "/mcp";
    private readonly ToolsTestApp _app = new();
    private readonly OAuthDriver _claude;

    public ConnectionStateTests() => _claude = new OAuthDriver(_app);

    public void Dispose() => _app.Dispose();

    private Task<OAuthDriver.Tokens> ConnectAsync() => _claude.ConnectAsync(resource: Resource, slug: Slug);

    private async Task<bool> CallAsync(OAuthDriver.Tokens tokens, string tool, object? arguments = null) =>
        (await new McpTestClient(_app.Client(), () => Task.FromResult(tokens.AccessToken), path: $"/{Slug}/mcp").CallAsync(tool, arguments)).IsError;

    private async Task CallWellAsync(OAuthDriver.Tokens tokens) => Assert.False(await CallAsync(tokens, "echo_whoami", new { note = "hi" }));

    private async Task CallBadlyAsync(OAuthDriver.Tokens tokens) => Assert.True(await CallAsync(tokens, "echo_fail"));

    private async Task<string> RowHtmlAsync(string email = TestPeople.Owner) =>
        Regex.Match(await (await _app.SignedInClientAsync(email)).GetStringAsync("/"), $"(?s)<li data-service=\"{Slug}\">(.*?)</li>").Groups[1].Value;

    /// <summary>The service row on the home page: its status text and its Claude button.</summary>
    private async Task<(string Status, string Button, string Href)> RowAsync(string email = TestPeople.Owner)
    {
        var row = await RowHtmlAsync(email);
        var status = Regex.Match(row, "(?s)<span[^>]*data-connections[^>]*>(.*?)</span>").Groups[1].Value;
        var button = Regex.Match(row, "(?s)<a [^>]*href=\"([^\"]*)\"[^>]*data-agent=\"Claude\"[^>]*>(.*?)</a>");
        return (WebUtility.HtmlDecode(status.Trim()), button.Groups[2].Value, WebUtility.HtmlDecode(button.Groups[1].Value));
    }

    [Fact]
    public async Task A_service_never_added_offers_to_add_it()
    {
        var row = await RowAsync();

        Assert.Equal("Not added", row.Status);
        Assert.Equal("Add to Claude", row.Button);
        Assert.Contains("modal=add-custom-connector", row.Href);
    }

    [Fact]
    public async Task A_connected_service_is_managed_instead_of_added_again()
    {
        await ConnectAsync();

        Assert.Equal(("Connected: Claude", "Manage in Claude", "https://claude.ai/customize/connectors"), await RowAsync());
    }

    [Fact]
    public async Task A_call_that_succeeds_shows_the_connection_works_and_how_long_ago()
    {
        await CallWellAsync(await ConnectAsync());

        Assert.Equal("Connected: Claude (working, last used just now)", (await RowAsync()).Status);
        _app.Clock.Advance(TimeSpan.FromMinutes(7));
        Assert.Equal("Connected: Claude (working, last used 7 minutes ago)", (await RowAsync()).Status);
    }

    [Fact]
    public async Task The_latest_call_decides_whether_the_connection_works()
    {
        var tokens = await ConnectAsync();
        await CallWellAsync(tokens);
        _app.Clock.Advance(TimeSpan.FromMinutes(1));

        await CallBadlyAsync(tokens);
        Assert.Equal("Connected: Claude (last call failed just now)", (await RowAsync()).Status);

        _app.Clock.Advance(TimeSpan.FromMinutes(1));
        await CallWellAsync(tokens);
        Assert.Equal("Connected: Claude (working, last used just now)", (await RowAsync()).Status);
    }

    [Fact]
    public async Task Calls_that_go_like_the_last_one_are_saved_at_most_every_five_minutes()
    {
        var tokens = await ConnectAsync();
        await CallWellAsync(tokens);
        var first = await LastSuccessAsync();

        _app.Clock.Advance(TimeSpan.FromMinutes(4));
        await CallWellAsync(tokens);
        Assert.Equal(first, await LastSuccessAsync());

        _app.Clock.Advance(TimeSpan.FromMinutes(1));
        await CallWellAsync(tokens);
        Assert.Equal(first!.Value.AddMinutes(5), await LastSuccessAsync());
    }

    private Task<DateTimeOffset?> LastSuccessAsync() => _app.Services.GetRequiredService<IAuthStore>()
        .ReadAsync(s => s.Connections.Values.Single().LastSuccessAt, CancellationToken.None);

    [Fact]
    public async Task When_the_site_sign_in_ends_the_row_asks_to_sign_in_again()
    {
        await CallWellAsync(await ConnectAsync());

        await _claude.Revoker.RevokeAccountAsync(await _claude.OwnerAsync(), Slug, "acct-1", CancellationToken.None);

        // Claude still has the connector and refuses to add its address twice, so the button opens its connectors.
        Assert.Equal(("Sign in again: Claude", "Reconnect in Claude", "https://claude.ai/customize/connectors"), await RowAsync());
    }

    [Fact]
    public async Task Connecting_again_forgets_how_the_old_connections_calls_went()
    {
        var tokens = await ConnectAsync();
        await CallBadlyAsync(tokens);
        var pkce = OAuthDriver.NewPkce();
        var code = await _claude.CodeAsync(OAuthDriver.AuthorizeParameters(tokens.ClientId, pkce, resource: Resource), OAuthDriver.Account(site: Slug), Slug);
        var exchange = OAuthDriver.CodeExchange(tokens.ClientId, code, pkce);
        exchange["resource"] = Resource;

        Assert.Equal(HttpStatusCode.OK, (await _claude.TokenAsync(exchange)).Status);

        Assert.Equal("Connected: Claude", (await RowAsync()).Status);
    }

    [Fact]
    public async Task A_renewed_token_keeps_how_the_calls_went()
    {
        var tokens = await ConnectAsync();
        await CallWellAsync(tokens);

        Assert.Equal(HttpStatusCode.OK, (await _claude.TokenAsync(OAuthDriver.Refresh(tokens.ClientId, tokens.RefreshToken))).Status);

        Assert.Equal("Connected: Claude (working, last used just now)", (await RowAsync()).Status);
    }

    [Fact]
    public async Task An_agent_that_gives_up_its_own_sign_in_is_no_longer_added()
    {
        var tokens = await ConnectAsync();

        await _claude.Http.PostAsync("/oauth/revoke", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["token"] = tokens.RefreshToken,
            ["client_id"] = tokens.ClientId,
        }));

        Assert.Equal("Not added", (await RowAsync()).Status);
    }

    [Fact]
    public async Task A_sign_in_that_lapses_from_disuse_is_shown_for_ninety_days_and_then_forgotten()
    {
        await CallWellAsync(await ConnectAsync());

        _app.Clock.Advance(TimeSpan.FromDays(90)); // How long the sign-in lasts unused.
        Assert.Equal("Sign in again: Claude", (await RowAsync()).Status);
        _app.Clock.Advance(TimeSpan.FromDays(89));
        Assert.Equal("Sign in again: Claude", (await RowAsync()).Status);
        _app.Clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal("Not added", (await RowAsync()).Status);
        // The next write drops it from the store too.
        Assert.Equal(0, await _app.Services.GetRequiredService<IAuthStore>()
            .WriteAsync(s => StoreWrite.Unchanged(s.Connections.Count), CancellationToken.None));
    }

    [Fact]
    public async Task A_revoked_connection_is_forgotten_ninety_days_after_it_was_revoked()
    {
        await ConnectAsync();
        _app.Clock.Advance(TimeSpan.FromDays(10));
        await _claude.Revoker.RevokeAccountAsync(await _claude.OwnerAsync(), Slug, "acct-1", CancellationToken.None);

        _app.Clock.Advance(TimeSpan.FromDays(89));
        Assert.Equal("Sign in again: Claude", (await RowAsync()).Status);
        _app.Clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal("Not added", (await RowAsync()).Status);
    }

    [Fact]
    public async Task Giving_up_one_of_two_sign_ins_keeps_what_is_known_of_the_other()
    {
        // Two Claude accounts of one person: the same client id, two sign-ins.
        var kept = await ConnectAsync();
        await CallWellAsync(kept);
        var store = _app.Services.GetRequiredService<IAuthStore>();
        await store.WriteAsync(s =>
        {
            var other = s.Grants.Values.Single() with { Id = "other" };
            s.Grants["other"] = other;
            s.RefreshTokens[OAuthCrypto.Hash("other-token")] = new RefreshTokenRecord("other", other.ClientId, _app.Clock.GetUtcNow().AddDays(90));
            return StoreWrite.Changed(0);
        }, CancellationToken.None);

        await _claude.Http.PostAsync("/oauth/revoke", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["token"] = "other-token",
            ["client_id"] = kept.ClientId,
        }));

        Assert.False(await store.ReadAsync(s => s.Grants.ContainsKey("other"), CancellationToken.None));
        Assert.Equal("Connected: Claude (working, last used just now)", (await RowAsync()).Status);
    }

    [Fact]
    public async Task An_agent_that_gives_up_its_sign_in_takes_its_older_ended_ones_along()
    {
        await ConnectAsync();
        await _claude.Revoker.RevokeAccountAsync(await _claude.OwnerAsync(), Slug, "acct-1", CancellationToken.None);
        // The same agent, registered as another client, as one that registers anew for each connector does.
        await _app.Services.GetRequiredService<IAuthStore>().WriteAsync(s =>
        {
            var (key, old) = s.Connections.Single();
            s.Connections.Remove(key);
            s.Connections[AgentConnectionRecord.KeyOf(old.Owner, old.Site, "older")] = old with { ClientId = "older" };
            return StoreWrite.Changed(0);
        }, CancellationToken.None);
        var tokens = await ConnectAsync();

        await _claude.Http.PostAsync("/oauth/revoke", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["token"] = tokens.RefreshToken,
            ["client_id"] = tokens.ClientId,
        }));

        Assert.Equal("Not added", (await RowAsync()).Status);
    }

    [Fact]
    public async Task A_connected_row_can_still_add_the_service_again()
    {
        const string hiddenLink = "<a class=\"add-again\" hidden";
        Assert.Equal(3, Regex.Count(await RowHtmlAsync(), hiddenLink)); // Claude, ChatGPT and Gemini

        await ConnectAsync();

        var link = Regex.Match(await RowHtmlAsync(), "<a class=\"add-again\"[^>]*data-add-again=\"Claude\"[^>]*>").Value;
        Assert.Contains("modal=add-custom-connector", link);
        Assert.DoesNotContain("hidden", link);
        Assert.Equal(2, Regex.Count(await RowHtmlAsync(), hiddenLink));
    }

    [Fact]
    public async Task A_note_that_cannot_be_saved_never_fails_the_call()
    {
        var notes = new AgentCallNotes(new BrokenStore(), _app.Clock, NullLogger<AgentCallNotes>.Instance);

        await notes.NoteAsync(Caller(), succeeded: true);
    }

    [Fact]
    public async Task Parallel_calls_are_noted_once()
    {
        using var store = new CountingStore(_app.Clock);
        await store.WriteAsync(s =>
        {
            s.Grants["g"] = new GrantRecord("g", "c", Slug, null, Resource, "", _app.Clock.GetUtcNow(), "o", "Claude");
            s.RefreshTokens["r"] = new RefreshTokenRecord("g", "c", _app.Clock.GetUtcNow().AddDays(1));
            return StoreWrite.Changed(0);
        }, CancellationToken.None);
        var notes = new AgentCallNotes(store, _app.Clock, NullLogger<AgentCallNotes>.Instance);
        var held = new TaskCompletionSource();
        store.Hold = held.Task;
        var holding = store.WriteAsync(_ => StoreWrite.Changed(0), CancellationToken.None);
        // All ask whether to note before any does.
        var calls = Enumerable.Range(0, 8).Select(_ => notes.NoteAsync(Caller(), succeeded: true)).ToList();
        held.SetResult();
        await Task.WhenAll([holding, .. calls]);

        Assert.Equal(3, store.Saves); // The grant, the write that held the store, and one note.
    }

    private static ClaimsPrincipal Caller() => new(new ClaimsIdentity(
        [new Claim(SiteClaims.Owner, "o"), new Claim(SiteClaims.Site, Slug), new Claim(SiteClaims.ClientId, "c")]));

    private sealed class BrokenStore : IAuthStore
    {
        public Task<T> ReadAsync<T>(Func<AuthState, T> read, CancellationToken ct) => Task.FromException<T>(new CryptographicException("no key"));
        public Task<T> WriteAsync<T>(Func<AuthState, StoreWrite<T>> write, CancellationToken ct) => Task.FromException<T>(new CryptographicException("no key"));
    }

    private sealed class CountingStore(TimeProvider time) : AuthStoreBase(time)
    {
        public int Saves { get; private set; }
        public Task Hold { get; set; } = Task.CompletedTask;
        protected override Task<AuthState> LoadAsync(CancellationToken ct) => Task.FromResult(new AuthState());
        protected override async Task SaveAsync(AuthState state, CancellationToken ct)
        {
            Saves++;
            await Hold;
        }
    }

    [Fact]
    public async Task The_status_address_answers_for_the_signed_in_person_alone()
    {
        await CallWellAsync(await ConnectAsync());

        var mine = JsonDocument.Parse(await (await _app.SignedInClientAsync()).GetStringAsync(ConnectionStatusEndpoint.Path)).RootElement;
        var agent = Assert.Single(mine.GetProperty(Slug).EnumerateArray());
        Assert.Equal("Claude", agent.GetProperty("name").GetString());
        Assert.True(agent.GetProperty("connected").GetBoolean());
        Assert.Equal("Claude (working, last used just now)", agent.GetProperty("label").GetString());

        Assert.Equal("{}", await (await _app.SignedInClientAsync(TestPeople.Friend)).GetStringAsync(ConnectionStatusEndpoint.Path));
        Assert.Equal("Not added", (await RowAsync(TestPeople.Friend)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Client().GetAsync(ConnectionStatusEndpoint.Path)).StatusCode);
    }
}
