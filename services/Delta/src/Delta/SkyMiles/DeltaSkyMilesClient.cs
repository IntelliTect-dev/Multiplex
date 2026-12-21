using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Multiplex.Sites.Delta.Shop;

namespace Multiplex.Sites.Delta.SkyMiles;

/// <summary>The SkyMiles account a session belongs to, as Delta's account dashboard reports it.</summary>
/// <param name="TierCode">Delta's Medallion tier code (its search sends it with every signed-in search).</param>
/// <param name="Medallion">Delta's name for the status, such as Diamond Medallion; null for a member without one.</param>
public sealed record SkyMilesAccount(
    string Number,
    string? FirstName,
    string? LastName,
    long? MilesBalance,
    string? TierCode,
    string? Medallion,
    long? MedallionQualifyingMiles,
    bool MillionMiler,
    string? MemberSince,
    string? HomeAirport,
    IReadOnlyList<string> Cards,
    bool SkyClubMember);

/// <summary>Delta's sign-in has ended (or was never there): the person must sign in again.</summary>
public sealed class DeltaSignedOutException(string message) : DeltaException(message);

/// <summary>
/// Delta's bot shield (Akamai) refused the call before Delta saw it: HTTP 444 "Access Denied". Nothing was changed.
/// </summary>
public sealed class DeltaBlockedException(string message) : DeltaException(message);

/// <summary>
/// delta.com as its signed-in pages call it, over plain HTTPS with the person's captured session (<see cref="DeltaSession"/>).
/// Reads only. The User-Agent names this project honestly and carries no URL (Delta's firewall refuses one that does).
/// Unproven live: whether Delta's bot shield lets a captured session through over plain HTTPS is the first sign-in's
/// test (issue #343; a guest search over plain HTTPS was refused, HTTP 444, on 2026-12-21).
/// </summary>
public sealed class DeltaSkyMilesClient : IDisposable
{
    private static readonly Uri Origin = new("https://www.delta.com/");
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public DeltaSkyMilesClient() : this(new HttpClient(DeltaClient.CreateHandler()) { Timeout = TimeSpan.FromSeconds(60) }, ownsHttp: true)
    {
    }

    /// <summary>A client over <paramref name="http"/>, whose handler must keep no cookies and follow no redirects.</summary>
    public DeltaSkyMilesClient(HttpClient http) : this(http, ownsHttp: false)
    {
    }

    private DeltaSkyMilesClient(HttpClient http, bool ownsHttp)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _ownsHttp = ownsHttp;
    }

    /// <summary>The signed-in person's SkyMiles account: number, miles, Medallion status, Million Miler.</summary>
    [Description(DeltaDocs.SkyMilesAccount)]
    public async Task<SkyMilesAccount> GetAccountAsync(DeltaSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        using var request = Post(session, new Uri(Origin, "login/login/getDashBrdData"), new JsonObject(), []);
        request.Headers.Referrer = new Uri(Origin, "flightsearch/book-a-flight");
        using var doc = await SendAsync(session, request, ct).ConfigureAwait(false);
        return ParseAccount(doc.RootElement);
    }

    /// <summary>A page of flights, priced in cash or miles, with each fare's upgrade-certificate status.</summary>
    [Description(DeltaDocs.SearchFlights)]
    public async Task<FlightSearchResult> SearchFlightsAsync(DeltaSession session, FlightSearch search, DeltaShop.Member? member = null,
        CancellationToken ct = default)
    {
        using var request = Post(session, DeltaShop.Endpoint, DeltaShop.SearchBody(search, member), DeltaShop.Headers("search"));
        using var doc = await SendAsync(session, request, ct).ConfigureAwait(false);
        return DeltaShop.ParseSearch(doc.RootElement, search);
    }

    /// <summary>The lowest fare per day around the search's dates (Delta's price calendar).</summary>
    [Description(DeltaDocs.PriceCalendar)]
    public async Task<IReadOnlyList<CalendarDay>> GetPriceCalendarAsync(DeltaSession session, FlightSearch search,
        DeltaShop.Member? member = null, CancellationToken ct = default)
    {
        using var request = Post(session, DeltaShop.Endpoint, DeltaShop.CalendarBody(search, member), DeltaShop.Headers("calendar"));
        using var doc = await SendAsync(session, request, ct).ConfigureAwait(false);
        return DeltaShop.ParseCalendar(doc.RootElement);
    }

    /// <summary>The flexible-dates grid: outbound days against return days, each with its lowest fare.</summary>
    [Description(DeltaDocs.FlexibleDates)]
    public async Task<IReadOnlyList<FlexibleDateFare>> GetFlexibleDatesAsync(DeltaSession session, FlightSearch search, int days = 3,
        DeltaShop.Member? member = null, CancellationToken ct = default)
    {
        using var request = Post(session, DeltaShop.Endpoint, DeltaShop.FlexibleDatesBody(search, days, member), DeltaShop.Headers("dates"));
        using var doc = await SendAsync(session, request, ct).ConfigureAwait(false);
        return DeltaShop.ParseFlexibleDates(doc.RootElement);
    }

    public static SkyMilesAccount ParseAccount(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new DeltaFormatException("Delta's account answer did not have the expected shape.");
        if (Str(root, "loggedIn") is "false" || (root.TryGetProperty("loggedIn", out var li) && li.ValueKind == JsonValueKind.False))
            throw new DeltaSignedOutException("Delta says this session is not signed in.");
        var number = Str(root, "smNumber");
        if (string.IsNullOrWhiteSpace(number)) throw new DeltaSignedOutException("Delta's account answer named no SkyMiles number.");
        var cards = (Str(root, "cobrandCardtypeDescList") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var medallion = Str(root, "medallionMemberDesc");
        return new SkyMilesAccount(
            number,
            Str(root, "firstName"),
            Str(root, "lastName"),
            Long(root, "smBalance"),
            Str(root, "membershipLevel"),
            string.IsNullOrWhiteSpace(medallion) ? null : medallion,
            Long(root, "MQMBalance"),
            Flag(root, "millionMiler"),
            Str(root, "enrollmentDate"),
            Str(root, "usrProvdPrefHomeArptCd") ?? Str(root, "sysDrvdPrefHomeArptCd"),
            cards,
            Flag(root, "isSkyClubMember") || Flag(root, "skyClubMember"));
    }

    private static HttpRequestMessage Post(DeltaSession session, Uri url, JsonNode body, IEnumerable<KeyValuePair<string, string>> headers)
    {
        ArgumentNullException.ThrowIfNull(session);
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.UserAgent.ParseAdd(DeltaClientOptions.UserAgent);
        request.Headers.Accept.ParseAdd("application/json, text/plain, */*");
        request.Headers.TryAddWithoutValidation("origin", "https://www.delta.com");
        request.Headers.Referrer ??= Origin;
        request.Headers.TryAddWithoutValidation("transactionid", $"{Guid.NewGuid()}_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
        if (session.CookieFor(url.Host) is { Length: > 0 } cookie) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        if (session.TokenFor(url.Host) is { Length: > 0 } token) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        return request;
    }

    /// <summary>Akamai's refusal page (HTML "Access Denied"), not Delta's own JSON answer.</summary>
    private static bool IsShieldPage(HttpResponseMessage response, string text) =>
        response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true
        || text.Contains("Access Denied", StringComparison.OrdinalIgnoreCase);

    private async Task<JsonDocument> SendAsync(DeltaSession session, HttpRequestMessage request, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new DeltaServiceException($"Could not reach Delta ({request.RequestUri?.Host}).", DeltaStep.Lookup, null, ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new DeltaServiceException($"Delta ({request.RequestUri?.Host}) did not answer in time.", DeltaStep.Lookup, null, ex);
        }
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(CancellationToken.None).ConfigureAwait(false);
            var code = (int)response.StatusCode;
            var host = request.RequestUri?.Host ?? "";
            if (code == 444 || (code == 403 && IsShieldPage(response, text)))
                throw new DeltaBlockedException(
                    $"Delta's bot shield refused the call to {host} (HTTP {code} Access Denied). Nothing was changed.");
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                // A host whose own token was never captured: Delta may simply not take another app's token there.
                if (!string.Equals(host, DeltaSession.AccountHost, StringComparison.OrdinalIgnoreCase) && !session.HasOwnToken(host))
                {
                    // Tell an ended sign-in from a token this host never takes: ask the account pages, which do take it.
                    // An ended sign-in throws DeltaSignedOutException here, so the renewal and reconnect path runs.
                    await GetAccountAsync(session, ct).ConfigureAwait(false);
                    throw new DeltaServiceException(
                        $"Delta's {host} refused the saved sign-in (HTTP {code}). The sign-in captured no token of its own for it, " +
                        "and Delta's account pages still take the sign-in, so signing in again will not change this.", DeltaStep.Lookup, code);
                }
                throw new DeltaSignedOutException($"Delta answered HTTP {code}: the sign-in has ended.");
            }
            if (code is >= 300 and < 400 && response.Headers.Location is { } location && location.ToString().Contains("login", StringComparison.OrdinalIgnoreCase))
                throw new DeltaSignedOutException("Delta sent the call to its sign-in page: the sign-in has ended.");
            if (!response.IsSuccessStatusCode)
                throw new DeltaServiceException($"Delta answered HTTP {code} to {request.RequestUri?.AbsolutePath}.", DeltaStep.Lookup, code);
            try
            {
                return JsonDocument.Parse(text);
            }
            catch (JsonException ex)
            {
                throw new DeltaFormatException($"Delta's answer from {request.RequestUri?.AbsolutePath} was not JSON.", ex);
            }
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        } : null;

    private static long? Long(JsonElement e, string name) =>
        long.TryParse(Str(e, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static bool Flag(JsonElement e, string name) => Str(e, name) is "true" or "Y" or "1";

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
