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
        var node = ToNode(input is PSObject pso ? pso.BaseObject : input);
        return node as JsonObject
               ?? throw new ArgumentException($"-{parameterName} must be a hashtable, object or JSON object string.");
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
            case string s when s.TrimStart().StartsWith('{') || s.TrimStart().StartsWith('['):
                return JsonNode.Parse(s);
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

/// <summary>
/// <para type="synopsis">Creates a TripIt trip.</para>
/// <para type="description">The trip is private (not shared with the Inner Circle) unless
/// -ShareWithInnerCircle is given.</para>
/// </summary>
[Cmdlet(VerbsCommon.New, "TripItTrip", SupportsShouldProcess = true)]
[OutputType(typeof(Trip))]
public sealed class NewTripItTripCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0)] public string Destination { get; set; } = "";
    [Parameter(Mandatory = true)] public DateTime StartDate { get; set; }
    [Parameter(Mandatory = true)] public DateTime EndDate { get; set; }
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

/// <summary>
/// <para type="synopsis">Changes a trip's name, destination, dates, description or sharing.</para>
/// </summary>
[Cmdlet(VerbsCommon.Set, "TripItTrip", SupportsShouldProcess = true)]
[OutputType(typeof(Trip))]
public sealed class SetTripItTripCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true)] public string Uuid { get; set; } = "";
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

/// <summary>
/// <para type="synopsis">Permanently deletes a trip and every plan in it.</para>
/// <para type="description">Asks first, naming the trip, its dates and how many plans go with it
/// (-Confirm:$false skips the question; -WhatIf only describes). The trip is read again just
/// before the delete, and nothing is deleted if its name has changed since it was shown.</para>
/// </summary>
[Cmdlet(VerbsCommon.Remove, "TripItTrip", SupportsShouldProcess = true, ConfirmImpact = ConfirmImpact.High)]
public sealed class RemoveTripItTripCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true)] public string Uuid { get; set; } = "";

    protected override void ProcessRecord()
    {
        var trip = RunSync(ct => Operations.ReadTripAsync(Uuid, ct));
        if (!ShouldProcessPreview(TripItOperations.DeleteTripPreview(trip), "Permanently delete TripIt trip")) return;
        RunSync(ct => Operations.DeleteTripAsync(trip, ct));
    }
}

/// <summary>
/// <para type="synopsis">Adds a plan (flight, hotel, car, note, …) using TripIt field names.</para>
/// <para type="description">-Fields takes a hashtable, object or JSON string with TripIt's field
/// names, e.g. @{ supplier_name='Hotel Borg'; StartDateTime=@{date='2027-01-18';time='15:00'};
/// EndDateTime=@{date='2027-01-21'} }. Get-TripItPlanSchema lists the fields per type.</para>
/// </summary>
[Cmdlet(VerbsCommon.New, "TripItPlan", SupportsShouldProcess = true)]
[OutputType(typeof(PSObject))]
public sealed class NewTripItPlanCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0)]
    [ArgumentCompleter(typeof(ObjectTypeCompleter))]
    public string Type { get; set; } = "";

    [Parameter(Mandatory = true, Position = 1)] public object? Fields { get; set; }

    [Parameter(ValueFromPipelineByPropertyName = true)] public string? TripUuid { get; set; }

    protected override void ProcessRecord()
    {
        var type = TripItObjectTypes.Parse(Type);
        var fields = PSJson.ToJsonObject(Fields, nameof(Fields));
        if (!ShouldProcess(TripUuid ?? "(auto-filed)", $"Add {type.ToDisplayName()}")) return;
        WritePlan(RunSync(ct => Operations.AddPlanAsync(type, fields, TripUuid, ct)));
    }
}

/// <summary>
/// <para type="synopsis">Changes fields of a plan; everything not mentioned is kept.</para>
/// <para type="description">Nested objects merge (@{StartDateTime=@{time='16:00'}} changes only
/// the time); $null removes a field. -SegmentUuid targets one leg of a flight, train, transfer
/// or cruise.</para>
/// </summary>
[Cmdlet(VerbsCommon.Set, "TripItPlan", SupportsShouldProcess = true)]
[OutputType(typeof(PSObject))]
public sealed class SetTripItPlanCommand : TripItCmdletBase
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true)]
    [Alias("ObjectType")]
    [ArgumentCompleter(typeof(ObjectTypeCompleter))]
    public string Type { get; set; } = "";

    [Parameter(Mandatory = true, Position = 1, ValueFromPipelineByPropertyName = true)]
    [Alias("ObjectUuid")]
    public string Uuid { get; set; } = "";

    [Parameter(Mandatory = true, Position = 2)] public object? Changes { get; set; }

    [Parameter(ValueFromPipelineByPropertyName = true)] public string? SegmentUuid { get; set; }

    protected override void ProcessRecord()
    {
        var type = TripItObjectTypes.Parse(Type);
        var changes = PSJson.ToJsonObject(Changes, nameof(Changes));
        if (!ShouldProcess($"{type.ToDisplayName()} {Uuid}", "Update TripIt plan")) return;
        WritePlan(RunSync(ct => Operations.UpdatePlanAsync(type, Uuid, changes, SegmentUuid, ct)));
    }
}

/// <summary>
/// <para type="synopsis">Permanently deletes a plan, or one segment (leg) of it.</para>
/// <para type="description">-SegmentUuid deletes one leg of the plan named by -Type and -Uuid, and
/// only if the leg belongs to that plan. A piped itinerary item supplies -Type and -Uuid.</para>
/// </summary>
[Cmdlet(VerbsCommon.Remove, "TripItPlan", SupportsShouldProcess = true, ConfirmImpact = ConfirmImpact.High,
    DefaultParameterSetName = PlanSet)]
public sealed class RemoveTripItPlanCommand : TripItCmdletBase
{
    private const string PlanSet = "Plan";
    private const string SegmentSet = "Segment";

    // Type and Uuid name the plan in both sets: a segment is deleted only if it is a leg of that plan.
    [Parameter(ParameterSetName = PlanSet, Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true)]
    [Parameter(ParameterSetName = SegmentSet, Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true)]
    [Alias("ObjectType")]
    [ArgumentCompleter(typeof(ObjectTypeCompleter))]
    public string Type { get; set; } = "";

    [Parameter(ParameterSetName = PlanSet, Mandatory = true, Position = 1, ValueFromPipelineByPropertyName = true)]
    [Parameter(ParameterSetName = SegmentSet, Mandatory = true, Position = 1, ValueFromPipelineByPropertyName = true)]
    [Alias("ObjectUuid")]
    public string Uuid { get; set; } = "";

    [Parameter(ParameterSetName = SegmentSet, Mandatory = true)]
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

/// <summary>
/// <para type="synopsis">Moves a plan to another trip, or to Unfiled Items.</para>
/// </summary>
[Cmdlet(VerbsCommon.Move, "TripItPlan", SupportsShouldProcess = true, DefaultParameterSetName = ToTripSet)]
[OutputType(typeof(PSObject))]
public sealed class MoveTripItPlanCommand : TripItCmdletBase
{
    private const string ToTripSet = "ToTrip";
    private const string UnfiledSet = "Unfiled";

    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true)]
    [Alias("ObjectType")]
    [ArgumentCompleter(typeof(ObjectTypeCompleter))]
    public string Type { get; set; } = "";

    [Parameter(Mandatory = true, Position = 1, ValueFromPipelineByPropertyName = true)]
    [Alias("ObjectUuid")]
    public string Uuid { get; set; } = "";

    [Parameter(ParameterSetName = ToTripSet, Mandatory = true)] public string? DestinationTripUuid { get; set; }
    [Parameter(ParameterSetName = UnfiledSet, Mandatory = true)] public SwitchParameter Unfiled { get; set; }

    protected override void ProcessRecord()
    {
        var type = TripItObjectTypes.Parse(Type);
        var target = Unfiled.IsPresent ? null : DestinationTripUuid;
        if (!ShouldProcess($"{type.ToDisplayName()} {Uuid}", $"Move to {target ?? "Unfiled Items"}")) return;
        WritePlan(RunSync(ct => Operations.MovePlanAsync(type, Uuid, target, ct)));
    }
}

/// <summary>
/// <para type="synopsis">Moves bookings for other people out of my trips into trips of their own.</para>
/// <para type="description">Finds plans TripIt filed into an upcoming trip I travel on although I am
/// not among their travelers (family members' flights I forwarded), and moves each into a trip I plan
/// but do not travel on: an existing one for the same people whose dates overlap, else a new one
/// named '&lt;YYYY&gt;-&lt;MM&gt;: &lt;names&gt; &lt;destination&gt;', shared with my Inner Circle. Plans it cannot
/// place for sure are left where they are and reported in Skipped. -WhatIf moves nothing. Writes one
/// result: Moved, NotMoved (declined, or -WhatIf) and Skipped (with the reason).</para>
/// </summary>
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

/// <summary>
/// <para type="synopsis">Lists the fields TripIt accepts for a plan type.</para>
/// </summary>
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
