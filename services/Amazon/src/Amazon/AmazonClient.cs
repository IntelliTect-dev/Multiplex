using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;

namespace Multiplex.Web.Services.Amazon;

/// <summary>The Amazon service's own <see cref="SiteGate"/>: one for the whole host.</summary>
public sealed record AmazonGate(SiteGate Gate);

/// <summary>An input the client refuses before any request: the caller's mistake, said in words the caller can act on.</summary>
public sealed class AmazonInputException(string message) : ArgumentException(message);

/// <summary>A product's main picture, as fetched.</summary>
public sealed record AmazonImage(byte[] Data, string MimeType);

/// <summary>
/// Reads Amazon's pages over plain HTTPS, as itself: an honest user agent, signed out, one request
/// at a time through the <see cref="SiteGate"/>, robots.txt obeyed, and a stop at any block.
/// One instance serves the whole host; what it remembers (the pause, robots.txt, ten minutes of
/// parsed pages) belongs to the process, never to an MCP session.
/// </summary>
public sealed partial class AmazonClient
{
    public const string HttpClientName = "amazon";
    public const string Host = AmazonPageClassifier.Host;
    /// <summary>The names this service answers to in robots.txt.</summary>
    public static readonly string[] RobotsNames = ["Multiplex-Amazon", "Multiplex"];
    /// <summary>The only hosts a picture is ever fetched from.</summary>
    public static readonly string[] ImageHosts = ["m.media-amazon.com", "images-na.ssl-images-amazon.com"];

    public static readonly TimeSpan CallDeadline = TimeSpan.FromSeconds(50);
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(10);
    public const int CacheSize = 200;
    public static readonly TimeSpan RobotsLifetime = TimeSpan.FromDays(1);
    public static readonly TimeSpan RobotsRetryAfterFailure = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan FirstPause = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan LongestPause = TimeSpan.FromHours(2);
    public static readonly TimeSpan LongestRetryAfter = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan RetryWithoutRetryAfter = TimeSpan.FromSeconds(5);
    /// <summary>The largest picture sent on. The "large" gallery size is 25 to 60 KB; this also bounds what the cache holds.</summary>
    public const int MaxImageBytes = 512 * 1024;

    private static readonly string UserAgent =
        $"Multiplex-Amazon/{typeof(AmazonClient).Assembly.GetName().Version?.ToString(2) ?? "1.0"}";

    private readonly IHttpClientFactory _http;
    private readonly SiteGate _gate;
    private readonly TimeProvider _time;
    private readonly ILogger<AmazonClient> _log;
    private readonly CircuitBreaker _breaker;
    private readonly AmazonLinks _links;
    private readonly object _cacheLock = new();
    private readonly Dictionary<string, (DateTimeOffset At, object Value)> _cache = [];
    private readonly ConcurrentDictionary<string, Lazy<Task<object>>> _inFlight = new();
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, RobotsRules Rules)> _robots = new();
    private long _sequence;

    public AmazonClient(IHttpClientFactory http, AmazonGate gate, AmazonLinks links, TimeProvider time, ILogger<AmazonClient> log)
    {
        _http = http;
        _links = links;
        _gate = gate.Gate;
        _time = time;
        _log = log;
        _breaker = new CircuitBreaker(time, FirstPause, LongestPause);
    }

    [GeneratedRegex("^[A-Z0-9]{10}$")]
    private static partial Regex AsinPattern();

    [GeneratedRegex("/(?:dp|gp/product|clp)/([A-Za-z0-9]{10})(?:[/?]|$)")]
    private static partial Regex AsinInPath();

    /// <summary>The ASIN in <paramref name="product"/>: an ASIN itself, or an Amazon product link.</summary>
    /// <exception cref="AmazonInputException">It is neither; no request is made.</exception>
    public static string ParseAsin(string? product)
    {
        var text = product?.Trim() ?? "";
        // Every ASIN and ISBN-10 has a digit; a ten-letter word ("headphones") is not one.
        if (AsinPattern().IsMatch(text.ToUpperInvariant()) && text.Any(char.IsAsciiDigit)) return text.ToUpperInvariant();
        if (Uri.TryCreate(text, UriKind.Absolute, out var url)
            && url.Scheme is "https" or "http"
            && (url.Host.Equals(Host, StringComparison.OrdinalIgnoreCase) || url.Host.Equals("amazon.com", StringComparison.OrdinalIgnoreCase))
            && AsinInPath().Match(url.AbsolutePath) is { Success: true } match)
        {
            return match.Groups[1].Value.ToUpperInvariant();
        }
        throw new AmazonInputException(
            $"'{Shorten(text)}' is not an Amazon product. Give a 10-character ASIN such as B088NRLMPV, or a www.amazon.com product link.");
    }

    private static string Shorten(string text) => text.Length > 60 ? text[..60] + "..." : text;

    // ---- search ------------------------------------------------------------------------------

    [Description(AmazonDocs.Search)]
    public async Task<AmazonSearchAnswer> SearchAsync(AmazonSearchRequest request, CancellationToken ct)
    {
        var plan = AmazonSearch.Plan(request);
        var deadline = _time.GetUtcNow() + CallDeadline;
        var sequence = $"search-{Interlocked.Increment(ref _sequence)}";

        var read = new List<(int Page, DateTimeOffset At, AmazonSearchPageData Data)>();
        var warnings = new List<string>();
        AmazonHandOver? handOver = null;
        int? nextPage = null;
        foreach (var page in plan.Pages)
        {
            try
            {
                if (read.Count > 0 && _time.GetUtcNow() >= deadline)
                    throw new SiteBusyException("The call ran out of time before Amazon could be asked again.");
                var (at, data) = await CachedAsync(plan.PageUrl(page).AbsoluteUri,
                    token => FetchSearchPageAsync(plan.PageUrl(page), page, sequence, deadline, token), ct).ConfigureAwait(false);
                read.Add((page, at, data));
                nextPage = data.HasNextPage && page < AmazonSearchPlan.LastPage ? page + 1 : null;
                if (!data.HasNextPage) break;
            }
            catch (SiteException ex) when (read.Count > 0)
            {
                // The pages already read are still an answer; say where it stopped and why.
                warnings.Add($"Page {page} was not read: {ex.Message}");
                if (ex is SiteHandOverException check) handOver = new AmazonHandOver(check.Url.AbsoluteUri, check.ExpiresAt);
                nextPage = page;
                break;
            }
        }

        var outcome = AmazonSearch.Combine(plan, read.Select(r => r.Data));
        warnings.AddRange(read.SelectMany(r => r.Data.Warnings).Distinct());
        return new AmazonSearchAnswer(
            plan.Request.Query,
            plan.Request.Sort,
            plan.Minimums,
            "USD",
            read.Select(r => r.Page).ToList(),
            nextPage,
            read[0].Data.TotalResults,
            outcome.SponsoredRemoved,
            outcome.FilteredOut,
            outcome.Results,
            outcome.Note,
            read[0].Data.Filters,
            warnings,
            handOver,
            read.Select(r => plan.PageUrl(r.Page).AbsoluteUri).ToList(),
            read.Min(r => r.At));
    }

    private async Task<AmazonSearchPageData> FetchSearchPageAsync(Uri url, int page, string sequence, DateTimeOffset deadline, CancellationToken ct)
    {
        var body = await FetchPageAsync(url, $"search page {page}", sequence, deadline, ct).ConfigureAwait(false);
        return AmazonSearchPage.Parse(body);
    }

    // ---- product -----------------------------------------------------------------------------

    [Description(AmazonDocs.GetProduct)]
    public async Task<(AmazonProduct Product, AmazonImage? Image)> GetProductAsync(string product, CancellationToken ct)
    {
        var asin = ParseAsin(product);
        var deadline = _time.GetUtcNow() + CallDeadline;
        var url = new Uri($"https://{Host}/dp/{asin}");
        var (_, value) = await CachedAsync(url.AbsoluteUri, async token =>
        {
            string body;
            try
            {
                body = await FetchPageAsync(url, $"product {asin}", sequence: null, deadline, token).ConfigureAwait(false);
            }
            catch (SiteNotFoundException)
            {
                throw new SiteNotFoundException($"Amazon has no product with the ASIN {asin}.");
            }
            var parsed = AmazonProductPage.Parse(body, _time.GetUtcNow());
            var (image, warning) = await FetchMainImageAsync(parsed.MainImageUrl, deadline, token).ConfigureAwait(false);
            if (warning is not null) parsed = parsed with { Warnings = [.. parsed.Warnings, warning] };
            return (parsed, image);
        }, ct).ConfigureAwait(false);
        return value;
    }

    private Task<(AmazonImage? Image, string? Warning)> FetchMainImageAsync(string? address, DateTimeOffset deadline, CancellationToken ct)
    {
        if (address is null) return Task.FromResult<(AmazonImage?, string?)>((null, null));
        if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || !IsAmazonImage(url))
        {
            _log.LogWarning("Amazon named a product picture on a host that is not one of its image hosts; it was not fetched.");
            return Task.FromResult<(AmazonImage?, string?)>((null, "The main image was not fetched: its address is not on one of Amazon's image hosts."));
        }
        return FetchImageAsync(url, deadline, ThrowIfStopped, ct);
    }

    /// <summary>Whether <paramref name="url"/> is a picture this service may fetch: HTTPS, on one of Amazon's image hosts, nothing odd in the address.</summary>
    internal static bool IsAmazonImage(Uri url) =>
        url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && url.UserInfo.Length == 0
        && ImageHosts.Contains(url.Host, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Fetches one picture from an Amazon image host: through the gate, under that host's
    /// robots.txt, without cookies, and only if what comes back is an image of a sensible size.
    /// A picture that will not come is a warning, never a block.
    /// </summary>
    private async Task<(AmazonImage? Image, string? Warning)> FetchImageAsync(Uri url, DateTimeOffset deadline, Action beforeSend, CancellationToken ct)
    {
        if (!IsAmazonImage(url)) return (null, "The image was not fetched: its address is not on one of Amazon's image hosts.");
        try
        {
            await EnsureRobotsAsync(url, deadline, ct).ConfigureAwait(false);
            ThrowIfDisallowed(url);
            using var response = await _gate.RunAsync(SiteRequestKind.Image, null, deadline,
                () => { beforeSend(); ThrowIfDisallowed(url); },
                token => SendAsync(url, "image/*", cookies: null, token), ct).ConfigureAwait(false);
            var type = response.Content.Headers.ContentType?.MediaType;
            if (response.StatusCode != HttpStatusCode.OK || type is null || !type.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                _log.LogInformation("Amazon image fetch answered {Status} {Type}; carrying on without it.", (int)response.StatusCode, type);
                return (null, "The main image could not be fetched; the image links are in images.");
            }
            if (response.Content.Headers.ContentLength is > MaxImageBytes)
                return (null, "The main image was too large to include; the image links are in images.");
            var data = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            return data.Length is 0 or > MaxImageBytes
                ? (null, "The main image was too large to include; the image links are in images.")
                : (new AmazonImage(data, type), null);
        }
        catch (Exception ex) when (ex is (SiteException and not (SiteBlockedException or SiteHandOverException))
                                       or HttpRequestException or IOException
                                   || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // A pause or an open robot check is not caught here: a stop is the call's answer, never a warning.
            _log.LogInformation("Amazon image fetch failed ({Reason}); carrying on without it.", ex.GetType().Name);
            return (null, "The main image could not be fetched; the image links are in images.");
        }
    }

    // ---- the request pipeline ----------------------------------------------------------------

    /// <summary>
    /// Fetches one page and returns its body once the classifier calls it a page. Anything else
    /// becomes a <see cref="SiteException"/>; a block also pauses the service.
    /// </summary>
    private async Task<string> FetchPageAsync(Uri url, string what, string? sequence, DateTimeOffset deadline, CancellationToken ct)
    {
        var retried = false;
        var redirected = false;
        while (true)
        {
            RequireAmazonHttps(url);
            ThrowIfStopped();
            await EnsureRobotsAsync(url, deadline, ct).ConfigureAwait(false);
            ThrowIfDisallowed(url);

            var target = url;
            var (answer, status, location, retryAfter, body) = await _gate.RunAsync(SiteRequestKind.Page, sequence, deadline,
                // Checked again at the front of the queue: the call ahead may have met a block or a robot check.
                () => { ThrowIfStopped(); ThrowIfDisallowed(target); },
                token => ReadPageAsync(target, what, token), ct).ConfigureAwait(false);

            switch (answer)
            {
                case AmazonAnswer.Page:
                    return body;
                case AmazonAnswer.NotFound:
                    throw new SiteNotFoundException("Amazon has no such page.");
                case AmazonAnswer.Redirect when !redirected:
                    redirected = true;
                    url = AmazonPageClassifier.Resolve(url, location!);
                    continue;
                case AmazonAnswer.Redirect:
                    throw new SiteUnavailableException("Amazon redirected the request twice; it was not followed further.");
                default: // throttled or unavailable: ReadPageAsync threw for every other answer
                    var wait = retryAfter ?? RetryWithoutRetryAfter;
                    if (wait > LongestRetryAfter)
                    {
                        throw new SiteUnavailableException(
                            $"Amazon asked for a wait until {_time.GetUtcNow() + wait:HH:mm} UTC; try again then.");
                    }
                    if (retried || _time.GetUtcNow() + wait >= deadline)
                    {
                        throw new SiteUnavailableException(answer == AmazonAnswer.Throttled
                            ? "Amazon said there were too many requests; try again in a few minutes."
                            : $"Amazon answered with an error ({(int)status}); try again in a few minutes.");
                    }
                    retried = true;
                    await _gate.DelayAsync(wait, ct).ConfigureAwait(false);
                    continue;
            }
        }
    }

    /// <summary>
    /// Sends one page request and records what its answer means for later requests. It runs inside the caller's turn at
    /// the gate, so a robot check or a pause is in force before the next request in the queue looks for one (#522).
    /// </summary>
    /// <exception cref="SiteException">The answer stops the service.</exception>
    private async Task<(AmazonAnswer Answer, HttpStatusCode Status, Uri? Location, TimeSpan? RetryAfter, string Body)> ReadPageAsync(
        Uri url, string what, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var (status, headers, location, retryAfter, body, cookiesSet) = await SendPageAsync(url, what, SessionCookies(), ct).ConfigureAwait(false);
        var answer = AmazonPageClassifier.Classify(status, headers, url, location, body);
        _log.LogInformation("Amazon {What}: {Status} {Answer} in {Elapsed} ms.", what, (int)status, answer,
            (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);

        switch (answer)
        {
            case AmazonAnswer.Page:
                _breaker.Succeeded();
                KeepSessionCookies(cookiesSet);
                break;
            case AmazonAnswer.Throttled when retryAfter is null:
                throw Pause("it said there were too many requests, without saying how long to wait");
            case AmazonAnswer.NotFound or AmazonAnswer.Redirect or AmazonAnswer.Throttled or AmazonAnswer.Unavailable:
                break;
            case AmazonAnswer.RobotCheck when (int)status is < 300 or >= 400:
                // A check with a page to read: a person can answer it (a redirect to one has no form to hand over).
                throw OpenCheckFor(body, url, cookiesSet);
            default:
                throw Pause(answer switch
                {
                    AmazonAnswer.RobotCheck => "it showed a robot check",
                    AmazonAnswer.AutomatedAccessRefused => "it said automated access needs its permission",
                    AmazonAnswer.Challenge => "it asked for a check that only a browser can pass",
                    AmazonAnswer.SignInWall => "it asked for a sign-in",
                    _ => "it redirected or refused the request",
                });
        }
        return (answer, status, location, retryAfter, body);
    }

    private SiteBlockedException Pause(string reason)
    {
        var until = _breaker.Trip(reason);
        // Whatever session a person's answer had opened is over: after a pause the service starts as a new visitor.
        lock (_checkLock) _cookies = [];
        _log.LogWarning("Amazon requests are paused until {Until:HH:mm} UTC: {Reason}.", until, reason);
        return new SiteBlockedException(PausedMessage(_breaker.Pause!.Value.Reason, until));
    }

    private void ThrowIfPaused()
    {
        if (_breaker.Pause is { } pause) throw new SiteBlockedException(PausedMessage(pause.Reason, pause.Until));
    }

    private static string PausedMessage(string reason, DateTimeOffset until) =>
        $"Amazon refused this kind of request ({reason}). Amazon requests are paused until {until:HH:mm} UTC.";

    private static void RequireAmazonHttps(Uri url)
    {
        if (url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || url.UserInfo.Length > 0
            || !url.Host.Equals(Host, StringComparison.OrdinalIgnoreCase))
            throw new SiteBlockedException("Only https://www.amazon.com pages are read.");
    }

    private TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta) return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        if (header?.Date is { } date)
        {
            var wait = date - _time.GetUtcNow();
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }
        return null;
    }

    private async Task<HttpResponseMessage> SendAsync(Uri url, string accept, IReadOnlyDictionary<string, string>? cookies, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation("Accept", accept);
        request.Headers.TryAddWithoutValidation("Accept-Language", "en-US");
        // Cookies only ever go to www.amazon.com, and only the ones a person's answered check left behind.
        if (cookies is { Count: > 0 } && url.Host.Equals(Host, StringComparison.OrdinalIgnoreCase))
            request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookies.Select(c => $"{c.Key}={c.Value}")));
        return await _http.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>Sends one page request and reads the whole answer, with the cookies Amazon set in it.</summary>
    private async Task<(HttpStatusCode Status, List<string> Headers, Uri? Location, TimeSpan? RetryAfter, string Body, Dictionary<string, string?> CookiesSet)>
        SendPageAsync(Uri url, string what, IReadOnlyDictionary<string, string>? cookies, CancellationToken ct)
    {
        try
        {
            using var response = await SendAsync(url, "text/html", cookies, ct).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return (response.StatusCode, response.Headers.Select(h => h.Key).ToList(), response.Headers.Location,
                RetryAfter(response), text, CookiesSet(response));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException
                                   || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // No answer at all (the network, a timeout, a page too large to hold): an error, not a block.
            _log.LogWarning("Amazon {What}: no answer ({Reason}).", what, ex.GetType().Name);
            throw new SiteUnavailableException("Amazon could not be reached; try again in a few minutes.");
        }
    }

    /// <summary>
    /// The name and value of each cookie an answer set. One that Amazon cleared (an empty value,
    /// <c>Max-Age=0</c>, or an expiry in the past) comes back as null.
    /// </summary>
    private Dictionary<string, string?> CookiesSet(HttpResponseMessage response)
    {
        var cookies = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (!response.Headers.TryGetValues("Set-Cookie", out var lines)) return cookies;
        foreach (var line in lines)
        {
            var parts = line.Split(';');
            var equals = parts[0].IndexOf('=');
            if (equals <= 0) continue;
            var name = parts[0][..equals].Trim();
            var value = parts[0][(equals + 1)..].Trim();
            // A cookie header is one line: nothing with a line break, a semicolon, a comma or a space is kept.
            if (name.Length is 0 or > 128 || value.Length > 2048 || (name + value).Any(c => c is ';' or ',' or '\r' or '\n' or ' ')) continue;
            var cleared = value.Length == 0 || parts.Skip(1).Select(p => p.Trim()).Any(attribute =>
                attribute.StartsWith("max-age=", StringComparison.OrdinalIgnoreCase)
                    ? int.TryParse(attribute["max-age=".Length..], out var seconds) && seconds <= 0
                    : attribute.StartsWith("expires=", StringComparison.OrdinalIgnoreCase)
                      && DateTimeOffset.TryParse(attribute["expires=".Length..], System.Globalization.CultureInfo.InvariantCulture,
                          System.Globalization.DateTimeStyles.AssumeUniversal, out var expires)
                      && expires <= _time.GetUtcNow());
            cookies[name] = cleared ? null : value;
        }
        return cookies;
    }

    // ---- robots.txt --------------------------------------------------------------------------

    /// <summary>
    /// Makes sure this host's robots.txt is in memory and under a day old, fetching it (in a turn
    /// of its own) when it is not. Callers check paths against the copy in memory afterwards, so
    /// nothing fetches while holding the gate.
    /// </summary>
    private async Task EnsureRobotsAsync(Uri url, DateTimeOffset deadline, CancellationToken ct)
    {
        var host = url.Host.ToLowerInvariant();
        if (_robots.TryGetValue(host, out var held) && _time.GetUtcNow() - held.At < RobotsLifetime) return;

        var shared = _inFlight.GetOrAdd("robots:" + host, key => new Lazy<Task<object>>(async () =>
        {
            // Yield first: a caller that shares this fetch must never wait on the Lazy while the first is still sending.
            await Task.Yield();
            try
            {
                return await FetchRobotsAsync(host, deadline).ConfigureAwait(false);
            }
            finally
            {
                _inFlight.TryRemove(key, out _);
            }
        }));
        await shared.Value.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<object> FetchRobotsAsync(string host, DateTimeOffset deadline)
    {
        var url = new Uri($"https://{host}/robots.txt");
        var hadCopy = _robots.TryGetValue(host, out var held);
        try
        {
            var (answer, body) = await _gate.RunAsync(SiteRequestKind.Page, null, deadline, ThrowIfPaused,
                async token =>
                {
                    using var response = await SendAsync(url, "text/plain", SessionCookies(), token).ConfigureAwait(false);
                    var text = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                    var means = AmazonPageClassifier.Classify(response.StatusCode, response.Headers.Select(h => h.Key).ToList(), url,
                        response.Headers.Location, text);
                    // A web page where the rules should be is no robots.txt; reading it as "no rules" would allow everything.
                    if (means == AmazonAnswer.Page && LooksLikeHtml(text)) means = AmazonAnswer.Unavailable;
                    _log.LogInformation("Amazon robots.txt on {Host}: {Status} {Answer}.", host, (int)response.StatusCode, means);
                    // A refusal pauses the service inside this turn, before the next request in the queue looks for a pause (#522).
                    if (means is not (AmazonAnswer.Page or AmazonAnswer.NotFound or AmazonAnswer.Throttled or AmazonAnswer.Unavailable))
                        throw Pause("it refused the request for its robots.txt");
                    return (means, text);
                }, CancellationToken.None).ConfigureAwait(false);

            switch (answer)
            {
                case AmazonAnswer.Page:
                    _robots[host] = (_time.GetUtcNow(), RobotsRules.Parse(body));
                    break;
                case AmazonAnswer.NotFound:
                    _robots[host] = (_time.GetUtcNow(), RobotsRules.AllowAll);
                    break;
                default: // throttled or unavailable
                    KeepStaleCopy();
                    break;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            KeepStaleCopy();
        }
        return held;

        // With an older copy, carry on under it and try again in a few minutes, not on every call. With none, stop.
        void KeepStaleCopy()
        {
            if (!hadCopy)
                throw new SiteUnavailableException("Amazon's robots.txt could not be read, so nothing was requested; try again in a few minutes.");
            _robots[host] = (_time.GetUtcNow() - RobotsLifetime + RobotsRetryAfterFailure, held.Rules);
        }
    }

    private static bool LooksLikeHtml(string body) =>
        body.AsSpan().TrimStart().StartsWith("<", StringComparison.Ordinal);

    /// <summary>Checks <paramref name="url"/> against the robots.txt in memory; it never fetches.</summary>
    private void ThrowIfDisallowed(Uri url)
    {
        if (!_robots.TryGetValue(url.Host.ToLowerInvariant(), out var held))
            throw new SiteBusyException("Amazon's robots.txt has not been read yet; try again.");
        if (!held.Rules.IsAllowed(url.PathAndQuery, RobotsNames))
        {
            var path = url.AbsolutePath.Length > 40 ? url.AbsolutePath[..40] : url.AbsolutePath;
            throw new SiteBusyException($"Amazon's robots.txt does not allow this service to read {path} on {url.Host}.");
        }
    }

    // ---- cache -------------------------------------------------------------------------------

    /// <summary>
    /// The parsed answer for <paramref name="key"/>: from the last ten minutes if there is one,
    /// else fetched once however many callers ask at the same moment.
    /// </summary>
    private async Task<(DateTimeOffset At, T Value)> CachedAsync<T>(string key, Func<CancellationToken, Task<T>> fetch, CancellationToken ct)
        where T : notnull
    {
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out var hit) && _time.GetUtcNow() - hit.At < CacheLifetime) return (hit.At, (T)hit.Value);
        }
        var shared = _inFlight.GetOrAdd(key, k => new Lazy<Task<object>>(async () =>
        {
            await Task.Yield();
            try
            {
                // Not the first caller's token: the callers sharing this fetch must not lose it when that one leaves.
                var value = await fetch(CancellationToken.None).ConfigureAwait(false);
                var entry = (At: _time.GetUtcNow(), Value: (object)value);
                lock (_cacheLock)
                {
                    _cache[k] = entry;
                    while (_cache.Count > CacheSize) _cache.Remove(_cache.MinBy(e => e.Value.At).Key);
                }
                return entry;
            }
            finally
            {
                _inFlight.TryRemove(k, out _);
            }
        }));
        var (at, boxed) = ((DateTimeOffset, object))await shared.Value.WaitAsync(ct).ConfigureAwait(false);
        return (at, (T)boxed);
    }
}
