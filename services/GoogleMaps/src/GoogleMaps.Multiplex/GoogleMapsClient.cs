using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

using Docs = Multiplex.Sites.GoogleMaps.GoogleMapsDocs;

namespace Multiplex.Web.Services.GoogleMaps;

/// <summary>The Google Maps services' own <see cref="SiteGate"/>: one for the whole host, shared by both connectors.</summary>
public sealed record GoogleMapsGate(SiteGate Gate);

/// <summary>
/// Calls Google Maps' own web endpoints on www.google.com over plain HTTPS, one request at a time through the
/// <see cref="GoogleMapsGate"/>, and a stop at any block. Both connectors use this one client: Google Maps signed out
/// (no cookies, <c>authuser=0</c>) and Google Maps - Signed In, which hands each call the person's
/// <see cref="GoogleMapsSession"/> (their cookies, and their email as <c>authuser</c>). They send from the same address,
/// so they share the gate and the pause. Google can refuse a whole network for hours, so a refusal (a redirect to its
/// "unusual traffic" check, HTTP 429 or 403) pauses every call for a while, doubling with each refusal in a row; nothing
/// is ever retried at once, and a list change is never retried at all. What it remembers (the pause) belongs to the
/// process, never to an MCP session.
/// </summary>
public sealed partial class GoogleMapsClient(IHttpClientFactory http, GoogleMapsGate gate, TimeProvider time, ILogger<GoogleMapsClient> log)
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

    /// <summary>How long a signed-in <c>/maps</c> page's tokens and account check are reused for reads.</summary>
    public static readonly TimeSpan BootstrapLifetime = TimeSpan.FromMinutes(5);

    private readonly CircuitBreaker _breaker = new(time, FirstPause, LongestPause);

    /// <summary>The last signed-in <c>/maps</c> page read per account, with the session it was read with.</summary>
    private readonly ConcurrentDictionary<string, (string Cookie, GoogleMapsBootstrap Page, DateTimeOffset Until)> _bootstraps =
        new(StringComparer.OrdinalIgnoreCase);

    [Description(Docs.ClientSearch)]
    public async Task<GoogleMapsSearchAnswer> SearchAsync(string query, int limit, GoogleMapsPoint? near, CancellationToken ct,
        GoogleMapsSession? session = null)
    {
        var answer = GoogleMapsResponses.ParseSearch(query.Trim(),
            await GetAsync(GoogleMapsRequests.Search(query, limit, near, session?.Email), session, ct).ConfigureAwait(false));
        // Google may list more than it was asked for; the caller asked for at most limit.
        return answer.Results.Count > limit ? answer with { Results = [.. answer.Results.Take(limit)] } : answer;
    }

    [Description(Docs.ClientGetPlace)]
    public async Task<GoogleMapsPlace> GetPlaceAsync(string placeId, CancellationToken ct, GoogleMapsSession? session = null) =>
        GoogleMapsResponses.ParsePlace(await GetAsync(GoogleMapsRequests.Place(placeId, session?.Email), session, ct).ConfigureAwait(false));

    /// <summary>
    /// Signed out: the first page in <paramref name="sort"/> order (Google gives 5 and no more pages). Signed in: a page of
    /// 10, the page after <paramref name="pageToken"/> when given, with the token for the next one when Google holds more.
    /// </summary>
    [Description(Docs.ClientGetReviews)]
    public async Task<GoogleMapsReviewsAnswer> GetReviewsAsync(string placeId, GoogleMapsReviewSort sort, CancellationToken ct,
        GoogleMapsSession? session = null, string? pageToken = null)
    {
        var id = GoogleMapsRequests.RequirePlaceId(placeId);
        if (session is null)
        {
            var body = await SendAsync(HttpMethod.Post, GoogleMapsRequests.ReviewsUrl, GoogleMapsRequests.ReviewsBody(id, sort), null, ct)
                .ConfigureAwait(false);
            var page = GoogleMapsResponses.ParseReviews(body);
            return new GoogleMapsReviewsAnswer(id, sort, page.Reviews, page.MoreExist
                ? "Google Maps has more reviews than these, but this service reads only the first page; " +
                  "ask again with another sort (relevant, newest, highest, lowest) for others."
                : "Signed out, Google Maps gives the first few reviews in each order and no further pages; " +
                  "ask again with another sort (relevant, newest, highest, lowest) for others. More needs a Google sign-in: the Google Maps - Signed In connector pages through them.");
        }

        var token = pageToken is null ? null : GoogleMapsRequests.RequireReviewsToken(pageToken);
        var bootstrap = await BootstrapAsync(session, ct).ConfigureAwait(false);
        var signedIn = GoogleMapsResponses.ParseReviews(await SendAsync(HttpMethod.Post, GoogleMapsRequests.ReviewsUrlFor(session.Email),
            GoogleMapsRequests.ReviewsBody(id, sort, token, bootstrap.Kei, bootstrap.At), session, ct).ConfigureAwait(false));
        return new GoogleMapsReviewsAnswer(id, sort, signedIn.Reviews, signedIn.Continuation is null
            ? "These are the last reviews Google Maps gave in this order: it held no further page."
            : "Google Maps has more reviews in this order: pass nextPageToken as pageToken, with the same placeId and sort, for the next page.")
        {
            NextPageToken = signedIn.Continuation,
        };
    }

    [Description(Docs.ClientGetDirections)]
    public async Task<GoogleMapsDirectionsAnswer> GetDirectionsAsync(GoogleMapsDirectionsRequest request, CancellationToken ct,
        GoogleMapsSession? session = null) =>
        GoogleMapsResponses.ParseDirections(await GetAsync(GoogleMapsRequests.Directions(request, session?.Email), session, ct).ConfigureAwait(false));

    /// <summary>
    /// The signed-in <c>/maps</c> page's <c>kEI</c>, write tokens and <c>at</c>, after checking that it is signed in to the
    /// session's account. Reads reuse a page read with the same session for <see cref="BootstrapLifetime"/>, so paging does
    /// not reload it; a change (<paramref name="fresh"/>) always reads it again. A <see cref="GoogleMapsSignedOutException"/>
    /// from here comes before anything was changed.
    /// </summary>
    public async Task<GoogleMapsBootstrap> BootstrapAsync(GoogleMapsSession session, CancellationToken ct, bool fresh = false)
    {
        var now = time.GetUtcNow();
        if (!fresh && _bootstraps.TryGetValue(session.Email, out var kept) && kept.Cookie == session.Cookie && kept.Until > now)
            return kept.Page;
        _bootstraps.TryRemove(session.Email, out _);
        var page = GoogleMapsResponses.ParseBootstrap(
            await SendAsync(HttpMethod.Get, GoogleMapsRequests.MapsPage(session.Email), null, session, ct, page: true).ConfigureAwait(false),
            session.Email);
        _bootstraps[session.Email] = (session.Cookie, page, time.GetUtcNow() + BootstrapLifetime);
        return page;
    }

    [Description(Docs.ClientListLists)]
    public async Task<GoogleMapsListsAnswer> ListListsAsync(GoogleMapsSession session, CancellationToken ct)
    {
        var bootstrap = await BootstrapAsync(session, ct).ConfigureAwait(false);
        return GoogleMapsResponses.ParseLists(
            await GetAsync(GoogleMapsRequests.Lists(session.Email, bootstrap.Kei), session, ct).ConfigureAwait(false));
    }

    [Description(Docs.ClientGetList)]
    public async Task<GoogleMapsListPage> GetListAsync(GoogleMapsSession session, GoogleMapsListHandle list, string? pageToken, CancellationToken ct)
    {
        var token = pageToken is null ? null : GoogleMapsRequests.RequireListPageToken(pageToken);
        var bootstrap = await BootstrapAsync(session, ct).ConfigureAwait(false);
        return GoogleMapsResponses.ParseListPage(
            await GetAsync(GoogleMapsRequests.GetList(session.Email, list, bootstrap.Kei, token), session, ct).ConfigureAwait(false));
    }

    [Description(Docs.ClientCreateList)]
    public async Task<GoogleMapsListChange> CreateListAsync(GoogleMapsSession session, string name, CancellationToken ct)
    {
        var title = GoogleMapsRequests.RequireListName(name);
        var bootstrap = await BootstrapAsync(session, ct, fresh: true).ConfigureAwait(false);
        var answer = await WriteAsync(GoogleMapsRequests.CreateList(session.Email, title, bootstrap), session, ct).ConfigureAwait(false);
        GoogleMapsListHandle created;
        try
        {
            created = GoogleMapsResponses.ParseCreatedList(answer);
        }
        catch (SiteLayoutChangedException)
        {
            throw new SiteException($"Google Maps accepted the new list \"{title}\" but its answer did not give the new list's id, so the " +
                                    "list was probably created. Do not create it again: check your lists with list_lists.");
        }
        return new GoogleMapsListChange($"Created the private list \"{title}\".", created.ToString(), title);
    }

    [Description(Docs.ClientRenameList)]
    public async Task<GoogleMapsListChange> RenameListAsync(GoogleMapsSession session, GoogleMapsListHandle list, string name, CancellationToken ct)
    {
        var title = GoogleMapsRequests.RequireListName(name);
        var bootstrap = await BootstrapAsync(session, ct, fresh: true).ConfigureAwait(false);
        GoogleMapsResponses.ParseWrite(
            await WriteAsync(GoogleMapsRequests.RenameList(session.Email, list, title, bootstrap), session, ct).ConfigureAwait(false));
        return new GoogleMapsListChange($"Renamed the list to \"{title}\".", list.ToString(), title);
    }

    [Description(Docs.ClientDeleteList)]
    public async Task<GoogleMapsListChange> DeleteListAsync(GoogleMapsSession session, GoogleMapsListHandle list, CancellationToken ct)
    {
        var bootstrap = await BootstrapAsync(session, ct, fresh: true).ConfigureAwait(false);
        GoogleMapsResponses.ParseWrite(
            await WriteAsync(GoogleMapsRequests.DeleteList(session.Email, list, bootstrap), session, ct).ConfigureAwait(false));
        return new GoogleMapsListChange("Deleted the list.", list.ToString());
    }

    /// <summary>Saves a place to a list (<paramref name="add"/>) or removes it: the page, then the place's details, then the change.</summary>
    [Description(Docs.ClientChangeListItem)]
    public async Task<GoogleMapsListChange> ChangeListItemAsync(GoogleMapsSession session, GoogleMapsListHandle list, string placeId, bool add,
        CancellationToken ct)
    {
        var id = GoogleMapsRequests.RequirePlaceId(placeId);
        var bootstrap = await BootstrapAsync(session, ct, fresh: true).ConfigureAwait(false);
        var place = await GetPlaceAsync(id, ct, session).ConfigureAwait(false);
        var token = bootstrap.WriteToken(add ? GoogleMapsRequests.WriteTokenIndex.CreateItem : GoogleMapsRequests.WriteTokenIndex.DeleteItem);
        GoogleMapsResponses.ParseWrite(await WriteAsync(
            GoogleMapsRequests.ListItem(add, session.Email, list, place, GoogleMapsEventIds.New(), token), session, ct).ConfigureAwait(false));
        return new GoogleMapsListChange(add ? $"Saved {place.Name} to the list." : $"Removed {place.Name} from the list.",
            list.ToString(), PlaceId: place.PlaceId);
    }

    /// <summary>
    /// A list change: sent once and never again. Its errors say what came back (no answer, or which HTTP status) and
    /// whether the change may have been made, so nobody sends it twice on a guess.
    /// </summary>
    private async Task<string> WriteAsync(Uri url, GoogleMapsSession session, CancellationToken ct)
    {
        try
        {
            return await SendAsync(HttpMethod.Get, url, null, session, ct, write: true).ConfigureAwait(false);
        }
        catch (GoogleMapsSignedOutException)
        {
            throw new SiteException("Google Maps did not accept the Google sign-in for this change, so it was not made, and it was " +
                                    "not sent again. Ask again; if this repeats, reconnect the Google Maps - Signed In connector.");
        }
    }

    private Task<string> GetAsync(Uri url, GoogleMapsSession? session, CancellationToken ct) => SendAsync(HttpMethod.Get, url, null, session, ct);

    /// <param name="write">
    /// A list change: no answer or a server error says the change may or may not have been made; any other refusal names its
    /// status and does not pause the service (a refusal of one change, not of the network), unless it is Google's check.
    /// </param>
    /// <param name="page">
    /// An HTML page (the <c>/maps</c> bootstrap) rather than a guarded answer: its text holds Google's own messages, so only a
    /// redirect to the check or a refusal status is a block there, never a phrase in it.
    /// </param>
    private async Task<string> SendAsync(HttpMethod method, Uri url, string? form, GoogleMapsSession? session, CancellationToken ct,
        bool page = false, bool write = false)
    {
        ThrowIfPaused();
        var (status, location, body) = await gate.Gate.RunAsync(SiteRequestKind.Page, null, time.GetUtcNow() + CallDeadline,
            // Checked again at the front of the queue: the call ahead may have met a block.
            ThrowIfPaused,
            async token =>
            {
                using var request = new HttpRequestMessage(method, url);
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                request.Headers.TryAddWithoutValidation("Accept", page ? "text/html,*/*" : "*/*");
                request.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
                // Signed in, the person's own cookies; signed out, none at all.
                if (session is not null) request.Headers.TryAddWithoutValidation("Cookie", session.Cookie);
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
                    throw new SiteUnavailableException(write
                        ? WriteOutcomeUnknown("did not answer the change")
                        : "Google Maps could not be reached; try again in a few minutes.");
                }
            }, ct).ConfigureAwait(false);

        log.LogInformation("Google Maps {Method} {Path}: {Status}.", method, url.AbsolutePath, (int)status);
        if (location.Contains("/sorry/", StringComparison.OrdinalIgnoreCase)
            // Only a page can be the check: an answer behind the )]}' guard may quote anything (a review, say).
            || (!page && !body.StartsWith(")]}'", StringComparison.Ordinal) && body.Contains("unusual traffic", StringComparison.OrdinalIgnoreCase)))
            throw Pause("it asked for its \"unusual traffic\" check, which only a person in a browser can clear");
        if (session is not null && (status == HttpStatusCode.Unauthorized || IsSignInRedirect(location)))
            throw new GoogleMapsSignedOutException("Google Maps sent this connection's Google sign-in back to its sign-in page.");
        if (write && status != HttpStatusCode.OK)
        {
            if (status >= HttpStatusCode.InternalServerError)
                throw new SiteUnavailableException(WriteOutcomeUnknown($"answered the change with a server error (HTTP {(int)status})"));
            throw new SiteException($"Google Maps refused the change (HTTP {(int)status}), so it was most likely not made, and it was not sent " +
                                    "again. Check the list (get_list or list_lists) before asking for it again.");
        }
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
                    ? $"Google Maps answered HTTP {(int)status}, redirecting to {WithoutAccount(location)}, where an answer was expected."
                    : $"Google Maps answered HTTP {(int)status} where an answer was expected.");
        }
    }

    private static string WriteOutcomeUnknown(string what) =>
        $"Google Maps {what}, so it may or may not have been made, and it was not sent again. Check the list (get_list or " +
        "list_lists) before asking for it again.";

    /// <summary>A redirect target without the account it echoes (<c>authuser</c>), for an error a person reads.</summary>
    internal static string WithoutAccount(string location) =>
        AuthUserParameter().Replace(location, "$1").TrimEnd('?', '&');

    [GeneratedRegex(@"([?&])authuser=[^&#]*&?", RegexOptions.IgnoreCase)]
    private static partial Regex AuthUserParameter();

    private static bool IsSignInRedirect(string location) =>
        Uri.TryCreate(location, UriKind.Absolute, out var uri) && uri.Host.Equals("accounts.google.com", StringComparison.OrdinalIgnoreCase);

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
