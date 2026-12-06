using System.ComponentModel;
using ModelContextProtocol.Server;
using Docs = TripIt.TripItDocs;
using TripIt;
using TripIt.Tools;

namespace TripItMcp;

/// <summary>
/// MCP tools that change TripIt data. Registered unless <c>TRIPIT_MCP_READONLY=1</c>.
///
/// Payloads follow the TripIt web app's own serializers (see <see cref="PlanSchema"/>):
/// field names are TripIt's (<c>supplier_conf_num</c>, <c>StartDateTime</c>, …), dates are
/// <c>yyyy-MM-dd</c> and times <c>HH:mm</c>, local to the place. Time zones are optional —
/// TripIt infers them from airports and addresses. The behaviour lives in
/// <see cref="TripItOperations"/>, shared with the Multiplex-hosted server.
/// </summary>
[McpServerToolType]
public sealed class TripItWriteTools(TripItClient client)
{
    private readonly TripItOperations _ops = new(client);

    // ── Trips ────────────────────────────────────────────────────────────────

    [McpServerTool(Name = "tripit_create_trip", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description(Docs.CreateTrip)]
    public Task<string> CreateTrip(
        [Description(Docs.Destination)] string destination,
        [Description(Docs.StartDate)] string startDate,
        [Description(Docs.EndDate)] string endDate,
        [Description(Docs.TripName)] string? name = null,
        [Description(Docs.TripDescription)] string? description = null,
        [Description(Docs.ShareWithInnerCircle)]
        bool shareWithInnerCircle = false,
        [Description(Docs.Purpose)] string purpose = "leisure",
        [Description(Docs.IAmTraveling)]
        bool iAmTraveling = true,
        CancellationToken ct = default)
        => _ops.CreateTripAsync(destination, startDate, endDate, name, description, shareWithInnerCircle, purpose,
            iAmTraveling, ct);

    [McpServerTool(Name = "tripit_update_trip", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.UpdateTrip)]
    public Task<string> UpdateTrip(
        [Description(Docs.TripUuid)] string tripUuid,
        [Description(Docs.NewName)] string? name = null,
        [Description(Docs.NewDestination)] string? destination = null,
        [Description(Docs.NewStartDate)] string? startDate = null,
        [Description(Docs.NewEndDate)] string? endDate = null,
        [Description(Docs.NewDescription)] string? description = null,
        [Description(Docs.NewShareWithInnerCircle)] bool? shareWithInnerCircle = null,
        [Description(Docs.NewPurpose)] string? purpose = null,
        [Description(Docs.NewIAmTraveling)] bool? iAmTraveling = null,
        CancellationToken ct = default)
        => _ops.UpdateTripAsync(tripUuid, name, destination, startDate, endDate, description, shareWithInnerCircle,
            purpose, iAmTraveling, ct);

    [McpServerTool(Name = "tripit_delete_trip", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(Docs.DeleteTripStdio)]
    public Task<string> DeleteTrip(
        [Description(Docs.TripUuid)] string tripUuid,
        [Description(Docs.ConfirmName)] string confirmName,
        CancellationToken ct = default)
        => _ops.DeleteTripAsync(tripUuid, confirmName, ct);

    [McpServerTool(Name = "tripit_merge_trips", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(Docs.MergeTripsStdio)]
    public Task<string> MergeTrips(
        [Description(Docs.SourceTripUuid)] string sourceTripUuid,
        [Description(Docs.DestinationTripUuid)] string destinationTripUuid,
        [Description(Docs.ConfirmSourceName)] string confirmSourceName,
        CancellationToken ct = default)
        => _ops.MergeTripsAsync(sourceTripUuid, destinationTripUuid, confirmSourceName, ct);

    // ── Participants ─────────────────────────────────────────────────────────

    [McpServerTool(Name = "tripit_add_participants", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description(Docs.AddParticipantsStdio)]
    public Task<string> AddParticipants(
        [Description(Docs.TripUuid)] string tripUuid,
        [Description(Docs.Emails)] string emails,
        [Description(Docs.ParticipantRole)] string role = "viewer",
        [Description(Docs.InvitationMessage)] string? message = null,
        CancellationToken ct = default)
        => _ops.AddParticipantsAsync(tripUuid, emails, role, message, ct);

    [McpServerTool(Name = "tripit_change_participant_role", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.ChangeParticipantRole)]
    public Task<string> ChangeParticipantRole(
        [Description(Docs.TripUuid)] string tripUuid,
        [Description(Docs.ProfileRef)] string profileRef,
        [Description(Docs.NewParticipantRole)] string role,
        CancellationToken ct = default)
        => _ops.ChangeParticipantRoleAsync(tripUuid, profileRef, role, ct);

    [McpServerTool(Name = "tripit_remove_participant", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(Docs.RemoveParticipantStdio)]
    public Task<string> RemoveParticipant(
        [Description(Docs.TripUuid)] string tripUuid,
        [Description(Docs.ProfileRef)] string profileRef,
        CancellationToken ct = default)
        => _ops.RemoveParticipantAsync(tripUuid, profileRef, ct);

    // ── Typed conveniences for the common plans ─────────────────────────────

    [McpServerTool(Name = "tripit_add_flight", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description(Docs.AddFlight)]
    public Task<string> AddFlight(
        [Description(Docs.LegsJson)]
        string legsJson,
        [Description(Docs.FileInTrip)] string? tripUuid = null,
        [Description(Docs.FlightConfirmation)] string? confirmation = null,
        [Description(Docs.BookingSite)] string? bookingSite = null,
        [Description(Docs.FlightCost)] string? totalCost = null,
        [Description(Docs.TravelersJson)]
        string? travelersJson = null,
        [Description(Docs.Notes)] string? notes = null,
        CancellationToken ct = default)
        => _ops.AddFlightAsync(legsJson, tripUuid, confirmation, bookingSite, totalCost, travelersJson, notes, ct);

    [McpServerTool(Name = "tripit_add_lodging", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description(Docs.AddLodging)]
    public Task<string> AddLodging(
        [Description(Docs.LodgingName)] string name,
        [Description(Docs.CheckInDate)] string checkInDate,
        [Description(Docs.CheckOutDate)] string checkOutDate,
        [Description(Docs.FileInTrip)] string? tripUuid = null,
        [Description(Docs.CheckInTime)] string? checkInTime = null,
        [Description(Docs.CheckOutTime)] string? checkOutTime = null,
        [Description(Docs.StreetAddress)] string? address = null,
        [Description(Docs.Confirmation)] string? confirmation = null,
        [Description(Docs.Phone)] string? phone = null,
        [Description(Docs.RoomType)] string? roomType = null,
        [Description(Docs.Guests)] int? guests = null,
        [Description(Docs.LodgingCost)] string? totalCost = null,
        [Description(Docs.Notes)] string? notes = null,
        CancellationToken ct = default)
        => _ops.AddLodgingAsync(name, checkInDate, checkOutDate, tripUuid, checkInTime, checkOutTime, address,
            confirmation, phone, roomType, guests, totalCost, notes, ct);

    [McpServerTool(Name = "tripit_add_note", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description(Docs.AddNote)]
    public Task<string> AddNote(
        [Description(Docs.NoteTripUuid)] string tripUuid,
        [Description(Docs.NoteTitle)] string title,
        [Description(Docs.NoteText)] string? text = null,
        [Description(Docs.NoteDate)] string? date = null,
        [Description(Docs.NoteTime)] string? time = null,
        [Description(Docs.NoteAddress)] string? address = null,
        [Description(Docs.NoteUrl)] string? url = null,
        CancellationToken ct = default)
        => _ops.AddNoteAsync(tripUuid, title, text, date, time, address, url, ct);

    // ── Generic plan CRUD ────────────────────────────────────────────────────

    [McpServerTool(Name = "tripit_add_plan", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description(Docs.AddPlan)]
    public Task<string> AddPlan(
        [Description(Docs.PlanType)] string type,
        [Description(Docs.FieldsJson)] string fieldsJson,
        [Description(Docs.FileInTrip)] string? tripUuid = null,
        CancellationToken ct = default)
        => _ops.AddPlanAsync(type, fieldsJson, tripUuid, ct);

    [McpServerTool(Name = "tripit_update_plan", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.UpdatePlan)]
    public Task<string> UpdatePlan(
        [Description(Docs.PlanType)] string type,
        [Description(Docs.ObjectUuid)] string uuid,
        [Description(Docs.ChangesJson)] string changesJson,
        [Description(Docs.SegmentUuidToChange)] string? segmentUuid = null,
        CancellationToken ct = default)
        => _ops.UpdatePlanAsync(type, uuid, changesJson, segmentUuid, ct);

    [McpServerTool(Name = "tripit_delete_plan", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(Docs.DeletePlanStdio)]
    public Task<string> DeletePlan(
        [Description(Docs.PlanType)] string type,
        [Description(Docs.ObjectUuid)] string uuid,
        CancellationToken ct = default)
        => _ops.DeletePlanAsync(type, uuid, ct);

    [McpServerTool(Name = "tripit_delete_segment", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(Docs.DeleteSegmentStdio)]
    public Task<string> DeleteSegment(
        [Description(Docs.SegmentUuid)] string segmentUuid,
        CancellationToken ct = default)
        => _ops.DeleteSegmentAsync(segmentUuid, ct);

    [McpServerTool(Name = "tripit_move_plan", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.MovePlan)]
    public Task<string> MovePlan(
        [Description(Docs.PlanType)] string type,
        [Description(Docs.ObjectUuid)] string uuid,
        [Description(Docs.MoveToTrip)] string? tripUuid = null,
        CancellationToken ct = default)
        => _ops.MovePlanAsync(type, uuid, tripUuid, ct);

    [McpServerTool(Name = "tripit_move_misfiled_plans", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.MoveMisfiledPlans)]
    public Task<string> MoveMisfiledPlans(CancellationToken ct = default) => _ops.MoveMisfiledPlansAsync(ct);
}
