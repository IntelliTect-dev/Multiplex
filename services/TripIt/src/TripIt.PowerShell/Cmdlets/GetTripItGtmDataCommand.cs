using System.ComponentModel;
using System.Management.Automation;

namespace TripIt.PowerShell;

[Description(TripItDocs.GtmDataCommand)]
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
