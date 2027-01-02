using System.Net;
using System.Text.Json;
using Multiplex.Server.SignIn;
using Multiplex.Sites.Delta;
using Multiplex.Sites.Delta.Cancel;
using Multiplex.Sites.Delta.Trips;
using PuppeteerSharp;

namespace Multiplex.Web.Services.Delta;

/// <summary>
/// Delta's trip cancel in its own page (#518): the preview its cancel page gets, and the cancel itself. The cancel runs
/// only after <c>approve</c> accepts the fresh preview, and sends Delta's own cancel call from Delta's page.
/// </summary>
public interface IDeltaCancelPage
{
    /// <summary>Opens Delta's cancel page for the booking and returns its preview. Clicks nothing; cancels nothing.</summary>
    Task<DeltaPageAnswer> PreviewAsync(string confirmation, string firstName, string lastName, DeltaPageProfile profile, CancellationToken ct);

    /// <summary>
    /// Opens Delta's cancel page, hands its fresh preview to <paramref name="approve"/> (which returns the refund option to
    /// use, or throws to stop with nothing sent), then sends Delta's cancel call built from that preview and returns Delta's answer.
    /// </summary>
    Task<DeltaPageAnswer> CancelAsync(string confirmation, string firstName, string lastName, Func<JsonElement, string> approve, DeltaPageProfile profile,
        CancellationToken ct);
}

public sealed class DeltaCancelPage(SiteBrowserManager browsers, ILogger<DeltaCancelPage> log) : IDeltaCancelPage
{
    public static readonly Uri Orders = new("https://www.delta.com/newtripcancel/orders");
    public static readonly Uri Encrypt = new("https://mytrips-api.delta.com/v1/encrypt/");
    public static readonly Uri Cancel = new("https://www.delta.com/newtripcancel/cancel");

    /// <summary>How long Delta may take to look the trip up and show its cancel preview; an AI client waits 60 seconds for a tool (#569).</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(50);

    /// <summary>How long Delta may take to answer the cancel call once it is sent.</summary>
    public static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(60);

    /// <summary>What every failure after the cancel call was sent says: Delta may or may not have cancelled.</summary>
    public static string Uncertain(string what) =>
        $"{what} Delta may or may not have cancelled the booking. Check it on delta.com (My Trips) before doing anything else; do not cancel again.";

    private const string Route = "orders";
    private const string EncryptRoute = "encrypt";

    /// <summary>Delta's own cancel call, sent from Delta's page with its session, as its Confirm Cancellation button sends it.</summary>
    internal const string SendCancel = """
        async (url, body) => {
          const r = await fetch(url, { method: 'POST', credentials: 'include',
            headers: { 'content-type': 'application/json', 'accept': 'application/json, text/plain, */*' }, body });
          return JSON.stringify({ status: r.status, text: await r.text() });
        }
        """;

    internal static (string Route, bool Refused, bool AsMember)? Read(string url, string method, HttpStatusCode status,
        IEnumerable<KeyValuePair<string, string>>? headers)
    {
        if (DeltaTripPage.Read(url, method, status, headers) is { } trip) return trip;
        if (!method.Equals("POST", StringComparison.OrdinalIgnoreCase)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
        var route = uri.Host.Equals(Orders.Host, StringComparison.OrdinalIgnoreCase)
                    && uri.AbsolutePath.Equals(Orders.AbsolutePath, StringComparison.OrdinalIgnoreCase) ? Route
            : uri.Host.Equals(Encrypt.Host, StringComparison.OrdinalIgnoreCase)
              && uri.AbsolutePath.StartsWith(Encrypt.AbsolutePath, StringComparison.Ordinal) ? EncryptRoute
            : null;
        return route is null ? null : (route, status is (HttpStatusCode)444 or HttpStatusCode.Forbidden, DeltaSearchPage.SentAsMember(headers));
    }

    /// <summary>The preview, or a clear failure when Delta's cancel service failed without its own error list.</summary>
    internal static DeltaPageAnswer Checked(DeltaPageAnswer answer)
    {
        if ((int)answer.Status < 400) return answer;
        try
        {
            using var doc = JsonDocument.Parse(answer.Json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("errors", out _)) return answer;
        }
        catch (JsonException)
        {
        }
        throw new DeltaPageException($"Delta's cancel service failed (HTTP {(int)answer.Status}). Nothing was cancelled; try again later.");
    }

    public Task<DeltaPageAnswer> PreviewAsync(string confirmation, string firstName, string lastName, DeltaPageProfile profile, CancellationToken ct) =>
        RunAsync(confirmation, firstName, lastName, profile, (_, preview, _, _) => Task.FromResult(preview), ct);

    public Task<DeltaPageAnswer> CancelAsync(string confirmation, string firstName, string lastName, Func<JsonElement, string> approve,
        DeltaPageProfile profile, CancellationToken ct) =>
        RunAsync(confirmation, firstName, lastName, profile, (page, preview, link, token) =>
            SendApprovedAsync(preview, link, approve, (body, t) => page.EvaluateFunctionAsync<string>(SendCancel, Cancel.AbsoluteUri, body).WaitAsync(t),
                SendTimeout, log, token), ct);

    /// <summary>
    /// Approves the fresh preview, builds the cancel body from it, and only then sends it. A failure before the send
    /// cancels nothing; every failure after it says Delta may or may not have cancelled.
    /// </summary>
    internal static async Task<DeltaPageAnswer> SendApprovedAsync(DeltaPageAnswer preview, CancelLink link, Func<JsonElement, string> approve,
        Func<string, CancellationToken, Task<string>> send, TimeSpan sendTimeout, ILogger log, CancellationToken ct)
    {
        string body;
        using (var doc = JsonDocument.Parse(preview.Json))
        {
            var option = approve(doc.RootElement);
            body = DeltaCancel.Request(doc.RootElement, option, link).ToJsonString();
        }
        log.LogWarning("Sending Delta's cancel call for an approved booking.");
        string sent;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            deadline.CancelAfter(sendTimeout);
            try
            {
                sent = await send(body, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new DeltaPageException(Uncertain($"Delta did not answer the cancel call within {sendTimeout.TotalSeconds:0} seconds."));
            }
            catch (OperationCanceledException)
            {
                throw new DeltaPageException(Uncertain("The call was stopped after the cancel was sent to Delta."));
            }
            catch (PuppeteerException)
            {
                throw new DeltaPageException(Uncertain("The server's browser lost Delta's page while the cancel call was under way."));
            }
            catch (Exception e) when (e is not DeltaPageException)
            {
                // Every failure once the send began leaves the booking uncertain.
                log.LogWarning(e, "The cancel call failed after it was sent.");
                throw new DeltaPageException(Uncertain("The cancel call failed after it was sent to Delta."));
            }
        }
        return Answered(sent, preview.AsMember);
    }

    /// <summary>Delta's answer to the cancel call, as the page's script reported it.</summary>
    internal static DeltaPageAnswer Answered(string sent, bool asMember)
    {
        int status;
        string text;
        try
        {
            using var doc = JsonDocument.Parse(sent);
            status = doc.RootElement.GetProperty("status").GetInt32();
            text = doc.RootElement.GetProperty("text").GetString() ?? "";
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new DeltaPageException(Uncertain("The server could not read Delta's answer to the cancel call."));
        }
        // Only 444 is the shield's own code; a 403 here may be an authorization refusal and starts no pause.
        if (status == 444)
            throw new DeltaPageException(Uncertain("Delta's bot shield refused the cancel call.")) { ShieldRefused = true, KeepMessage = true };
        return new DeltaPageAnswer(text, asMember, (HttpStatusCode)status);
    }

    /// <summary>
    /// Opens the cancel page the way Delta's trip page links to it: looks the trip up, reads the encrypted confirmation
    /// number Delta gives its own page, and opens the cancel page with that. With the plain number the cancel page finds
    /// no booking (#569). Cancels nothing.
    /// </summary>
    internal static async Task<(DeltaPageAnswer Preview, CancelLink Link)> OpenPreviewAsync(IPage page, DeltaSearchPage.Answers answers,
        string confirmation, string firstName, string lastName, CancellationToken ct)
    {
        DeltaPageAnswer trip;
        try
        {
            trip = await DeltaTripPage.LookUpAsync(page, answers, confirmation, firstName, lastName, ct).ConfigureAwait(false);
        }
        catch (DeltaPageException e) when (!e.ShieldRefused)
        {
            throw new DeltaPageException(e.Message + " Nothing was cancelled.");
        }
        CancelLink link;
        try
        {
            using (var found = JsonDocument.Parse(trip.Json))
                if (DeltaTrips.ParseBookings(found.RootElement).Count == 0)
                    throw new DeltaPageException(DeltaTripAnswers.NotFound + " Nothing was cancelled.");
            var (_, encrypted) = await DeltaSearchPage.AnswerAsync(page, answers, [EncryptRoute], ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(Checked(encrypted).Json);
            link = DeltaCancel.Link(doc.RootElement);
        }
        catch (DeltaException e)
        {
            throw new DeltaPageException(e.Message + " Nothing was cancelled.");
        }
        await DeltaSearchPage.OpenAsync(page, DeltaCancel.PageFor(link), ct).ConfigureAwait(false);
        return (Checked((await DeltaSearchPage.AnswerAsync(page, answers, [Route], ct).ConfigureAwait(false)).Answer), link);
    }

    private async Task<DeltaPageAnswer> RunAsync(string confirmation, string firstName, string lastName, DeltaPageProfile profile,
        Func<IPage, DeltaPageAnswer, CancelLink, CancellationToken, Task<DeltaPageAnswer>> then, CancellationToken ct) =>
        await new DeltaBrowser(browsers).RunAsync(profile, "cancel trips", async (page, token) =>
        {
            var answers = new DeltaSearchPage.Answers(log, Read);
            page.Response += answers.OnResponse;
            DeltaPageAnswer preview;
            CancelLink link;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(Timeout);
                try
                {
                    (preview, link) = await OpenPreviewAsync(page, answers, confirmation, firstName, lastName, deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new DeltaPageException($"Delta's cancel page did not show the booking within {Timeout.TotalSeconds:0} seconds. Nothing was cancelled.");
                }
            }
            finally
            {
                page.Response -= answers.OnResponse;
            }
            return await then(page, preview, link, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
}

/// <summary>Keeps cancel pages inside the server-wide shield pause and the one-page-at-a-time turn.</summary>
public sealed class ShieldGuardedCancelPage(IDeltaCancelPage inner, DeltaPageTurn turn) : IDeltaCancelPage
{
    public Task<DeltaPageAnswer> PreviewAsync(string confirmation, string firstName, string lastName, DeltaPageProfile profile, CancellationToken ct) =>
        turn.RunAsync(() => inner.PreviewAsync(confirmation, firstName, lastName, profile, ct), ct);

    public Task<DeltaPageAnswer> CancelAsync(string confirmation, string firstName, string lastName, Func<JsonElement, string> approve,
        DeltaPageProfile profile, CancellationToken ct) =>
        turn.RunAsync(() => inner.CancelAsync(confirmation, firstName, lastName, approve, profile, ct), ct);
}

/// <summary>Stands in for <see cref="DeltaCancelPage"/> on a host that runs no site browsers.</summary>
internal sealed class NoDeltaCancelPage : IDeltaCancelPage
{
    public Task<DeltaPageAnswer> PreviewAsync(string confirmation, string firstName, string lastName, DeltaPageProfile profile, CancellationToken ct) =>
        throw new DeltaPageException("This server runs no browser, so it cannot open Delta's cancel page.");

    public Task<DeltaPageAnswer> CancelAsync(string confirmation, string firstName, string lastName, Func<JsonElement, string> approve,
        DeltaPageProfile profile, CancellationToken ct) =>
        throw new DeltaPageException("This server runs no browser, so it cannot open Delta's cancel page. Nothing was cancelled.");
}
