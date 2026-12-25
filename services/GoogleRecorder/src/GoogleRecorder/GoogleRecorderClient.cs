using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Docs = Multiplex.Sites.GoogleRecorder.GoogleRecorderDocs;

namespace Multiplex.Sites.GoogleRecorder;

/// <summary>
/// recorder.google.com's own API over plain HTTPS, with the person's own Google cookies. Every request goes through one
/// <see cref="SiteGate"/>. Before the first call of a session it reads <c>/clientconfig</c>, which gives the API key and
/// says who is signed in: a session that is not signed in to its own account reads nothing. Nothing here changes a recording.
/// </summary>
public sealed class GoogleRecorderClient(HttpClient http, SiteGate gate, TimeProvider time, ILogger<GoogleRecorderClient>? logger = null)
{
    public const string WebOrigin = "https://recorder.google.com";
    private const string DownloadUrl = "https://usercontent.recorder.google.com/download/playback/";
    private const string Service = "/$rpc/java.com.google.wireless.android.pixel.recorder.protos.PlaybackService/";
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36";

    public const int MaxPageSize = 100;

    /// <summary>What the site itself asks for; a larger page is unproven.</summary>
    public const int DefaultPageSize = 10;

    /// <summary>The most pages one <see cref="FindAsync"/> reads, so a rare title does not walk a whole library in one call.</summary>
    internal const int MaxPagesPerFind = 10;

    private const int MaxRedirects = 5;
    private static readonly TimeSpan ConfigLifetime = TimeSpan.FromMinutes(10);

    /// <summary>How long a download may go without a byte before it counts as broken.</summary>
    internal TimeSpan StallLimit { get; init; } = TimeSpan.FromSeconds(60);

    private readonly ILogger _log = logger ?? NullLogger<GoogleRecorderClient>.Instance;
    private readonly CircuitBreaker _breaker = new(time, TimeSpan.FromMinutes(5), TimeSpan.FromHours(1));
    private readonly ConcurrentDictionary<string, (string Cookie, GoogleRecorderConfig Config, DateTimeOffset Until)> _configs =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The handler every host uses: a redirect is an answer to read, and each request carries its own Cookie header.</summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        UseCookies = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    };

    /// <summary>The gate for one process. The caps leave room to download a large library, at a pace one person could browse it.</summary>
    public static SiteGate CreateGate(TimeProvider time) => new(new SiteGateOptions
    {
        Site = GoogleRecorderResponses.Site,
        PageSpacing = TimeSpan.FromMilliseconds(500),
        PageJitter = TimeSpan.FromMilliseconds(500),
        QueueLimit = TimeSpan.FromSeconds(60),
        HourlyCap = 2000,
        DailyCap = 10000,
    }, time);

    /// <summary>The account a Cookie header is signed in to, for a sign-in that starts from cookies alone.</summary>
    [Description(Docs.ClientSignIn)]
    public async Task<GoogleRecorderSession> SignInAsync(string cookie, CancellationToken ct)
    {
        cookie = cookie.Trim();
        if (cookie.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)) cookie = cookie["Cookie:".Length..].Trim();
        if (cookie.Any(char.IsControl) || GoogleRecorderSession.CookieValue(cookie, GoogleRecorderSession.AuthorizationCookie) is null)
            throw new GoogleRecorderInputException(
                "That is not the Cookie header of a signed-in recorder.google.com page: it must be one line that holds the SAPISID cookie.");
        var config = await ReadConfigAsync(cookie, ct).ConfigureAwait(false);
        return new GoogleRecorderSession(config.Email ?? throw SignedOut(), cookie, time.GetUtcNow());
    }

    /// <param name="pageToken">The time to list before, from an earlier page; null starts at the newest recording.</param>
    [Description(Docs.ClientListPage)]
    public async Task<GoogleRecordingPage> ListPageAsync(GoogleRecorderSession session, int pageSize, string? pageToken, CancellationToken ct)
    {
        if (pageSize is < 1 or > MaxPageSize) throw new GoogleRecorderInputException($"The page size must be 1 to {MaxPageSize}.");
        var before = (pageToken ?? GoogleRecorderResponses.PageToken(time.GetUtcNow())).Split('.');
        if (before.Length != 2 || !long.TryParse(before[0], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || before[1].Length != 9 || !int.TryParse(before[1], NumberStyles.None, CultureInfo.InvariantCulture, out var nanoseconds))
            throw new GoogleRecorderInputException("That page token is not one an earlier list returned.");
        var page = GoogleRecorderResponses.ParseList(
            await CallAsync(session, "GetRecordingList", new object[] { new object[] { seconds, nanoseconds }, pageSize }, ct).ConfigureAwait(false));
        // A page that ends where it began would be asked for again without end.
        return page.NextPageToken == pageToken ? page with { NextPageToken = null } : page;
    }

    /// <summary>Up to <paramref name="limit"/> recordings whose title contains <paramref name="titleContains"/> (null: every recording), newest first.</summary>
    [Description(Docs.ClientFind)]
    public async Task<GoogleRecordingPage> FindAsync(GoogleRecorderSession session, string? titleContains, int limit, string? pageToken, CancellationToken ct)
    {
        if (limit is < 1 or > MaxPageSize) throw new GoogleRecorderInputException($"The limit must be 1 to {MaxPageSize}.");
        var found = new List<GoogleRecording>();
        for (var pages = 0; pages < MaxPagesPerFind; pages++)
        {
            var page = await ListPageAsync(session, DefaultPageSize, pageToken, ct).ConfigureAwait(false);
            foreach (var recording in page.Recordings)
            {
                // A recording at a page's edge may be given twice.
                if (found.Any(f => f.RecordingId == recording.RecordingId)) continue;
                if (!string.IsNullOrWhiteSpace(titleContains) && !recording.Title.Contains(titleContains.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                found.Add(recording);
                if (found.Count < limit) continue;
                var last = recording.RecordingId == page.Recordings[^1].RecordingId;
                return new GoogleRecordingPage(found, last ? page.NextPageToken : GoogleRecorderResponses.PageToken(recording.Created));
            }
            pageToken = page.NextPageToken;
            if (pageToken is null) break;
        }
        return new GoogleRecordingPage(found, pageToken);
    }

    [Description(Docs.ClientGetRecording)]
    public async Task<GoogleRecording> GetRecordingAsync(GoogleRecorderSession session, string recordingId, CancellationToken ct)
    {
        var id = RequireRecordingId(recordingId);
        return GoogleRecorderResponses.ParseInfo(await CallAsync(session, "GetRecordingInfo", new object[] { id }, ct).ConfigureAwait(false))
               ?? throw NotFound(id);
    }

    [Description(Docs.ClientGetTranscript)]
    public async Task<GoogleRecordingTranscript> GetTranscriptAsync(GoogleRecorderSession session, string recordingId, CancellationToken ct) =>
        // The recording names its speakers; the transcript only numbers them.
        await GetTranscriptAsync(session, await GetRecordingAsync(session, recordingId, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    /// <summary>The transcript of a recording already read, without reading the recording again.</summary>
    public async Task<GoogleRecordingTranscript> GetTranscriptAsync(GoogleRecorderSession session, GoogleRecording recording, CancellationToken ct)
    {
        var body = await CallAsync(session, "GetTranscription", new object[] { recording.RecordingId }, ct).ConfigureAwait(false);
        return new GoogleRecordingTranscript(recording, GoogleRecorderResponses.ParseTranscript(body, recording.Speakers));
    }

    /// <summary>Writes the recording's audio (an .m4a file) to <paramref name="destination"/> and returns its length in bytes.</summary>
    [Description(Docs.ClientDownloadAudio)]
    public async Task<long> DownloadAudioAsync(GoogleRecorderSession session, string recordingId, Stream destination, CancellationToken ct)
    {
        var id = RequireRecordingId(recordingId);
        var config = await ConfigAsync(session, ct).ConfigureAwait(false);
        var url = new Uri(DownloadUrl + id);
        for (var hop = 0; ; hop++)
        {
            using var response = await SendAsync(HttpMethod.Get, url, null, session.Cookie, config.ApiKey, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (response.Headers.Location is { } location && (int)response.StatusCode is >= 300 and < 400)
            {
                url = new Uri(url, location);
                if (url.Scheme != Uri.UriSchemeHttps || !(IsGoogle(url) || IsHost(url, "googleusercontent.com")) || hop >= MaxRedirects)
                    throw new SiteLayoutChangedException(GoogleRecorderResponses.Site, "the recording's audio");
                continue;
            }
            // An error page saved as audio would look like a good download.
            if (response.Content.Headers.ContentType?.MediaType is { } type
                && !type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) && !type.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
                && !type.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
                throw new SiteLayoutChangedException(GoogleRecorderResponses.Site, "the recording's audio");
            var length = await CopyAsync(response.Content, destination, ct).ConfigureAwait(false);
            return length > 0 ? length : throw new SiteUnavailableException("Google Recorder sent an empty audio file; try again in a few minutes.");
        }
    }

    internal static bool IsRecordingId(string value) => Guid.TryParseExact(value, "D", out _);

    /// <summary>An https address of Google's own, the only kind the person's cookies are sent to.</summary>
    internal static bool IsGoogle(Uri url) => url.Scheme == Uri.UriSchemeHttps && IsHost(url, "google.com");

    private static bool IsHost(Uri url, string domain) => url.Host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    private static string RequireRecordingId(string? value) =>
        value?.Trim() is { } id && IsRecordingId(id)
            ? id
            : throw new GoogleRecorderInputException("A recording id is a UUID, such as 0a1b2c3d-0000-4000-8000-000000000000. List the recordings to find it.");

    /// <summary>The session's configuration, kept for a few minutes, after checking that Google shows the session signed in to its account.</summary>
    private async Task<GoogleRecorderConfig> ConfigAsync(GoogleRecorderSession session, CancellationToken ct)
    {
        if (_configs.TryGetValue(session.Email, out var kept) && kept.Cookie == session.Cookie && kept.Until > time.GetUtcNow()) return kept.Config;
        _configs.TryRemove(session.Email, out _);
        var config = await ReadConfigAsync(session.Cookie, ct).ConfigureAwait(false);
        if (!string.Equals(config.Email, session.Email, StringComparison.OrdinalIgnoreCase)) throw SignedOut();
        _configs[session.Email] = (session.Cookie, config, time.GetUtcNow() + ConfigLifetime);
        return config;
    }

    private async Task<GoogleRecorderConfig> ReadConfigAsync(string cookie, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, new Uri(WebOrigin + "/clientconfig"), null, cookie, null, HttpCompletionOption.ResponseContentRead, ct)
            .ConfigureAwait(false);
        if (IsRedirect(response)) throw SignedOut();
        return GoogleRecorderResponses.ParseConfig(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    private async Task<string> CallAsync(GoogleRecorderSession session, string method, object[] arguments, CancellationToken ct)
    {
        var config = await ConfigAsync(session, ct).ConfigureAwait(false);
        try
        {
            using var response = await SendAsync(HttpMethod.Post, new Uri(config.ApiUrl, Service + method), JsonSerializer.Serialize(arguments),
                session.Cookie, config.ApiKey, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            if (IsRedirect(response)) throw SignedOut();
            return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (GoogleRecorderSignedOutException)
        {
            _configs.TryRemove(session.Email, out _);
            throw;
        }
    }

    /// <summary>One request in its turn. It returns a success or a redirect; anything else is thrown.</summary>
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri url, string? json, string cookie, string? apiKey,
        HttpCompletionOption completion, CancellationToken ct)
    {
        ThrowIfPaused();
        return await gate.RunAsync(SiteRequestKind.Page, null, null, ThrowIfPaused, async token =>
        {
            using var request = new HttpRequestMessage(method, url);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Accept", "*/*");
            request.Headers.TryAddWithoutValidation("Referer", WebOrigin + "/");
            if (IsGoogle(url))
            {
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
                if (apiKey is not null)
                {
                    request.Headers.TryAddWithoutValidation("Origin", WebOrigin);
                    request.Headers.TryAddWithoutValidation("Authorization", Authorization(cookie));
                    request.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
                    request.Headers.TryAddWithoutValidation("x-goog-authuser", "0");
                    request.Headers.TryAddWithoutValidation("x-user-agent", "grpc-web-javascript/0.1");
                }
            }
            if (json is not null)
            {
                request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(json));
                request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json+protobuf");
            }

            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, completion, token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
            {
                _log.LogWarning("Google Recorder {Method} {Host}: no answer ({Reason}).", method, url.Host, e.GetType().Name);
                throw new SiteUnavailableException("Google Recorder could not be reached; try again in a few minutes.");
            }
            try
            {
                Check(response, url);
                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }, ct).ConfigureAwait(false);
    }

    private void Check(HttpResponseMessage response, Uri url)
    {
        var status = (int)response.StatusCode;
        // The host only: a path can name a recording.
        _log.LogInformation("Google Recorder {Host}: {Status}.", url.Host, status);
        var location = response.Headers.Location is { } to ? new Uri(url, to) : null;
        if (location?.AbsolutePath.StartsWith("/sorry/", StringComparison.OrdinalIgnoreCase) == true)
            throw Pause("it asked for its \"unusual traffic\" check, which only a person in a browser can clear");
        if (status == 401 || location?.Host.Equals("accounts.google.com", StringComparison.OrdinalIgnoreCase) == true) throw SignedOut();
        switch (status)
        {
            case >= 200 and < 400:
                _breaker.Succeeded();
                return;
            case 429:
                throw Pause("it said there were too many requests (HTTP 429)");
            case 404:
                throw url.AbsolutePath == "/clientconfig"
                    ? new SiteLayoutChangedException(GoogleRecorderResponses.Site, "its client configuration")
                    : new SiteNotFoundException("Google Recorder has no such recording in this account.");
            case >= 500:
                throw new SiteUnavailableException($"Google Recorder had a server error (HTTP {status}); try again in a few minutes.");
            default:
                throw new SiteException($"Google Recorder refused the request (HTTP {status}).");
        }
    }

    private async Task<long> CopyAsync(HttpContent content, Stream destination, CancellationToken ct)
    {
        await using var source = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            int read;
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stall.CancelAfter(StallLimit);
            try
            {
                read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
            {
                throw new SiteUnavailableException("The audio download stopped before the end; try again.");
            }
            if (read == 0) return total;
            await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            total += read;
        }
    }

    /// <summary>Google's cookie-based API authorization: a hash of the time, the SAPISID cookie and the site.</summary>
    internal string Authorization(string cookie)
    {
        var secret = GoogleRecorderSession.CookieValue(cookie, GoogleRecorderSession.AuthorizationCookie) ?? throw SignedOut();
        var now = time.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return $"SAPISIDHASH {now}_{Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes($"{now} {secret} {WebOrigin}")))}";
    }

    private static bool IsRedirect(HttpResponseMessage response) => (int)response.StatusCode is >= 300 and < 400;

    private static GoogleRecorderSignedOutException SignedOut() => new("Google Recorder does not show this Google sign-in as signed in.");

    private static SiteNotFoundException NotFound(string id) => new($"Google Recorder has no recording {id} in this account.");

    private SiteBlockedException Pause(string reason)
    {
        var until = _breaker.Trip(reason);
        _log.LogWarning("Google Recorder requests are paused until {Until:HH:mm} UTC: {Reason}.", until, reason);
        return Paused(_breaker.Pause!.Value.Reason, until);
    }

    private void ThrowIfPaused()
    {
        if (_breaker.Pause is { } pause) throw Paused(pause.Reason, pause.Until);
    }

    private static SiteBlockedException Paused(string reason, DateTimeOffset until) =>
        new($"Google Recorder refused this service's requests ({reason}). Requests are paused until {until:HH:mm} UTC.");
}
