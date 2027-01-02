using PuppeteerSharp;

namespace Multiplex.Sites.WhatsApp;

/// <summary>Opens WhatsApp Web in a browser that is already running, and waits until its chats can be read.</summary>
public static class WhatsAppBrowser
{
    /// <summary>How long the page may take to load and to catch up with new messages.</summary>
    public static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(90);

    private static readonly TimeSpan s_poll = TimeSpan.FromMilliseconds(500);

    /// <summary>A client on WhatsApp Web's page in <paramref name="browser"/>, signed in and caught up.</summary>
    /// <param name="newLink">The QR code is being scanned: keeps a page that is on WhatsApp Web already, and accepts a signed-in one that still copies its first messages.</param>
    /// <exception cref="WhatsAppSignedOutException">The page shows its QR code.</exception>
    public static async Task<(WhatsAppClient Client, WhatsAppState State)> OpenAsync(IBrowser browser, TimeProvider time, CancellationToken ct, bool newLink = false)
    {
        try
        {
            var page = (await browser.PagesAsync().WaitAsync(ct).ConfigureAwait(false)).FirstOrDefault()
                       ?? await browser.NewPageAsync().WaitAsync(ct).ConfigureAwait(false);
            if (!newLink || !WhatsAppPage.IsWhatsApp(page.Url)) await page.GoToAsync(WhatsAppPage.Origin + "/", new NavigationOptions
            {
                Timeout = (int)StartTimeout.TotalMilliseconds,
                WaitUntil = [WaitUntilNavigation.DOMContentLoaded],
            }).WaitAsync(ct).ConfigureAwait(false);
            var client = new WhatsAppClient(new WhatsAppPage(page));
            return (client, await WaitUntilReadyAsync(client, time, StartTimeout, newLink, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is PuppeteerException or TimeoutException)
        {
            throw new SiteUnavailableException("WhatsApp Web did not open. Try again in a minute.");
        }
    }

    internal static async Task<WhatsAppState> WaitUntilReadyAsync(WhatsAppClient client, TimeProvider time, TimeSpan timeout, bool newLink, CancellationToken ct)
    {
        var started = time.GetTimestamp();
        WhatsAppState? state = null;
        while (time.GetElapsedTime(started) < timeout)
        {
            try
            {
                state = await client.GetStateAsync(ct).ConfigureAwait(false);
                if (state.SignedOut) throw new WhatsAppSignedOutException();
                if (state.Ready) return state;
            }
            catch (Exception ex) when (ex is SiteLayoutChangedException or SiteUnavailableException)
            {
                // The page is still loading its parts.
            }
            await Task.Delay(s_poll, time, ct).ConfigureAwait(false);
        }
        if (newLink && state is { SignedIn: true, Phone: not null }) return state;
        throw new SiteUnavailableException(state is { SignedIn: true }
            ? "WhatsApp Web is signed in, but it is still receiving messages. Try again in a minute."
            : "WhatsApp Web did not finish loading. Try again in a minute.");
    }
}
