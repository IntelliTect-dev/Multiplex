using System.ComponentModel;
using System.Collections;
using System.Management.Automation;

namespace TripIt.PowerShell;

[Description(TripItDocs.RawCommand)]
[Cmdlet(VerbsLifecycle.Invoke, "TripItRaw")]
[OutputType(typeof(string))]
public sealed class InvokeTripItRawCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0, HelpMessage = TripItDocs.RawPathParameter)]
    [ValidateNotNullOrEmpty]
    public string Path { get; set; } = "";

    [Parameter]
    public Hashtable? Query { get; set; }

    protected override void ProcessRecord()
    {
        List<KeyValuePair<string, string?>>? q = null;
        if (Query is not null)
        {
            q = new List<KeyValuePair<string, string?>>();
            foreach (DictionaryEntry entry in Query)
            {
                q.Add(new KeyValuePair<string, string?>(
                    entry.Key.ToString() ?? "",
                    entry.Value?.ToString()));
            }
        }

        // RawGetAsync refuses a path without a leading '/' before any request.
        WriteObject(RunSync(ct => Operations.RawGetAsync(Path, q, ct)));
    }
}
