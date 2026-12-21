using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Multiplex.Server.Mcp;
using Multiplex.Sites.Delta;
using Multiplex.Sites.Delta.Shop;
using Multiplex.Sites.Delta.SkyMiles;
using Docs = Multiplex.Sites.Delta.DeltaDocs;

namespace Multiplex.Web.Services.Delta;

/// <summary>
/// Delta SkyMiles at <c>/delta-skymiles/mcp</c> (#343): Delta read as the person's own signed-in SkyMiles account, over
/// plain HTTPS with the session the mirrored sign-in kept (<see cref="DeltaSkyMilesSignInDefinition"/>). A session Delta
/// refuses as signed out is renewed once in the saved browser; failing that, the person is asked to sign in again.
/// Reads only, in this version.
/// </summary>
[McpServerToolType]
[McpEndpoint(DeltaServiceRegistration.SkyMilesSlug)]
public sealed class DeltaSkyMilesTools(DeltaSkyMilesClient client, DeltaSkyMilesSessions sessions, IHttpContextAccessor http, IServiceProvider services)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    [McpServerTool(Name = "delta_skymiles_get_account", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.SkyMilesAccount)]
    public Task<string> GetAccount(CancellationToken ct = default) =>
        RunAsync(session => client.GetAccountAsync(session, ct), a => (object)new
        {
            skymiles_number = a.Number,
            name = string.Join(" ", new[] { a.FirstName, a.LastName }.Where(n => !string.IsNullOrWhiteSpace(n))),
            miles = a.MilesBalance,
            medallion = a.Medallion,
            tier_code = a.TierCode,
            medallion_qualifying_miles = a.MedallionQualifyingMiles,
            million_miler = a.MillionMiler,
            member_since = a.MemberSince,
            home_airport = a.HomeAirport,
            cards = a.Cards,
            sky_club_member = a.SkyClubMember,
        }, ct);

    [McpServerTool(Name = "delta_skymiles_search_flights", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.SearchFlights)]
    public Task<string> SearchFlights(
        [Description(Docs.Flights)] SearchLegInput[] flights,
        [Description(Docs.PriceInMiles)] bool price_in_miles = false,
        [Description(Docs.Adults)] int adults = 1,
        [Description(Docs.Brand)] string brand = "MAIN",
        [Description(Docs.IncludeBasic)] bool include_basic = false,
        [Description(Docs.RefundableOnly)] bool refundable_only = false,
        [Description(Docs.NonstopOnly)] bool nonstop_only = false,
        [Description(Docs.ResultsPage)] int page = 1,
        CancellationToken ct = default)
    {
        var search = Search(flights, price_in_miles, adults, brand, include_basic, refundable_only, nonstop_only, page);
        return RunAsync(async session => await client.SearchFlightsAsync(session, search, await MemberAsync(session, ct), ct), r => (object)new
        {
            trip = r.Kind,
            priced_in = r.PriceIn,
            page = r.Page,
            itineraries = r.Itineraries.Select(i => new
            {
                trips = i.Trips.Select(t => new
                {
                    origin = t.Origin,
                    destination = t.Destination,
                    departs = t.Departs,
                    arrives = t.Arrives,
                    stops = t.Stops,
                    duration_minutes = t.DurationMinutes,
                    flights = t.Legs.Select(l => new
                    {
                        flight = l.Airline + l.FlightNumber,
                        operated_by = l.OperatedBy,
                        origin = l.Origin,
                        destination = l.Destination,
                        departs = l.Departs,
                        arrives = l.Arrives,
                        aircraft = l.Aircraft,
                        duration_minutes = l.DurationMinutes,
                    }),
                }),
                upgrade_certificates = i.UpgradeCertificates.Select(Certificate),
                fares = i.Fares.Select(f => new
                {
                    brand = f.Brand,
                    brand_name = DeltaShop.BrandNames.TryGetValue(f.Brand, out var n) ? n : null,
                    price = f.Price.ToString(),
                    cash = f.Price.Cash,
                    currency = f.Price.Currency,
                    miles = f.Price.Miles,
                    before_discount = f.PriceBeforeDiscount?.ToString(),
                    refundable = f.Refundable,
                    sold_out = f.SoldOut ? true : (bool?)null,
                    seats_left = f.SeatsLeft,
                    fare_classes = f.FareClasses,
                    upgrade_certificates_by_flight = f.LegUpgradeCertificates.Select(Certificate),
                }),
            }),
        }, ct);
    }

    [McpServerTool(Name = "delta_skymiles_price_calendar", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.PriceCalendar)]
    public Task<string> PriceCalendar(
        [Description(Docs.Flights)] SearchLegInput[] flights,
        [Description(Docs.PriceInMiles)] bool price_in_miles = false,
        [Description(Docs.Brand)] string brand = "MAIN",
        [Description(Docs.IncludeBasic)] bool include_basic = false,
        [Description(Docs.NonstopOnly)] bool nonstop_only = false,
        CancellationToken ct = default)
    {
        var search = Search(flights, price_in_miles, 1, brand, include_basic, false, nonstop_only, 1);
        return RunAsync(async session => await client.GetPriceCalendarAsync(session, search, await MemberAsync(session, ct), ct), days => (object)new
        {
            days = days.Select(d => new
            {
                date = d.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                price = d.Price?.ToString(),
                miles = d.Price?.Miles,
                cash = d.Price?.Cash,
                available = d.Available,
                stops = d.Stops,
                lowest = d.Lowest ? true : (bool?)null,
            }),
        }, ct);
    }

    [McpServerTool(Name = "delta_skymiles_flexible_dates", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.FlexibleDates)]
    public Task<string> FlexibleDates(
        [Description(Docs.Flights)] SearchLegInput[] flights,
        [Description(Docs.FlexDays)] int days = 3,
        [Description(Docs.PriceInMiles)] bool price_in_miles = false,
        [Description(Docs.Brand)] string brand = "MAIN",
        [Description(Docs.IncludeBasic)] bool include_basic = false,
        CancellationToken ct = default)
    {
        var search = Search(flights, price_in_miles, 1, brand, include_basic, false, false, 1);
        return RunAsync(async session => await client.GetFlexibleDatesAsync(session, search, days, await MemberAsync(session, ct), ct), cells => (object)new
        {
            fares = cells.Select(c => new
            {
                departs = c.Departs.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                returns = c.Returns?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                price = c.Price?.ToString(),
                miles = c.Price?.Miles,
                cash = c.Price?.Cash,
                available = c.Available,
                lowest = c.Lowest ? true : (bool?)null,
            }),
        }, ct);
    }

    /// <summary>
    /// The member facts Delta's own signed-in search sends (tier code, upgrade and pay-with-miles eligible), read from
    /// the account once per saved session.
    /// </summary>
    private async Task<DeltaShop.Member> MemberAsync(DeltaSession session, CancellationToken ct)
    {
        if (sessions.CachedTier(session) is { } tier) return new DeltaShop.Member(tier.Length > 0 ? tier : null);
        var account = await client.GetAccountAsync(session, ct).ConfigureAwait(false);
        sessions.RememberTier(session, account.TierCode ?? "");
        return new DeltaShop.Member(account.TierCode);
    }

    private static object Certificate(UpgradeCertificate c) => new { status = c.Status, code = c.Code.Length > 0 ? c.Code : null, brand = c.Brand };

    private static FlightSearch Search(SearchLegInput[]? flights, bool miles, int adults, string brand, bool basic, bool refundable,
        bool nonstop, int page)
    {
        if (flights is not { Length: > 0 } || flights.Any(f => f is null))
            throw new McpException("Give at least one flight, each with origin, destination and date.");
        var legs = flights.Select((f, i) => new SearchLeg(f.Origin, f.Destination,
            DateOnly.TryParseExact(f.Date?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                ? d
                : throw new McpException($"Flight {i + 1}: the date must be yyyy-MM-dd."))).ToList();
        var search = new FlightSearch(legs, miles ? PriceIn.Miles : PriceIn.Cash, adults, brand, basic, refundable, nonstop, Page: page);
        try
        {
            DeltaShop.Validate(search);
        }
        catch (DeltaValidationException e)
        {
            throw new McpException(e.Message + " Nothing was sent to Delta.");
        }
        return search;
    }

    private async Task<string> RunAsync<T>(Func<DeltaSession, Task<T>> call, Func<T, object> shape, CancellationToken ct)
    {
        if (SiteClaims.AccountOf(http.HttpContext?.User) is not { } account || account.Site != DeltaServiceRegistration.SkyMilesSlug)
            throw new McpException("This request is not signed in to a Delta SkyMiles account. Reconnect the Delta SkyMiles connector.");
        try
        {
            var session = await sessions.LoadAsync(services, account.Owner, account.AccountId, ct).ConfigureAwait(false);
            T result;
            try
            {
                result = await call(session).ConfigureAwait(false);
            }
            catch (DeltaSignedOutException)
            {
                var renewed = await sessions.RenewAsync(services, account.Owner, account.AccountId, session, ct).ConfigureAwait(false);
                result = await call(renewed).ConfigureAwait(false);
            }
            return JsonSerializer.Serialize(shape(result), Json);
        }
        catch (DeltaSignedOutException)
        {
            throw new McpException(DeltaSkyMilesSessions.ReconnectMessage);
        }
        catch (Exception e) when (DeltaFailure.From(e) is { } failure)
        {
            throw new McpException(failure.Message);
        }
        catch (SiteException e)
        {
            throw new McpException(e.Message);
        }
    }
}

/// <summary>One flight of a search, as a tool caller sends it.</summary>
public sealed class SearchLegInput
{
    [Description(Docs.SearchOrigin)]
    [JsonPropertyName("origin")]
    public string Origin { get; set; } = "";

    [Description(Docs.SearchDestination)]
    [JsonPropertyName("destination")]
    public string Destination { get; set; } = "";

    [Description(Docs.SearchDate)]
    [JsonPropertyName("date")]
    public string Date { get; set; } = "";
}

/// <summary>
/// Signed-in Delta sessions, per person and account: the account's snapshot from the host's <see cref="ISiteSessionStore"/>,
/// renewed through <see cref="ISiteSessionRefresher"/> when Delta treats it as signed out: one renewal per account at a
/// time, then a one-minute cool-down. The same rules as the Grammarly Pro and Google Maps sessions.
/// </summary>
public sealed class DeltaSkyMilesSessions(TimeProvider time, ILogger<DeltaSkyMilesSessions> log)
{
    public const string ReconnectMessage =
        "Your Delta sign-in has ended (Delta ends it after about 30 minutes). Reconnect the Delta SkyMiles connector "
        + "(in Claude or ChatGPT, open the connector and choose Connect) to sign in again, then retry.";

    public static readonly TimeSpan RefreshCooldown = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, AccountState> _accounts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string, DateTimeOffset), string> _tiers = new();

    /// <summary>The member's tier code read with this saved session, if read already ("" for none).</summary>
    public string? CachedTier(DeltaSession session) => _tiers.TryGetValue((session.AccountId, session.CapturedAt), out var t) ? t : null;

    public void RememberTier(DeltaSession session, string tier)
    {
        // One entry per account: an older saved session's tier is not needed again.
        foreach (var key in _tiers.Keys.Where(k => k.Item1 == session.AccountId && k.Item2 != session.CapturedAt).ToList()) _tiers.TryRemove(key, out _);
        _tiers[(session.AccountId, session.CapturedAt)] = tier;
    }

    /// <summary>The account's stored session; throws <see cref="DeltaSignedOutException"/> when there is none.</summary>
    public async Task<DeltaSession> LoadAsync(IServiceProvider services, string owner, string accountId, CancellationToken ct) =>
        Usable(accountId, await Store(services).GetAsync(owner, DeltaServiceRegistration.SkyMilesSlug, accountId, ct).ConfigureAwait(false))
        ?? throw new DeltaSignedOutException("There is no Delta sign-in for this account yet.");

    /// <summary>
    /// A renewed session after Delta refused <paramref name="rejected"/>. Throws <see cref="DeltaSignedOutException"/> when
    /// the person must sign in again, and <see cref="SiteUnavailableException"/> when a renewal cannot be had just now.
    /// </summary>
    public async Task<DeltaSession> RenewAsync(IServiceProvider services, string owner, string accountId, DeltaSession rejected, CancellationToken ct)
    {
        var state = _accounts.GetOrAdd(owner + "/" + accountId, static _ => new AccountState());
        await state.Lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Usable(accountId, await Store(services).GetAsync(owner, DeltaServiceRegistration.SkyMilesSlug, accountId, ct).ConfigureAwait(false))
                    is { } stored && stored.CapturedAt != rejected.CapturedAt)
                return stored;
            if (services.GetService<ISiteSessionRefresher>() is not { } refresher)
                throw new DeltaSignedOutException("This server cannot renew Delta sessions.");
            var now = time.GetUtcNow();
            if (state.LastRefresh is { } last && now - last < RefreshCooldown)
                throw new SiteUnavailableException("Delta refused the session again moments after it was renewed; try again in a minute.");
            state.LastRefresh = now;
            log.LogInformation("Renewing the Delta session of an account.");
            string? json;
            try
            {
                json = await refresher.RefreshAsync(owner, DeltaServiceRegistration.SkyMilesSlug, accountId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError("Renewing a Delta session failed ({Error}).", ex.GetType().Name);
                throw new SiteUnavailableException("Delta refused the saved session and it could not be renewed just now; try again in a few minutes.");
            }
            // Null: the refresher found the account signed out and has already revoked its grants.
            if (json is null) throw new DeltaSignedOutException("Delta's sign-in has ended.");
            return Usable(accountId, json) ?? throw new SiteUnavailableException("Delta's session could not be renewed just now; try again in a few minutes.");
        }
        finally
        {
            state.Lock.Release();
        }
    }

    private static DeltaSession? Usable(string accountId, string? json) =>
        DeltaSession.FromJson(json) is { } s && s.AccountId == accountId ? s : null;

    private static ISiteSessionStore Store(IServiceProvider services) =>
        services.GetService<ISiteSessionStore>()
        ?? throw new SiteUnavailableException("Delta sign-in is not set up on this server (no session store).");

    private sealed class AccountState
    {
        public SemaphoreSlim Lock { get; } = new(1, 1);
        public DateTimeOffset? LastRefresh { get; set; }
    }
}
