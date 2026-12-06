using System.ComponentModel;
using System.Management.Automation;
using System.Text.Json;
using TripIt.Json;
using TripIt.Models;

namespace TripIt.PowerShell;

[Description(TripItDocs.GetItineraryCommand)]
[Cmdlet(VerbsCommon.Get, "TripItItinerary")]
[OutputType(typeof(ItineraryItem))]
public sealed class GetTripItItineraryCommand : TripItCmdletBase
{
    [Parameter(Position = 0, ValueFromPipelineByPropertyName = true)]
    [Alias("Uuid")]
    public string? TripUuid { get; set; }

    [Parameter] public SwitchParameter IncludeWeather { get; set; }

    [Parameter] [ValidateSet("All", "Mine", "Others")] public string Traveler { get; set; } = "Mine";

    protected override void ProcessRecord()
    {
        var details = RunSync(ct => Operations.ReadItinerariesAsync(TripUuid, Traveler, ct));
        foreach (var detail in details)
        {
            foreach (var item in ItineraryBuilder.Build(detail.Objects, IncludeWeather.IsPresent))
            {
                var pso = PSObject.AsPSObject(item);
                pso.Properties.Add(new PSNoteProperty("TripName", detail.Trip.DisplayName));
                pso.Properties.Add(new PSNoteProperty("TripUuid", detail.Trip.Uuid));
                WriteObject(pso);
            }
        }
    }
}

[Description(TripItDocs.GetObjectCommand)]
[Cmdlet(VerbsCommon.Get, "TripItObject", DefaultParameterSetName = ByUuidSet)]
[OutputType(typeof(PSObject))]
public sealed class GetTripItObjectCommand : TripItCmdletBase
{
    private const string ByUuidSet = "ByUuid";
    private const string ByTripSet = "ByTrip";
    private const string UnfiledSet = "Unfiled";

    [Parameter(ParameterSetName = ByUuidSet, Mandatory = true, Position = 0, HelpMessage = TripItDocs.PlanType)]
    [Parameter(ParameterSetName = ByTripSet)]
    [Parameter(ParameterSetName = UnfiledSet)]
    [ArgumentCompleter(typeof(ObjectTypeCompleter))]
    public string? Type { get; set; }

    [Parameter(ParameterSetName = ByUuidSet, Mandatory = true, Position = 1, ValueFromPipelineByPropertyName = true, HelpMessage = TripItDocs.ObjectUuid)]
    [Alias("ObjectUuid")]
    public string? Uuid { get; set; }

    [Parameter(ParameterSetName = ByTripSet, Mandatory = true, ValueFromPipelineByPropertyName = true, HelpMessage = TripItDocs.TripUuid)]
    public string? TripUuid { get; set; }

    [Parameter(ParameterSetName = UnfiledSet, Mandatory = true, HelpMessage = TripItDocs.UnfiledParameter)]
    public SwitchParameter Unfiled { get; set; }

    [Parameter(ParameterSetName = ByTripSet)]
    [Parameter(ParameterSetName = UnfiledSet)]
    public int PageSize { get; set; } = 100;

    [Parameter(ParameterSetName = ByTripSet)]
    [Parameter(ParameterSetName = UnfiledSet)]
    public int PageNum { get; set; } = 1;

    protected override void ProcessRecord()
    {
        TripItObjectType? filter = Type is null ? null : TripItObjectTypes.Parse(Type);

        if (ParameterSetName == ByUuidSet)
        {
            var obj = RunSync(ct => Operations.ReadObjectAsync(filter!.Value, Uuid!, ct));
            WriteObject(PSJson.ToPSObject(this, filter!.Value, obj));
            return;
        }

        var list = RunSync(ct => Operations.ReadObjectsAsync(
            ParameterSetName == ByTripSet ? TripUuid : null, Unfiled.IsPresent, filter, PageSize, PageNum, ct));
        foreach (var (type, objects) in list.Objects)
        {
            foreach (var obj in objects)
            {
                WriteObject(PSJson.ToPSObject(this, type, obj));
            }
        }
    }
}

/// <summary>Tab completion for TripIt object types.</summary>
public sealed class ObjectTypeCompleter : IArgumentCompleter
{
    public IEnumerable<CompletionResult> CompleteArgument(string commandName, string parameterName,
        string wordToComplete, System.Management.Automation.Language.CommandAst commandAst,
        System.Collections.IDictionary fakeBoundParameters)
        => TripItObjectTypes.All
            .Select(t => t.ToPathSegment())
            .Where(p => p.StartsWith(wordToComplete ?? "", StringComparison.OrdinalIgnoreCase))
            .Select(p => new CompletionResult(p));
}

[Description(TripItDocs.SearchTripCommand)]
[Cmdlet(VerbsCommon.Search, "TripItTrip")]
[OutputType(typeof(Trip))]
public sealed class SearchTripItTripCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0, HelpMessage = TripItDocs.SearchTextParameter)]
    [ValidateNotNullOrEmpty]
    public string Text { get; set; } = "";

    [Parameter] public SwitchParameter UpcomingOnly { get; set; }
    [Parameter] public int MaxResults { get; set; } = 25;
    [Parameter] [ValidateSet("All", "Mine", "Others")] public string Traveler { get; set; } = "Mine";

    protected override void ProcessRecord()
    {
        var trips = RunSync(ct => Operations.FindTripsAsync(Text, !UpcomingOnly.IsPresent, MaxResults, Traveler, ct));
        WriteObject(trips, enumerateCollection: true);
    }
}

[Description(TripItDocs.FindReferenceCommand)]
[Cmdlet(VerbsCommon.Find, "TripItReference")]
[OutputType(typeof(LookupResult))]
public sealed class FindTripItReferenceCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0, HelpMessage = TripItDocs.LookupKind)]
    [ValidateSet("Airport", "Airline", "Place", "Country", "State", "Address")]
    public string Kind { get; set; } = "Airport";

    [Parameter(Mandatory = true, Position = 1, HelpMessage = TripItDocs.LookupQuery)]
    [ValidateNotNullOrEmpty]
    public string Query { get; set; } = "";

    protected override void ProcessRecord()
    {
        WriteObject(RunSync(ct => Operations.FindReferencesAsync(Kind, Query, ct)), enumerateCollection: true);
    }
}
