using PuppeteerSharp;

namespace Multiplex.Web.Services.GoogleMaps.SignIn;

/// <summary>
/// Reads the person's saved lists in the server's browser (#370; browser use approved by the owner for this provider and
/// use case on 2026-12-09). Google answers HTTP 400 to every plain-HTTP form of the lists call
/// (<c>/locationhistory/preview/mas</c>): it most likely needs a BotGuard key (<c>x-maps-bgkey</c>) that only Google's
/// own page script makes. So nothing here builds that call or that key: on Google Maps, signed in, this presses the
/// page's own Saved button, Google's page makes its own lists call, and this reads the answer it gets back from the
/// browser's network events, with the same parser as every other answer. Every other list call stays plain HTTP by id.
/// </summary>
/// <remarks>Seen working on 2026-12-09 with the Google test account: the Saved button made one lists call, answered 200.</remarks>
public static class GoogleMapsSavedListsPage
{
    /// <summary>The lists call Google's Maps page makes when its Saved view opens.</summary>
    public const string ListsPath = "/locationhistory/preview/mas";

    /// <summary>Presses the navigation rail's Saved button; false while the page has not drawn it yet.</summary>
    internal const string PressSavedScript =
        """
        (() => {
          const button = document.querySelector('button[jsaction*="navigationrail.saved"]');
          if (!button) return false;
          button.click();
          return true;
        })()
        """;

    private static readonly TimeSpan ButtonPoll = TimeSpan.FromMilliseconds(500);

    /// <summary>How long to wait for the page to draw its Saved button; the longer wait is only for Google's answer.</summary>
    public static readonly TimeSpan ButtonTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The saved lists Google's own page reads when its Saved button is pressed, or null when they could not be read
    /// within <paramref name="timeout"/>: no Saved button within <see cref="ButtonTimeout"/>, or no answer from Google that
    /// it accepted and that is in the known layout (a refused or unreadable answer does not end the wait; a later one may
    /// still come). Never throws for those; the caller keeps what it had. <paramref name="page"/> must be Google Maps,
    /// signed in to the account the lists are for. The answer's content is never logged.
    /// </summary>
    public static Task<IReadOnlyList<GoogleMapsSavedList>?> ReadAsync(IPage page, TimeSpan timeout, CancellationToken ct) =>
        ReadAsync(page, ButtonTimeout, timeout, ct);

    internal static async Task<IReadOnlyList<GoogleMapsSavedList>?> ReadAsync(IPage page, TimeSpan buttonTimeout, TimeSpan timeout,
        CancellationToken ct)
    {
        var answer = new TaskCompletionSource<IReadOnlyList<GoogleMapsSavedList>>(TaskCreationOptions.RunContinuationsAsynchronously);

        async void OnResponse(object? sender, ResponseCreatedEventArgs e)
        {
            try
            {
                if (!IsListsCall(e.Response.Url) || !e.Response.Ok) return;
                answer.TrySetResult(GoogleMapsResponses.ParseLists(await e.Response.TextAsync().ConfigureAwait(false)).Lists);
            }
            catch (Exception)
            {
                // The body was gone, or not in the known layout: wait on, for another answer, until the deadline.
            }
        }

        page.Response += OnResponse;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        using var buttonDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        buttonDeadline.CancelAfter(buttonTimeout);
        try
        {
            while (!await TryPressSavedAsync(page).ConfigureAwait(false))
                await Task.Delay(ButtonPoll, buttonDeadline.Token).ConfigureAwait(false);
            return await answer.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            page.Response -= OnResponse;
        }
    }

    internal static bool IsListsCall(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Equals("www.google.com", StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.Equals(ListsPath, StringComparison.Ordinal);

    private static async Task<bool> TryPressSavedAsync(IPage page)
    {
        try
        {
            return await page.EvaluateExpressionAsync<bool>(PressSavedScript).ConfigureAwait(false);
        }
        catch (PuppeteerException)
        {
            // The page is between documents; look again.
            return false;
        }
    }
}
