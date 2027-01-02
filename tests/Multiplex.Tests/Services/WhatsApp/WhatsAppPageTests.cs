using Multiplex.Sites.WhatsApp;
using Multiplex.Web.Services.WhatsApp;
using PuppeteerSharp;

namespace Multiplex.Tests.Services.WhatsApp;

/// <summary>
/// The page script in a real browser, on a stand-in for WhatsApp Web with the page modules the real one was seen to have,
/// and the sign-in that reads it. Every request is answered here, so nothing reaches WhatsApp; every value is invented.
/// </summary>
public sealed class WhatsAppPageTests : IAsyncLifetime
{
    private const string Sam = "15555550111@c.us";
    private const string Club = "1203630001@g.us";
    private static readonly CancellationToken s_ct = CancellationToken.None;

    /// <summary>WhatsApp Web's modules, as far as the script uses them.</summary>
    private const string SignedInPage =
        """
        <div id="pane-side"></div>
        <script>
        const id = (user, server) => ({ user, server, _serialized: user + '@' + server });
        const sam = id('15555550111', 'c.us'), club = id('1203630001', 'g.us'), locked = id('15555550133', 'c.us'), lid = id('777', 'lid');
        const models = list => ({ getModelsArray: () => list, get: k => list.find(x => x.id._serialized === (k?._serialized ?? k)) });
        window.sends = [];
        window.ack = 1;
        window.store = { earlier: [] };
        const msg = (chat, key, t, more) => ({ id: { remote: chat, fromMe: false, _serialized: 'false_' + chat._serialized + '_' + key }, from: chat, t, type: 'chat', ...more });
        const chat = (wid, title, t, list, more) => ({ id: wid, formattedTitle: title, t, unreadCount: 0, archive: false, msgs: models(list), ...more });
        const chats = [
          chat(club, 'Hiking club', 200, [
            msg(club, 'JOIN', 100, { type: 'gp2' }),
            msg(club, 'A', 110, { body: 'Dinner?', author: lid, quotedStanzaID: 'Q' }),
            msg(club, 'P', 120, { type: 'image', body: 'thumbnail', caption: 'The lake', mimetype: 'image/jpeg', size: 5, directPath: '/p', mediaKey: 'k' }),
            msg(club, 'ONCE', 130, { type: 'image', isViewOnce: true, mimetype: 'image/jpeg', size: 5, directPath: '/p', mediaKey: 'k' }),
            msg(club, 'GONE', 140, { type: 'ptt', mimetype: 'audio/ogg; codecs=opus', size: 5, duration: '7', directPath: '/404', mediaKey: 'k' }),
          ], { mute: { isMuted: true } }),
          chat(sam, 'Sam Example', 300, [msg(sam, 'C', 300, { body: 'c' })], { unreadCount: -1 }),
          chat(locked, 'Secret', 400, [msg(locked, 'S', 400, { body: 'secret' })], { isLocked: true }),
          chat(id('status', 'broadcast'), 'Status', 500, []),
        ];
        store.earlier = [msg(sam, 'B', 200, { body: 'b' }), msg(sam, 'A', 100, { body: 'a' })];
        const all = () => chats.flatMap(c => c.msgs.getModelsArray());
        const modules = {
          WAWebUserPrefsMeUser: { getMaybeMePnUser: () => id('15555550100', 'c.us') },
          WAWebSocketModel: { Socket: { state: 'CONNECTED', hasSynced: true } },
          WAWebApiContact: { getPhoneNumber: l => l._serialized === lid._serialized ? id('15555550144', 'c.us') : null },
          WAWebCollections: {
            Chat: models(chats),
            Contact: models([{ id: sam, name: 'Sam Example' }, { id: lid, pushname: 'Kim' }]),
            Msg: {
              get: k => all().find(m => m.id._serialized === k),
              getMessagesById: async () => ({ messages: [] }),
              search: async (q, page, limit, chatId) => ({ eof: page > 1, messages: all().filter(m => m.body?.includes(q) && (!chatId || m.id.remote === chatId)) }),
            },
          },
          WAWebChatLoadMessages: { loadEarlierMsgs: async ({ chat }) => {
            const next = chat.id === sam ? store.earlier.shift() : null;
            if (next) chat.msgs.getModelsArray().unshift(next);
            return next ? [next] : [];
          } },
          WAWebDownloadManager: { downloadManager: { downloadAndMaybeDecrypt: async o => {
            if (o.directPath === '/404') throw new Error('MediaNotFoundError 404');
            return new Uint8Array([1, 2, 3, 250, 255]).buffer;
          } } },
          WAWebSendTextMsgChatAction: { sendTextMsgToChat: (chat, body) => {
            sends.push(body);
            if (window.ack === null) return Promise.reject(new Error('broken'));
            chat.msgs.getModelsArray().push(msg(chat.id, 'SENT', 999, { body, ack: window.ack, id: { remote: chat.id, fromMe: true, _serialized: 'true_' + chat.id._serialized + '_SENT' } }));
            return Promise.resolve();
          } },
        };
        window.require = name => { if (!modules[name]) throw new Error('unknown'); return modules[name]; };
        </script>
        """;

    private const string SignedOutPage =
        """
        <style>body { margin: 0 }</style><div style="padding-left: 176px"><canvas aria-label="Scan this QR code" width="228" height="228"></canvas></div>
        <script>
        window.require = name => ({ WAWebUserPrefsMeUser: { getMaybeMePnUser: () => null }, WAWebSocketModel: { Socket: { state: 'UNPAIRED', hasSynced: false } } })[name];
        </script>
        """;

    private readonly WhatsAppSignInDefinition _signIn = new() { SyncTimeout = TimeSpan.FromSeconds(1) };
    private IBrowser? _browser;
    private IPage _page = null!;
    private WhatsAppClient _client = null!;

    public async Task InitializeAsync()
    {
        if (ChromiumLocator.Path is null) return;
        _browser = await Puppeteer.LaunchAsync(new LaunchOptions
        {
            HeadlessMode = HeadlessMode.True,
            ExecutablePath = ChromiumLocator.Path,
            // Also what a page's requests do not cover, such as an early connection: no name resolves, and no proxy is used.
            Args = ["--no-first-run", "--no-default-browser-check", "--no-proxy-server", "--host-resolver-rules=\"MAP * ~NOTFOUND\""],
        });
        _page = await _browser.NewPageAsync();
        _client = new WhatsAppClient(new WhatsAppPage(_page));
    }

    public async Task DisposeAsync()
    {
        if (_browser is not null) await _browser.DisposeAsync();
    }

    private async Task OpenAsync(string html)
    {
        await _page.SetRequestInterceptionAsync(true);
        _page.Request += async (_, e) => await e.Request.RespondAsync(new ResponseData { ContentType = "text/html; charset=utf-8", Body = "<!doctype html><body>" + html });
        await _page.GoToAsync(WhatsAppPage.Origin + "/");
    }

    [ChromiumFact]
    public async Task Chats_come_newest_first_without_locked_ones_or_status()
    {
        await OpenAsync(SignedInPage);

        var all = await _client.ListChatsAsync(null, false, false, 0, 10, s_ct);

        Assert.Equal([Sam, Club], all.Chats.Select(c => c.ChatId));
        Assert.Equal(("+15555550111", true, 0), (all.Chats[0].Phone, all.Chats[0].MarkedUnread, all.Chats[0].UnreadCount));
        Assert.True(all.Chats[1] is { IsGroup: true, Muted: true, CanSend: true });
        Assert.Equal(Club, (await _client.ListChatsAsync("hiking", false, false, 0, 10, s_ct)).Chats.Single().ChatId);
        Assert.Equal(Sam, (await _client.ListChatsAsync("555-0111", false, false, 0, 10, s_ct)).Chats.Single().ChatId);
        Assert.Equal(Sam, (await _client.ListChatsAsync(null, true, false, 0, 10, s_ct)).Chats.Single().ChatId);
        Assert.Empty((await _client.ListChatsAsync(null, false, true, 0, 10, s_ct)).Chats);
        await Assert.ThrowsAsync<SiteNotFoundException>(() => _client.ReadMessagesAsync("15555550133@c.us", null, 10, s_ct));
    }

    [ChromiumFact]
    public async Task Messages_are_read_back_as_far_as_asked()
    {
        await OpenAsync(SignedInPage);

        var newest = await _client.ReadMessagesAsync(Sam, null, 1, s_ct);
        Assert.Equal(["c"], newest.Messages.Select(m => m.Text));
        Assert.True(newest.HasEarlier);
        var rest = await _client.ReadMessagesAsync(Sam, newest.Messages[0].MessageId, 10, s_ct);
        Assert.Equal(["a", "b"], rest.Messages.Select(m => m.Text));
        Assert.False(rest.HasEarlier);
        await Assert.ThrowsAsync<SiteNotFoundException>(() => _client.ReadMessagesAsync(Sam, "none", 10, s_ct));
    }

    [ChromiumFact]
    public async Task A_message_says_who_wrote_it_and_what_it_is()
    {
        await OpenAsync(SignedInPage);

        var messages = (await _client.ReadMessagesAsync(Club, null, 10, s_ct)).Messages;

        Assert.Equal(["text", "photo", "photo", "voice"], messages.Select(m => m.Kind));
        Assert.Equal(("Kim", "+15555550144", "Q", "Hiking club"), (messages[0].SenderName, messages[0].SenderPhone, messages[0].QuotedMessageId, messages[0].ChatName));
        Assert.Equal("The lake", messages[1].Text);
        Assert.True(messages[2].ViewOnce);
        Assert.Equal(7, messages[3].DurationSeconds);
    }

    [ChromiumFact]
    public async Task A_search_covers_every_open_chat_or_one()
    {
        await OpenAsync(SignedInPage);

        Assert.Equal(["c"], (await _client.SearchMessagesAsync("c", null, 1, 10, s_ct)).Messages.Select(m => m.Text));
        var other = await _client.SearchMessagesAsync("c", Club, 2, 10, s_ct);
        Assert.Equal((0, false), (other.Messages.Count, other.HasMore));
    }

    [ChromiumFact]
    public async Task Media_is_read_whole_or_refused_with_the_reason()
    {
        await OpenAsync(SignedInPage);
        Task<WhatsAppMedia> Get(string key, long most = 100) => _client.GetMediaAsync($"false_{Club}_{key}", most, s_ct);

        Assert.Equal([1, 2, 3, 250, 255], (await Get("P")).Data);
        Assert.Contains("at most 4", (await Assert.ThrowsAsync<WhatsAppInputException>(() => Get("P", 4))).Message);
        Assert.Contains("view-once", (await Assert.ThrowsAsync<WhatsAppInputException>(() => Get("ONCE"))).Message);
        Assert.Contains("no longer has", (await Assert.ThrowsAsync<WhatsAppInputException>(() => Get("GONE"))).Message);
        Assert.Contains("no photo", (await Assert.ThrowsAsync<WhatsAppInputException>(() => Get("A"))).Message);
        Assert.StartsWith("No message", (await Assert.ThrowsAsync<SiteNotFoundException>(() => _client.GetMediaAsync("false_15555550133@c.us_S", 100, s_ct))).Message);
    }

    [ChromiumFact]
    public async Task A_message_is_sent_once_and_read_back()
    {
        await OpenAsync(SignedInPage);

        var sent = await _client.SendTextAsync(Sam, "On my way", s_ct);

        Assert.Equal((true, "On my way"), (sent.FromMe, sent.Text));
        Assert.Equal(["On my way"], await _page.EvaluateExpressionAsync<string[]>("sends"));
    }

    [ChromiumTheory]
    [InlineData("-1")]
    [InlineData("null")]
    public async Task A_send_that_WhatsApp_does_not_take_is_reported_as_unsure(string ack)
    {
        await OpenAsync(SignedInPage);
        await _page.EvaluateExpressionAsync($"window.ack = {ack}");

        await Assert.ThrowsAsync<WhatsAppSendUncheckedException>(() => _client.SendTextAsync(Sam, "On my way", s_ct));
        Assert.Single(await _page.EvaluateExpressionAsync<string[]>("sends"));
    }

    [ChromiumFact]
    public async Task An_older_message_with_the_same_text_does_not_confirm_a_new_one()
    {
        await OpenAsync(SignedInPage);
        await _page.EvaluateExpressionAsync(
            "chats[1].msgs.getModelsArray().unshift(msg(sam, 'OLD', 1, { body: 'Again', ack: 3, id: { remote: sam, fromMe: true, _serialized: 'true_old' } })); window.ack = null");

        // Nothing new appears in the chat, and then one that failed.
        await Assert.ThrowsAsync<WhatsAppSendUncheckedException>(() => _client.SendTextAsync(Sam, "Again", s_ct));
        await _page.EvaluateExpressionAsync("window.ack = -1");
        await Assert.ThrowsAsync<WhatsAppSendUncheckedException>(() => _client.SendTextAsync(Sam, "Again", s_ct));

        var mine = (await _client.ReadMessagesAsync(Sam, null, 10, s_ct)).Messages.Where(m => m.FromMe);
        Assert.Equal(["read", "failed"], mine.Select(m => m.Status));
    }

    [ChromiumFact]
    public async Task A_chat_the_person_cannot_write_in_gets_no_message()
    {
        await OpenAsync(SignedInPage);
        await _page.EvaluateExpressionAsync("chats[0].isReadOnly = true");

        await Assert.ThrowsAsync<WhatsAppInputException>(() => _client.SendTextAsync(Club, "On my way", s_ct));
        Assert.Empty(await _page.EvaluateExpressionAsync<string[]>("sends"));
    }

    [ChromiumFact]
    public async Task A_page_part_that_is_gone_is_named()
    {
        await OpenAsync(SignedInPage);
        await _page.EvaluateExpressionAsync("delete modules.WAWebChatLoadMessages");

        Assert.Contains("WAWebChatLoadMessages", (await Assert.ThrowsAsync<SiteLayoutChangedException>(() => _client.ReadMessagesAsync(Sam, null, 1, s_ct))).Message);
    }

    [ChromiumFact]
    public async Task A_page_elsewhere_is_never_asked()
    {
        await Assert.ThrowsAsync<SiteUnavailableException>(() => _client.GetStateAsync(s_ct));
        Assert.False(WhatsAppPage.IsWhatsApp("https://web.whatsapp.com.example.test/"));
    }

    [ChromiumFact]
    public async Task The_sign_in_sees_the_account_and_keeps_nothing_but_its_mark()
    {
        await OpenAsync(SignedInPage);

        var account = await _signIn.TryGetSignedInAccountAsync(_page, s_ct);

        Assert.Equal(WhatsAppSignInDefinition.AccountIdOf("+15555550100"), account!.AccountId);
        Assert.DoesNotContain("5555550100", account.AccountId);
        Assert.Equal("+15555550100", account.DisplayName);
        Assert.False(await _signIn.IsSignedOutAsync(_page));
        Assert.Equal($$"""{"account":"{{account.AccountId}}"}""", await _signIn.CaptureSnapshotAsync(_page, s_ct));
    }

    [ChromiumFact]
    public async Task The_QR_code_means_signed_out_and_fits_a_phones_width()
    {
        await _page.SetViewportAsync(new ViewPortOptions { Width = 390, Height = 844 });
        await OpenAsync(SignedOutPage);

        Assert.Null(await _signIn.TryGetSignedInAccountAsync(_page, s_ct));
        Assert.True(await _signIn.IsSignedOutAsync(_page));
        Assert.True(await _page.EvaluateExpressionAsync<bool>("document.querySelector('canvas').getBoundingClientRect().right <= innerWidth"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _signIn.CaptureSnapshotAsync(_page, s_ct));
    }

    [ChromiumFact]
    public async Task A_page_that_still_loads_is_neither_signed_in_nor_out()
    {
        await OpenAsync("<p>Loading</p>");

        Assert.Null(await _signIn.TryGetSignedInAccountAsync(_page, s_ct));
        Assert.False(await _signIn.IsSignedOutAsync(_page));
    }
}
