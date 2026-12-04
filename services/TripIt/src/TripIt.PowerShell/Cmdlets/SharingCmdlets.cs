using System.Management.Automation;
using TripIt.Models;
using TripIt.Tools;

namespace TripIt.PowerShell;

/// <summary>
/// <para type="synopsis">Lists the people a trip is shared with, and their roles.</para>
/// </summary>
[Cmdlet(VerbsCommon.Get, "TripItParticipant")]
[OutputType(typeof(TripParticipant))]
public sealed class GetTripItParticipantCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true)]
    [Alias("Uuid")]
    public string TripUuid { get; set; } = "";

    protected override void ProcessRecord()
    {
        foreach (var p in RunSync(ct => Operations.ReadParticipantsAsync(TripUuid, ct)))
        {
            var pso = PSObject.AsPSObject(p);
            pso.Properties.Add(new PSNoteProperty("TripUuid", TripUuid));
            WriteObject(pso);
        }
    }
}

/// <summary>
/// <para type="synopsis">Shares a trip with people by email. TripIt emails each address an invitation.</para>
/// </summary>
[Cmdlet(VerbsCommon.Add, "TripItParticipant", SupportsShouldProcess = true, ConfirmImpact = ConfirmImpact.High)]
public sealed class AddTripItParticipantCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true)]
    [Alias("Uuid")]
    public string TripUuid { get; set; } = "";

    [Parameter(Mandatory = true, Position = 1)] public string[] Email { get; set; } = [];

    [Parameter] [ValidateSet("Viewer", "Editor", "Traveler")] public string Role { get; set; } = "Viewer";

    [Parameter] public string? Message { get; set; }

    protected override void ProcessRecord()
    {
        var emails = string.Join(", ", Email);
        // The preview checks every address and the role before anyone is emailed.
        var preview = RunSync(ct => Operations.PreviewAddParticipantsAsync(TripUuid, emails, Role, Message, ct));
        if (!ShouldProcessPreview(preview, "Email TripIt invitations")) return;
        RunSync(ct => Operations.AddParticipantsAsync(TripUuid, emails, Role, Message, ct));
    }
}

/// <summary>
/// <para type="synopsis">Changes a participant's role on a trip (Viewer, Editor or Traveler).</para>
/// </summary>
[Cmdlet(VerbsCommon.Set, "TripItParticipant", SupportsShouldProcess = true)]
public sealed class SetTripItParticipantCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true)] public string TripUuid { get; set; } = "";
    [Parameter(Mandatory = true, Position = 1, ValueFromPipelineByPropertyName = true)] public string ProfileRef { get; set; } = "";
    [Parameter(Mandatory = true)] [ValidateSet("Viewer", "Editor", "Traveler")] public string Role { get; set; } = "Viewer";

    protected override void ProcessRecord()
    {
        if (!ShouldProcess($"{ProfileRef} on {TripUuid}", $"Set role to {Role}")) return;
        RunSync(ct => Operations.ChangeParticipantRoleAsync(TripUuid, ProfileRef, Role, ct));
    }
}

/// <summary>
/// <para type="synopsis">Removes a participant from a trip.</para>
/// </summary>
[Cmdlet(VerbsCommon.Remove, "TripItParticipant", SupportsShouldProcess = true, ConfirmImpact = ConfirmImpact.High)]
public sealed class RemoveTripItParticipantCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true)] public string TripUuid { get; set; } = "";
    [Parameter(Mandatory = true, Position = 1, ValueFromPipelineByPropertyName = true)] public string ProfileRef { get; set; } = "";

    protected override void ProcessRecord()
    {
        // The preview refuses someone who is not on the trip, and the trip's owner.
        var preview = RunSync(ct => Operations.PreviewRemoveParticipantAsync(TripUuid, ProfileRef, ct));
        if (!ShouldProcessPreview(preview, "Remove TripIt participant")) return;
        RunSync(ct => Operations.RemoveParticipantAsync(TripUuid, ProfileRef, ct));
    }
}

/// <summary>
/// <para type="synopsis">Merges one trip into another; the source trip is deleted.</para>
/// <para type="description">Asks first, naming both trips (-Confirm:$false skips the question;
/// -WhatIf only describes). The source is read again just before the merge, and nothing is merged
/// if its name has changed since it was shown.</para>
/// </summary>
[Cmdlet(VerbsData.Merge, "TripItTrip", SupportsShouldProcess = true, ConfirmImpact = ConfirmImpact.High)]
[OutputType(typeof(TripDetail))]
public sealed class MergeTripItTripCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0)] public string SourceUuid { get; set; } = "";
    [Parameter(Mandatory = true, Position = 1)] public string DestinationUuid { get; set; } = "";

    protected override void ProcessRecord()
    {
        var source = RunSync(ct => Operations.ReadTripAsync(SourceUuid, ct));
        var into = RunSync(ct => Operations.ReadTripAsync(DestinationUuid, ct));
        if (!ShouldProcessPreview(TripItOperations.MergeTripsPreview(source, into), "Merge TripIt trips")) return;
        WriteObject(RunSync(ct => Operations.MergeTripsAsync(source, DestinationUuid, ct)));
    }
}
