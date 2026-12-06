using System.ComponentModel;
using System.Management.Automation;
using TripIt.Models;

namespace TripIt.PowerShell;

[Description(TripItDocs.ProAlertCommand)]
[Cmdlet(VerbsCommon.Get, "TripItProAlert")]
[OutputType(typeof(ProAlert))]
public sealed class GetTripItProAlertCommand : TripItCmdletBase
{
    protected override void ProcessRecord()
    {
        WriteObject(RunSync(Operations.ReadProAlertsAsync), enumerateCollection: true);
    }
}
