using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Multiplex.Server.Mcp;
using Multiplex.Server.SignIn;
using Multiplex.Sites.WhatsApp;
using Multiplex.Sites.WhatsApp.Tests;
using Multiplex.Tests.Auth;
using Multiplex.Tests.Identity;
using Multiplex.Tests.Services.TripIt;
using Multiplex.Web.Services.WhatsApp;

namespace Multiplex.Tests.Services.WhatsApp;

/// <summary>
/// WhatsApp through its MCP address, on the real host with its real OAuth protection, against the stand-in account its
/// client tests use. Every value is invented.
/// </summary>
public sealed class WhatsAppMcpTests : IDisposable
{
    private const string Tool = WhatsAppServiceRegistration.Slug + "_";
    private static readonly string s_account = WhatsAppSignInDefinition.AccountIdOf(FakeWhatsApp.Phone);

    private readonly WhatsAppTestApp _app = new();
    private readonly McpTestClient _mcp;

    public WhatsAppMcpTests() => _mcp = _app.McpFor(s_account);

    public void Dispose() => _app.Dispose();

    private async Task<JsonElement> GoodAsync(string tool, object arguments)
    {
        var (isError, text) = await _mcp.CallAsync(Tool + tool, arguments);
        Assert.False(isError, text);
        return JsonDocument.Parse(text).RootElement;
    }

    private async Task<string> ErrorAsync(string tool, object arguments)
    {
        var (isError, text) = await _mcp.CallAsync(Tool + tool, arguments);
        Assert.True(isError, text);
        return text;
    }

    private async Task<string> TokenAsync(string chatId, string text) =>
        (await GoodAsync("send_message", new { chatId, text })).GetProperty("confirm_token").GetString()!;

    [Fact]
    public async Task It_offers_five_tools_and_only_one_changes_anything()
    {
        var tools = await _mcp.ListToolsAsync();

        Assert.Equal(["whatsapp_get_media", "whatsapp_list_chats", "whatsapp_read_messages", "whatsapp_search_messages", "whatsapp_send_message"],
            tools.Select(t => t.GetProperty("name").GetString()!).Order(StringComparer.Ordinal));
        Assert.All(tools, t =>
        {
            var sends = t.GetProperty("name").GetString() == Tool + "send_message";
            Assert.Equal(!sends, t.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
            Assert.Equal(sends, t.GetProperty("annotations").GetProperty("destructiveHint").GetBoolean());
        });
    }

    [Fact]
    public async Task Without_a_token_the_address_is_challenged()
    {
        var response = await new OAuthDriver(_app).InitializeAsync("/whatsapp/mcp", accessToken: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("scope=\"whatsapp\"", response.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task Chats_are_listed_and_one_is_read()
    {
        var chats = await GoodAsync("list_chats", new { query = "sam" });
        var chat = Assert.Single(chats.GetProperty("chats").EnumerateArray());
        Assert.Equal(FakeWhatsApp.Sam, chat.GetProperty("chatId").GetString());
        Assert.Equal("2027-01-01T10:40:00Z", chat.GetProperty("lastActivity").GetString());
        Assert.Equal(1, chats.GetProperty("total").GetInt32());

        var read = await GoodAsync("read_messages", new { chatId = FakeWhatsApp.Sam, limit = 2 });
        Assert.Equal(["voice", "file"], read.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("kind").GetString()));
        Assert.True(read.GetProperty("hasEarlier").GetBoolean());
        var earlier = await GoodAsync("read_messages", new { chatId = FakeWhatsApp.Sam, limit = 2, beforeMessageId = FakeWhatsApp.Voice });
        Assert.Equal("Are you free for dinner?", earlier.GetProperty("messages")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task All_chats_are_searched_or_only_one()
    {
        Assert.Equal(3, (await GoodAsync("search_messages", new { query = "dinner" })).GetProperty("messages").GetArrayLength());
        var one = (await GoodAsync("search_messages", new { query = "dinner", chatId = FakeWhatsApp.Club })).GetProperty("messages");
        Assert.Equal("Dinner after the hike?", Assert.Single(one.EnumerateArray()).GetProperty("text").GetString());
    }

    [Theory]
    [InlineData(FakeWhatsApp.Photo, "image", "image/jpeg")]
    [InlineData(FakeWhatsApp.Voice, "audio", "audio/ogg")]
    [InlineData(FakeWhatsApp.File, "resource", "application/pdf")]
    public async Task Media_comes_as_what_it_is(string messageId, string type, string mimeType)
    {
        var content = (await _mcp.SendAsync("tools/call", new { name = Tool + "get_media", arguments = new { messageId } })).Message!.Value.GetProperty("result").GetProperty("content");

        Assert.Contains(messageId, content[0].GetProperty("text").GetString());
        Assert.Equal(type, content[1].GetProperty("type").GetString());
        var media = type == "resource" ? content[1].GetProperty("resource") : content[1];
        Assert.Equal(mimeType, media.GetProperty("mimeType").GetString());
        Assert.Equal(FakeWhatsApp.MediaBytes, media.GetProperty(type == "resource" ? "blob" : "data").GetBytesFromBase64());
    }

    [Fact]
    public async Task A_message_is_shown_first_and_sent_once_when_confirmed()
    {
        var preview = await GoodAsync("send_message", new { chatId = FakeWhatsApp.Sam, text = " On my way " });
        Assert.Equal("Sam Example", preview.GetProperty("chat").GetProperty("name").GetString());
        Assert.Equal("On my way", preview.GetProperty("text").GetString());
        Assert.Empty(_app.Page.Sent);

        var confirmed = new { chatId = FakeWhatsApp.Sam, text = " On my way ", confirm_token = preview.GetProperty("confirm_token").GetString() };
        Assert.True((await GoodAsync("send_message", confirmed)).GetProperty("sent").GetBoolean());
        Assert.Equal([(FakeWhatsApp.Sam, "On my way")], _app.Page.Sent);

        Assert.Contains("already been used", await ErrorAsync("send_message", confirmed));
        Assert.Single(_app.Page.Sent);
    }

    [Theory]
    [InlineData(FakeWhatsApp.Club, "On my way")]
    [InlineData(FakeWhatsApp.Sam, "On my way!")]
    public async Task A_confirmation_is_only_for_the_chat_and_text_that_were_shown(string chatId, string text)
    {
        var token = await TokenAsync(FakeWhatsApp.Sam, "On my way");

        Assert.Contains("different request", await ErrorAsync("send_message", new { chatId, text, confirm_token = token }));
        Assert.Empty(_app.Page.Sent);
    }

    [Fact]
    public async Task A_confirmation_is_only_for_the_account_it_was_given_to()
    {
        var token = await TokenAsync(FakeWhatsApp.Sam, "On my way");

        foreach (var other in new[] { _app.McpFor("wa-0123456789abcdef"), _app.McpFor(s_account, TestPeople.Friend) })
        {
            var (isError, text) = await other.CallAsync(Tool + "send_message", new { chatId = FakeWhatsApp.Sam, text = "On my way", confirm_token = token });
            Assert.True(isError);
            Assert.Contains("different request", text);
        }
        Assert.Empty(_app.Page.Sent);
    }

    [Fact]
    public async Task A_page_that_does_not_open_for_a_confirmed_message_says_that_nothing_was_sent()
    {
        var token = await TokenAsync(FakeWhatsApp.Sam, "Hello");
        // The chat is looked up again first; the page is gone when the message should go out.
        _app.Page.Instead = (o, _) =>
        {
            if (o == "chat") _app.Pages.SignedOut = true;
            return null;
        };

        Assert.Contains("Nothing was sent", await ErrorAsync("send_message", new { chatId = FakeWhatsApp.Sam, text = "Hello", confirm_token = token }));
        Assert.Empty(_app.Page.Sent);
    }

    [Fact]
    public async Task All_Services_reads_and_sends_as_the_persons_own_account()
    {
        await _app.Services.GetRequiredService<SiteAccountIndex>()
            .UpsertAsync(TestPeople.OwnerOf(TestPeople.Owner), new SiteAccount(WhatsAppServiceRegistration.Slug, s_account, [], FakeWhatsApp.Phone), CancellationToken.None);
        var all = await _app.AllServicesAsync();

        var (_, preview) = await all.CallAsync(Tool + "send_message", new { chatId = FakeWhatsApp.Sam, text = "Hello" });
        var token = JsonDocument.Parse(preview).RootElement.GetProperty("confirm_token").GetString();
        var (isError, text) = await all.CallAsync(Tool + "send_message", new { chatId = FakeWhatsApp.Sam, text = "Hello", confirm_token = token });

        Assert.False(isError, text);
        Assert.Equal([(FakeWhatsApp.Sam, "Hello")], _app.Page.Sent);
        Assert.All(_app.Pages.Used, u => Assert.Equal((TestPeople.OwnerOf(TestPeople.Owner), s_account), u));
    }

    [Fact]
    public async Task A_message_that_cannot_be_sent_gets_no_token()
    {
        Assert.Contains("cannot send messages", await ErrorAsync("send_message", new { chatId = FakeWhatsApp.ClubAdmins, text = "Hello" }));
        Assert.Contains("No chat", await ErrorAsync("send_message", new { chatId = "15555550199@c.us", text = "Hello" }));
        Assert.Contains("Nothing was sent", await ErrorAsync("send_message", new { chatId = FakeWhatsApp.Sam, text = " " }));
    }

    [Fact]
    public async Task A_message_that_may_have_been_sent_is_reported_as_such()
    {
        var token = await TokenAsync(FakeWhatsApp.Sam, "Hello");
        _app.Page.Instead = (o, _) => o == "send" ? FakeWhatsApp.Refusal("unchecked") : null;

        Assert.Contains("may or may not have been sent", await ErrorAsync("send_message", new { chatId = FakeWhatsApp.Sam, text = "Hello", confirm_token = token }));
    }

    [Fact]
    public async Task Each_call_uses_the_page_of_its_own_person_and_account()
    {
        const string other = "wa-0123456789abcdef";

        await GoodAsync("list_chats", new { });
        await _app.McpFor(other, TestPeople.Friend).CallAsync(Tool + "list_chats", new { });

        Assert.Equal([(TestPeople.OwnerOf(TestPeople.Owner), s_account), (TestPeople.OwnerOf(TestPeople.Friend), other)], _app.Pages.Used);
    }

    [Theory]
    [InlineData(null, "no longer linked")]
    [InlineData("{}", "try again shortly")]
    public async Task A_page_found_signed_out_is_checked_by_the_host_before_the_person_must_act(string? snapshot, string expected)
    {
        _app.Pages.SignedOut = true;
        _app.Refresher.Next = () => snapshot;

        Assert.Contains(expected, await ErrorAsync("list_chats", new { }));
        Assert.Equal(1, _app.Refresher.Calls);
    }

    [Fact]
    public async Task A_check_that_fails_shows_nothing_of_its_cause()
    {
        _app.Pages.SignedOut = true;
        _app.Refresher.Next = () => throw new InvalidOperationException("page content");

        var error = await ErrorAsync("list_chats", new { });

        Assert.Contains("try again shortly", error);
        Assert.DoesNotContain("page content", error);
    }

    [Fact]
    public void The_host_gives_it_its_browser()
    {
        using var host = new AuthTestApp();

        Assert.IsType<WhatsAppPages>(host.Services.GetRequiredService<IWhatsAppPages>());
    }

    [Fact]
    public async Task An_account_the_server_has_no_profile_for_opens_no_browser()
    {
        using var host = new AuthTestApp();
        var pages = host.Services.GetRequiredService<IWhatsAppPages>();

        var owner = TestPeople.OwnerOf(TestPeople.Owner);

        var error = await Assert.ThrowsAsync<SiteUnavailableException>(() =>
            pages.UseAsync(owner, s_account, w => w.GetStateAsync(CancellationToken.None), CancellationToken.None));

        Assert.Contains("keeps no WhatsApp sign-in", error.Message);
        // The profile is free for a sign-in again.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var held = await host.Services.GetRequiredService<SiteBrowserManager>().LockAccountAsync(owner, WhatsAppServiceRegistration.Slug, s_account, timeout.Token);
    }

    [Fact]
    public void A_page_of_another_or_no_account_is_not_this_accounts()
    {
        Assert.True(WhatsAppSignInDefinition.IsAccount(new WhatsAppState(true, FakeWhatsApp.Phone, false, true), s_account));
        Assert.False(WhatsAppSignInDefinition.IsAccount(new WhatsAppState(true, "+15555550199", false, true), s_account));
        Assert.False(WhatsAppSignInDefinition.IsAccount(new WhatsAppState(false, null, false, false), s_account));
    }
}

/// <summary>The real app with its OAuth protection, the stand-in account and a scripted refresher.</summary>
internal sealed class WhatsAppTestApp : AuthTestApp
{
    private readonly ConcurrentDictionary<string, Task<string>> _tokens = new();

    public FakeWhatsApp Page { get; } = new();
    public FakePages Pages { get; }
    public FakeRefresher Refresher { get; } = new();

    public WhatsAppTestApp() => Pages = new FakePages(Page);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IWhatsAppPages>();
            services.AddSingleton<IWhatsAppPages>(Pages);
            services.RemoveAll<ISiteSessionRefresher>();
            services.AddSingleton<ISiteSessionRefresher>(Refresher);
        });
    }

    /// <summary>An MCP client connected by <paramref name="person"/> to the WhatsApp account <paramref name="accountId"/>.</summary>
    public McpTestClient McpFor(string accountId, string person = TestPeople.Owner) =>
        new(CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }),
            () => _tokens.GetOrAdd(person + "/" + accountId, async _ =>
                (await new OAuthDriver(this, person).ConnectAsync(OAuthDriver.Account(accountId, WhatsAppServiceRegistration.Slug),
                    BaseUrl + "/whatsapp/mcp", WhatsAppServiceRegistration.Slug)).AccessToken),
            "/whatsapp/mcp");

    /// <summary>An MCP client on All Services, connected by the owner.</summary>
    public async Task<McpTestClient> AllServicesAsync()
    {
        const string resource = BaseUrl + "/all/mcp";
        var driver = new OAuthDriver(this, TestPeople.Owner);
        var clientId = await driver.RegisterAsync();
        var pkce = OAuthDriver.NewPkce();
        var exchange = OAuthDriver.CodeExchange(clientId, await driver.CodeAsync(OAuthDriver.AuthorizeParameters(clientId, pkce, resource: resource), account: null, "all"), pkce);
        exchange["resource"] = resource;
        var token = (await driver.TokenAsync(exchange)).Item2.GetProperty("access_token").GetString()!;
        return new(CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }), () => Task.FromResult(token), "/all/mcp");
    }

    public sealed class FakePages(FakeWhatsApp page) : IWhatsAppPages
    {
        public ConcurrentQueue<(string Owner, string AccountId)> Used { get; } = new();
        public bool SignedOut { get; set; }

        public Task<T> UseAsync<T>(string owner, string accountId, Func<WhatsAppClient, Task<T>> call, CancellationToken ct)
        {
            Used.Enqueue((owner, accountId));
            return SignedOut ? throw new WhatsAppSignedOutException() : call(new WhatsAppClient(page));
        }
    }

    public sealed class FakeRefresher : ISiteSessionRefresher
    {
        public Func<string?> Next { get; set; } = () => "{}";
        public int Calls { get; private set; }

        public Task<string?> RefreshAsync(string owner, string site, string accountId, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(Next());
        }
    }
}
