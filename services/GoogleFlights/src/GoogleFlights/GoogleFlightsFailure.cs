namespace Multiplex.Sites.GoogleFlights;

/// <summary>The kinds of failure a Google Flights call ends in, the same for every front end (#232).</summary>
public enum GoogleFlightsFailureKind
{
    /// <summary>The request is wrong; the message says what to fix. Nothing was sent to Google.</summary>
    InvalidRequest,

    /// <summary>
    /// Google is refusing or throttling this network, or the client is cooling down after it did. Never retried
    /// straight away: not before <see cref="GoogleFlightsFailure.RetryAfter"/>.
    /// </summary>
    Throttled,

    /// <summary>Google could not answer or rejected the request, or what was asked is not available; the message says what to do.</summary>
    Failed,
}

/// <summary>
/// What a failed Google Flights call means, classified once so every front end reports it the same way (#232): each
/// maps the <see cref="Kind"/> to its own form (a tool error, a PowerShell error record) and adds only its own words.
/// </summary>
/// <param name="Kind">What kind of failure it is.</param>
/// <param name="Exception">What the call threw; its message is written for the person or AI to act on.</param>
/// <param name="Id">
/// A short name for the failure that stays the same across releases, e.g. <c>InvalidArgument</c>,
/// <c>GoogleFlightsRefused</c> or <c>GoogleFlightsUnavailableException</c>.
/// </param>
/// <param name="RetryAfter">For <see cref="GoogleFlightsFailureKind.Throttled"/>: the earliest time to ask again.</param>
public sealed record GoogleFlightsFailure(GoogleFlightsFailureKind Kind, Exception Exception, string Id, DateTimeOffset? RetryAfter)
{
    public string Message => Exception.Message;

    /// <summary>
    /// The failure <paramref name="exception"/> means, or <c>null</c> for one that is neither an argument error nor a
    /// Google Flights error (a cancellation, or a fault such as <see cref="InvalidOperationException"/>), which a front end
    /// lets through. Every <see cref="ArgumentException"/> is an invalid request, as both front ends always treated it.
    /// </summary>
    public static GoogleFlightsFailure? Of(Exception exception) => exception switch
    {
        ArgumentException => new(GoogleFlightsFailureKind.InvalidRequest, exception, "InvalidArgument", null),
        GoogleFlightsThrottledException t => new(GoogleFlightsFailureKind.Throttled, t, $"GoogleFlights{t.Reason}", t.RetryAfter),
        GoogleFlightsException => new(GoogleFlightsFailureKind.Failed, exception, exception.GetType().Name, null),
        _ => null,
    };
}
