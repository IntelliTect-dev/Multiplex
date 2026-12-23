using System.Net;
using Multiplex.Server.SignIn;
using Multiplex.Sites.Delta.Booking;

namespace Multiplex.Web.Services.Delta;

/// <summary>Delta's answers for a Google Flights hand-off: its offer (deep link) and, when the trip summary loaded, its trip total.</summary>
public sealed record DeltaHandoffAnswer(DeltaPageAnswer Offer, DeltaPageAnswer? Total);

/// <summary>Opens a Google Flights "Book with Delta" link the way a person does, without booking (#516).</summary>
public interface IDeltaBookingPage
{
    /// <summary>
    /// Opens the checked link in Delta's page on the person's saved profile and returns Delta's offer and trip total.
    /// Clicks nothing: it stops at Delta's trip summary (review) page. Throws <see cref="DeltaPageException"/> when
    /// Delta's page cannot price the link.
    /// </summary>
    Task<DeltaHandoffAnswer> PrepareAsync(HandoffLink link, DeltaPageProfile profile, CancellationToken ct);
}

/// <summary>
/// Google Flights' hand-off in the server's browser (#516, recording S3). Delta's page reads the link, posts it to
/// <c>www.delta.com/shop/deeplink</c> and moves on to its trip summary, which posts
/// <c>www.delta.com/checkout/tripTotalForAllPax</c>. This reads both answers and clicks nothing.
/// </summary>
public sealed class DeltaBookingPage(SiteBrowserManager browsers, ILogger<DeltaBookingPage> log) : IDeltaBookingPage
{
    public static readonly Uri Deeplink = new("https://www.delta.com/shop/deeplink");
    public static readonly Uri TripTotal = new("https://www.delta.com/checkout/tripTotalForAllPax");

    /// <summary>How long Delta's page may take to price the link.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    /// <summary>How long to wait for the trip total once the offer has come.</summary>
    public static readonly TimeSpan TotalWait = TimeSpan.FromSeconds(30);

    private const string OfferRoute = "deeplink";
    private const string TotalRoute = "total";

    /// <summary>What one response in the page is: Delta's offer or trip total, refused or not; else null.</summary>
    internal static (string Route, bool Refused, bool AsMember)? Read(string url, string method, HttpStatusCode status,
        IEnumerable<KeyValuePair<string, string>>? headers)
    {
        if (!method.Equals("POST", StringComparison.OrdinalIgnoreCase) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || !uri.Host.Equals(Deeplink.Host, StringComparison.OrdinalIgnoreCase))
            return null;
        var route = uri.AbsolutePath.Equals(Deeplink.AbsolutePath, StringComparison.OrdinalIgnoreCase) ? OfferRoute
            : uri.AbsolutePath.Equals(TripTotal.AbsolutePath, StringComparison.OrdinalIgnoreCase) ? TotalRoute
            : null;
        return route is null ? null : (route, status is (HttpStatusCode)444 or HttpStatusCode.Forbidden, DeltaSearchPage.SentAsMember(headers));
    }

    /// <summary>Delta's offer, or a clear failure when Delta's booking service failed (HTTP 4xx or 5xx).</summary>
    internal static DeltaPageAnswer Checked(DeltaPageAnswer offer) =>
        (int)offer.Status >= 400
            ? throw new DeltaPageException($"Delta's booking service failed (HTTP {(int)offer.Status}), so it did not price the link. Try a fresh link later; nothing was booked.")
            : offer;

    public async Task<DeltaHandoffAnswer> PrepareAsync(HandoffLink link, DeltaPageProfile profile, CancellationToken ct) =>
        await new DeltaBrowser(browsers).RunAsync(profile, "prepare a booking", async (page, token) =>
        {
            var answers = new DeltaSearchPage.Answers(log, Read);
            page.Response += answers.OnResponse;
            try
            {
                var answer = await CollectAsync(
                    open: t => DeltaSearchPage.OpenAsync(page, link.Address, t),
                    next: async (route, t) => (await DeltaSearchPage.AnswerAsync(page, answers, [route], t).ConfigureAwait(false)).Answer,
                    Timeout, TotalWait, log, token).ConfigureAwait(false);
                log.LogInformation("Delta's page priced a hand-off link ({As}).", answer.Offer.AsMember ? "signed in" : "as a guest");
                return answer;
            }
            finally
            {
                page.Response -= answers.OnResponse;
            }
        }, ct).ConfigureAwait(false);

    /// <summary>
    /// Opens the page and collects Delta's offer within <paramref name="timeout"/>, then its trip total within
    /// <paramref name="totalWait"/> more. A missing or failed total leaves the offer's own price; a late offer still counts
    /// while the total is awaited.
    /// </summary>
    internal static async Task<DeltaHandoffAnswer> CollectAsync(Func<CancellationToken, Task> open, Func<string, CancellationToken, Task<DeltaPageAnswer>> next,
        TimeSpan timeout, TimeSpan totalWait, ILogger log, CancellationToken ct)
    {
        DeltaPageAnswer offer;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            deadline.CancelAfter(timeout);
            try
            {
                await open(deadline.Token).ConfigureAwait(false);
                offer = Checked(await next(OfferRoute, deadline.Token).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("Delta's hand-off page timed out.");
                throw new DeltaPageException("Delta's page did not price the link within a minute and a half; try a fresh link from Google Flights.");
            }
        }
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(totalWait);
        try
        {
            var total = await next(TotalRoute, wait.Token).ConfigureAwait(false);
            return new DeltaHandoffAnswer(offer, (int)total.Status < 400 ? total : null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            log.LogInformation("Delta's trip summary gave no trip total in time; the offer's own price stands.");
            return new DeltaHandoffAnswer(offer, null);
        }
    }
}

/// <summary>Keeps hand-offs inside the server-wide shield pause and the one-page-at-a-time turn.</summary>
public sealed class ShieldGuardedBookingPage(IDeltaBookingPage inner, DeltaPageTurn turn) : IDeltaBookingPage
{
    public Task<DeltaHandoffAnswer> PrepareAsync(HandoffLink link, DeltaPageProfile profile, CancellationToken ct) =>
        turn.RunAsync(() => inner.PrepareAsync(link, profile, ct), ct);
}

/// <summary>Stands in for <see cref="DeltaBookingPage"/> on a host that runs no site browsers.</summary>
internal sealed class NoDeltaBookingPage : IDeltaBookingPage
{
    public Task<DeltaHandoffAnswer> PrepareAsync(HandoffLink link, DeltaPageProfile profile, CancellationToken ct) =>
        throw new DeltaPageException("This server runs no browser, so it cannot open Delta's booking pages.");
}
