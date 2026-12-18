using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Multiplex.Hosting;
using Multiplex.Sites.Google.Web;

namespace Multiplex.Sites.GooglePhotos;

/// <summary>The Google session is missing or no longer signed in: the person signs in to Google again.</summary>
public sealed class GooglePhotosSignedOutException(string message) : SiteException(message);

/// <summary>
/// Google Photos' read calls. The <see cref="HttpClient"/> it is given carries the signed-in Google session (its cookies);
/// sign-in, pacing and caching are the caller's. The page tokens the calls need are read from photos.google.com on the
/// first call and read again once when Google refuses a request, as it does when they expire.
/// </summary>
/// <param name="http">An HttpClient whose handler sends the Google session's cookies.</param>
/// <param name="authUser">The Google account index or email when the session holds more than one account; null for the first.</param>
public sealed class GooglePhotosClient(HttpClient http, string? authUser = null)
{
    private readonly SemaphoreSlim _tokensLock = new(1, 1);
    private PageTokens? _tokens;
    private long _requestId = Random.Shared.Next(1000, 9999) * 100;

    /// <summary>Searches Google Photos for the items taken in one month, a page at a time (up to 100 items a page). Read-only.</summary>
    public async Task<GooglePhotosPage> SearchMonthAsync(int year, int month, string? pageToken = null, CancellationToken ct = default) =>
        GooglePhotosResponses.ParseSearch(await CallAsync(GooglePhotosRequests.SearchRpc, GooglePhotosRequests.MonthSearch(year, month, pageToken), ct).ConfigureAwait(false));

    /// <summary>Searches Google Photos as its search box does: semantic, so things, places and dates in the photos match, not only captions. Read-only.</summary>
    public async Task<GooglePhotosPage> SearchTextAsync(string text, string? pageToken = null, CancellationToken ct = default) =>
        GooglePhotosResponses.ParseSearch(await CallAsync(GooglePhotosRequests.SearchRpc, GooglePhotosRequests.TextSearch(text, pageToken), ct).ConfigureAwait(false));

    /// <summary>Lists one person's photos, by the person key from the People list. Read-only.</summary>
    public async Task<GooglePhotosPage> SearchPersonAsync(string personKey, string? pageToken = null, CancellationToken ct = default) =>
        GooglePhotosResponses.ParseSearch(await CallAsync(GooglePhotosRequests.SearchRpc, GooglePhotosRequests.PersonSearch(personKey, pageToken), ct).ConfigureAwait(false));

    /// <summary>Lists one kind of item, such as all videos. Read-only.</summary>
    public async Task<GooglePhotosPage> SearchMediaTypeAsync(GooglePhotosMediaType type, string? pageToken = null, CancellationToken ct = default) =>
        GooglePhotosResponses.ParseSearch(await CallAsync(GooglePhotosRequests.SearchRpc, GooglePhotosRequests.MediaTypeSearch(type, pageToken), ct).ConfigureAwait(false));

    /// <summary>Reads the library's date index: ranges of time with an item count each, to see which months hold items. Read-only.</summary>
    public async Task<GooglePhotosDateIndex> GetDateIndexAsync(string? token = null, CancellationToken ct = default) =>
        GooglePhotosResponses.ParseDateIndex(await CallAsync(GooglePhotosRequests.DateIndexRpc, GooglePhotosRequests.DateIndex(token), ct).ConfigureAwait(false));

    /// <summary>Reads an item as the photo viewer opens it, with the original file's download URL and the camera. Read-only. An unknown media key is an error.</summary>
    public async Task<GooglePhotosDetail> GetDetailAsync(string mediaKey, CancellationToken ct = default) =>
        GooglePhotosResponses.ParseDetail(await CallAsync(GooglePhotosRequests.DetailRpc, GooglePhotosRequests.Detail(mediaKey), ct).ConfigureAwait(false));

    /// <summary>Reads an item's info panel: Google's own file name, taken time and zone, size, dimensions, location, camera and description, which may differ from the file's. Read-only. An unknown media key is an error.</summary>
    public async Task<GooglePhotosInfo> GetInfoAsync(string mediaKey, CancellationToken ct = default) =>
        GooglePhotosResponses.ParseInfo(await CallAsync(GooglePhotosRequests.InfoRpc, GooglePhotosRequests.Info(mediaKey), ct).ConfigureAwait(false));

    /// <summary>
    /// Every item taken from <paramref name="from"/> up to but not including <paramref name="to"/>, oldest month first, each once.
    /// Google has no range search, so this runs one month search per month (all pages) and keeps the items in range.
    /// </summary>
    public IAsyncEnumerable<GooglePhotosItem> SearchRangeAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        if (to <= from) throw new ArgumentException("to must be after from.", nameof(to));
        return SearchRange(from, to, ct);
    }

    private async IAsyncEnumerable<GooglePhotosItem> SearchRange(DateTimeOffset from, DateTimeOffset to, [EnumeratorCancellation] CancellationToken ct)
    {
        // Months by the local calendar of each end, widened one month each way: an item's month is its own local time's.
        var month = Clamp(new DateTime(from.Year, from.Month, 1), -1);
        var last = Clamp(new DateTime(to.Year, to.Month, 1), 1);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            string? token = null;
            var tokens = new HashSet<string>(StringComparer.Ordinal);
            do
            {
                var page = await SearchMonthAsync(month.Year, month.Month, token, ct).ConfigureAwait(false);
                foreach (var item in page.Items)
                    if (item.TakenAt is { } t && t >= from && t < to && seen.Add(item.MediaKey)) yield return item;
                // A page that hands back a token already followed would loop forever.
                token = page.NextPageToken is { } next && tokens.Add(next) ? next : null;
            }
            while (token is not null);
            if (month >= last) break;
            month = month.AddMonths(1);
        }
    }

    private static readonly DateTime FirstMonth = new(GooglePhotosRequests.FirstYear, 1, 1);
    private static readonly DateTime LastMonth = new(GooglePhotosRequests.LastYear, 12, 1);

    /// <summary>A month moved by <paramref name="months"/>, kept within the years a month search accepts.</summary>
    private static DateTime Clamp(DateTime month, int months)
    {
        var moved = months < 0 ? (month > FirstMonth ? month.AddMonths(months) : month) : (month < LastMonth ? month.AddMonths(months) : month);
        return moved < FirstMonth ? FirstMonth : moved > LastMonth ? LastMonth : moved;
    }

    /// <summary>
    /// Sends one RPC and returns the raw answer. When Google refuses the request (HTTP 400, 401 or 403, or an <c>er</c> frame
    /// with 400 or 401, as for an expired <c>at</c>), the page tokens are read again, once, and the call is retried.
    /// </summary>
    private async Task<string> CallAsync(string rpcId, string arguments, CancellationToken ct)
    {
        var tokens = await TokensAsync(refresh: false, ct).ConfigureAwait(false);
        var answer = await PostAsync(rpcId, arguments, tokens, ct).ConfigureAwait(false);
        if (!Refused(answer, rpcId)) return Checked(answer);
        tokens = await TokensAsync(refresh: true, ct).ConfigureAwait(false);
        return Checked(await PostAsync(rpcId, arguments, tokens, ct).ConfigureAwait(false));
    }

    /// <summary>True when Google refused the whole request, by its status or by an <c>er</c> frame, and answered nothing for the RPC.</summary>
    private static bool Refused(Answer answer, string rpcId)
    {
        if (answer.SignInPage) return false;
        if (answer.Status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return true;
        if (answer.Status != HttpStatusCode.OK) return false;
        try
        {
            BatchExecute.Payload(answer.Body, rpcId, GooglePhotosResponses.Site).Dispose();
            return false;
        }
        catch (SiteRpcException e) when (e.ErrorCode is 400 or 401)
        {
            return true;
        }
        catch (SiteException)
        {
            return false; // the parser reports it
        }
    }

    private async Task<Answer> PostAsync(string rpcId, string arguments, PageTokens tokens, CancellationToken ct)
    {
        var url = GooglePhotosRequests.BatchUrl(rpcId, tokens.FSid, tokens.Bl, Interlocked.Increment(ref _requestId), authUser);
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(BatchExecute.Body(rpcId, arguments, tokens.At), Encoding.UTF8, "application/x-www-form-urlencoded"),
        };
        // The web app also sends the "1" tag on detail calls, an x-goog-ext header and soc-* query keys; they are left out
        // until the live check shows whether Google needs them (api-surface.md).
        request.Headers.TryAddWithoutValidation("x-same-domain", "1");
        request.Headers.Referrer = GooglePhotosRequests.Origin;
        return await SendAsync(request, ct).ConfigureAwait(false);
    }

    private async Task<PageTokens> TokensAsync(bool refresh, CancellationToken ct)
    {
        if (!refresh && _tokens is { } cached) return cached;
        await _tokensLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!refresh && _tokens is { } again) return again;
            var page = authUser is null ? GooglePhotosRequests.Origin : new Uri(GooglePhotosRequests.Origin, "?authuser=" + Uri.EscapeDataString(authUser));
            using var request = new HttpRequestMessage(HttpMethod.Get, page);
            var answer = await SendAsync(request, ct).ConfigureAwait(false);
            // The page itself refused: the session is gone.
            if (answer.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new GooglePhotosSignedOutException("Google Photos refused the session: sign in to Google again.");
            var tokens = PageTokens.Read(Checked(answer));
            if (tokens.At is null)
                throw new GooglePhotosSignedOutException("Google Photos did not show a signed-in page: sign in to Google again.");
            return _tokens = tokens;
        }
        finally
        {
            _tokensLock.Release();
        }
    }

    /// <summary>
    /// The body of a successful answer, or the error it stands for. A 401, or a redirect to Google's sign-in page, means the
    /// session is gone. A 403 or 429 while the page still shows a signed-in session means Google is refusing the traffic.
    /// </summary>
    private static string Checked(Answer answer)
    {
        if (answer.SignInPage)
            throw new GooglePhotosSignedOutException("Google Photos sent this session to Google's sign-in page: sign in to Google again.");
        return answer.Status switch
        {
            HttpStatusCode.OK => answer.Body,
            HttpStatusCode.Unauthorized => throw new GooglePhotosSignedOutException("Google Photos refused the session: sign in to Google again."),
            HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests =>
                throw new SiteBlockedException($"Google Photos refused the request ({(int)answer.Status}), as it does when it treats traffic as automated. Wait before trying again."),
            >= HttpStatusCode.InternalServerError => throw new SiteUnavailableException($"Google Photos answered {(int)answer.Status}. Try again later."),
            _ when (int)answer.Status is >= 200 and < 300 => answer.Body,
            _ => throw new SiteException($"Google Photos answered {(int)answer.Status}."),
        };
    }

    private async Task<Answer> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        // A signed-out session is sent to the sign-in page.
        var signIn = response.RequestMessage?.RequestUri?.Host == "accounts.google.com";
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return new Answer(response.StatusCode, body, signIn);
    }

    private sealed record Answer(HttpStatusCode Status, string Body, bool SignInPage);
}
