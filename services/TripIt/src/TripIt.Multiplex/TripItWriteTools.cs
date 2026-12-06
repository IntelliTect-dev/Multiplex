using System.ComponentModel;
using ModelContextProtocol.Server;
using Docs = TripIt.TripItDocs;

namespace Multiplex.Web.Services.TripIt;

/// <summary>
/// TripIt tools that change data, at <c>/tripit/mcp</c>, for the request's signed-in account.
/// Payloads follow the TripIt web app's own serializers: field names are TripIt's
/// (<c>supplier_conf_num</c>, <c>StartDateTime</c>, …), dates are <c>yyyy-MM-dd</c> only and
/// times <c>HH:mm</c>, local to the place.
/// </summary>
/// <remarks>
/// Deletes, merges, participant removal and invitations (which email people) take a confirm
/// step: called without <c>confirm_token</c> they change nothing and return a preview plus a
/// token; called again with the same arguments and that token, they act. See
/// <see cref="ConfirmTokens"/>. <c>tripit_raw_get</c> is deliberately not served here.
/// </remarks>
[McpServerToolType]
[McpEndpoint("tripit")]
public sealed class TripItWriteTools(TripItToolContext tripIt)
{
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
        => tripIt.RunAsync("tripit_create_trip", ops => ops.CreateTripAsync(destination, startDate, endDate, name,
            description, shareWithInnerCircle, purpose, iAmTraveling, ct), ct);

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
        => tripIt.RunAsync("tripit_update_trip", ops => ops.UpdateTripAsync(tripUuid, name, destination, startDate,
            endDate, description, shareWithInnerCircle, purpose, iAmTraveling, ct), ct);

    [McpServerTool(Name = "tripit_delete_trip", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(Docs.DeleteTrip)]
    public Task<string> DeleteTrip(
        [Description(Docs.TripUuid)] string tripUuid,
        [Description(Docs.ConfirmName)] string confirmName,
        [Description(Docs.ConfirmToken)] string? confirm_token = null,
        CancellationToken ct = default)
        => tripIt.RunConfirmedAsync("tripit_delete_trip", confirm_token,
            Args(("tripUuid", tripUuid), ("confirmName", confirmName)),
            ops => ops.PreviewDeleteTripAsync(tripUuid, confirmName, ct),
            ops => ops.DeleteTripAsync(tripUuid, confirmName, ct), ct);

    [McpServerTool(Name = "tripit_merge_trips", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(Docs.MergeTrips)]
    public Task<string> MergeTrips(
        [Description(Docs.SourceTripUuid)] string sourceTripUuid,
        [Description(Docs.DestinationTripUuid)] string destinationTripUuid,
        [Description(Docs.ConfirmSourceName)] string confirmSourceName,
        [Description(Docs.ConfirmToken)] string? confirm_token = null,
        CancellationToken ct = default)
        => tripIt.RunConfirmedAsync("tripit_merge_trips", confirm_token,
            Args(("sourceTripUuid", sourceTripUuid), ("destinationTripUuid", destinationTripUuid),
                ("confirmSourceName", confirmSourceName)),
            ops => ops.PreviewMergeTripsAsync(sourceTripUuid, destinationTripUuid, confirmSourceName, ct),
            ops => ops.MergeTripsAsync(sourceTripUuid, destinationTripUuid, confirmSourceName, ct), ct);

    // ── Participants ─────────────────────────────────────────────────────────

    [McpServerTool(Name = "tripit_add_participants", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description(Docs.AddParticipants)]
    public Task<string> AddParticipants(
        [Description(Docs.TripUuid)] string tripUuid,
        [Description(Docs.Emails)] string emails,
        [Description(Docs.ParticipantRole)] string role = "viewer",
        [Description(Docs.InvitationMessage)] string? message = null,
        [Description(Docs.ConfirmToken)] string? confirm_token = null,
        CancellationToken ct = default)
        => tripIt.RunConfirmedAsync("tripit_add_participants", confirm_token,
            Args(("tripUuid", tripUuid), ("emails", emails), ("role", role), ("message", message)),
            ops => ops.PreviewAddParticipantsAsync(tripUuid, emails, role, message, ct),
            ops => ops.AddParticipantsAsync(tripUuid, emails, role, message, ct), ct);

    [McpServerTool(Name = "tripit_change_participant_role", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.ChangeParticipantRole)]
    public Task<string> ChangeParticipantRole(
        [Description(Docs.TripUuid)] string tripUuid,
        [Description(Docs.ProfileRef)] string profileRef,
        [Description(Docs.NewParticipantRole)] string role,
        CancellationToken ct = default)
        => tripIt.RunAsync("tripit_change_participant_role", ops => ops.ChangeParticipantRoleAsync(tripUuid, profileRef, role, ct), ct);

    [McpServerTool(Name = "tripit_remove_participant", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(Docs.RemoveParticipant)]
    public Task<string> RemoveParticipant(
        [Description(Docs.TripUuid)] string tripUuid,
        [Description(Docs.ProfileRef)] string profileRef,
        [Description(Docs.ConfirmToken)] string? confirm_token = null,
        CancellationToken ct = default)
        => tripIt.RunConfirmedAsync("tripit_remove_participant", confirm_token,
            Args(("tripUuid", tripUuid), ("profileRef", profileRef)),
            ops => ops.PreviewRemoveParticipantAsync(tripUuid, profileRef, ct),
            ops => ops.RemoveParticipantAsync(tripUuid, profileRef, ct), ct);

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
        => tripIt.RunAsync("tripit_add_flight", ops => ops.AddFlightAsync(legsJson, tripUuid, confirmation, bookingSite,
            totalCost, travelersJson, notes, ct), ct);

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
        => tripIt.RunAsync("tripit_add_lodging", ops => ops.AddLodgingAsync(name, checkInDate, checkOutDate, tripUuid,
            checkInTime, checkOutTime, address, confirmation, phone, roomType, guests, totalCost, notes, ct), ct);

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
        => tripIt.RunAsync("tripit_add_note", ops => ops.AddNoteAsync(tripUuid, title, text, date, time, address, url, ct), ct);

    // ── Generic plan CRUD ────────────────────────────────────────────────────

    [McpServerTool(Name = "tripit_add_plan", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description(Docs.AddPlan)]
    public Task<string> AddPlan(
        [Description(Docs.PlanType)] string type,
        [Description(Docs.FieldsJson)] string fieldsJson,
        [Description(Docs.FileInTrip)] string? tripUuid = null,
        CancellationToken ct = default)
        => tripIt.RunAsync("tripit_add_plan", ops => ops.AddPlanAsync(type, fieldsJson, tripUuid, ct), ct);

    [McpServerTool(Name = "tripit_update_plan", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.UpdatePlan)]
    public Task<string> UpdatePlan(
        [Description(Docs.PlanType)] string type,
        [Description(Docs.ObjectUuid)] string uuid,
        [Description(Docs.ChangesJson)] string changesJson,
        [Description(Docs.SegmentUuidToChange)] string? segmentUuid = null,
        CancellationToken ct = default)
        => tripIt.RunAsync("tripit_update_plan", ops => ops.UpdatePlanAsync(type, uuid, changesJson, segmentUuid, ct), ct);

    [McpServerTool(Name = "tripit_delete_plan", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(Docs.DeletePlan)]
    public Task<string> DeletePlan(
        [Description(Docs.PlanType)] string type,
        [Description(Docs.ObjectUuid)] string uuid,
        [Description(Docs.ConfirmToken)] string? confirm_token = null,
        CancellationToken ct = default)
        => tripIt.RunConfirmedAsync("tripit_delete_plan", confirm_token,
            Args(("type", type), ("uuid", uuid)),
            ops => ops.PreviewDeletePlanAsync(type, uuid, ct),
            ops => ops.DeletePlanAsync(type, uuid, ct), ct);

    [McpServerTool(Name = "tripit_delete_segment", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(Docs.DeleteSegment)]
    public Task<string> DeleteSegment(
        [Description(Docs.SegmentUuid)] string segmentUuid,
        [Description(Docs.SegmentPlanType)] string type,
        [Description(Docs.SegmentObjectUuid)] string objectUuid,
        [Description(Docs.ConfirmToken)] string? confirm_token = null,
        CancellationToken ct = default)
        => tripIt.RunConfirmedAsync("tripit_delete_segment", confirm_token,
            Args(("segmentUuid", segmentUuid), ("type", type), ("objectUuid", objectUuid)),
            ops => ops.PreviewDeleteSegmentAsync(segmentUuid, type, objectUuid, ct),
            ops => ops.DeleteSegmentAsync(segmentUuid, type, objectUuid, ct), ct);

    [McpServerTool(Name = "tripit_move_plan", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.MovePlan)]
    public Task<string> MovePlan(
        [Description(Docs.PlanType)] string type,
        [Description(Docs.ObjectUuid)] string uuid,
        [Description(Docs.MoveToTrip)] string? tripUuid = null,
        CancellationToken ct = default)
        => tripIt.RunAsync("tripit_move_plan", ops => ops.MovePlanAsync(type, uuid, tripUuid, ct), ct);

    [McpServerTool(Name = "tripit_move_misfiled_plans", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.MoveMisfiledPlans)]
    public Task<string> MoveMisfiledPlans(CancellationToken ct = default)
        => tripIt.RunAsync("tripit_move_misfiled_plans", ops => ops.MoveMisfiledPlansAsync(ct), ct);

    /// <summary>The bound arguments of a confirm-step tool, after defaults, without the token.</summary>
    private static Dictionary<string, string?> Args(params (string Name, string? Value)[] arguments)
        => arguments.ToDictionary(a => a.Name, a => a.Value, StringComparer.Ordinal);

}
