using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Http.Resilience;
using Multiplex.Sites.GoogleFlights.Wire;
using Polly;
using Polly.RateLimiting;
using Polly.Timeout;

namespace Multiplex.Sites.GoogleFlights.Http;

/// <summary>
/// Fetches Google Flights search pages, and sends the airport lookup RPC, over direct HTTPS, and turns each answer
/// into frames or the right exception.
/// Retries, back-off, pacing and timeouts come from the shared resilience package
/// (Microsoft.Extensions.Http.Resilience); refusals go to the <see cref="RefusalGate"/> and are never retried.
/// </summary>
internal sealed class GoogleFlightsTransport : IDisposable
{

    private const string BatchUrl =
        "https://www.google.com/_/FlightsFrontendUi/data/batchexecute?rpcids={0}&source-path=%2Ftravel%2Fflights&hl=en-US&soc-app=162&soc-platform=1&soc-device=1&rt=c";

    /// <summary>Where a relative redirect is resolved against.</summary>
    private static readonly Uri Google = new("https://www.google.com/");

    private readonly HttpClient _http;
    private readonly RefusalGate _gate;
    /// <summary>The browser reads' own cool-down (#469): their trouble stops them alone, never search.</summary>
    private readonly RefusalGate _pageGate;
    private readonly TimeSpan _pageInterval;
    private readonly Lock _pageLock = new();
    private DateTimeOffset _nextPageAt = DateTimeOffset.MinValue;
    private readonly TimeProvider _time;
    private readonly RateLimiter? _ownedLimiter;
    private readonly RateLimiter _limiter;
    private readonly TimeSpan _interval;
    private readonly TimeSpan _totalTimeout;

    public GoogleFlightsTransport(GoogleFlightsClientOptions options, TimeProvider time, HttpMessageHandler? transport)
    {
        _time = time;
        _interval = options.RequestInterval;
        _totalTimeout = options.TotalTimeout;
        _gate = new RefusalGate(options.RefusalCooldown, options.MaxRefusalCooldown, time);
        _pageGate = new RefusalGate(options.CalendarRefusalCooldown, options.MaxCalendarRefusalCooldown, time);
        _pageInterval = options.CalendarPageInterval;

        var limiter = options.RateLimiter;
        if (limiter is null)
        {
            limiter = _ownedLimiter = new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
            {
                TokenLimit = Math.Max(1, options.BurstRequests),
                TokensPerPeriod = 1,
                ReplenishmentPeriod = options.RequestInterval,
                QueueLimit = Math.Max(0, options.MaxWaitingRequests),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                AutoReplenishment = true,
            });
        }

        _limiter = limiter;

        var builder = new ResiliencePipelineBuilder<HttpResponseMessage> { TimeProvider = time }
            .AddTimeout(options.TotalTimeout);
        if (options.MaxRetries > 0)
        {
            builder.AddRetry(new HttpRetryStrategyOptions
            {
                MaxRetryAttempts = options.MaxRetries,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                Delay = options.RetryDelay,
                // 429 is Google throttling: handled as a refusal, never retried.
                ShouldRetryAfterHeader = false,
                ShouldHandle = args => ValueTask.FromResult(IsTransient(args.Outcome)),
            });
        }
        var pipeline = builder
            .AddRateLimiter(limiter)
            .AddTimeout(options.AttemptTimeout)
            .Build();

        // Pacing waits happen inside the pipeline, so the cool-down is checked again per attempt, after the wait.
        var gated = new RefusalGateHandler(_gate) { InnerHandler = transport ?? CreateNetworkHandler() };
        _http = new HttpClient(new ResilienceHandler(pipeline) { InnerHandler = gated })
        {
            Timeout = Timeout.InfiniteTimeSpan, // the pipeline's timeouts apply
        };
    }

    /// <summary>The handler that reaches Google over the network.</summary>
    internal static SocketsHttpHandler CreateNetworkHandler() => new()
    {
        // A redirect is how Google says "unusual traffic": the client must see it, never follow it.
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        // NID, which Google sets on its first answer, is sent back as any HTTP client would. Nothing else.
        UseCookies = true,
        CookieContainer = new CookieContainer(),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    };

    /// <summary>
    /// Fetches a Google Flights search page and returns the first answer its HTML carries (data block <c>ds:1</c>), as
    /// one payload laid out like a <c>GetShoppingResults</c> answer (protocol.md section 5).
    /// </summary>
    public Task<RpcFrames> SearchPageAsync(Uri pageUrl, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, pageUrl);
        request.Headers.TryAddWithoutValidation("User-Agent", GoogleFlightsClientOptions.UserAgent);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xhtml+xml"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*", 0.8));
        return SendAsync(request, ClassifyPage, ct);
    }

    /// <summary>A batchexecute RPC (the airport lookup): answered without the page's token (protocol.md section 2).</summary>
    public Task<RpcFrames> BatchAsync(string rpcId, string inner, string jspb, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, string.Format(System.Globalization.CultureInfo.InvariantCulture, BatchUrl, rpcId));
        request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(RequestEncoder.BatchBody(rpcId, inner)));
        // Exactly the header Google answered; ByteArrayContent sets none of its own.
        request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/x-www-form-urlencoded;charset=UTF-8");
        request.Headers.TryAddWithoutValidation("User-Agent", GoogleFlightsClientOptions.UserAgent);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        request.Headers.TryAddWithoutValidation("x-same-domain", "1");
        request.Headers.TryAddWithoutValidation("x-goog-ext-259736195-jspb", jspb);
        return SendAsync(request, ClassifyRpc, ct);
    }

    /// <summary>
    /// A price view read from Google Flights' own search page, in a browser (#464): never a request of the client's own.
    /// The read takes its turn under the client's pacing and is not made during a refusal cool-down. A bot check, a refusal
    /// or an error answer in the browser stops browser reads for hours, and at most one read is made per interval (#469);
    /// neither ever starts or ends the cool-down that the client's own requests share (#466).
    /// </summary>
    /// <exception cref="GoogleFlightsUnavailableException">The page did not show the view this time.</exception>
    public async Task<RpcFrames> CalendarPageAsync(IGoogleFlightsCalendarPage page, Uri pageUrl, CalendarView view, CancellationToken ct)
    {
        _gate.ThrowIfCoolingDown();
        var name = CalendarPageSigns.ButtonText(view);
        ThrowIfPagePaused(name, pageUrl);
        CalendarPageResult result;
        using (var turn = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            turn.CancelAfter(_totalTimeout);
            RateLimitLease lease;
            try
            {
                lease = await _limiter.AcquireAsync(1, turn.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw Paced();
            }
            using (lease)
            {
                if (!lease.IsAcquired)
                    throw Paced();
                // The wait for a turn may have outlasted a refusal that came in meanwhile.
                _gate.ThrowIfCoolingDown();
                TakePageTurn(name, pageUrl);
                // The read's own deadline starts once it has its turn, so waiting in line does not use it up.
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(_totalTimeout);
                try
                {
                    result = await page.ReadAsync(pageUrl, view, deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    result = CalendarPageResult.NotShown;
                }
                catch (Exception e) when (e is not OperationCanceledException and not GoogleFlightsException)
                {
                    // The browser itself failed (it would not start, or closed mid-way): nothing is known about prices.
                    throw new GoogleFlightsUnavailableException(
                        $"The {name} is not available right now: the browser could not read Google's page ({e.GetType().Name}: {e.Message}). " +
                        $"Open the search page and its {name}: {pageUrl}", pageUrl);
                }
            }
        }

        // A browser's bot check or refusal stops browser reads only. It never starts the cool-down that the plain-HTTPS
        // search shares (#466): on 2026-12-20 one Price graph bot check on xr12 stopped every flight search for an hour.
        // Nor does a browser answer end a cool-down that search started.
        switch (result.Outcome)
        {
            case CalendarPageOutcome.Challenged:
                _pageGate.Refused();
                throw new GoogleFlightsUnavailableException(
                    $"The {name} is not available right now: Google Flights sent the browser to a bot check when it opened the {name}. " +
                    $"Nobody clears it. {SearchGoesOn} Open the search page and its {name} yourself: {pageUrl}", pageUrl);
            case CalendarPageOutcome.Refused:
                _pageGate.Refused();
                throw new GoogleFlightsUnavailableException(
                    $"The {name} is not available right now: Google Flights refused the page's {name} (HTTP 429 or 403, or its \"unsupported browser\" page). " +
                    $"{SearchGoesOn} Open the search page and its {name} yourself: {pageUrl}", pageUrl);
            case CalendarPageOutcome.Answered when result.Body is { } body:
                if (!ResponseFrames.TryParse(body, out var frames))
                    throw new GoogleFlightsFormatException($"Google's answer to the page's {name} was not in its usual framed format.");
                if (frames.Errors.Count > 0 && frames.Payloads.Count == 0)
                {
                    _pageGate.Refused();
                    throw new GoogleFlightsUnavailableException(
                        $"The {name} is not available right now: Google Flights answered the page's {name} with an error (gRPC {frames.Errors[0].Code}). " +
                        $"{SearchGoesOn} Open the search page and its {name} yourself: {pageUrl}", pageUrl);
                }
                _pageGate.Answered();
                return frames;
            default:
                throw new GoogleFlightsUnavailableException(
                    $"The {name} is not available right now: the Google Flights page did not show its {name} this time, so nothing is known about those prices. " +
                    $"Try again in a few minutes, or open the search page and its {name}: {pageUrl}", pageUrl);
        }
    }

    /// <summary>Said with every browser trouble. Google may still check this network's searches: that is Google's, not ours.</summary>
    private const string SearchGoesOn = "The service stops these browser reads for some hours; it did not pause flight search.";

    /// <exception cref="GoogleFlightsUnavailableException">Browser reads are paused after a refusal, or one was made too recently.</exception>
    private void ThrowIfPagePaused(string name, Uri pageUrl)
    {
        if (_pageGate.CoolingDownUntil is { } until)
            throw new GoogleFlightsUnavailableException(
                $"The {name} is not available right now: Google Flights turned away an earlier browser read, so the service opens no Date grid or " +
                $"Price graph before {until:u}. It did not pause flight search. Open the search page and its {name} yourself: {pageUrl}", pageUrl);
        lock (_pageLock)
            if (_time.GetUtcNow() < _nextPageAt)
                throw TooSoon(name, pageUrl);
    }

    /// <summary>Takes the one browser read of this interval, checked and taken together so two calls cannot both have it.</summary>
    private void TakePageTurn(string name, Uri pageUrl)
    {
        lock (_pageLock)
        {
            ThrowIfPagePaused(name, pageUrl);
            _nextPageAt = _time.GetUtcNow() + _pageInterval;
        }
    }

    private GoogleFlightsUnavailableException TooSoon(string name, Uri pageUrl) => new(
        $"The {name} is not available right now: the service opens Google's Date grid or Price graph at most once every " +
        $"{_pageInterval.TotalMinutes:0} minutes, because Google turns away quicker reads. Ask again after {_nextPageAt:u}, " +
        $"or open the search page and its {name} yourself: {pageUrl}", pageUrl);

    private GoogleFlightsThrottledException Paced() => new(
        "Too many Google Flights requests are already waiting their turn; the client paces itself to avoid a block. Try again shortly.",
        ThrottleReason.Paced, _time.GetUtcNow() + _interval);

    private async Task<RpcFrames> SendAsync(HttpRequestMessage request, Func<HttpResponseMessage, string, RpcFrames> classify, CancellationToken ct)
    {
        using (request)
        {
            _gate.ThrowIfCoolingDown();

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (RateLimiterRejectedException e)
            {
                throw new GoogleFlightsThrottledException(
                    "Too many Google Flights requests are already waiting their turn; the client paces itself to avoid a block. Try again shortly.",
                    ThrottleReason.Paced, _time.GetUtcNow() + (e.RetryAfter ?? _interval));
            }
            catch (TimeoutRejectedException e)
            {
                throw new GoogleFlightsTransientException("Google Flights did not answer in time.", e);
            }
            catch (HttpRequestException e)
            {
                throw new GoogleFlightsTransientException($"Could not reach Google Flights: {e.Message}", e);
            }

            using (response)
            {
                var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                return classify(response, text);
            }
        }
    }

    private RpcFrames ClassifyRpc(HttpResponseMessage response, string text)
    {
        CheckStatus(response);

        if (!ResponseFrames.TryParse(text, out var frames))
        {
            throw text.Contains("unusual traffic", StringComparison.OrdinalIgnoreCase)
                ? Challenge()
                : new GoogleFlightsFormatException("Google Flights' answer was not in its usual framed format.");
        }

        CheckRpcErrors(frames);

        _gate.Answered();
        return frames;
    }

    private RpcFrames ClassifyPage(HttpResponseMessage response, string text)
    {
        // How Google turns away a page request from a client it does not serve pages to (P5, P9): a refusal, with a
        // cool-down like any other. Read before the status, which would call it an unexpected redirect.
        // Only a redirect TO that page: a /sorry/ check whose own link mentions it is still a check.
        if ((int)response.StatusCode is >= 300 and < 400
            && RedirectPath(response).StartsWith("/travel/flights/unsupported", StringComparison.OrdinalIgnoreCase))
        {
            var until = _gate.Refused();
            throw new GoogleFlightsThrottledException(
                $"Google Flights redirected the client to its \"unsupported browser\" page: it is not serving its search pages to this client. The client will not ask again until {until:u}.",
                ThrottleReason.Refused, until);
        }

        CheckStatus(response);

        // The flights decide first: a page that carries them is an answer, whatever its scripts or help texts say.
        if (SearchPageData.Read(text) is { } payload)
        {
            _gate.Answered();
            return new RpcFrames([payload], []);
        }

        if (text.Contains("/sorry/", StringComparison.OrdinalIgnoreCase) || text.Contains("unusual traffic", StringComparison.OrdinalIgnoreCase))
            throw Challenge();

        throw new GoogleFlightsFormatException("Google Flights' search page did not carry its flight data (no ds:1 block).");
    }

    private void CheckStatus(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        var location = response.Headers.Location?.ToString() ?? "";

        // Every block signal in the status or headers is read before the body is parsed, so a body that fails
        // to parse can never hide one.
        if (location.Contains("/sorry/", StringComparison.OrdinalIgnoreCase))
            throw Challenge();

        // A redirect to /sgsync is Google's "Verifying..." page, which runs its bot-check script (seen 2026-12-19).
        // The client never runs that script: it is a check, like /sorry/.
        if (RedirectPath(response).StartsWith("/sgsync", StringComparison.OrdinalIgnoreCase))
            throw Challenge("Google Flights is sending this client to its \"Verifying...\" page, a bot check that runs in a browser. The client never runs it; it has stopped sending requests for a while.");

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var until = _gate.Refused(RetryAfter(response));
            throw new GoogleFlightsThrottledException(
                $"Google Flights is limiting requests from this network (HTTP 429). The client will not ask again until {until:u}.",
                ThrottleReason.TooManyRequests, until);
        }

        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            // A common block page. Treated like any refusal: stop and back off, never retry straight away.
            var until = _gate.Refused();
            throw new GoogleFlightsThrottledException(
                $"Google Flights refused the request (HTTP 403). The client will not ask again until {until:u}, to avoid a block on this network.",
                ThrottleReason.Refused, until);
        }

        if (status is >= 500 and < 600)
            throw new GoogleFlightsTransientException($"Google Flights had a server error (HTTP {status}).");

        if (status != 200)
        {
            throw new GoogleFlightsFormatException(location.Length > 0
                ? $"Google Flights answered HTTP {status}, redirecting to {location}, where an answer was expected."
                : $"Google Flights answered HTTP {status} where an answer was expected.");
        }
    }

    private void CheckRpcErrors(RpcFrames frames)
    {
        if (frames.Errors.Count > 0 && frames.Payloads.Count == 0)
        {
            var code = frames.Errors[0].Code;
            switch (code)
            {
                case 13:
                    var until = _gate.Refused();
                    throw new GoogleFlightsThrottledException(
                        $"Google Flights refused the request (gRPC 13). It does not say why; the client will not ask again until {until:u}, to avoid a block on this network.",
                        ThrottleReason.Refused, until);
                case 3:
                    _gate.Answered();
                    throw new GoogleFlightsRequestException(
                        "Google Flights rejected the request as invalid (gRPC 3): check the airports, dates and filters.");
                case 14:
                    throw new GoogleFlightsTransientException("Google Flights is unavailable just now (gRPC 14).");
                case 9:
                    // Seen from a network Google was refusing and from one it was answering, whose next search was
                    // answered: it says nothing about a block. Not retried here: requests close together came before refusals.
                    throw new GoogleFlightsTransientException("Google Flights could not answer just now (gRPC 9). Try again in a few minutes.");
                default:
                    // A code the client does not know: stop and back off, as for 13. Asking again at once could only
                    // deepen a block.
                    var stopUntil = _gate.Refused();
                    throw new GoogleFlightsThrottledException(
                        $"Google Flights refused the request with an error the client does not know (gRPC {code}); it will not ask again until {stopUntil:u}.",
                        ThrottleReason.Refused, stopUntil);
            }
        }
    }


    private GoogleFlightsThrottledException Challenge(
        string message = "Google Flights is asking for a check that a person must clear in a browser (\"unusual traffic\"). The client never clears it; it has stopped sending requests.")
        => new(message, ThrottleReason.Challenge, _gate.Refused());

    /// <summary>The path a redirect points to, resolved against google.com; empty when there is none or it cannot be read.</summary>
    private static string RedirectPath(HttpResponseMessage response) =>
        response.Headers.Location is { } location && Uri.TryCreate(Google, location, out var target) ? target.AbsolutePath : "";

    private DateTimeOffset? RetryAfter(HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        if (retry?.Date is { } date)
            return date;
        if (retry?.Delta is { } delta)
            return _time.GetUtcNow() + delta;
        return null;
    }

    private static bool IsTransient(Outcome<HttpResponseMessage> outcome) => outcome switch
    {
        { Exception: HttpRequestException or TimeoutRejectedException } => true,
        { Result: { } r } => (int)r.StatusCode >= 500 || r.StatusCode == HttpStatusCode.RequestTimeout,
        _ => false,
    };

    public void Dispose()
    {
        _http.Dispose();
        _ownedLimiter?.Dispose();
    }
}
