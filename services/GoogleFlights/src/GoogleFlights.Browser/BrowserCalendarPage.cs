using PuppeteerSharp;

namespace Multiplex.Sites.GoogleFlights.Browser;

/// <summary>
/// Reads Google Flights' own Date grid and Price graph in a headless browser (#464). Browser use is approved by the
/// owner for provider Google Flights, use case "Date grid and Price graph only" (Mark, 2026-12-20, N92 option 1).
/// Google answers the calendar requests (<c>GetCalendarGrid</c>, <c>GetCalendarGraph</c>) only when they carry the
/// <c>x-goog-batchexecute-bgr</c> BotGuard token that the page's own script makes (protocol.md section 2). So nothing
/// here builds those requests or that token: this opens Google's search page, presses the page's own "Date grid" or
/// "Price graph" button, and reads the answer Google's page gets back from the browser's network events. A bot check
/// is reported, never cleared. The answer's content is never logged.
/// </summary>
/// <param name="launch">Starts a fresh browser on a throwaway profile for one read; each read closes its own.</param>
public sealed class BrowserCalendarPage(Func<CancellationToken, Task<OpenBrowser>> launch) : IGoogleFlightsCalendarPage
{
    /// <summary>A desktop window: the page's grid and graph buttons are in its desktop layout.</summary>
    internal static readonly ViewPortOptions Viewport = new() { Width = 1366, Height = 900 };

    /// <summary>How long to wait for the page to draw its button; the rest of the caller's time is for Google's answer.</summary>
    public TimeSpan ButtonTimeout { get; init; } = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    public async Task<CalendarPageResult> ReadAsync(Uri searchPage, CalendarView view, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(searchPage);
        // One browser at a time: the client's pacing already spaces them out, and each is a whole Chrome.
        await _oneAtATime.WaitAsync(ct).ConfigureAwait(false);
        OpenBrowser? browser = null;
        try
        {
            browser = await launch(ct).ConfigureAwait(false);
            var page = await browser.Browser.NewPageAsync().ConfigureAwait(false);
            await page.SetViewportAsync(Viewport).ConfigureAwait(false);
            return await ReadAsync(page, searchPage, view, ButtonTimeout, ct).ConfigureAwait(false);
        }
        finally
        {
            if (browser is not null)
                await browser.CloseAsync().ConfigureAwait(false);
            _oneAtATime.Release();
        }
    }

    /// <summary>
    /// Opens <paramref name="searchPage"/> in <paramref name="page"/>, presses the page's own button for
    /// <paramref name="view"/>, and returns the first answer Google gives the page for it. A bot check at any point is
    /// <see cref="CalendarPageResult.Challenged"/>; no button within <paramref name="buttonTimeout"/>, or no answer before
    /// <paramref name="ct"/> ends, is <see cref="CalendarPageResult.NotShown"/>. Cancellation of <paramref name="ct"/> by
    /// the caller is reported as not shown too: the caller's deadline is the only one.
    /// </summary>
    internal static async Task<CalendarPageResult> ReadAsync(IPage page, Uri searchPage, CalendarView view, TimeSpan buttonTimeout,
        CancellationToken ct)
    {
        var answer = new TaskCompletionSource<CalendarPageResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        async void OnResponse(object? sender, ResponseCreatedEventArgs e)
        {
            try
            {
                var url = e.Response.Url;
                if (CalendarPageSigns.IsBotCheck(url) || IsRedirectToBotCheck(e.Response))
                {
                    answer.TrySetResult(CalendarPageResult.Challenged);
                    return;
                }
                if (!CalendarPageSigns.IsAnswer(url, view) || !e.Response.Ok)
                    return;
                answer.TrySetResult(CalendarPageResult.Answered(await e.Response.TextAsync().ConfigureAwait(false)));
            }
            catch (Exception)
            {
                // The body was gone: wait on, for another answer, until the deadline.
            }
        }

        page.Response += OnResponse;
        try
        {
            try
            {
                await page.GoToAsync(searchPage.AbsoluteUri, new NavigationOptions
                {
                    WaitUntil = [WaitUntilNavigation.DOMContentLoaded],
                    Timeout = (int)buttonTimeout.TotalMilliseconds,
                }).WaitAsync(ct).ConfigureAwait(false);
            }
            catch (NavigationException)
            {
                // A slow page: look for the button anyway, until its deadline.
            }
            if (answer.Task.IsCompleted || CalendarPageSigns.IsBotCheck(page.Url))
                return answer.Task.IsCompleted ? await answer.Task.ConfigureAwait(false) : CalendarPageResult.Challenged;

            using var buttonDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            buttonDeadline.CancelAfter(buttonTimeout);
            try
            {
                while (!answer.Task.IsCompleted && !await TryPressAsync(page, view).ConfigureAwait(false))
                {
                    if (CalendarPageSigns.IsBotCheck(page.Url))
                        return CalendarPageResult.Challenged;
                    await Task.Delay(ButtonPoll, buttonDeadline.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!answer.Task.IsCompleted)
            {
                return CalendarPageResult.NotShown;
            }
            return await answer.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return CalendarPageResult.NotShown;
        }
        finally
        {
            page.Response -= OnResponse;
        }
    }

    private static readonly TimeSpan ButtonPoll = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Presses the first visible button whose text or label is exactly the view's name (the page is asked for in
    /// English); false while the page has not drawn one.
    /// </summary>
    internal const string PressScript =
        """
        (name) => {
          const candidates = document.querySelectorAll('button, [role="button"], [role="tab"]');
          for (const el of candidates) {
            const label = (el.getAttribute('aria-label') || '').trim();
            const text = (el.innerText || el.textContent || '').trim();
            if (label !== name && text !== name) continue;
            if (!el.getClientRects().length) continue;
            el.click();
            return true;
          }
          return false;
        }
        """;

    private static async Task<bool> TryPressAsync(IPage page, CalendarView view)
    {
        try
        {
            return await page.EvaluateFunctionAsync<bool>(PressScript, CalendarPageSigns.ButtonText(view)).ConfigureAwait(false);
        }
        catch (PuppeteerException)
        {
            // The page is between documents; look again.
            return false;
        }
    }

    private static bool IsRedirectToBotCheck(IResponse response) =>
        (int)response.Status is >= 300 and < 400
        && response.Headers.TryGetValue("location", out var location)
        && Uri.TryCreate(new Uri(response.Url), location, out var target)
        && CalendarPageSigns.IsBotCheck(target.AbsoluteUri);
}

/// <summary>A browser started for one read, and how to close it and delete its throwaway profile.</summary>
public sealed record OpenBrowser(IBrowser Browser, Func<Task> CloseAsync);
