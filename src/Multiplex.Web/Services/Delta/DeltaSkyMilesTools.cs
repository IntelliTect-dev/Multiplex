using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using Multiplex.Hosting;
using ModelContextProtocol.Server;
using Multiplex.Server.Mcp;
using Multiplex.Server.SignIn;
using Multiplex.Sites.Delta;
using Multiplex.Sites.Delta.SkyMiles;
using Docs = Multiplex.Sites.Delta.DeltaDocs;

namespace Multiplex.Web.Services.Delta;

/// <summary>
/// The tools of <c>/delta/mcp</c> that need the person's own SkyMiles account (#343). The account is read over plain HTTPS
/// with the session the mirrored sign-in kept (<see cref="DeltaSkyMilesSignInDefinition"/>); a session Delta refuses as
/// signed out is renewed once in the saved browser. Trips, booking hand-offs and cancels run in Delta's own page in the
/// server's browser, on the person's saved profile (#496), because Delta's bot shield refuses requests sent outside a
/// browser. Without a sign-in each answers with the page where the person signs in (#579).
/// </summary>
[McpServerToolType]
[McpEndpoint(DeltaServiceRegistration.Slug)]
public sealed class DeltaSkyMilesTools(DeltaSkyMilesClient client, DeltaSkyMilesSessions sessions, IDeltaTripPage tripPage, IDeltaBookingPage bookingPage, IDeltaCancelPage cancelPage, ConfirmTokens confirmTokens,
    IHttpContextAccessor http, IMultiplexAddress address, IServiceProvider services)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    [McpServerTool(Name = "delta_get_account", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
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

    [McpServerTool(Name = "delta_list_trips", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.SkyMilesListTrips)]
    public async Task<string> ListTrips(CancellationToken ct = default)
    {
        var profile = Profile();
        try
        {
            return await DeltaTripAnswers.ListAsync(tripPage, profile, ct).ConfigureAwait(false);
        }
        catch (McpException e) when (e.Message.Contains(DeltaTripPage.SignInAgain, StringComparison.Ordinal))
        {
            throw new McpException(e.Message.Replace(DeltaTripPage.SignInAgain, $"{DeltaTripPage.SignInAgain} at {SignInPage}", StringComparison.Ordinal));
        }
    }

    [McpServerTool(Name = "delta_prepare_booking", ReadOnly = true, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description(Docs.SkyMilesPrepareBooking)]
    public Task<string> PrepareBooking([Description(Docs.DeltaLink)] string delta_link, CancellationToken ct = default) =>
        DeltaHandoffAnswers.PrepareAsync(bookingPage, delta_link, Profile(), ct);

    [McpServerTool(Name = "delta_preview_cancel", ReadOnly = true, Destructive = false, Idempotent = false, OpenWorld = true)]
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

    /// <summary>The signed-in person's saved Delta browser profile; without one, the answer is where to sign in.</summary>
    private DeltaPageProfile Profile() =>
        DeltaServiceRegistration.ProfileOf(http.HttpContext?.User)
        ?? throw new McpException($"This needs your Delta account. You are not signed in to Delta, or you have several Delta accounts here and have not chosen one. Sign in, or choose the account, at {SignInPage}, then try again.");

    /// <summary>This server's page where the person signs in to Delta, for every app they connected.</summary>
    private string SignInPage => address.BaseUrl + DirectSignIn.PathFor(DeltaServiceRegistration.Slug);

    private async Task<string> RunAsync<T>(Func<DeltaSession, Task<T>> call, Func<T, object> shape, CancellationToken ct)
    {
        var account = Profile();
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
            throw new McpException($"Your Delta sign-in has ended (Delta ends it after about 30 minutes). Sign in again at {SignInPage}, then try again.");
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
    public static readonly TimeSpan RefreshCooldown = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, AccountState> _accounts = new(StringComparer.Ordinal);
    /// <summary>The account's stored session; throws <see cref="DeltaSignedOutException"/> when there is none.</summary>
    public async Task<DeltaSession> LoadAsync(IServiceProvider services, string owner, string accountId, CancellationToken ct) =>
        Usable(accountId, await Store(services).GetAsync(owner, DeltaServiceRegistration.Slug, accountId, ct).ConfigureAwait(false))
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
            if (Usable(accountId, await Store(services).GetAsync(owner, DeltaServiceRegistration.Slug, accountId, ct).ConfigureAwait(false))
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
                json = await refresher.RefreshAsync(owner, DeltaServiceRegistration.Slug, accountId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError("Renewing a Delta session failed ({Error}).", ex.GetType().Name);
                throw new SiteUnavailableException("Delta refused the saved session and it could not be renewed just now; try again in a few minutes.");
            }
            // Null: the refresher found the account signed out and has already removed its session.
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
