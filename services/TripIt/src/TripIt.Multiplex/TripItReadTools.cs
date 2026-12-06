using System.ComponentModel;
using ModelContextProtocol.Server;
using TripIt.Tools;
using Docs = TripIt.TripItDocs;

namespace Multiplex.Web.Services.TripIt;

/// <summary>
/// Read-only TripIt tools at <c>/tripit/mcp</c>, acting for the request's signed-in TripIt
/// account. Every tool declares readOnlyHint, destructiveHint, idempotentHint and
/// openWorldHint explicitly (ChatGPT asks before calling a tool without readOnlyHint).
/// The descriptions are <see cref="Docs"/>, shared with the stdio server and the PowerShell module.
/// </summary>
[McpServerToolType]
[McpEndpoint("tripit")]
public sealed class TripItReadTools(TripItToolContext tripIt)
{
    // ── Trips ────────────────────────────────────────────────────────────────

    [McpServerTool(Name = "tripit_list_trips", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.ListTrips)]
    public Task<string> ListTrips(
        [Description(Docs.Timeframe)] string timeframe = "upcoming",
        [Description(Docs.TripPageSize)] int pageSize = 25,
        [Description(Docs.PageNum)] int pageNum = 1,
        [Description(Docs.Traveler)] string traveler = "mine",
        CancellationToken ct = default)
        => tripIt.RunAsync("tripit_list_trips", ops => ops.ListTripsAsync(timeframe, pageSize, pageNum, traveler, ct), ct);

    [McpServerTool(Name = "tripit_search_trips", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.SearchTrips)]
    public Task<string> SearchTrips(
        [Description(Docs.SearchText)] string text,
        [Description(Docs.IncludePast)] bool includePast = true,
        [Description(Docs.MaxResults)] int maxResults = 25,
        [Description(Docs.Traveler)] string traveler = "mine",
        CancellationToken ct = default)
        => tripIt.RunAsync("tripit_search_trips", ops => ops.SearchTripsAsync(text, includePast, maxResults, traveler, ct), ct);

    [McpServerTool(Name = "tripit_get_trip", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.GetTrip)]
    public Task<string> GetTrip(
        [Description(Docs.TripUuidFromList)] string tripUuid,
        [Description(Docs.IncludeRaw)] bool includeRaw = false,
        [Description(Docs.IncludeWeather)] bool includeWeather = false,
        CancellationToken ct = default)
        => tripIt.RunAsync("tripit_get_trip", ops => ops.GetTripAsync(tripUuid, includeRaw, includeWeather, ct), ct);

    [McpServerTool(Name = "tripit_get_upcoming_itinerary", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.GetUpcomingItinerary)]
    public Task<string> GetUpcomingItinerary(
        [Description(Docs.WithinDays)] int withinDays = 0,
        [Description(Docs.IncludeWeather)] bool includeWeather = false,
        [Description(Docs.Traveler)] string traveler = "mine",
        CancellationToken ct = default)
        => tripIt.RunAsync("tripit_get_upcoming_itinerary",
            ops => ops.GetUpcomingItineraryAsync(withinDays, includeWeather, traveler, ct), ct);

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
        => tripIt.RunAsync("tripit_list_objects",
            ops => ops.ListObjectsAsync(tripUuid, unfiledOnly, type, pageSize, pageNum, includeRaw, ct), ct);

    [McpServerTool(Name = "tripit_get_object", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.GetObject)]
    public Task<string> GetObject(
        [Description(Docs.PlanType)] string type,
        [Description(Docs.ObjectUuid)] string uuid,
        CancellationToken ct = default)
        => tripIt.RunAsync("tripit_get_object", ops => ops.GetObjectAsync(type, uuid, ct), ct);

    // ── Account ──────────────────────────────────────────────────────────────

    [McpServerTool(Name = "tripit_get_profile", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.GetProfile)]
    public Task<string> GetProfile(CancellationToken ct = default)
        => tripIt.RunAsync("tripit_get_profile", ops => ops.GetProfileAsync(ct), ct);

    [McpServerTool(Name = "tripit_get_traveler_profile", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.GetTravelerProfile)]
    public Task<string> GetTravelerProfile(
        [Description(Docs.RevealNumbers)] bool revealNumbers = false,
        CancellationToken ct = default)
        => tripIt.RunAsync("tripit_get_traveler_profile", ops => ops.GetTravelerProfileAsync(revealNumbers, ct), ct);

    [McpServerTool(Name = "tripit_list_alerts", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.ListAlerts)]
    public Task<string> ListAlerts(CancellationToken ct = default)
        => tripIt.RunAsync("tripit_list_alerts", ops => ops.ListAlertsAsync(ct), ct);

    [McpServerTool(Name = "tripit_get_purchased_products", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.GetPurchasedProducts)]
    public Task<string> GetPurchasedProducts(CancellationToken ct = default)
        => tripIt.RunAsync("tripit_get_purchased_products", ops => ops.GetPurchasedProductsAsync(ct), ct);

    // ── Lookups and reference ────────────────────────────────────────────────

    [McpServerTool(Name = "tripit_lookup", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.Lookup)]
    public Task<string> Lookup(
        [Description(Docs.LookupKind)] string kind,
        [Description(Docs.LookupQuery)] string query,
        CancellationToken ct = default)
        => tripIt.RunAsync("tripit_lookup", ops => ops.LookupAsync(kind, query, ct), ct);

    [McpServerTool(Name = "tripit_lookup_flight", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.LookupFlight)]
    public Task<string> LookupFlight(
        [Description(Docs.AirlineCode)] string airlineCode,
        [Description(Docs.FlightNumber)] string flightNumber,
        [Description(Docs.FlightDate)] string date,
        CancellationToken ct = default)
        => tripIt.RunAsync("tripit_lookup_flight", ops => ops.LookupFlightAsync(airlineCode, flightNumber, date, ct), ct);

    [McpServerTool(Name = "tripit_describe_plan_fields", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.DescribePlanFields)]
    public string DescribePlanFields([Description(Docs.PlanType)] string type)
    {
        try
        {
            return TripItOperations.DescribePlanFields(type);
        }
        catch (ArgumentException ex)
        {
            throw new ModelContextProtocol.McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "tripit_find_misfiled_plans", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.FindMisfiledPlans)]
    public Task<string> FindMisfiledPlans(CancellationToken ct = default)
        => tripIt.RunAsync("tripit_find_misfiled_plans", ops => ops.ListMisfiledPlansAsync(ct), ct);

    // ── Diagnostics ──────────────────────────────────────────────────────────

    [McpServerTool(Name = "tripit_session_status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.SessionStatus)]
    public Task<string> SessionStatus(CancellationToken ct = default)
        => tripIt.RunAsync("tripit_session_status",
            ops => ops.SessionStatusAsync($"Multiplex session store (account {tripIt.AccountId})", ct), ct);
}
