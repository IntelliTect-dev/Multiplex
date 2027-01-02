namespace Multiplex.Sites.WhatsApp;

/// <summary>An open WhatsApp Web page that is ready to use, and how to close its browser.</summary>
public sealed record OpenWhatsAppPage(WhatsAppClient Client, Func<Task> CloseAsync);

/// <summary>
/// Keeps one account's page open for a short while after a call, because opening it takes many seconds: it catches up
/// with new messages first. One call at a time. The browser profile is free again once the page is closed.
/// </summary>
/// <param name="open">Opens the page, signed in and caught up, or throws.</param>
/// <param name="isUsable">Whether a page that shows this can still be used for this account.</param>
public sealed class WhatsAppPageKeeper(Func<CancellationToken, Task<OpenWhatsAppPage>> open, Func<WhatsAppState, bool> isUsable, TimeProvider time) : IAsyncDisposable
{
    /// <summary>How long the page stays open after its last call.</summary>
    public static readonly TimeSpan IdleTime = TimeSpan.FromMinutes(1);

    /// <summary>How long an open page may take to say that it still works.</summary>
    internal static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private OpenWhatsAppPage? _page;
    private long _uses;
    private bool _disposed;

    /// <summary>Runs <paramref name="call"/> at most once: an error while opening means that it did not run.</summary>
    public async Task<T> UseAsync<T>(Func<WhatsAppClient, Task<T>> call, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _uses++;
            if (!await IsPageUsableAsync(ct).ConfigureAwait(false))
            {
                await ClosePageAsync().ConfigureAwait(false);
                _page = await open(ct).ConfigureAwait(false);
                if (_disposed)
                {
                    await ClosePageAsync().ConfigureAwait(false);
                    throw new ObjectDisposedException(nameof(WhatsAppPageKeeper));
                }
            }
            try
            {
                return await call(_page!.Client).ConfigureAwait(false);
            }
            catch (SiteUnavailableException)
            {
                // The next call starts on a fresh page. A message that WhatsApp did not confirm keeps its page: it may still be on its way.
                await ClosePageAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            if (_page is not null) _ = CloseWhenIdleAsync(_uses);
            _gate.Release();
        }
    }

    /// <summary>Closes the page now, and waits for its browser to exit.</summary>
    public async Task CloseAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ClosePageAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> IsPageUsableAsync(CancellationToken ct)
    {
        if (_page is null) return false;
        try
        {
            return await _page.Client.GetStateAsync(ct).WaitAsync(CheckTimeout, time, ct).ConfigureAwait(false) is { Ready: true } state && isUsable(state);
        }
        catch (Exception ex) when (ex is SiteException or TimeoutException)
        {
            return false;
        }
    }

    private async Task CloseWhenIdleAsync(long uses)
    {
        await Task.Delay(IdleTime, time).ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_uses == uses) await ClosePageAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ClosePageAsync()
    {
        if (_page is not { } page) return;
        _page = null;
        await page.CloseAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        // A call still running loses its page rather than hold up the exit.
        var mine = await _gate.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        try
        {
            _disposed = true;
            await ClosePageAsync().ConfigureAwait(false);
        }
        finally
        {
            if (mine) _gate.Release();
        }
    }
}
