using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using TripIt;
using TripIt.Models;
using TripIt.Tools;
using Docs = TripIt.TripItDocs;

namespace TripItMcp;

/// <summary>
/// Read-only MCP tools over the TripIt web backend. The behaviour lives in
/// <see cref="TripItOperations"/> (shared with the Multiplex-hosted server) and the descriptions in
/// <see cref="Docs"/>; this class adds names and annotations for the stdio server.
/// </summary>
[McpServerToolType]
public sealed class TripItTools(TripItClient client)
{
    private readonly TripItOperations _ops = new(client);

    internal static string ToJson<T>(T value) => TripItOperations.ToJson(value);

    // ── Trips ────────────────────────────────────────────────────────────────

    [McpServerTool(Name = "tripit_list_trips", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.ListTrips)]
    public Task<string> ListTrips(
        [Description(Docs.Timeframe)] string timeframe = "upcoming",
        [Description(Docs.TripPageSize)] int pageSize = 25,
        [Description(Docs.PageNum)] int pageNum = 1,
        [Description(Docs.Traveler)] string traveler = "mine",
        CancellationToken ct = default)
        => _ops.ListTripsAsync(timeframe, pageSize, pageNum, traveler, ct);

    [McpServerTool(Name = "tripit_search_trips", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.SearchTrips)]
    public Task<string> SearchTrips(
        [Description(Docs.SearchText)] string text,
        [Description(Docs.IncludePast)] bool includePast = true,
        [Description(Docs.MaxResults)] int maxResults = 25,
        [Description(Docs.Traveler)] string traveler = "mine",
        CancellationToken ct = default)
        => _ops.SearchTripsAsync(text, includePast, maxResults, traveler, ct);

    [McpServerTool(Name = "tripit_get_trip", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.GetTrip)]
    public Task<string> GetTrip(
        [Description(Docs.TripUuidFromList)] string tripUuid,
        [Description(Docs.IncludeRaw)] bool includeRaw = false,
        [Description(Docs.IncludeWeather)] bool includeWeather = false,
        CancellationToken ct = default)
        => _ops.GetTripAsync(tripUuid, includeRaw, includeWeather, ct);

    [McpServerTool(Name = "tripit_get_upcoming_itinerary", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.GetUpcomingItinerary)]
    public Task<string> GetUpcomingItinerary(
        [Description(Docs.WithinDays)] int withinDays = 0,
        [Description(Docs.IncludeWeather)] bool includeWeather = false,
        [Description(Docs.Traveler)] string traveler = "mine",
        CancellationToken ct = default)
        => _ops.GetUpcomingItineraryAsync(withinDays, includeWeather, traveler, ct);

    // ── Travel objects ───────────────────────────────────────────────────────

    [McpServerTool(Name = "tripit_list_objects", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.ListObjects)]
    public Task<string> ListObjects(
        [Description(Docs.ListTripUuid)] string? tripUuid = null,
        [Description(Docs.UnfiledOnly)] bool unfiledOnly = false,
        [Description(Docs.TypeFilter)] string? type = null,
        [Description(Docs.ObjectPageSize)] int pageSize = 50,
        [Description(Docs.PageNum)] int pageNum = 1,
        [Description(Docs.IncludeRaw)] bool includeRaw = false,
        CancellationToken ct = default)
        => _ops.ListObjectsAsync(tripUuid, unfiledOnly, type, pageSize, pageNum, includeRaw, ct);

    [McpServerTool(Name = "tripit_get_object", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.GetObject)]
    public Task<string> GetObject(
        [Description(Docs.PlanType)] string type,
        [Description(Docs.ObjectUuid)] string uuid,
        CancellationToken ct = default)
        => _ops.GetObjectAsync(type, uuid, ct);

    // ── Account ──────────────────────────────────────────────────────────────

    [McpServerTool(Name = "tripit_get_profile", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.GetProfile)]
    public Task<string> GetProfile(CancellationToken ct = default) => _ops.GetProfileAsync(ct);

    [McpServerTool(Name = "tripit_get_traveler_profile", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.GetTravelerProfile)]
    public Task<string> GetTravelerProfile(
        [Description(Docs.RevealNumbers)] bool revealNumbers = false,
        CancellationToken ct = default)
        => _ops.GetTravelerProfileAsync(revealNumbers, ct);

    /// <summary>Masks sensitive number fields in place, keeping the last 4 characters.</summary>
    internal static void MaskSensitiveNumbers(JsonNode? node) => TripItOperations.MaskSensitiveNumbers(node);

    [McpServerTool(Name = "tripit_list_alerts", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.ListAlerts)]
    public Task<string> ListAlerts(CancellationToken ct = default) => _ops.ListAlertsAsync(ct);

    [McpServerTool(Name = "tripit_get_purchased_products", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.GetPurchasedProducts)]
    public Task<string> GetPurchasedProducts(CancellationToken ct = default) => _ops.GetPurchasedProductsAsync(ct);

    // ── Lookups and reference (read-only) ────────────────────────────────────

    [McpServerTool(Name = "tripit_lookup", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.Lookup)]
    public Task<string> Lookup(
        [Description(Docs.LookupKind)] string kind,
        [Description(Docs.LookupQuery)] string query,
        CancellationToken ct = default)
        => _ops.LookupAsync(kind, query, ct);

    [McpServerTool(Name = "tripit_lookup_flight", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.LookupFlight)]
    public Task<string> LookupFlight(
        [Description(Docs.AirlineCode)] string airlineCode,
        [Description(Docs.FlightNumber)] string flightNumber,
        [Description(Docs.FlightDate)] string date,
        CancellationToken ct = default)
        => _ops.LookupFlightAsync(airlineCode, flightNumber, date, ct);

    [McpServerTool(Name = "tripit_describe_plan_fields", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.DescribePlanFields)]
    public string DescribePlanFields([Description(Docs.PlanType)] string type)
        => TripItOperations.DescribePlanFields(type);

    [McpServerTool(Name = "tripit_find_misfiled_plans", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.FindMisfiledPlans)]
    public Task<string> FindMisfiledPlans(CancellationToken ct = default) => _ops.ListMisfiledPlansAsync(ct);

    // ── Diagnostics ──────────────────────────────────────────────────────────

    [McpServerTool(Name = "tripit_session_status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.SessionStatusStdio)]
    public Task<string> SessionStatus(CancellationToken ct = default) => _ops.SessionStatusAsync(client.SessionSource, ct);

    // ── Shaping helpers (kept for callers of the previous API) ───────────────

    internal static object Summarize(Trip t, string? me = null) => TripItOperations.Summarize(t, me);

    internal static object DescribeTrip(TripDetail detail, bool includeRaw, bool includeWeather, string? me = null)
        => TripItOperations.DescribeTrip(detail, includeRaw, includeWeather, me);
}
