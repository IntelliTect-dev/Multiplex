using System.ComponentModel;
using System.Collections;
using System.Management.Automation;
using System.Text.Json;
using System.Text.Json.Nodes;
using TripIt.Json;
using TripIt.Models;
using TripIt.Tools;

namespace TripIt.PowerShell;

/// <summary>Converts PowerShell input (hashtable, PSCustomObject or JSON string) to a JsonObject.</summary>
internal static class PSJson
{
    public static JsonObject ToJsonObject(object? input, string parameterName)
    {
        // Only the whole value may be JSON text. Inside it a string is text: a note may start with "[" or "{".
        var node = (input is PSObject pso ? pso.BaseObject : input) is string json ? Parse(json, parameterName) : ToNode(input);
        return node as JsonObject
               ?? throw new ArgumentException($"-{parameterName} must be a hashtable, object or JSON object string.");
    }

    private static JsonNode? Parse(string json, string parameterName)
    {
        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"-{parameterName} is not valid JSON: {ex.Message}");
        }
    }

    private static JsonNode? ToNode(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case PSObject pso when pso.BaseObject is PSCustomObject:
            {
                var o = new JsonObject();
                foreach (var p in pso.Properties) o[p.Name] = ToNode(p.Value);
                return o;
            }
            case PSObject pso:
                return ToNode(pso.BaseObject);
            case string s:
                return s;
            case IDictionary dict:
            {
                var o = new JsonObject();
                foreach (DictionaryEntry e in dict) o[e.Key.ToString()!] = ToNode(e.Value);
                return o;
            }
            case IEnumerable seq:
                return new JsonArray([.. seq.Cast<object?>().Select(ToNode)]);
            case bool b:
                return b ? "true" : "false";
            case DateTime dt:
                return dt.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            case IFormattable f:
                return f.ToString(null, System.Globalization.CultureInfo.InvariantCulture);
            default:
                return value.ToString();
        }
    }

    /// <summary>A PowerShell date as TripIt takes it: <c>yyyy-MM-dd</c>.</summary>
    public static string Date(DateTime date) => date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Converts a TripIt object to a PSCustomObject (empty fields removed).</summary>
    public static PSObject ToPSObject(PSCmdlet cmdlet, TripItObjectType type, JsonElement obj)
    {
        var json = TripItJson.Prune(obj)?.ToJsonString() ?? "{}";
        var converted = cmdlet.InvokeCommand.InvokeScript("param($j) $j | ConvertFrom-Json -Depth 64", json)
            .FirstOrDefault() ?? new PSObject();
        converted.Properties.Add(new PSNoteProperty("ObjectType", type.ToPathSegment()));
        return converted;
    }
}

[Description(TripItDocs.NewTripCommand)]
[Cmdlet(VerbsCommon.New, "TripItTrip", SupportsShouldProcess = true)]
[OutputType(typeof(Trip))]
public sealed class NewTripItTripCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0, HelpMessage = TripItDocs.Destination)] public string Destination { get; set; } = "";
    [Parameter(Mandatory = true, HelpMessage = TripItDocs.StartDate)] public DateTime StartDate { get; set; }
    [Parameter(Mandatory = true, HelpMessage = TripItDocs.EndDate)] public DateTime EndDate { get; set; }
    [Parameter] public string? Name { get; set; }
    [Parameter] public string? Description { get; set; }
    [Parameter] public SwitchParameter ShareWithInnerCircle { get; set; }
    [Parameter] [ValidateSet("Leisure", "Business")] public string Purpose { get; set; } = "Leisure";
    /// <summary>Create the trip with me as organiser/planner rather than traveler.</summary>
    [Parameter] public SwitchParameter NotTraveling { get; set; }

    protected override void ProcessRecord()
    {
        var trip = new NewTrip(Destination: Destination, StartDate: PSJson.Date(StartDate), EndDate: PSJson.Date(EndDate),
            Name: Name, Description: Description, ShareWithInnerCircle: ShareWithInnerCircle.IsPresent, Purpose: Purpose,
            IAmTraveling: !NotTraveling.IsPresent);
        if (!ShouldProcess($"{Name ?? Destination} ({trip.StartDate} – {trip.EndDate})", "Create TripIt trip")) return;
        WriteObject(RunSync(ct => Operations.CreateTripAsync(trip, ct)));
    }
}

[Description(TripItDocs.SetTripCommand)]
[Cmdlet(VerbsCommon.Set, "TripItTrip", SupportsShouldProcess = true)]
[OutputType(typeof(Trip))]
public sealed class SetTripItTripCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true, HelpMessage = TripItDocs.TripUuid)] public string Uuid { get; set; } = "";
    [Parameter] public string? Name { get; set; }
    [Parameter] public string? Destination { get; set; }
    [Parameter] public DateTime? StartDate { get; set; }
    [Parameter] public DateTime? EndDate { get; set; }
    [Parameter] public string? Description { get; set; }
    [Parameter] public bool? ShareWithInnerCircle { get; set; }
    /// <summary>Whether the trip owner travels ($true) or only plans the trip ($false).</summary>
    [Parameter] public bool? IAmTraveling { get; set; }

    protected override void ProcessRecord()
    {
        if (!ShouldProcess(Uuid, "Update TripIt trip")) return;
        var changes = new TripChanges(Destination: Destination, StartDate: StartDate is { } s ? PSJson.Date(s) : null,
            EndDate: EndDate is { } e ? PSJson.Date(e) : null, Name: Name, Description: Description,
            ShareWithInnerCircle: ShareWithInnerCircle, IAmTraveling: IAmTraveling);
        WriteObject(RunSync(ct => Operations.UpdateTripAsync(Uuid, changes, ct)));
    }
}

[Description(TripItDocs.RemoveTripCommand)]
[Cmdlet(VerbsCommon.Remove, "TripItTrip", SupportsShouldProcess = true, ConfirmImpact = ConfirmImpact.High)]
public sealed class RemoveTripItTripCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true, HelpMessage = TripItDocs.TripUuid)] public string Uuid { get; set; } = "";

    protected override void ProcessRecord()
    {
        var trip = RunSync(ct => Operations.ReadTripAsync(Uuid, ct));
        if (!ShouldProcessPreview(TripItOperations.DeleteTripPreview(trip), "Permanently delete TripIt trip")) return;
        RunSync(ct => Operations.DeleteTripAsync(trip, ct));
    }
}

[Description(TripItDocs.NewPlanCommand)]
[Cmdlet(VerbsCommon.New, "TripItPlan", SupportsShouldProcess = true)]
[OutputType(typeof(PSObject))]
public sealed class NewTripItPlanCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0, HelpMessage = TripItDocs.PlanType)]
    [ArgumentCompleter(typeof(ObjectTypeCompleter))]
    public string Type { get; set; } = "";

    [Parameter(Mandatory = true, Position = 1, HelpMessage = TripItDocs.PlanFieldsParameter)] public object? Fields { get; set; }

    [Parameter(ValueFromPipelineByPropertyName = true)] public string? TripUuid { get; set; }

    protected override void ProcessRecord()
    {
        var type = TripItObjectTypes.Parse(Type);
        var fields = PSJson.ToJsonObject(Fields, nameof(Fields));
        if (!ShouldProcess(TripUuid ?? "(auto-filed)", $"Add {type.ToDisplayName()}")) return;
        WritePlan(RunSync(ct => Operations.AddPlanAsync(type, fields, TripUuid, ct)));
    }
}

[Description(TripItDocs.SetPlanCommand)]
[Cmdlet(VerbsCommon.Set, "TripItPlan", SupportsShouldProcess = true)]
[OutputType(typeof(PSObject))]
public sealed class SetTripItPlanCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true, HelpMessage = TripItDocs.PlanType)]
    [Alias("ObjectType")]
    [ArgumentCompleter(typeof(ObjectTypeCompleter))]
    public string Type { get; set; } = "";

    [Parameter(Mandatory = true, Position = 1, ValueFromPipelineByPropertyName = true, HelpMessage = TripItDocs.ObjectUuid)]
    [Alias("ObjectUuid")]
    public string Uuid { get; set; } = "";

    [Parameter(Mandatory = true, Position = 2, HelpMessage = TripItDocs.PlanChangesParameter)] public object? Changes { get; set; }

    [Parameter(ValueFromPipelineByPropertyName = true)] public string? SegmentUuid { get; set; }

    protected override void ProcessRecord()
    {
        var type = TripItObjectTypes.Parse(Type);
        var changes = PSJson.ToJsonObject(Changes, nameof(Changes));
        if (!ShouldProcess($"{type.ToDisplayName()} {Uuid}", "Update TripIt plan")) return;
        WritePlan(RunSync(ct => Operations.UpdatePlanAsync(type, Uuid, changes, SegmentUuid, ct)));
    }
}

[Description(TripItDocs.RemovePlanCommand)]
[Cmdlet(VerbsCommon.Remove, "TripItPlan", SupportsShouldProcess = true, ConfirmImpact = ConfirmImpact.High,
    DefaultParameterSetName = PlanSet)]
public sealed class RemoveTripItPlanCommand : TripItCmdletBase
{
    private const string PlanSet = "Plan";
    private const string SegmentSet = "Segment";

    // Type and Uuid name the plan in both sets: a segment is deleted only if it is a leg of that plan.
    [Parameter(ParameterSetName = PlanSet, Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true, HelpMessage = TripItDocs.PlanType)]
    [Parameter(ParameterSetName = SegmentSet, Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true, HelpMessage = TripItDocs.PlanType)]
    [Alias("ObjectType")]
    [ArgumentCompleter(typeof(ObjectTypeCompleter))]
    public string Type { get; set; } = "";

    [Parameter(ParameterSetName = PlanSet, Mandatory = true, Position = 1, ValueFromPipelineByPropertyName = true, HelpMessage = TripItDocs.ObjectUuid)]
    [Parameter(ParameterSetName = SegmentSet, Mandatory = true, Position = 1, ValueFromPipelineByPropertyName = true, HelpMessage = TripItDocs.ObjectUuid)]
    [Alias("ObjectUuid")]
    public string Uuid { get; set; } = "";

    [Parameter(ParameterSetName = SegmentSet, Mandatory = true, HelpMessage = TripItDocs.SegmentToDeleteParameter)]
    public string? SegmentUuid { get; set; }

    protected override void ProcessRecord()
    {
        if (ParameterSetName == SegmentSet)
        {
            // Both calls check that the segment is a leg of the named plan; the second checks again
            // because the plan may have changed while the prompt was open.
            var leg = RunSync(ct => Operations.PreviewDeleteSegmentAsync(SegmentUuid!, Type, Uuid, ct));
            if (ShouldProcessPreview(leg, "Permanently delete TripIt segment"))
            {
                RunSync(ct => Operations.DeleteSegmentAsync(SegmentUuid!, Type, Uuid, ct));
            }
            return;
        }
        var plan = RunSync(ct => Operations.PreviewDeletePlanAsync(Type, Uuid, ct));
        if (ShouldProcessPreview(plan, "Permanently delete TripIt plan"))
        {
            RunSync(ct => Operations.DeletePlanAsync(Type, Uuid, ct));
        }
    }
}

[Description(TripItDocs.MovePlanCommand)]
[Cmdlet(VerbsCommon.Move, "TripItPlan", SupportsShouldProcess = true, DefaultParameterSetName = ToTripSet)]
[OutputType(typeof(PSObject))]
public sealed class MoveTripItPlanCommand : TripItCmdletBase
{
    private const string ToTripSet = "ToTrip";
    private const string UnfiledSet = "Unfiled";

    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true, HelpMessage = TripItDocs.PlanType)]
    [Alias("ObjectType")]
    [ArgumentCompleter(typeof(ObjectTypeCompleter))]
    public string Type { get; set; } = "";

    [Parameter(Mandatory = true, Position = 1, ValueFromPipelineByPropertyName = true, HelpMessage = TripItDocs.ObjectUuid)]
    [Alias("ObjectUuid")]
    public string Uuid { get; set; } = "";

    [Parameter(ParameterSetName = ToTripSet, Mandatory = true, HelpMessage = TripItDocs.MoveDestinationParameter)] public string? DestinationTripUuid { get; set; }
    [Parameter(ParameterSetName = UnfiledSet, Mandatory = true, HelpMessage = TripItDocs.UnfiledParameter)] public SwitchParameter Unfiled { get; set; }

    protected override void ProcessRecord()
    {
        var type = TripItObjectTypes.Parse(Type);
        var target = Unfiled.IsPresent ? null : DestinationTripUuid;
        if (!ShouldProcess($"{type.ToDisplayName()} {Uuid}", $"Move to {target ?? "Unfiled Items"}")) return;
        WritePlan(RunSync(ct => Operations.MovePlanAsync(type, Uuid, target, ct)));
    }
}

[Description(TripItDocs.MoveMisfiledPlanCommand)]
[Cmdlet(VerbsCommon.Move, "TripItMisfiledPlan", SupportsShouldProcess = true)]
[OutputType(typeof(MisfiledPlanResult))]
public sealed class MoveTripItMisfiledPlanCommand : TripItCmdletBase
{
    protected override void ProcessRecord()
    {
        var report = RunSync(ct => Operations.FindMisfiledPlansAsync(ct));
        // Ask here, on the pipeline thread, before any change: ShouldProcess cannot run inside the async move.
        var approved = report.Misfiled
            .Where(p => ShouldProcess($"{p.Plan} ({string.Join(", ", p.People)})",
                $"Move from '{p.From.Name}' to '{p.To.Name}'{(p.To.Uuid is null ? " (new trip)" : "")}"))
            .ToList();
        WriteObject(RunSync(ct => Operations.MoveMisfiledPlansAsync(report, approved, ct)));
    }
}

[Description(TripItDocs.PlanSchemaCommand)]
[Cmdlet(VerbsCommon.Get, "TripItPlanSchema")]
[OutputType(typeof(PlanSchema.TypeSchema))]
public sealed class GetTripItPlanSchemaCommand : PSCmdlet
{
    [Parameter(Position = 0)]
    [ArgumentCompleter(typeof(ObjectTypeCompleter))]
    public string? Type { get; set; }

    protected override void ProcessRecord()
    {
        if (Type is null)
        {
            WriteObject(PlanSchema.Types.Values, enumerateCollection: true);
            return;
        }
        WriteObject(PlanSchema.For(TripItObjectTypes.Parse(Type)));
    }
}
