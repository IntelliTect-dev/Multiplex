using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Multiplex.Server.SignIn;
using Multiplex.Sites.Delta.Trips;
using PuppeteerSharp;

namespace Multiplex.Web.Services.Delta;

/// <summary>Reads Delta's My Trips pages the way a person does: in Delta's own page, in the server's browser (#512).</summary>
public interface IDeltaTripPage
{
    /// <summary>
    /// Opens Delta's trip details page for one booking and returns the answer Delta's page got: a booking found by
    /// confirmation number and a passenger's name. With <paramref name="profile"/>, on the person's saved Delta profile.
    /// Throws <see cref="DeltaPageException"/> when Delta's page cannot show the trip.
    /// </summary>
    Task<DeltaPageAnswer> ReadTripAsync(string confirmation, string firstName, string lastName, DeltaPageProfile? profile, CancellationToken ct);

    /// <summary>Opens Delta's upcoming trips page on the person's saved profile and returns Delta's list of their trips.</summary>
    Task<DeltaPageAnswer> ListTripsAsync(DeltaPageProfile profile, CancellationToken ct);
}

/// <summary>
/// Delta's My Trips in the server's browser (#512). Delta's trip service refuses calls sent outside a browser (HTTP 444
/// from its bot shield, 2026-12-23), so this opens Delta's own page and reads the answer the page gets from
/// <c>mytrips-api.delta.com/v1/mytrips/travelreservations</c>. Nothing is clicked: the trip details page looks up the
/// booking that Delta's Find Trip page left for it in the tab's session storage, and the upcoming trips page lists a
/// signed-in member's trips by itself. The trip details page's address is no way in: its <c>recordLocator</c> is a value
/// Delta encrypted, and the plain confirmation number there makes Delta's trip service fail with HTTP 500 (#569). Read-only.
/// </summary>
public sealed partial class DeltaTripPage(SiteBrowserManager browsers, ILogger<DeltaTripPage> log) : IDeltaTripPage
{
    public static readonly Uri FindTrip = new("https://www.delta.com/my-trips/search");
    public static readonly Uri TripDetails = new("https://www.delta.com/my-trips/trip-details");
    public static readonly Uri UpcomingTrips = new("https://www.delta.com/my-trips/upcoming-trips");
    public static readonly Uri TripService = new("https://mytrips-api.delta.com/v1/mytrips/travelreservations");

    /// <summary>
    /// How long Delta's page may take to show a trip or the list. Shorter than the 60 seconds an AI client waits for a
    /// tool, so the person gets this server's reason and not the client's own timeout (#569).
    /// </summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(45);

    internal const string Route = "trips";

    /// <summary>Where a message asks for a new sign-in; the tool, which knows this server's address, adds the link after it.</summary>
    internal const string SignInAgain = "Sign in to Delta again";

    public Task<DeltaPageAnswer> ReadTripAsync(string confirmation, string firstName, string lastName, DeltaPageProfile? profile, CancellationToken ct) =>
        RunAsync(profile, list: false, (page, answers, token) => LookUpAsync(page, answers, confirmation, firstName, lastName, token),
            $"Delta's page did not show the trip within {Timeout.TotalSeconds:0} seconds; check the confirmation number and name, then try again.", ct);

    public Task<DeltaPageAnswer> ListTripsAsync(DeltaPageProfile profile, CancellationToken ct) =>
        RunAsync(profile, list: true, ListAsync,
            $"Delta's page did not list your trips within {Timeout.TotalSeconds:0} seconds. Delta may have signed you out. {SignInAgain}, then try again.", ct);

    /// <summary>
    /// Looks one booking up with what Delta's Find Trip page hands over: the plain confirmation number and name, in the
    /// tab's session storage before the trip details page's own scripts run. That page then sends the lookup itself (#569).
    /// </summary>
    internal static async Task<DeltaPageAnswer> LookUpAsync(IPage page, DeltaSearchPage.Answers answers, string confirmation, string firstName,
        string lastName, CancellationToken ct)
    {
        await page.EvaluateExpressionOnNewDocumentAsync(FindTripScript(confirmation, firstName, lastName)).WaitAsync(ct).ConfigureAwait(false);
        await DeltaSearchPage.OpenAsync(page, TripDetails, ct).ConfigureAwait(false);
        try
        {
            return await WantedAsync(page, answers, list: false, SentBack, ct).ConfigureAwait(false);
        }
        catch (DeltaPageException e) when (!e.ShieldRefused)
        {
            var reason = await ReasonAsync(page, ct).ConfigureAwait(false)
                ?? (e.Message == SentBack ? "Check the confirmation number and the name as it is on the ticket; if they are right, try again later." : null);
            if (reason is null) throw;
            throw new DeltaPageException($"{e.Message} {reason}");
        }
    }

    private const string SentBack = "Delta's page went back to its Find Trip form without showing a booking.";

    /// <summary>
    /// Why Delta did not show a booking, from its Find Trip page; null when that page does not come or names no reason.
    /// Delta's trip page leaves for it as soon as a lookup fails, often before the answer's body can be read: the error
    /// code is then only in the address, and the page shows Delta's message for that code (#572).
    /// Running out of time ends only this search for a reason: the failure already known still reaches the person.
    /// </summary>
    private static async Task<string?> ReasonAsync(IPage page, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(ReasonWait);
        string? code = null;
        var message = "";
        try
        {
            while (!IsFindTrip(page.Url)) await Task.Delay(ReasonPoll, wait.Token).ConfigureAwait(false);
            code = ErrorCode(page.Url);
            while (code is not null && message.Length == 0)
            {
                await Task.Delay(ReasonPoll, wait.Token).ConfigureAwait(false);
                try
                {
                    message = Spaces().Replace(await page.EvaluateExpressionAsync<string>(ReasonText).WaitAsync(wait.Token).ConfigureAwait(false) ?? "", " ").Trim();
                }
                catch (PuppeteerException)
                {
                    // The page is between documents: read it again.
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        if (code is null) return null;
        if (message.Length > 300) message = message[..300] + "...";
        return message.Length == 0 ? $"Delta's code for this is {code}." : $"Delta's page says: \"{message}\" (Delta's code {code}).";
    }

    private static readonly TimeSpan ReasonWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ReasonPoll = TimeSpan.FromMilliseconds(250);

    /// <summary>The text of the message a person sees in either of the two forms Delta's Find Trip page has.</summary>
    private const string ReasonText =
        "[...document.querySelectorAll('.compact-messaging-label, .mt-flight-lookup-alert-content')].find(e => e.offsetParent !== null && e.textContent.trim())?.textContent ?? ''";

    /// <summary>Delta's error code in its Find Trip page's address; null for none, for "0" (Delta gave no code) and for anything not a code.</summary>
    internal static string? ErrorCode(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && System.Web.HttpUtility.ParseQueryString(uri.Query)["errorCodes"] is { } code && code != "0" && Code().IsMatch(code)
            ? code
            : null;

    [GeneratedRegex(@"\A[A-Za-z0-9_,-]{1,40}\z")]
    private static partial Regex Code();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    /// <summary>Opens the upcoming trips page and reads the member's list. Delta sends a signed-out person to its Find Trip page instead.</summary>
    internal static async Task<DeltaPageAnswer> ListAsync(IPage page, DeltaSearchPage.Answers answers, CancellationToken ct)
    {
        await DeltaSearchPage.OpenAsync(page, UpcomingTrips, ct).ConfigureAwait(false);
        return await WantedAsync(page, answers, list: true,
            $"Delta has signed you out, so it did not list your trips. {SignInAgain}, then try again.", ct).ConfigureAwait(false);
    }

    /// <summary>Stores what Delta's Find Trip page stores for the trip details page, on that page only.</summary>
    internal static string FindTripScript(string confirmation, string firstName, string lastName)
    {
        var request = JsonSerializer.Serialize(new
        {
            app = "ft",
            recordLocator = confirmation,
            firstName = firstName.Trim(),
            lastName = lastName.Trim(),
            searchType = "confirmationNo",
        });
        return $"if (location.origin + location.pathname === {JsonSerializer.Serialize(TripDetails.AbsoluteUri)}) sessionStorage.setItem('trip_request', {JsonSerializer.Serialize(request)});";
    }

    private static async Task<DeltaPageAnswer> WantedAsync(IPage page, DeltaSearchPage.Answers answers, bool list, string sentBack, CancellationToken ct)
    {
        while (true)
        {
            var (_, next) = await DeltaSearchPage.AnswerAsync(page, answers, [Route], ct, () =>
            {
                if (IsFindTrip(page.Url)) throw new DeltaPageException(sentBack);
            }).ConfigureAwait(false);
            if (IsWanted(next, list)) return next;
        }
    }

    /// <summary>Whether the page is Delta's Find Trip form, where Delta sends a lookup it cannot show and a signed-out person.</summary>
    internal static bool IsFindTrip(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Equals(FindTrip.Host, StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.TrimEnd('/').Equals(FindTrip.AbsolutePath, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a response in the page is Delta's trip service answering it; refused on 444 or 403.</summary>
    internal static (string Route, bool Refused, bool AsMember)? Read(string url, string method, HttpStatusCode status,
        IEnumerable<KeyValuePair<string, string>>? headers) =>
        method.Equals("POST", StringComparison.OrdinalIgnoreCase)
        && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Equals(TripService.Host, StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.Equals(TripService.AbsolutePath, StringComparison.Ordinal)
            ? (Route, status is (HttpStatusCode)444 or HttpStatusCode.Forbidden, DeltaSearchPage.SentAsMember(headers))
            : null;

    /// <summary>
    /// Whether an answer is the one the page was opened for: the member's list, or a booking. Delta's error list ends
    /// the wait either way, so its message reaches the person. Any other failed answer (HTTP 4xx or 5xx) ends the wait
    /// with its status, rather than waiting out the deadline and blaming the name or number (#514).
    /// </summary>
    internal static bool IsWanted(DeltaPageAnswer answer, bool list)
    {
        try
        {
            using var doc = JsonDocument.Parse(answer.Json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("errors", out _)) return true;
            if (!Failed(answer)) return DeltaTrips.IsList(doc.RootElement) == list;
        }
        catch (JsonException) when (!Failed(answer))
        {
            return false;
        }
        catch (JsonException)
        {
        }
        throw new DeltaPageException(Failure((int)answer.Status, list));
    }

    /// <summary>What a failed trip-service answer means to the person, by its status and the page it came from.</summary>
    internal static string Failure(int status, bool list) => (status, list) switch
    {
        (401, true) => $"Delta has signed you out, so it did not list your trips (HTTP 401). {SignInAgain}, then try again.",
        (_, true) => $"Delta's trip service failed (HTTP {status}), so your trips could not be listed. Try again later; nothing was changed.",
        (400, false) => "Delta did not accept the lookup (HTTP 400), so the trip could not be read; nothing was changed.",
        _ => $"Delta's trip service failed (HTTP {status}), so the trip could not be read. Try again later; nothing was changed.",
    };

    private static bool Failed(DeltaPageAnswer answer) => (int)answer.Status >= 400;

    private async Task<DeltaPageAnswer> RunAsync(DeltaPageProfile? profile, bool list,
        Func<IPage, DeltaSearchPage.Answers, CancellationToken, Task<DeltaPageAnswer>> read, string timedOut, CancellationToken ct)
    {
        try
        {
            var answer = await new DeltaBrowser(browsers).RunAsync(profile, "show trips", async (page, token) =>
            {
                // The deadline starts once the page is open to use: waiting for the profile or Chrome is not Delta's delay.
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(Timeout);
                var answers = new DeltaSearchPage.Answers(log, Read);
                page.Response += answers.OnResponse;
                try
                {
                    return await read(page, answers, deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    log.LogWarning("Delta's trip page timed out.");
                    throw new DeltaPageException(timedOut);
                }
                finally
                {
                    page.Response -= answers.OnResponse;
                }
            }, ct).ConfigureAwait(false);
            log.LogInformation("Delta's page answered a trip {Kind} ({As}).", list ? "list" : "lookup", answer.AsMember ? "signed in" : "as a guest");
            return answer;
        }
        catch (PuppeteerException e)
        {
            log.LogWarning("Delta's trip page failed ({Error}).", e.GetType().Name);
            throw new DeltaPageException("Delta's page could not show the trip just now; try again in a few minutes.");
        }
    }
}

/// <summary>
/// Keeps trip pages inside the server-wide shield pause and the one-page-at-a-time turn (<see cref="DeltaPageTurn"/>).
/// </summary>
public sealed class ShieldGuardedTripPage(IDeltaTripPage inner, DeltaPageTurn turn) : IDeltaTripPage
{
    public static readonly TimeSpan MinimumGap = DeltaPageTurn.MinimumGap;

    public ShieldGuardedTripPage(IDeltaTripPage inner, DeltaShieldPause pause, TimeProvider clock) : this(inner, new DeltaPageTurn(pause, clock)) { }

    public ShieldGuardedTripPage(IDeltaTripPage inner, DeltaShieldPause pause) : this(inner, pause, TimeProvider.System) { }

    public Task<DeltaPageAnswer> ReadTripAsync(string confirmation, string firstName, string lastName, DeltaPageProfile? profile, CancellationToken ct) =>
        turn.RunAsync(() => inner.ReadTripAsync(confirmation, firstName, lastName, profile, ct), ct);

    public Task<DeltaPageAnswer> ListTripsAsync(DeltaPageProfile profile, CancellationToken ct) =>
        turn.RunAsync(() => inner.ListTripsAsync(profile, ct), ct);
}

/// <summary>Stands in for <see cref="DeltaTripPage"/> on a host that runs no site browsers.</summary>
internal sealed class NoDeltaTripPage : IDeltaTripPage
{
    public Task<DeltaPageAnswer> ReadTripAsync(string confirmation, string firstName, string lastName, DeltaPageProfile? profile, CancellationToken ct) =>
        throw new DeltaPageException("This server runs no browser, so it cannot show Delta trips.");

    public Task<DeltaPageAnswer> ListTripsAsync(DeltaPageProfile profile, CancellationToken ct) =>
        throw new DeltaPageException("This server runs no browser, so it cannot show Delta trips.");
}
