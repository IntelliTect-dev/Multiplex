using System.ComponentModel;
using System.Management.Automation;

namespace TripIt.PowerShell;

[Description(TripItDocs.ProfileCommand)]
[Cmdlet(VerbsCommon.Get, "TripItProfile")]
[OutputType(typeof(TripIt.Models.Profile))]
public sealed class GetTripItProfileCommand : TripItCmdletBase
{
    protected override void ProcessRecord()
    {
        var profile = RunSync(Operations.ReadProfileAsync);
        WriteObject(profile);
    }
}
