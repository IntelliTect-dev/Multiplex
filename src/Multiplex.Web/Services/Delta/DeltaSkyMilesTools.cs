using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using Multiplex.Hosting;
using ModelContextProtocol.Server;
using Multiplex.Server.Mcp;
using Multiplex.Sites.Delta;
using Multiplex.Sites.Delta.SkyMiles;
using Docs = Multiplex.Sites.Delta.DeltaDocs;

namespace Multiplex.Web.Services.Delta;

/// <summary>
/// Delta SkyMiles at <c>/delta-skymiles/mcp</c> (#343): Delta read as the person's own signed-in SkyMiles account. The
/// account is read over plain HTTPS with the session the mirrored sign-in kept (<see cref="DeltaSkyMilesSignInDefinition"/>);
/// a session Delta refuses as signed out is renewed once in the saved browser, and failing that, the person is asked to
/// sign in again. Searches run in Delta's own page in the server's browser, on the person's saved profile (#496), because
/// Delta's bot shield refuses searches sent outside a browser. Reads only, in this version.
/// </summary>
[McpServerToolType]
[McpEndpoint(DeltaServiceRegistration.SkyMilesSlug)]
public sealed class DeltaSkyMilesTools(DeltaSkyMilesClient client, DeltaSkyMilesSessions sessions, IDeltaSearchPage searchPage,
    IDeltaTripPage tripPage, IDeltaBookingPage bookingPage, IDeltaCancelPage cancelPage, ConfirmTokens confirmTokens, IHttpContextAccessor http,
    IServiceProvider services)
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
    [Description(Docs.SkyMilesSearchFlights)]
    public Task<string> SearchFlights(
        [Description(Docs.Flights)] SearchLegInput[] flights,
        [Description(Docs.PriceInMiles)] bool price_in_miles = false,
        [Description(Docs.Adults)] int adults = 1,
        [Description(Docs.Brand)] string brand = "MAIN",
        [Description(Docs.IncludeBasic)] bool include_basic = false,
        [Description(Docs.RefundableOnly)] bool refundable_only = false,
        [Description(Docs.NonstopOnly)] bool nonstop_only = false,
        [Description(Docs.ResultsPage)] int page = 1,
        CancellationToken ct = default) =>
        DeltaSearch.FlightsAsync(searchPage,
            DeltaSearch.Build(flights, price_in_miles, adults, brand, include_basic, refundable_only, nonstop_only, page), Profile(), ct);

    [McpServerTool(Name = "delta_skymiles_price_calendar", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.SkyMilesPriceCalendar)]
    public Task<string> PriceCalendar(
        [Description(Docs.Flights)] SearchLegInput[] flights,
        [Description(Docs.PriceInMiles)] bool price_in_miles = false,
        [Description(Docs.Brand)] string brand = "MAIN",
        [Description(Docs.IncludeBasic)] bool include_basic = false,
        [Description(Docs.NonstopOnly)] bool nonstop_only = false,
        CancellationToken ct = default) =>
        DeltaSearch.CalendarAsync(searchPage, DeltaSearch.Build(flights, price_in_miles, 1, brand, include_basic, false, nonstop_only, 1), Profile(), ct);

    [McpServerTool(Name = "delta_skymiles_flexible_dates", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.SkyMilesFlexibleDates)]
    public Task<string> FlexibleDates(
        [Description(Docs.Flights)] SearchLegInput[] flights,
        [Description(Docs.PriceInMiles)] bool price_in_miles = false,
        [Description(Docs.Brand)] string brand = "MAIN",
        [Description(Docs.IncludeBasic)] bool include_basic = false,
        [Description(Docs.NonstopOnly)] bool nonstop_only = false,
        CancellationToken ct = default) =>
        DeltaSearch.FlexibleDatesAsync(searchPage, DeltaSearch.Build(flights, price_in_miles, 1, brand, include_basic, false, nonstop_only, 1), Profile(), ct);

    [McpServerTool(Name = "delta_skymiles_get_trip", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.SkyMilesGetTrip)]
    public Task<string> GetTrip(
        [Description(Docs.ConfirmationNumber)] string confirmation_number,
        [Description(Docs.FirstName)] string first_name,
        [Description(Docs.LastName)] string last_name,
        CancellationToken ct = default) =>
        DeltaTripAnswers.TripAsync(tripPage, confirmation_number, first_name, last_name, Profile(), ct);

    [McpServerTool(Name = "delta_skymiles_list_trips", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.SkyMilesListTrips)]
    public Task<string> ListTrips(CancellationToken ct = default) => DeltaTripAnswers.ListAsync(tripPage, Profile(), ct);

    [McpServerTool(Name = "delta_skymiles_prepare_booking", ReadOnly = true, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description(Docs.SkyMilesPrepareBooking)]
    public Task<string> PrepareBooking([Description(Docs.DeltaLink)] string delta_link, CancellationToken ct = default) =>
        DeltaHandoffAnswers.PrepareAsync(bookingPage, delta_link, Profile(), ct);

    [McpServerTool(Name = "delta_skymiles_preview_cancel", ReadOnly = true, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description(Docs.SkyMilesPreviewCancel)]
    public Task<string> PreviewCancel(
        [Description(Docs.ConfirmationNumber)] string confirmation_number,
        [Description(Docs.FirstName)] string first_name,
        [Description(Docs.LastName)] string last_name,
        CancellationToken ct = default) =>
        DeltaCancelAnswers.PreviewAsync(cancelPage, confirmTokens, Caller(), confirmation_number, first_name, last_name, Profile(), ct);

    [McpServerTool(Name = DeltaCancelAnswers.CancelTool, ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description(Docs.SkyMilesCancelTrip)]
    public Task<string> CancelTrip(
        [Description(Docs.ConfirmationNumber)] string confirmation_number,
        [Description(Docs.FirstName)] string first_name,
        [Description(Docs.LastName)] string last_name,
        [Description(Docs.RefundOption)] string refund_option,
        [Description(Docs.CancelConfirmToken)] string confirm_token,
        CancellationToken ct = default) =>
        DeltaCancelAnswers.CancelAsync(cancelPage, confirmTokens, Caller(), confirmation_number, first_name, last_name, refund_option, confirm_token,
            Profile(), ct);

    /// <summary>Whom a confirm token belongs to: the signed-in person and their Delta account.</summary>
    private string Caller() => Profile() is var p ? $"{p.Owner}/{p.AccountId}" : "";

    /// <summary>The signed-in person's saved Delta browser profile, for the search page.</summary>
    private DeltaPageProfile Profile() =>
        SiteClaims.AccountOf(http.HttpContext?.User) is { } account && account.Site == DeltaServiceRegistration.SkyMilesSlug
            ? new DeltaPageProfile(account.Owner, account.AccountId)
            : throw new McpException("This request is not signed in to a Delta SkyMiles account. Reconnect the Delta SkyMiles connector.");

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
