using System.ComponentModel;
using System.Management.Automation;
using TripIt.Models;
using TripIt.Tools;

namespace TripIt.PowerShell;

[Description(TripItDocs.GetParticipantCommand)]
[Cmdlet(VerbsCommon.Get, "TripItParticipant")]
[OutputType(typeof(TripParticipant))]
public sealed class GetTripItParticipantCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true, HelpMessage = TripItDocs.TripUuid)]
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

[Description(TripItDocs.AddParticipantCommand)]
[Cmdlet(VerbsCommon.Add, "TripItParticipant", SupportsShouldProcess = true, ConfirmImpact = ConfirmImpact.High)]
public sealed class AddTripItParticipantCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true, HelpMessage = TripItDocs.TripUuid)]
    [Alias("Uuid")]
    public string TripUuid { get; set; } = "";

    [Parameter(Mandatory = true, Position = 1, HelpMessage = TripItDocs.ParticipantEmailParameter)] public string[] Email { get; set; } = [];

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

[Description(TripItDocs.SetParticipantCommand)]
[Cmdlet(VerbsCommon.Set, "TripItParticipant", SupportsShouldProcess = true)]
public sealed class SetTripItParticipantCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true, HelpMessage = TripItDocs.TripUuid)] public string TripUuid { get; set; } = "";
    [Parameter(Mandatory = true, Position = 1, ValueFromPipelineByPropertyName = true, HelpMessage = TripItDocs.ProfileRefParameter)] public string ProfileRef { get; set; } = "";
    [Parameter(Mandatory = true, HelpMessage = TripItDocs.NewParticipantRole)] [ValidateSet("Viewer", "Editor", "Traveler")] public string Role { get; set; } = "Viewer";

    protected override void ProcessRecord()
    {
        if (!ShouldProcess($"{ProfileRef} on {TripUuid}", $"Set role to {Role}")) return;
        RunSync(ct => Operations.ChangeParticipantRoleAsync(TripUuid, ProfileRef, Role, ct));
    }
}

[Description(TripItDocs.RemoveParticipantCommand)]
[Cmdlet(VerbsCommon.Remove, "TripItParticipant", SupportsShouldProcess = true, ConfirmImpact = ConfirmImpact.High)]
public sealed class RemoveTripItParticipantCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true, HelpMessage = TripItDocs.TripUuid)] public string TripUuid { get; set; } = "";
    [Parameter(Mandatory = true, Position = 1, ValueFromPipelineByPropertyName = true, HelpMessage = TripItDocs.ProfileRefParameter)] public string ProfileRef { get; set; } = "";

    protected override void ProcessRecord()
    {
        // The preview refuses someone who is not on the trip, and the trip's owner.
        var preview = RunSync(ct => Operations.PreviewRemoveParticipantAsync(TripUuid, ProfileRef, ct));
        if (!ShouldProcessPreview(preview, "Remove TripIt participant")) return;
        RunSync(ct => Operations.RemoveParticipantAsync(TripUuid, ProfileRef, ct));
    }
}

[Description(TripItDocs.MergeTripCommand)]
[Cmdlet(VerbsData.Merge, "TripItTrip", SupportsShouldProcess = true, ConfirmImpact = ConfirmImpact.High)]
[OutputType(typeof(TripDetail))]
public sealed class MergeTripItTripCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0, HelpMessage = TripItDocs.MergeSourceParameter)] public string SourceUuid { get; set; } = "";
    [Parameter(Mandatory = true, Position = 1, HelpMessage = TripItDocs.MergeDestinationParameter)] public string DestinationUuid { get; set; } = "";

    protected override void ProcessRecord()
    {
        var source = RunSync(ct => Operations.ReadTripAsync(SourceUuid, ct));
        var into = RunSync(ct => Operations.ReadTripAsync(DestinationUuid, ct));
        if (!ShouldProcessPreview(TripItOperations.MergeTripsPreview(source, into), "Merge TripIt trips")) return;
        WriteObject(RunSync(ct => Operations.MergeTripsAsync(source, DestinationUuid, ct)));
    }
}
