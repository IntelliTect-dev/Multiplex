using System.ComponentModel;
using System.Management.Automation;
using Microsoft.Extensions.Logging.Abstractions;
using Multiplex.Hosting;
using Multiplex.Web.Services.GoogleMaps;
using Docs = Multiplex.Sites.GoogleMaps.GoogleMapsDocs;

namespace Multiplex.Sites.GoogleMaps.PowerShell;

/// <summary>
/// The commands' shared plumbing: one signed-out client for the process (so its gate and pause hold across commands and
/// runspaces), and a refusal as a PowerShell error.
/// </summary>
public abstract class GoogleMapsCmdlet : PSCmdlet
{
    private static readonly Lock s_clientLock = new();
    private static GoogleMapsClient? s_client;
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>Makes the process's client; tests replace it.</summary>
    internal static Func<GoogleMapsClient> ClientFactory { get; set; } = Create;

    /// <summary>Forgets the client, so the next command makes a new one.</summary>
    internal static void ResetClient()
    {
        lock (s_clientLock) s_client = null;
    }

    /// <summary>One client for every runspace of the process (ForEach-Object -Parallel included), so one gate paces them all.</summary>
    protected static GoogleMapsClient Client
    {
        get
        {
            lock (s_clientLock) return s_client ??= ClientFactory();
        }
    }

    protected override void StopProcessing() => _stopping.Cancel();

    private static GoogleMapsClient Create()
    {
        var time = TimeProvider.System;
        return new GoogleMapsClient(new OneHandler(), GoogleMapsHttp.CreateGate(time), time, NullLogger<GoogleMapsClient>.Instance);
    }

    /// <summary>Runs one call on the pipeline thread; a refusal becomes an error that says why.</summary>
    protected T? Run<T>(Func<CancellationToken, Task<T>> call, object? target) where T : class
    {
        try
        {
            return call(_stopping.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }
        catch (SiteException e)
        {
            var (id, category) = e switch
            {
                GoogleMapsInputException => ("InvalidArgument", ErrorCategory.InvalidArgument),
                SiteNotFoundException => ("NotFound", ErrorCategory.ObjectNotFound),
                SiteLayoutChangedException => ("LayoutChanged", ErrorCategory.InvalidResult),
                SiteBlockedException => ("Paused", ErrorCategory.LimitsExceeded),
                SiteBusyException => ("Busy", ErrorCategory.LimitsExceeded),
                SiteUnavailableException => ("Unavailable", ErrorCategory.ResourceUnavailable),
                _ => ("Failed", ErrorCategory.InvalidResult),
            };
            WriteError(new ErrorRecord(e, "GoogleMaps." + id, category, target));
        }
        return null;
    }

    /// <summary>Writes each item, and the answer's note as verbose text (as a warning when nothing came back).</summary>
    protected void WriteAll<T>(IReadOnlyList<T> items, string? note)
    {
        foreach (var item in items) WriteObject(item);
        if (string.IsNullOrWhiteSpace(note)) return;
        if (items.Count == 0) WriteWarning(note);
        else WriteVerbose(note);
    }

    /// <summary>One handler for the process, set up as the server sets up its own.</summary>
    private sealed class OneHandler : IHttpClientFactory
    {
        // A PowerShell session can last for days: renew connections, so a change of Google's addresses is seen.
        private readonly HttpMessageHandler _handler = WithLifetime(GoogleMapsHttp.CreateHandler());

        private static SocketsHttpHandler WithLifetime(SocketsHttpHandler handler)
        {
            handler.PooledConnectionLifetime = TimeSpan.FromMinutes(5);
            return handler;
        }

        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient(_handler, disposeHandler: false);
            GoogleMapsHttp.Configure(client);
            return client;
        }
    }
}

/// <summary>A search around a point: latitude and longitude, given together or not at all.</summary>
public abstract class GoogleMapsSearchCmdlet : GoogleMapsCmdlet
{
    [Parameter(HelpMessage = Docs.Limit)]
    [ValidateRange(1, 20)]
    public int Limit { get; set; } = 10;

    [Parameter(HelpMessage = Docs.Latitude)]
    [ValidateRange(-90.0, 90.0)]
    public double? Latitude { get; set; }

    [Parameter(HelpMessage = Docs.Longitude)]
    [ValidateRange(-180.0, 180.0)]
    public double? Longitude { get; set; }

    protected GoogleMapsPoint? Near => GoogleMapsInput.Near(Latitude, Longitude);
}

[Cmdlet(VerbsCommon.Find, "GoogleMapsPlace")]
[OutputType(typeof(GoogleMapsPlace))]
[Description(Docs.FindPlaceCommand)]
public sealed class FindGoogleMapsPlaceCommand : GoogleMapsSearchCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipeline = true, HelpMessage = Docs.Query)]
    public string Query { get; set; } = "";

    protected override void ProcessRecord()
    {
        if (Run(ct => Client.SearchAsync(Query, Limit, Near, ct), Query) is { } answer) WriteAll(answer.Results, null);
    }
}

[Cmdlet(VerbsCommon.Get, "GoogleMapsPlace")]
[OutputType(typeof(GoogleMapsPlace))]
[Description(Docs.GetPlaceCommand)]
public sealed class GetGoogleMapsPlaceCommand : GoogleMapsCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipeline = true, ValueFromPipelineByPropertyName = true, HelpMessage = Docs.PlaceIdCommand)]
    public string PlaceId { get; set; } = "";

    protected override void ProcessRecord()
    {
        if (Run(ct => Client.GetPlaceAsync(PlaceId, ct), PlaceId) is { } place) WriteObject(place);
    }
}

[Cmdlet(VerbsCommon.Get, "GoogleMapsReview")]
[OutputType(typeof(GoogleMapsReview))]
[Description(Docs.GetReviewCommand)]
public sealed class GetGoogleMapsReviewCommand : GoogleMapsCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipeline = true, ValueFromPipelineByPropertyName = true, HelpMessage = Docs.PlaceIdCommand)]
    public string PlaceId { get; set; } = "";

    [Parameter(HelpMessage = Docs.ReviewSort)]
    public GoogleMapsReviewSort Sort { get; set; } = GoogleMapsReviewSort.Relevant;

    protected override void ProcessRecord()
    {
        if (Run(ct => Client.GetReviewsAsync(PlaceId, Sort, ct), PlaceId) is { } answer) WriteAll(answer.Reviews, answer.Note);
    }
}

[Cmdlet(VerbsCommon.Get, "GoogleMapsDirections")]
[OutputType(typeof(GoogleMapsDirectionsAnswer))]
[Description(Docs.GetDirectionsCommand)]
public sealed class GetGoogleMapsDirectionsCommand : GoogleMapsCmdlet
{
    [Parameter(Mandatory = true, Position = 0, HelpMessage = Docs.Stops)]
    [ValidateCount(2, 25)]
    public string[] Stop { get; set; } = [];

    [Parameter(HelpMessage = Docs.TravelMode)]
    public GoogleMapsTravelMode TravelMode { get; set; } = GoogleMapsTravelMode.Driving;

    [Parameter(HelpMessage = Docs.DepartAtCommand)]
    [ClockTime]
    public string? DepartAt { get; set; }

    [Parameter(HelpMessage = Docs.ArriveByCommand)]
    [ClockTime]
    public string? ArriveBy { get; set; }

    [Parameter(HelpMessage = Docs.AvoidHighways)]
    public SwitchParameter AvoidHighways { get; set; }

    [Parameter(HelpMessage = Docs.AvoidTolls)]
    public SwitchParameter AvoidTolls { get; set; }

    protected override void EndProcessing()
    {
        if (Run(ct => Client.GetDirectionsAsync(new GoogleMapsDirectionsRequest(Stop, TravelMode,
                GoogleMapsInput.LocalTime(DepartAt, "departAt"), GoogleMapsInput.LocalTime(ArriveBy, "arriveBy"), AvoidHighways, AvoidTolls), ct), Stop)
            is { } answer) WriteObject(answer);
    }
}

/// <summary>
/// A date or time is read as Google reads it: the clock time where the place is, never converted to this machine's zone.
/// A [datetime] keeps its own date and clock digits; text is read as the tools read it, so text with a zone is refused.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ClockTimeAttribute(bool dateOnly = false) : ArgumentTransformationAttribute
{
    public override object? Transform(EngineIntrinsics engineIntrinsics, object? inputData) =>
        (inputData is PSObject ps ? ps.BaseObject : inputData) switch
        {
            DateTime at => at.ToString(dateOnly ? "yyyy-MM-dd" : "yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            DateOnly day => day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            var other => other,
        };
}

/// <summary>A command that prices a stay: both dates, checked before anything is sent.</summary>
internal interface IGoogleMapsStay
{
    string CheckIn { get; }

    string CheckOut { get; }
}

internal static class GoogleMapsStays
{
    public static GoogleMapsStay Of(IGoogleMapsStay command) => GoogleMapsInput.Stay(command.CheckIn, command.CheckOut);
}

[Cmdlet(VerbsCommon.Find, "GoogleMapsHotel")]
[OutputType(typeof(GoogleMapsHotelSummary))]
[Description(Docs.FindHotelCommand)]
public sealed class FindGoogleMapsHotelCommand : GoogleMapsSearchCmdlet, IGoogleMapsStay
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipeline = true, HelpMessage = Docs.HotelArea)]
    public string Area { get; set; } = "";

    [Parameter(Mandatory = true, HelpMessage = Docs.CheckInCommand)]
    [ClockTime(dateOnly: true)]
    public string CheckIn { get; set; } = "";

    [Parameter(Mandatory = true, HelpMessage = Docs.CheckOutCommand)]
    [ClockTime(dateOnly: true)]
    public string CheckOut { get; set; } = "";

    protected override void ProcessRecord()
    {
        if (Run(ct => Client.SearchHotelsAsync(Area, GoogleMapsStays.Of(this), Limit, Near, ct), Area) is { } answer)
            WriteAll(answer.Hotels, answer.Note);
    }
}

[Cmdlet(VerbsCommon.Get, "GoogleMapsHotelPrice")]
[OutputType(typeof(GoogleMapsHotelPricesAnswer))]
[Description(Docs.GetHotelPriceCommand)]
public sealed class GetGoogleMapsHotelPriceCommand : GoogleMapsCmdlet, IGoogleMapsStay
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipeline = true, ValueFromPipelineByPropertyName = true, HelpMessage = Docs.HotelPlaceIdCommand)]
    public string PlaceId { get; set; } = "";

    [Parameter(Mandatory = true, HelpMessage = Docs.CheckInCommand)]
    [ClockTime(dateOnly: true)]
    public string CheckIn { get; set; } = "";

    [Parameter(Mandatory = true, HelpMessage = Docs.CheckOutCommand)]
    [ClockTime(dateOnly: true)]
    public string CheckOut { get; set; } = "";

    protected override void ProcessRecord()
    {
        if (Run(ct => Client.GetHotelPricesAsync(PlaceId, GoogleMapsStays.Of(this), ct), PlaceId) is { } answer) WriteObject(answer);
    }
}

[Cmdlet(VerbsCommon.Find, "GoogleMapsRestaurant")]
[OutputType(typeof(GoogleMapsPlace))]
[Description(Docs.FindRestaurantCommand)]
public sealed class FindGoogleMapsRestaurantCommand : GoogleMapsSearchCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipeline = true, HelpMessage = Docs.RestaurantQuery)]
    public string Query { get; set; } = "";

    [Parameter(HelpMessage = Docs.RestaurantMinRating)]
    [ValidateRange(0.0, 5.0)]
    public double MinRating { get; set; } = 4.5;

    [Parameter(HelpMessage = Docs.OpenAtCommand)]
    [ClockTime]
    public string? OpenAt { get; set; }

    protected override void ProcessRecord()
    {
        if (Run(ct => Client.SearchRestaurantsAsync(Query, MinRating, GoogleMapsInput.OpenAt(OpenAt), Limit, Near, ct), Query) is { } answer)
            WriteAll(answer.Results, answer.Note);
    }
}

[Cmdlet(VerbsCommon.Find, "GoogleMapsThingToDo")]
[OutputType(typeof(GoogleMapsPlace))]
[Description(Docs.FindThingToDoCommand)]
public sealed class FindGoogleMapsThingToDoCommand : GoogleMapsSearchCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipeline = true, HelpMessage = Docs.ThingsToDoArea)]
    public string Area { get; set; } = "";

    [Parameter(HelpMessage = Docs.ThingsToDoMinRating)]
    [ValidateRange(0.0, 5.0)]
    public double? MinRating { get; set; }

    protected override void ProcessRecord()
    {
        if (Run(ct => Client.SearchThingsToDoAsync(Area, MinRating, Limit, Near, ct), Area) is { } answer)
            WriteAll(answer.Results, answer.Note);
    }
}
