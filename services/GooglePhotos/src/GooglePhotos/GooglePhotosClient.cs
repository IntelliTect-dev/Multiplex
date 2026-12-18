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

    /// <inheritdoc cref="GooglePhotosDocs.SearchMonth"/>
    public async Task<GooglePhotosPage> SearchMonthAsync(int year, int month, string? pageToken = null, CancellationToken ct = default) =>
        GooglePhotosResponses.ParseSearch(await CallAsync(GooglePhotosRequests.SearchRpc, GooglePhotosRequests.MonthSearch(year, month, pageToken), ct).ConfigureAwait(false));

    /// <inheritdoc cref="GooglePhotosDocs.SearchText"/>
    public async Task<GooglePhotosPage> SearchTextAsync(string text, string? pageToken = null, CancellationToken ct = default) =>
        GooglePhotosResponses.ParseSearch(await CallAsync(GooglePhotosRequests.SearchRpc, GooglePhotosRequests.TextSearch(text, pageToken), ct).ConfigureAwait(false));

    /// <inheritdoc cref="GooglePhotosDocs.SearchPerson"/>
    public async Task<GooglePhotosPage> SearchPersonAsync(string personKey, string? pageToken = null, CancellationToken ct = default) =>
        GooglePhotosResponses.ParseSearch(await CallAsync(GooglePhotosRequests.SearchRpc, GooglePhotosRequests.PersonSearch(personKey, pageToken), ct).ConfigureAwait(false));

    /// <inheritdoc cref="GooglePhotosDocs.SearchMediaType"/>
    public async Task<GooglePhotosPage> SearchMediaTypeAsync(GooglePhotosMediaType type, string? pageToken = null, CancellationToken ct = default) =>
        GooglePhotosResponses.ParseSearch(await CallAsync(GooglePhotosRequests.SearchRpc, GooglePhotosRequests.MediaTypeSearch(type, pageToken), ct).ConfigureAwait(false));

    /// <inheritdoc cref="GooglePhotosDocs.DateIndex"/>
    public async Task<GooglePhotosDateIndex> GetDateIndexAsync(string? token = null, CancellationToken ct = default) =>
        GooglePhotosResponses.ParseDateIndex(await CallAsync(GooglePhotosRequests.DateIndexRpc, GooglePhotosRequests.DateIndex(token), ct).ConfigureAwait(false));

    /// <inheritdoc cref="GooglePhotosDocs.Detail"/>
    public async Task<GooglePhotosDetail> GetDetailAsync(string mediaKey, CancellationToken ct = default) =>
        GooglePhotosResponses.ParseDetail(await CallAsync(GooglePhotosRequests.DetailRpc, GooglePhotosRequests.Detail(mediaKey), ct).ConfigureAwait(false));

    /// <inheritdoc cref="GooglePhotosDocs.Info"/>
    public async Task<GooglePhotosInfo> GetInfoAsync(string mediaKey, CancellationToken ct = default) =>
        GooglePhotosResponses.ParseInfo(await CallAsync(GooglePhotosRequests.InfoRpc, GooglePhotosRequests.Info(mediaKey), ct).ConfigureAwait(false));

    /// <summary>
    /// Every item taken from <paramref name="from"/> up to but not including <paramref name="to"/>, oldest month first.
    /// Google has no range search, so this runs one month search per month (all pages) and keeps the items in range.
    /// </summary>
    public async IAsyncEnumerable<GooglePhotosItem> SearchRangeAsync(DateTimeOffset from, DateTimeOffset to, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (to <= from) throw new ArgumentException("to must be after from.", nameof(to));
        // Months by the local calendar of each end, widened one month each way: an item's month is its own local time's.
        var month = new DateTime(from.Year, from.Month, 1).AddMonths(-1);
        var last = new DateTime(to.Year, to.Month, 1).AddMonths(1);
        for (; month <= last; month = month.AddMonths(1))
        {
            string? token = null;
            do
            {
                var page = await SearchMonthAsync(month.Year, month.Month, token, ct).ConfigureAwait(false);
                foreach (var item in page.Items)
                    if (item.TakenAt is { } t && t >= from && t < to) yield return item;
                token = page.NextPageToken;
            }
            while (token is not null);
        }
    }

    /// <summary>Sends one RPC and returns the raw answer. Reads the page tokens again, once, when Google refuses the request.</summary>
    private async Task<string> CallAsync(string rpcId, string arguments, CancellationToken ct)
    {
        var tokens = await TokensAsync(refresh: false, ct).ConfigureAwait(false);
        var body = await PostAsync(rpcId, arguments, tokens, ct).ConfigureAwait(false);
        if (!Refused(body, rpcId)) return body;
        tokens = await TokensAsync(refresh: true, ct).ConfigureAwait(false);
        return await PostAsync(rpcId, arguments, tokens, ct).ConfigureAwait(false);
    }

    /// <summary>True when Google refused the whole request (an <c>er</c> frame, as for an expired <c>at</c>) and answered nothing for the RPC.</summary>
    private static bool Refused(string body, string rpcId)
    {
        try
        {
            BatchExecute.Payload(body, rpcId, GooglePhotosResponses.Site).Dispose();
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

    private async Task<string> PostAsync(string rpcId, string arguments, PageTokens tokens, CancellationToken ct)
    {
        var url = GooglePhotosRequests.BatchUrl(rpcId, tokens.FSid, tokens.Bl, Interlocked.Increment(ref _requestId), authUser);
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(BatchExecute.Body(rpcId, arguments, tokens.At), Encoding.UTF8, "application/x-www-form-urlencoded"),
        };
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
            var html = await SendAsync(request, ct).ConfigureAwait(false);
            var tokens = PageTokens.Read(html);
            if (tokens.At is null)
                throw new GooglePhotosSignedOutException("Google Photos did not show a signed-in page: sign in to Google again.");
            return _tokens = tokens;
        }
        finally
        {
            _tokensLock.Release();
        }
    }

    private async Task<string> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new GooglePhotosSignedOutException("Google Photos refused the session: sign in to Google again.");
        // A signed-out session is sent to the sign-in page.
        if (response.RequestMessage?.RequestUri?.Host == "accounts.google.com")
            throw new GooglePhotosSignedOutException("Google Photos sent this session to Google's sign-in page: sign in to Google again.");
        if (!response.IsSuccessStatusCode)
            throw new SiteException($"Google Photos answered {(int)response.StatusCode} ({response.ReasonPhrase}).");
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }
}
