using System.Text.Json;
using PuppeteerSharp;

namespace Multiplex.Sites.WhatsApp.Tests;

public sealed class WhatsAppClientTests
{
    private static readonly CancellationToken s_ct = CancellationToken.None;
    private readonly FakeWhatsApp _page = new();
    private readonly WhatsAppClient _client;

    public WhatsAppClientTests() => _client = new WhatsAppClient(_page);

    [Fact]
    public async Task Times_are_read_as_UTC_and_written_as_ISO_8601()
    {
        var chat = (await _client.ListChatsAsync("sam", false, false, 0, 10, s_ct)).Chats.Single();

        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_798_800_000), chat.LastActivity);
        Assert.Contains("\"LastActivity\":\"2027-01-01T10:40:00Z\"", JsonSerializer.Serialize(chat));
    }

    [Theory]
    [InlineData("not_found", typeof(SiteNotFoundException))]
    [InlineData("input", typeof(WhatsAppInputException))]
    [InlineData("too_large", typeof(WhatsAppInputException))]
    [InlineData("gone", typeof(WhatsAppInputException))]
    [InlineData("busy", typeof(SiteBusyException))]
    [InlineData("layout", typeof(SiteLayoutChangedException))]
    [InlineData("failed", typeof(SiteUnavailableException))]
    public async Task A_refusal_becomes_its_own_kind_of_error(string code, Type expected)
    {
        _page.Instead = (_, _) => FakeWhatsApp.Refusal(code);

        Assert.IsType(expected, await Record.ExceptionAsync(() => _client.ReadMessagesAsync(FakeWhatsApp.Sam, null, 10, s_ct)));
    }

    [Fact]
    public async Task An_answer_of_another_shape_says_that_the_service_needs_updating()
    {
        _page.Instead = (_, _) => new { ok = new { chats = "none" } };
        Assert.IsType<SiteLayoutChangedException>(await Record.ExceptionAsync(() => _client.ListChatsAsync(null, false, false, 0, 10, s_ct)));

        _page.Instead = (_, _) => new[] { 1 };
        Assert.IsType<SiteLayoutChangedException>(await Record.ExceptionAsync(() => _client.ListChatsAsync(null, false, false, 0, 10, s_ct)));
    }

    [Fact]
    public async Task Values_out_of_range_are_refused_before_the_page_is_asked()
    {
        Func<Task>[] calls =
        [
            () => _client.ListChatsAsync(null, false, false, -1, 10, s_ct),
            () => _client.ListChatsAsync(null, false, false, 0, 201, s_ct),
            () => _client.ReadMessagesAsync(" ", null, 10, s_ct),
            () => _client.ReadMessagesAsync(FakeWhatsApp.Sam, null, 0, s_ct),
            () => _client.SearchMessagesAsync("", null, 1, 10, s_ct),
            () => _client.SearchMessagesAsync("dinner", null, 0, 10, s_ct),
            () => _client.GetMediaAsync("", 10, s_ct),
            () => _client.SendTextAsync(FakeWhatsApp.Sam, " \n ", s_ct),
            () => _client.SendTextAsync(FakeWhatsApp.Sam, new string('a', 4097), s_ct),
        ];

        foreach (var call in calls) await Assert.ThrowsAsync<WhatsAppInputException>(call);
        Assert.Empty(_page.Asked);
    }

    [Fact]
    public async Task A_message_is_sent_once_without_blank_ends()
    {
        var sent = await _client.SendTextAsync(FakeWhatsApp.Sam, "  One\r\ntwo \n", s_ct);

        Assert.True(sent.FromMe);
        Assert.Equal([(FakeWhatsApp.Sam, "One\ntwo")], _page.Sent);
    }

    /// <summary>What may have left must never be reported as not sent, whatever broke.</summary>
    [Theory]
    [InlineData("unchecked")]
    [InlineData("failed")]
    [InlineData("shape")]
    [InlineData("browser")]
    [InlineData("timeout")]
    public async Task A_send_that_was_not_confirmed_says_so_and_is_not_repeated(string what)
    {
        _page.Instead = (_, _) => what switch
        {
            "shape" => new { ok = 1 },
            "browser" => throw new PuppeteerException("Target closed."),
            "timeout" => throw new TimeoutException(),
            _ => FakeWhatsApp.Refusal(what),
        };

        await Assert.ThrowsAsync<WhatsAppSendUncheckedException>(() => _client.SendTextAsync(FakeWhatsApp.Sam, "Hello", s_ct));
        Assert.Single(_page.Asked);
    }

    [Theory]
    [InlineData("input", typeof(WhatsAppInputException))]
    [InlineData("not_found", typeof(SiteNotFoundException))]
    [InlineData("layout", typeof(SiteLayoutChangedException))]
    public async Task A_send_refused_before_it_left_says_why(string code, Type expected)
    {
        _page.Instead = (_, _) => FakeWhatsApp.Refusal(code);

        Assert.IsType(expected, await Record.ExceptionAsync(() => _client.SendTextAsync(FakeWhatsApp.Sam, "Hello", s_ct)));
    }

    [Fact]
    public async Task A_canceled_call_sends_nothing()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _client.SendTextAsync(FakeWhatsApp.Sam, "Hello", new CancellationToken(true)));
        Assert.Empty(_page.Sent);
    }

    [Fact]
    public async Task A_call_canceled_while_it_sends_still_says_what_happened()
    {
        using var stop = new CancellationTokenSource();
        _page.Instead = (_, _) =>
        {
            stop.Cancel();
            return null;
        };

        Assert.Equal("sent", (await _client.SendTextAsync(FakeWhatsApp.Sam, "Hello", stop.Token)).Status);
    }

    [Theory]
    [InlineData("audio/ogg; codecs=opus", "audio/ogg")]
    [InlineData(null, "application/octet-stream")]
    public void Media_has_a_plain_type(string? given, string expected) =>
        Assert.Equal(expected, new WhatsAppMedia(new("m", "c", null, null, false, null, null, "voice", null, null, given, null, null, false, null, null), []).MimeType);

    private Task<WhatsAppState> WaitUntilReadyAsync() => WaitUntilReadyAsync(newLink: false);

    private Task<WhatsAppState> WaitUntilReadyAsync(bool newLink) =>
        WhatsAppBrowser.WaitUntilReadyAsync(_client, TimeProvider.System, TimeSpan.FromSeconds(2), newLink, s_ct);

    [Fact]
    public async Task Opening_waits_while_the_page_loads_and_catches_up()
    {
        var asked = 0;
        _page.Instead = (_, _) => ++asked switch
        {
            1 => FakeWhatsApp.Refusal("layout"),
            2 => new { ok = new { signedIn = true, phone = FakeWhatsApp.Phone, signedOut = false, ready = false } },
            _ => null,
        };

        Assert.Equal(FakeWhatsApp.Phone, (await WaitUntilReadyAsync()).Phone);
        Assert.Equal(3, asked);
    }

    [Fact]
    public async Task A_QR_code_means_signed_out()
    {
        _page.State = new { signedIn = false, phone = (string?)null, signedOut = true, ready = false };

        await Assert.ThrowsAsync<WhatsAppSignedOutException>(WaitUntilReadyAsync);
    }

    [Fact]
    public async Task A_page_that_never_gets_ready_is_not_taken_for_signed_out()
    {
        _page.State = new { signedIn = true, phone = FakeWhatsApp.Phone, signedOut = false, ready = false };

        Assert.Contains("still receiving", (await Assert.ThrowsAsync<SiteUnavailableException>(WaitUntilReadyAsync)).Message);
        // Just linked, its first copy can take long; the link must not be thrown away for that.
        Assert.Equal(FakeWhatsApp.Phone, (await WaitUntilReadyAsync(newLink: true)).Phone);
    }
}
