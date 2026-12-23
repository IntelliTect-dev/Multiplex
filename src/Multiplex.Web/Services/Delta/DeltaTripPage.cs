using System.Net;
using System.Text.Json;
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
/// <c>mytrips-api.delta.com/v1/mytrips/travelreservations</c>. Nothing is clicked: the trip details page looks the
/// booking up from its address, and the upcoming trips page lists a signed-in member's trips by itself. Read-only.
/// </summary>
public sealed class DeltaTripPage(SiteBrowserManager browsers, ILogger<DeltaTripPage> log) : IDeltaTripPage
{
    public static readonly Uri TripDetails = new("https://www.delta.com/my-trips/trip-details");
    public static readonly Uri UpcomingTrips = new("https://www.delta.com/my-trips/upcoming-trips");
    public static readonly Uri TripService = new("https://mytrips-api.delta.com/v1/mytrips/travelreservations");

    /// <summary>How long Delta's page may take to show a trip or the list.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    private const string Route = "trips";

    /// <summary>The trip details page's address for one booking, as Delta's own links write it.</summary>
    public static Uri TripDetailsFor(string confirmation, string firstName, string lastName) =>
        new($"{TripDetails}?recordLocator={Uri.EscapeDataString(confirmation)}&firstName={Uri.EscapeDataString(firstName.Trim())}&lastName={Uri.EscapeDataString(lastName.Trim())}");

    public Task<DeltaPageAnswer> ReadTripAsync(string confirmation, string firstName, string lastName, DeltaPageProfile? profile, CancellationToken ct) =>
        RunAsync(profile, TripDetailsFor(confirmation, firstName, lastName), list: false,
            "Delta's page did not show the trip within a minute and a half; check the confirmation number and name, then try again.", ct);

    public Task<DeltaPageAnswer> ListTripsAsync(DeltaPageProfile profile, CancellationToken ct) =>
        RunAsync(profile, UpcomingTrips, list: true,
            "Delta's page did not list your trips within a minute and a half. Delta may have signed you out: reconnect the Delta SkyMiles connector, then try again.", ct);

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
        (401, true) => "Delta has signed you out, so it did not list your trips (HTTP 401). Reconnect the Delta SkyMiles connector, then try again.",
        (_, true) => $"Delta's trip service failed (HTTP {status}), so your trips could not be listed. Try again later; nothing was changed.",
        _ => $"Delta's trip service failed (HTTP {status}), so the trip could not be read. Try again later; nothing was changed.",
    };

    private static bool Failed(DeltaPageAnswer answer) => (int)answer.Status >= 400;

    private async Task<DeltaPageAnswer> RunAsync(DeltaPageProfile? profile, Uri address, bool list, string timedOut, CancellationToken ct)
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
                    await DeltaSearchPage.OpenAsync(page, address, deadline.Token).ConfigureAwait(false);
                    while (true)
                    {
                        var (_, next) = await DeltaSearchPage.AnswerAsync(page, answers, [Route], deadline.Token).ConfigureAwait(false);
                        if (IsWanted(next, list)) return next;
                    }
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
/// Keeps trip pages inside the server-wide shield pause (#512): while it runs no trip page opens, and a refusal on a
/// trip page starts it, as a refused search does (#509). Trip pages open one at a time, at least <see cref="MinimumGap"/>
/// after the last one ended, so many lookups at once do not load Delta rapidly.
/// </summary>
public sealed class ShieldGuardedTripPage(IDeltaTripPage inner, DeltaShieldPause pause, TimeProvider clock) : IDeltaTripPage
{
    public static readonly TimeSpan MinimumGap = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _turn = new(1, 1);
    private DateTimeOffset? _lastEnded;

    public ShieldGuardedTripPage(IDeltaTripPage inner, DeltaShieldPause pause) : this(inner, pause, TimeProvider.System) { }

    public Task<DeltaPageAnswer> ReadTripAsync(string confirmation, string firstName, string lastName, DeltaPageProfile? profile, CancellationToken ct) =>
        GuardAsync(() => inner.ReadTripAsync(confirmation, firstName, lastName, profile, ct), ct);

    public Task<DeltaPageAnswer> ListTripsAsync(DeltaPageProfile profile, CancellationToken ct) =>
        GuardAsync(() => inner.ListTripsAsync(profile, ct), ct);

    private async Task<DeltaPageAnswer> GuardAsync(Func<Task<DeltaPageAnswer>> open, CancellationToken ct)
    {
        await _turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_lastEnded is { } ended && clock.GetUtcNow() - ended < MinimumGap)
                await Task.Delay(MinimumGap - (clock.GetUtcNow() - ended), clock, ct).ConfigureAwait(false);
            // Checked after the wait, so a pause that began meanwhile holds.
            if (pause.Until is { } until)
                throw new DeltaPageException(
                    $"Delta's bot shield refused this server's browser a short while ago, so it opens no Delta page until {DeltaShieldPause.Utc(until)}. " +
                    "Nothing was sent to Delta.") { ShieldRefused = true };
            try
            {
                return await open().ConfigureAwait(false);
            }
            catch (DeltaPageException e) when (e.ShieldRefused)
            {
                var resume = pause.Start();
                throw new DeltaPageException(
                    $"Delta's bot shield refused the server's browser. This server opens no Delta page until {DeltaShieldPause.Utc(resume)}. Do not retry before then.")
                    { ShieldRefused = true };
            }
            finally
            {
                _lastEnded = clock.GetUtcNow();
            }
        }
        finally
        {
            _turn.Release();
        }
    }
}

/// <summary>Stands in for <see cref="DeltaTripPage"/> on a host that runs no site browsers.</summary>
internal sealed class NoDeltaTripPage : IDeltaTripPage
{
    public Task<DeltaPageAnswer> ReadTripAsync(string confirmation, string firstName, string lastName, DeltaPageProfile? profile, CancellationToken ct) =>
        throw new DeltaPageException("This server runs no browser, so it cannot show Delta trips.");

    public Task<DeltaPageAnswer> ListTripsAsync(DeltaPageProfile profile, CancellationToken ct) =>
        throw new DeltaPageException("This server runs no browser, so it cannot show Delta trips.");
}
