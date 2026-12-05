using System.Net;
using System.Reflection;
using System.Text;

namespace Multiplex.Web.Services.GoogleMaps;

/// <summary>The Google Maps service's own <see cref="SiteGate"/>: one for the whole host.</summary>
public sealed record GoogleMapsGate(SiteGate Gate);

/// <summary>
/// Calls Google Maps' own web endpoints on www.google.com over plain HTTPS: signed out, no cookies, one request at a
/// time through the <see cref="GoogleMapsGate"/>, and a stop at any block. Google can refuse a whole network for
/// hours, so a refusal (a redirect to its "unusual traffic" check, HTTP 429 or 403) pauses every call for a while,
/// doubling with each refusal in a row; nothing is ever retried at once. What it remembers (the pause) belongs to the
/// process, never to an MCP session.
/// </summary>
public sealed class GoogleMapsClient(IHttpClientFactory http, GoogleMapsGate gate, TimeProvider time, ILogger<GoogleMapsClient> log)
{
    public const string HttpClientName = "googlemaps";
    public const string InfoUrl = "https://github.com/IntelliTect-dev/Multiplex/tree/main/services/GoogleMaps";
    public static readonly TimeSpan CallDeadline = TimeSpan.FromSeconds(50);
    public static readonly TimeSpan FirstPause = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan LongestPause = TimeSpan.FromHours(6);

    /// <summary>
    /// Chrome's form, then this service's name and link in the conventional <c>(compatible; ...)</c> comment, as the
    /// Google Flights service does (owner's decision for Google, 2026-11-22): Google answers browser user agents.
    /// </summary>
    public static string UserAgent { get; } =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 "
        + $"(compatible; Multiplex-GoogleMaps/{typeof(GoogleMapsClient).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "1.0"}; +{InfoUrl})";

    private readonly CircuitBreaker _breaker = new(time, FirstPause, LongestPause);

    public async Task<GoogleMapsSearchAnswer> SearchAsync(string query, int limit, GoogleMapsPoint? near, CancellationToken ct)
    {
        var answer = GoogleMapsResponses.ParseSearch(query.Trim(), await GetAsync(GoogleMapsRequests.Search(query, limit, near), ct).ConfigureAwait(false));
        // Google may list more than it was asked for; the caller asked for at most limit.
        return answer.Results.Count > limit ? answer with { Results = [.. answer.Results.Take(limit)] } : answer;
    }

    public async Task<GoogleMapsPlace> GetPlaceAsync(string placeId, CancellationToken ct) =>
        GoogleMapsResponses.ParsePlace(await GetAsync(GoogleMapsRequests.Place(placeId), ct).ConfigureAwait(false));

    public async Task<GoogleMapsReviewsAnswer> GetReviewsAsync(string placeId, GoogleMapsReviewSort sort, CancellationToken ct)
    {
        var id = GoogleMapsRequests.RequirePlaceId(placeId);
        var body = await SendAsync(HttpMethod.Post, GoogleMapsRequests.ReviewsUrl, GoogleMapsRequests.ReviewsBody(id, sort), ct).ConfigureAwait(false);
        var page = GoogleMapsResponses.ParseReviews(body);
        return new GoogleMapsReviewsAnswer(id, sort, page.Reviews, page.MoreExist
            ? "Google Maps has more reviews than these, but this service reads only the first page; " +
              "ask again with another sort (relevant, newest, highest, lowest) for others."
            : "Signed out, Google Maps gives the first few reviews in each order and no further pages; " +
              "ask again with another sort (relevant, newest, highest, lowest) for others. More needs a Google sign-in, which this service does not do yet.");
    }

    public async Task<GoogleMapsDirectionsAnswer> GetDirectionsAsync(GoogleMapsDirectionsRequest request, CancellationToken ct) =>
        GoogleMapsResponses.ParseDirections(await GetAsync(GoogleMapsRequests.Directions(request), ct).ConfigureAwait(false));

    private Task<string> GetAsync(Uri url, CancellationToken ct) => SendAsync(HttpMethod.Get, url, null, ct);

    private async Task<string> SendAsync(HttpMethod method, Uri url, string? form, CancellationToken ct)
    {
        ThrowIfPaused();
        var (status, location, body) = await gate.Gate.RunAsync(SiteRequestKind.Page, null, time.GetUtcNow() + CallDeadline,
            // Checked again at the front of the queue: the call ahead may have met a block.
            ThrowIfPaused,
            async token =>
            {
                using var request = new HttpRequestMessage(method, url);
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                request.Headers.TryAddWithoutValidation("Accept", "*/*");
                request.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
                if (form is not null)
                {
                    request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(form));
                    request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/x-www-form-urlencoded;charset=UTF-8");
                    request.Headers.TryAddWithoutValidation("x-same-domain", "1");
                }
                try
                {
                    using var response = await http.CreateClient(HttpClientName).SendAsync(request, token).ConfigureAwait(false);
                    return (response.StatusCode, response.Headers.Location?.ToString() ?? "",
                        await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
                }
                catch (Exception e) when (e is HttpRequestException or IOException
                                          || (e is OperationCanceledException && !ct.IsCancellationRequested))
                {
                    // No answer at all (the network, a timeout, a cut-off answer): an error to try again, not a block.
                    log.LogWarning("Google Maps {Method} {Path}: no answer ({Reason}).", method, url.AbsolutePath, e.GetType().Name);
                    throw new SiteUnavailableException("Google Maps could not be reached; try again in a few minutes.");
                }
            }, ct).ConfigureAwait(false);

        log.LogInformation("Google Maps {Method} {Path}: {Status}.", method, url.AbsolutePath, (int)status);
        if (location.Contains("/sorry/", StringComparison.OrdinalIgnoreCase)
            // Only a page can be the check: an answer behind the )]}' guard may quote anything (a review, say).
            || (!body.StartsWith(")]}'", StringComparison.Ordinal) && body.Contains("unusual traffic", StringComparison.OrdinalIgnoreCase)))
            throw Pause("it asked for its \"unusual traffic\" check, which only a person in a browser can clear");
        switch (status)
        {
            case HttpStatusCode.TooManyRequests:
                throw Pause("it said there were too many requests (HTTP 429)");
            case HttpStatusCode.Forbidden:
                throw Pause("it refused the request (HTTP 403)");
            case >= HttpStatusCode.InternalServerError:
                throw new SiteUnavailableException($"Google Maps had a server error (HTTP {(int)status}); try again in a few minutes.");
            case HttpStatusCode.OK:
                _breaker.Succeeded();
                return body;
            default:
                throw new SiteUnavailableException(location.Length > 0
                    ? $"Google Maps answered HTTP {(int)status}, redirecting to {location}, where an answer was expected."
                    : $"Google Maps answered HTTP {(int)status} where an answer was expected.");
        }
    }

    private SiteBlockedException Pause(string reason)
    {
        var until = _breaker.Trip(reason);
        log.LogWarning("Google Maps requests are paused until {Until:HH:mm} UTC: {Reason}.", until, reason);
        return new SiteBlockedException(PausedMessage(_breaker.Pause!.Value.Reason, until));
    }

    private void ThrowIfPaused()
    {
        if (_breaker.Pause is { } pause) throw new SiteBlockedException(PausedMessage(pause.Reason, pause.Until));
    }

    private static string PausedMessage(string reason, DateTimeOffset until) =>
        $"Google Maps refused this service's requests ({reason}). Google Maps requests are paused until {until:HH:mm} UTC, so this network is not blocked for longer.";
}
