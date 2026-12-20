using System.Net;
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

    /// <summary>How long to wait for the page to draw its button and ask for the view.</summary>
    public TimeSpan ButtonTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long to wait for Google's answer once the page has asked for the view.</summary>
    public TimeSpan AnswerTimeout { get; init; } = TimeSpan.FromSeconds(20);

    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    public async Task<CalendarPageResult> ReadAsync(Uri searchPage, CalendarView view, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(searchPage);
        // One browser at a time: the client's pacing already spaces them out, and each is a whole Chrome.
        await _oneAtATime.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var browser = await launch(ct).ConfigureAwait(false);
            try
            {
                var page = await browser.Browser.NewPageAsync().WaitAsync(ct).ConfigureAwait(false);
                await page.SetViewportAsync(Viewport).WaitAsync(ct).ConfigureAwait(false);
                return await ReadAsync(page, searchPage, view, ButtonTimeout, AnswerTimeout, ct).ConfigureAwait(false);
            }
            finally
            {
                await browser.CloseAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    /// <summary>
    /// Opens <paramref name="searchPage"/> in <paramref name="page"/>, presses the page's own button for
    /// <paramref name="view"/>, and returns the first answer Google gives the page for it. A bot check at any point is
    /// <see cref="CalendarPageResult.Challenged"/>; HTTP 429 or 403 for the page or the view, or a redirect to Google's
    /// "unsupported browser" page, is <see cref="CalendarPageResult.Refused"/>. When a press asks for nothing (the page's
    /// script was not ready), the button is pressed again. No request for the view within <paramref name="buttonTimeout"/>,
    /// no answer within <paramref name="answerTimeout"/> of it, or <paramref name="ct"/> ending, is
    /// <see cref="CalendarPageResult.NotShown"/>.
    /// </summary>
    internal static async Task<CalendarPageResult> ReadAsync(IPage page, Uri searchPage, CalendarView view, TimeSpan buttonTimeout,
        TimeSpan answerTimeout, CancellationToken ct)
    {
        var answer = new TaskCompletionSource<CalendarPageResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = 0;

        void OnRequest(object? sender, RequestEventArgs e)
        {
            if (CalendarPageSigns.IsAnswer(e.Request.Url, view))
                Interlocked.Exchange(ref asked, 1);
        }

        async void OnResponse(object? sender, ResponseCreatedEventArgs e)
        {
            try
            {
                var response = e.Response;
                var url = response.Url;
                if (CalendarPageSigns.IsBotCheck(url) || IsRedirectTo(response, CalendarPageSigns.IsBotCheck))
                {
                    answer.TrySetResult(CalendarPageResult.Challenged);
                    return;
                }
                var isAnswer = CalendarPageSigns.IsAnswer(url, view);
                if ((isAnswer || (response.Request.IsNavigationRequest && response.Request.Frame == page.MainFrame)) && IsRefusal(response))
                {
                    answer.TrySetResult(CalendarPageResult.Refused);
                    return;
                }
                if (!isAnswer || !response.Ok)
                    return;
                answer.TrySetResult(CalendarPageResult.Answered(await response.TextAsync().ConfigureAwait(false)));
            }
            catch (Exception)
            {
                // The body was gone: wait on, for another answer, until the deadline.
            }
        }

        page.Request += OnRequest;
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
            if (!answer.Task.IsCompleted && CalendarPageSigns.IsBotCheck(page.Url))
                return CalendarPageResult.Challenged;

            using (var buttonDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                buttonDeadline.CancelAfter(buttonTimeout);
                DateTime? pressed = null;
                try
                {
                    while (!answer.Task.IsCompleted && Volatile.Read(ref asked) == 0)
                    {
                        if (CalendarPageSigns.IsBotCheck(page.Url))
                            return CalendarPageResult.Challenged;
                        if ((pressed is null || DateTime.UtcNow - pressed > PressAgainAfter)
                            && await TryPressAsync(page, view).WaitAsync(buttonDeadline.Token).ConfigureAwait(false))
                        {
                            pressed = DateTime.UtcNow;
                        }
                        await Task.Delay(ButtonPoll, buttonDeadline.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (!answer.Task.IsCompleted && !ct.IsCancellationRequested)
                {
                    return CalendarPageResult.NotShown;
                }
            }

            using var answerDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            answerDeadline.CancelAfter(answerTimeout);
            return await answer.Task.WaitAsync(answerDeadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // An answer that came in the same moment as a deadline still counts.
            return answer.Task.IsCompleted ? await answer.Task.ConfigureAwait(false) : CalendarPageResult.NotShown;
        }
        finally
        {
            page.Request -= OnRequest;
            page.Response -= OnResponse;
        }
    }

    /// <summary>How long after a press that asked for nothing the button is pressed again.</summary>
    private static readonly TimeSpan PressAgainAfter = TimeSpan.FromSeconds(5);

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

    private static bool IsRedirectTo(IResponse response, Func<string, bool> where) =>
        (int)response.Status is >= 300 and < 400
        && response.Headers.TryGetValue("location", out var location)
        && Uri.TryCreate(new Uri(response.Url), location, out var target)
        && where(target.AbsoluteUri);

    /// <summary>HTTP 429 or 403, or a redirect to Google's "unsupported browser" page: how Google refuses a client.</summary>
    internal static bool IsRefusal(IResponse response) =>
        response.Status is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden
        || IsRedirectTo(response, url => Uri.TryCreate(url, UriKind.Absolute, out var u)
            && u.AbsolutePath.StartsWith("/travel/flights/unsupported", StringComparison.OrdinalIgnoreCase));
}

/// <summary>A browser started for one read, and how to close it and delete its throwaway profile.</summary>
public sealed record OpenBrowser(IBrowser Browser, Func<Task> CloseAsync);
