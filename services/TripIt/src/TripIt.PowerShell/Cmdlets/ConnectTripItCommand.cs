using System.ComponentModel;
using System.Management.Automation;
using TripIt.Auth;

namespace TripIt.PowerShell;

[Description(TripItDocs.ConnectCommand)]
[Cmdlet(VerbsCommunications.Connect, "TripIt", SupportsShouldProcess = true)]
public sealed class ConnectTripItCommand : TripItCmdletBase
{
    [Parameter]
    [ValidateNotNullOrEmpty]
    public string? ExtractScriptPath { get; set; }

    protected override void ProcessRecord()
    {
        if (!ShouldProcess("TripIt session", "Connect"))
        {
            return;
        }

        var store = ResolveStore() ?? new UserSecretsSessionStore();
        WriteVerbose("Launching browser-based sign-in.");
        var creds = RunSync(ct => new TripItAuthenticator().BrowserLoginAsync(ExtractScriptPath, ct));

        store.Save(creds);
        WriteObject(new
        {
            Stored = store.Description,
            HasCsrf = !string.IsNullOrEmpty(creds.CsrfToken),
        });
    }
}
