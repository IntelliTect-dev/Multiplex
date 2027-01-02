using Microsoft.Extensions.Time.Testing;
using PuppeteerSharp;

namespace Multiplex.Sites.WhatsApp.Tests;

public sealed class WhatsAppPageKeeperTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly FakeWhatsApp _page = new();
    private readonly WhatsAppPageKeeper _keeper;
    private int _opened;
    private int _closed;

    public WhatsAppPageKeeperTests() => _keeper = new WhatsAppPageKeeper(_ =>
    {
        _opened++;
        return Task.FromResult(new OpenWhatsAppPage(new WhatsAppClient(_page), () =>
        {
            Interlocked.Increment(ref _closed);
            return Task.CompletedTask;
        }));
    }, s => s.Phone == FakeWhatsApp.Phone, _time);

    private Task<WhatsAppChat> UseAsync() => _keeper.UseAsync(w => w.GetChatAsync(FakeWhatsApp.Sam, CancellationToken.None), CancellationToken.None);

    private async Task ClosedAsync(int times)
    {
        for (var i = 0; i < 200 && Volatile.Read(ref _closed) < times; i++) await Task.Delay(10);
        Assert.Equal(times, _closed);
    }

    [Fact]
    public async Task Calls_share_one_page_which_closes_a_minute_after_the_last()
    {
        await UseAsync();
        _time.Advance(TimeSpan.FromSeconds(50));
        await UseAsync();
        _time.Advance(TimeSpan.FromSeconds(50));
        await UseAsync();
        Assert.Equal((1, 0), (_opened, _closed));

        _time.Advance(TimeSpan.FromSeconds(61));
        await ClosedAsync(1);
        await UseAsync();
        Assert.Equal(2, _opened);
    }

    [Theory]
    [InlineData(false, FakeWhatsApp.Phone)]
    [InlineData(true, "+15555550199")]
    public async Task A_page_that_is_not_ready_or_of_another_account_is_opened_again(bool ready, string phone)
    {
        await UseAsync();
        _page.State = new { signedIn = true, phone, signedOut = false, ready };

        await UseAsync();

        Assert.Equal((2, 1), (_opened, _closed));
    }

    [Fact]
    public async Task A_page_that_hangs_is_opened_again_soon()
    {
        await UseAsync();
        _page.Hangs = true;

        var use = UseAsync();
        Assert.False(use.IsCompleted);
        _time.Advance(WhatsAppPageKeeper.CheckTimeout);

        Assert.Equal(FakeWhatsApp.Sam, (await use.WaitAsync(TimeSpan.FromSeconds(10))).ChatId);
        Assert.Equal((2, 1), (_opened, _closed));
    }

    [Fact]
    public async Task A_page_that_failed_is_closed_and_one_that_refused_is_kept()
    {
        _page.Instead = (o, _) => o == "chat" ? FakeWhatsApp.Refusal("not_found") : null;
        await Assert.ThrowsAsync<SiteNotFoundException>(UseAsync);
        Assert.Equal(0, _closed);

        _page.Instead = (o, _) => o == "chat" ? throw new PuppeteerException("Target closed.") : null;
        await Assert.ThrowsAsync<SiteUnavailableException>(UseAsync);
        Assert.Equal(1, _closed);
    }

    [Fact]
    public async Task A_message_that_was_not_confirmed_keeps_its_page_to_go_out()
    {
        _page.Instead = (o, _) => o == "send" ? FakeWhatsApp.Refusal("unchecked") : null;

        await Assert.ThrowsAsync<WhatsAppSendUncheckedException>(() =>
            _keeper.UseAsync(w => w.SendTextAsync(FakeWhatsApp.Sam, "Hello", CancellationToken.None), CancellationToken.None));

        Assert.Equal((1, 0), (_opened, _closed));
    }

    [Fact]
    public async Task Disposing_closes_the_page_and_ends_its_use()
    {
        await UseAsync();

        await _keeper.DisposeAsync();

        Assert.Equal(1, _closed);
        await Assert.ThrowsAsync<ObjectDisposedException>(UseAsync);
    }
}
