using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using TripIt.Models;

namespace TripIt.Tools;

/// <summary>A trip to create: what <see cref="TripItOperations.CreateTripAsync(NewTrip, CancellationToken)"/> takes.</summary>
/// <param name="StartDate">First day, <c>yyyy-MM-dd</c>.</param>
/// <param name="EndDate">Last day, <c>yyyy-MM-dd</c>.</param>
/// <param name="Name">Trip name; TripIt generates one from the destination and dates when null.</param>
/// <param name="Purpose"><c>leisure</c> or <c>business</c>.</param>
/// <param name="IAmTraveling">Whether I travel on the trip (false: I only plan it).</param>
public sealed record NewTrip(
    string Destination,
    string StartDate,
    string EndDate,
    string? Name = null,
    string? Description = null,
    bool ShareWithInnerCircle = false,
    string Purpose = "leisure",
    bool IAmTraveling = true);

/// <summary>
/// Changes to a trip: what <see cref="TripItOperations.UpdateTripAsync(string, TripChanges, CancellationToken)"/>
/// takes. A null property keeps the trip's current value.
/// </summary>
public sealed record TripChanges(
    string? Destination = null,
    string? StartDate = null,
    string? EndDate = null,
    string? Name = null,
    string? Description = null,
    bool? ShareWithInnerCircle = null,
    string? Purpose = null,
    bool? IAmTraveling = null);

/// <summary>
/// The same operations for front ends that emit TripIt's objects rather than JSON text: the
/// PowerShell module. Reads are named <c>Read…</c> / <c>Find…</c>; writes are overloads that take
/// typed arguments. Where an MCP method in <c>TripItOperations.cs</c> does the same work it calls
/// one of these, so each check lives in one place.
/// </summary>
public sealed partial class TripItOperations
{
    // ── Account ──────────────────────────────────────────────────────────────

    public Task<Profile> ReadProfileAsync(CancellationToken ct) => client.GetProfileAsync(ct);

    /// <summary>The traveler profile as TripIt holds it: document numbers are not masked.</summary>
    /// <remarks>For the PowerShell module only. Not for an MCP tool: the MCP read masks them unless asked (<see cref="GetTravelerProfileAsync"/>).</remarks>
    public Task<TravelerProfile> ReadTravelerProfileAsync(bool excludeTemplates, CancellationToken ct)
        => client.GetTravelerProfileAsync(excludeTemplates ? true : null, ct);

    public Task<PurchasedProductInfo> ReadPurchasedProductsAsync(CancellationToken ct) => client.GetPurchasedProductsAsync(ct);

    public async Task<IReadOnlyList<ProAlert>> ReadProAlertsAsync(CancellationToken ct)
        => (await client.ListProAlertsAsync(ct).ConfigureAwait(false)).Items;

    public Task<AppConfig> ReadAppConfigAsync(CancellationToken ct) => client.GetAppConfigAsync(ct);

    public Task<GtmData> ReadGtmDataAsync(CancellationToken ct) => client.GetGtmDataAsync(ct);

    /// <summary>An authenticated GET of any path under www.tripit.com, returning the raw body.</summary>
    /// <remarks>A developer tool for the PowerShell module. Not for an MCP tool: it would hand a model the whole site.</remarks>
    [Description(TripItDocs.RawCommand)]
    public Task<string> RawGetAsync(string path, IEnumerable<KeyValuePair<string, string?>>? query, CancellationToken ct)
    {
        if (!path.StartsWith('/')) throw new ArgumentException("Path must start with '/'.", nameof(path));
        return client.SendRawAsync(path, query, ct);
    }

    // ── Trips ────────────────────────────────────────────────────────────────

    /// <summary>One page of trips, with TripIt's own list filters.</summary>
    /// <param name="traveler"><c>all</c>, <c>mine</c> or <c>others</c>.</param>
    public async Task<IReadOnlyList<Trip>> ReadTripPageAsync(bool past, int? pageSize, int? pageNum,
        string? tripPermissionFilter, string traveler, string? excludeTypes, bool sortByDate, CancellationToken ct)
    {
        var list = await client.ListTripsAsync(past, pageSize, pageNum, tripPermissionFilter,
            TripsClient.TravelerParam(TripsClient.ParseTravelerFilter(traveler)), excludeTypes,
            sortByDate ? true : null, ct).ConfigureAwait(false);
        return list.ItemsOf("Trip");
    }

    /// <summary>Every trip in the timeframe, paging as needed.</summary>
    public async Task<IReadOnlyList<Trip>> ReadAllTripsAsync(bool past, int pageSize, string traveler, CancellationToken ct)
    {
        var trips = new List<Trip>();
        await foreach (var t in client.Trips.ListAllAsync(past ? TripTimeframe.Past : TripTimeframe.Upcoming, pageSize, ct,
                           TripsClient.ParseTravelerFilter(traveler)).ConfigureAwait(false))
        {
            trips.Add(t);
        }
        return trips;
    }

    /// <summary>One trip with every plan in it.</summary>
    public Task<TripDetail> ReadTripAsync(string tripUuid, CancellationToken ct)
        => client.Trips.GetAsync(tripUuid, includeObjects: true, ct);

    /// <summary>Trips whose name, location or description contains <paramref name="text"/>.</summary>
    public Task<IReadOnlyList<Trip>> FindTripsAsync(string text, bool includePast, int maxResults, string traveler,
        CancellationToken ct)
        => client.Trips.SearchAsync(text, includePast, maxResults, ct, TripsClient.ParseTravelerFilter(traveler));

    /// <summary>
    /// One trip with its plans, or (when <paramref name="tripUuid"/> is null) every upcoming trip
    /// with its plans, earliest first.
    /// </summary>
    public async Task<IReadOnlyList<TripDetail>> ReadItinerariesAsync(string? tripUuid, string traveler, CancellationToken ct)
    {
        if (tripUuid is not null) return [await ReadTripAsync(tripUuid, ct).ConfigureAwait(false)];
        var trips = await client.Trips.ListWithObjectsAsync(TripTimeframe.Upcoming, 100, 1, ct,
            TripsClient.ParseTravelerFilter(traveler)).ConfigureAwait(false);
        return [.. trips.OrderBy(t => t.Trip.StartDate, StringComparer.Ordinal)];
    }

    // ── Travel objects ───────────────────────────────────────────────────────

    /// <summary>One plan with every field TripIt holds.</summary>
    public Task<JsonElement> ReadObjectAsync(TripItObjectType type, string uuid, CancellationToken ct)
        => client.Objects.GetAsync(type, uuid, ct);

    /// <summary>
    /// One page of a trip's plans, or of Unfiled Items. <paramref name="type"/> filters the page
    /// client-side: TripIt ignores a type filter here.
    /// </summary>
    public async Task<TripObjectList> ReadObjectsAsync(string? tripUuid, bool unfiledOnly, TripItObjectType? type,
        int? pageSize, int? pageNum, CancellationToken ct)
    {
        if ((tripUuid is null) == !unfiledOnly)
        {
            throw new ArgumentException("Specify exactly one of a trip uuid or unfiled-only.");
        }
        var list = await client.Objects.ListAsync(tripUuid, unfiledOnly, pageSize, pageNum, ct).ConfigureAwait(false);
        return type is not { } only ? list : new TripObjectList
        {
            Objects = list.Objects.Where(kv => kv.Key == only).ToDictionary(kv => kv.Key, kv => kv.Value),
            PageNum = list.PageNum,
            PageSize = list.PageSize,
            MaxPage = list.MaxPage,
            TotalItems = list.TotalItems,
        };
    }

    // ── Lookups ──────────────────────────────────────────────────────────────

    /// <param name="kind">airport, airline, place, country, state or address.</param>
    public async Task<IReadOnlyList<LookupResult>> FindReferencesAsync(string kind, string query, CancellationToken ct)
        => kind.Trim().ToLowerInvariant() switch
        {
            "airport" or "airports" => await client.Lookup.AirportsAsync(query, ct).ConfigureAwait(false),
            "airline" or "airlines" => await client.Lookup.AirlinesAsync(query, ct).ConfigureAwait(false),
            "place" or "places" or "city" => await client.Lookup.PlacesAsync(query, ct).ConfigureAwait(false),
            "country" or "countries" => await client.Lookup.CountriesAsync(query, ct).ConfigureAwait(false),
            "state" or "states" => await client.Lookup.StatesAsync(query, ct).ConfigureAwait(false),
            "address" or "addresses" => await client.Lookup.AddressesAsync(query, ct).ConfigureAwait(false),
            _ => throw new ArgumentException("kind must be one of: airport, airline, place, country, state, address."),
        };

    // ── Trip writes ──────────────────────────────────────────────────────────

    public Task<Trip> CreateTripAsync(NewTrip trip, CancellationToken ct)
        => client.Trips.CreateAsync(new TripInput
        {
            DisplayName = trip.Name,
            PrimaryLocation = trip.Destination,
            StartDate = trip.StartDate,
            EndDate = trip.EndDate,
            Description = trip.Description,
            IsPrivate = !trip.ShareWithInnerCircle,
            PurposeTypeCode = PurposeCode(trip.Purpose),
            IsOwnerTraveler = trip.IAmTraveling,
        }, ct);

    public Task<Trip> UpdateTripAsync(string tripUuid, TripChanges changes, CancellationToken ct)
    {
        // Parse before any request: a bad purpose must not cost a fetch.
        var purpose = changes.Purpose is null ? null : PurposeCode(changes.Purpose);
        return client.Trips.UpdateAsync(tripUuid, t => t with
        {
            DisplayName = changes.Name ?? t.DisplayName,
            PrimaryLocation = changes.Destination ?? t.PrimaryLocation,
            StartDate = changes.StartDate ?? t.StartDate,
            EndDate = changes.EndDate ?? t.EndDate,
            Description = changes.Description ?? t.Description,
            IsPrivate = changes.ShareWithInnerCircle is { } share ? !share : t.IsPrivate,
            PurposeTypeCode = purpose ?? t.PurposeTypeCode,
            IsOwnerTraveler = changes.IAmTraveling ?? t.IsOwnerTraveler,
        }, ct);
    }

    /// <summary>
    /// Deletes a trip the caller has shown (<see cref="DeleteTripPreview"/>) and had confirmed. The
    /// trip is read again first; if it is no longer named as shown, nothing is deleted.
    /// </summary>
    public async Task DeleteTripAsync(TripDetail confirmed, CancellationToken ct)
        => await DeleteNamedTripAsync(UuidOf(confirmed), confirmed.Trip.DisplayName, AsShown(confirmed), ct)
            .ConfigureAwait(false);

    /// <summary>
    /// Merges a trip the caller has shown (<see cref="MergeTripsPreview"/>) and had confirmed into
    /// another, and returns the merged trip. The source is read again first; if it is no longer
    /// named as shown, nothing is merged.
    /// </summary>
    public async Task<TripDetail> MergeTripsAsync(TripDetail confirmedSource, string destinationTripUuid, CancellationToken ct)
        => (await MergeNamedTripAsync(UuidOf(confirmedSource), destinationTripUuid, confirmedSource.Trip.DisplayName,
            AsShown(confirmedSource), ct).ConfigureAwait(false)).Merged;

    private static string UuidOf(TripDetail trip) => trip.Trip.Uuid ?? throw new ArgumentException("The trip has no uuid.");

    /// <summary>Names the check in a refusal: "The name shown when you confirmed ('X') does not match. …"</summary>
    private static string AsShown(TripDetail trip) => $"The name shown when you confirmed ('{trip.Trip.DisplayName}')";

    // ── Participants ─────────────────────────────────────────────────────────

    /// <summary>The people a trip is shared with, and their roles.</summary>
    public async Task<IReadOnlyList<TripParticipant>> ReadParticipantsAsync(string tripUuid, CancellationToken ct)
    {
        var me = await client.GetMyProfileRefAsync(ct).ConfigureAwait(false);
        var detail = await client.Trips.GetAsync(tripUuid, includeObjects: false, ct).ConfigureAwait(false);
        return TripsClient.Participants(detail, me);
    }

    // ── Plans ────────────────────────────────────────────────────────────────

    /// <summary>Adds a plan from TripIt's own field names. Warnings omit TripIt's routine ones.</summary>
    public async Task<PlanWriteResult> AddPlanAsync(TripItObjectType type, JsonObject fields, string? tripUuid,
        CancellationToken ct)
        => Shown(await client.Objects.CreateAsync(type, fields, tripUuid, ct).ConfigureAwait(false));

    /// <summary>
    /// Changes fields of a plan, or (with <paramref name="segmentUuid"/>) of one leg; everything not
    /// mentioned is kept. A leg change may name only leg fields, checked before any request.
    /// </summary>
    public async Task<PlanWriteResult> UpdatePlanAsync(TripItObjectType type, string uuid, JsonObject changes,
        string? segmentUuid, CancellationToken ct)
    {
        if (segmentUuid is not null)
        {
            // A leg patch may change any leg field except the leg's own uuid.
            var segFields = PlanSchema.For(type).SegmentFields?.Where(f => f != "uuid").ToList()
                ?? throw new ArgumentException($"{type.ToPathSegment()} plans have no segments.");
            var unknown = changes.Select(kv => kv.Key).Where(k => !segFields.Contains(k)).ToList();
            if (unknown.Count > 0)
            {
                throw new ArgumentException(
                    $"Unknown segment field(s): {string.Join(", ", unknown)}. Valid: {string.Join(", ", segFields)}");
            }
        }
        return Shown(await client.Objects.UpdateAsync(type, uuid, changes, segmentUuid, ct).ConfigureAwait(false));
    }

    /// <summary>Moves a plan to another trip, or to Unfiled Items when <paramref name="tripUuid"/> is null.</summary>
    public async Task<PlanWriteResult> MovePlanAsync(TripItObjectType type, string uuid, string? tripUuid, CancellationToken ct)
        => Shown(await client.Objects.MoveAsync(type, uuid, tripUuid, ct).ConfigureAwait(false));

    /// <summary>TripIt warns about <c>marketing_airline_code</c> on every flight it accepts; that one is noise.</summary>
    private static bool IsShownWarning(string warning) => !warning.Contains("marketing_airline_code", StringComparison.Ordinal);

    private static PlanWriteResult Shown(PlanWriteResult result)
        => result with { Warnings = [.. result.Warnings.Where(IsShownWarning)] };
}
