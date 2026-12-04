using System.Management.Automation;

namespace TripIt.PowerShell;

/// <summary>
/// <para type="synopsis">Gets the GTM/analytics data layer payload.</para>
/// </summary>
[Cmdlet(VerbsCommon.Get, "TripItGtmData")]
[OutputType(typeof(TripIt.Models.GtmData))]
public sealed class GetTripItGtmDataCommand : TripItCmdletBase
{
    protected override void ProcessRecord()
    {
        var result = RunSync(Operations.ReadGtmDataAsync);
        WriteObject(result);
    }
}
