using System.ComponentModel;
using System.Management.Automation;
using TripIt.Models;

namespace TripIt.PowerShell;

[Description(TripItDocs.GetTripCommand)]
[Cmdlet(VerbsCommon.Get, "TripItTrip", DefaultParameterSetName = ListSet)]
[OutputType(typeof(Trip), ParameterSetName = [ListSet])]
[OutputType(typeof(TripDetail), ParameterSetName = [UuidSet])]
public sealed class GetTripItTripCommand : TripItCmdletBase
{
    private const string ListSet = "List";
    private const string UuidSet = "Uuid";

    [Parameter(ParameterSetName = UuidSet, Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true, HelpMessage = TripItDocs.TripUuid)]
    [ValidateNotNullOrEmpty]
    public string? Uuid { get; set; }

    [Parameter(ParameterSetName = ListSet)] public SwitchParameter Past { get; set; }
    [Parameter(ParameterSetName = ListSet)] public SwitchParameter All { get; set; }
    [Parameter(ParameterSetName = ListSet)] public int? PageSize { get; set; }
    [Parameter(ParameterSetName = ListSet)] public int? PageNum { get; set; }
    [Parameter(ParameterSetName = ListSet)] public string? TripPermissionFilter { get; set; }
    /// <summary>All (default), Mine (trips I travel on) or Others (trips I'm on but not travelling).</summary>
    [Parameter(ParameterSetName = ListSet)]
    [ValidateSet("All", "Mine", "Others")]
    public string Traveler { get; set; } = "Mine";
    [Parameter(ParameterSetName = ListSet)] public string? ExcludeTypes { get; set; }
    [Parameter(ParameterSetName = ListSet)] public SwitchParameter SortByDate { get; set; }

    protected override void ProcessRecord()
    {
        if (ParameterSetName == UuidSet)
        {
            WriteObject(RunSync(ct => Operations.ReadTripAsync(Uuid!, ct)));
            return;
        }

        var trips = All.IsPresent
            ? RunSync(ct => Operations.ReadAllTripsAsync(Past.IsPresent, PageSize ?? 500, Traveler, ct))
            : RunSync(ct => Operations.ReadTripPageAsync(Past.IsPresent, PageSize, PageNum, TripPermissionFilter,
                Traveler, ExcludeTypes, SortByDate.IsPresent, ct));
        WriteObject(trips, enumerateCollection: true);
    }
}
