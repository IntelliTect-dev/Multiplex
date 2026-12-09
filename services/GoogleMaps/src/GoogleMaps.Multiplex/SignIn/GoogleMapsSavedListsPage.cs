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

    /// <summary>
    /// The saved lists Google's own page reads when its Saved button is pressed, or null when they could not be read
    /// within <paramref name="timeout"/>: no Saved button, Google refused the call, or its answer was not in the known
    /// layout. Never throws for those; the caller keeps what it had. <paramref name="page"/> must be Google Maps, signed
    /// in to the account the lists are for. The answer's content is never logged.
    /// </summary>
    public static async Task<IReadOnlyList<GoogleMapsSavedList>?> ReadAsync(IPage page, TimeSpan timeout, CancellationToken ct)
    {
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        async void OnResponse(object? sender, ResponseCreatedEventArgs e)
        {
            try
            {
                if (!IsListsCall(e.Response.Url)) return;
                answer.TrySetResult(e.Response.Ok ? await e.Response.TextAsync().ConfigureAwait(false) : null);
            }
            catch (Exception)
            {
                // The body was gone (the page moved on): no lists this time.
                answer.TrySetResult(null);
            }
        }

        page.Response += OnResponse;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            while (!await TryPressSavedAsync(page).ConfigureAwait(false))
                await Task.Delay(ButtonPoll, deadline.Token).ConfigureAwait(false);
            var body = await answer.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            return body is null ? null : GoogleMapsResponses.ParseLists(body).Lists;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (SiteException)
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
