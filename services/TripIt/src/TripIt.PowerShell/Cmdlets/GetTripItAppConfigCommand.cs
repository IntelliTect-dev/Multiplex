using System.ComponentModel;
using System.Management.Automation;

namespace TripIt.PowerShell;

[Description(TripItDocs.AppConfigCommand)]
[Cmdlet(VerbsCommon.Get, "TripItAppConfig")]
[OutputType(typeof(TripIt.Models.AppConfig))]
public sealed class GetTripItAppConfigCommand : TripItCmdletBase
{
    protected override void ProcessRecord()
    {
        var result = RunSync(Operations.ReadAppConfigAsync);
        WriteObject(result);
    }
}
