namespace Multiplex.Sites.GoogleFlights;

/// <summary>Which of a Google Flights search page's own price views to open.</summary>
public enum CalendarView
{
    /// <summary>The page's "Date grid": a round trip's prices for each departure by each return date, 7 by 7.</summary>
    DateGrid,

    /// <summary>The page's "Price graph": a round trip's price for each departure date, for a fixed trip length.</summary>
    PriceGraph,
}

/// <summary>How a <see cref="IGoogleFlightsCalendarPage"/> read ended.</summary>
public enum CalendarPageOutcome
{
    /// <summary>Google's page asked for the view and got an answer; <see cref="CalendarPageResult.Body"/> holds it.</summary>
    Answered,

    /// <summary>
    /// The page did not show the view in time: no button, or no answer from Google that it accepted. This says nothing
    /// about prices; it is never reported as "no prices".
    /// </summary>
    NotShown,

    /// <summary>Google sent the browser to a bot check (<c>/sorry/</c> or <c>/sgsync</c>). Nobody clears it.</summary>
    Challenged,

    /// <summary>
    /// Google refused the page or the view's request: HTTP 429 or 403, or a redirect to its "unsupported browser" page.
    /// </summary>
    Refused,
}

/// <summary>What a <see cref="IGoogleFlightsCalendarPage"/> read found.</summary>
/// <param name="Outcome">How the read ended.</param>
/// <param name="Body">For <see cref="CalendarPageOutcome.Answered"/>: the body of Google's answer to the page, as it came.</param>
public sealed record CalendarPageResult(CalendarPageOutcome Outcome, string? Body = null)
{
    public static CalendarPageResult Answered(string body) => new(CalendarPageOutcome.Answered, body);

    public static CalendarPageResult NotShown { get; } = new(CalendarPageOutcome.NotShown);

    public static CalendarPageResult Challenged { get; } = new(CalendarPageOutcome.Challenged);

    public static CalendarPageResult Refused { get; } = new(CalendarPageOutcome.Refused);
}

/// <summary>
/// Reads a price view from Google Flights' own search page, in a browser (#464). Google answers its calendar requests
/// (<c>GetCalendarGrid</c>, <c>GetCalendarGraph</c>) only when they carry a BotGuard token that the page's own script
/// makes for each request (protocol.md section 2), so the client never sends them. An implementation opens
/// <c>searchPage</c>, presses the page's own button for the view, and returns the answer Google's page gets back.
/// It never builds those requests or that token, and never clears a bot check.
/// </summary>
/// <remarks>
/// Owner's decision (Mark, 2026-12-20, N92 option 1): a browser may be used for provider Google Flights, for the
/// Date grid and Price graph only. Flight search, return flights and airport lookup stay plain HTTPS.
/// The client paces these reads and stops them during a refusal cool-down, as for its own requests. An implementation
/// must not log the answer's content.
/// </remarks>
public interface IGoogleFlightsCalendarPage
{
    /// <summary>
    /// The answer to the view's request that Google's page made, or <see cref="CalendarPageResult.NotShown"/> or
    /// <see cref="CalendarPageResult.Challenged"/>. Ends when <paramref name="ct"/> is cancelled.
    /// </summary>
    Task<CalendarPageResult> ReadAsync(Uri searchPage, CalendarView view, CancellationToken ct);
}

/// <summary>What a browser-backed <see cref="IGoogleFlightsCalendarPage"/> looks for on the page.</summary>
public static class CalendarPageSigns
{
    /// <summary>The path of the request Google's page makes for <paramref name="view"/>.</summary>
    public static string AnswerPath(CalendarView view) =>
        "/_/FlightsFrontendUi/data/travel.frontend.flights.FlightsFrontendService/" +
        (view == CalendarView.DateGrid ? "GetCalendarGrid" : "GetCalendarGraph");

    /// <summary>The text of the page's own button for <paramref name="view"/> (the page is asked for in English).</summary>
    public static string ButtonText(CalendarView view) => view == CalendarView.DateGrid ? "Date grid" : "Price graph";

    /// <summary>Whether <paramref name="url"/> is Google's answer to the page's request for <paramref name="view"/>.</summary>
    public static bool IsAnswer(string url, CalendarView view) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Equals("www.google.com", StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.Equals(AnswerPath(view), StringComparison.Ordinal);

    /// <summary>Whether <paramref name="url"/> is one of Google's bot checks: <c>/sorry/</c> or <c>/sgsync</c>.</summary>
    public static bool IsBotCheck(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Host.Equals("google.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".google.com", StringComparison.OrdinalIgnoreCase))
        && (uri.AbsolutePath.StartsWith("/sorry", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.StartsWith("/sgsync", StringComparison.OrdinalIgnoreCase));
}
