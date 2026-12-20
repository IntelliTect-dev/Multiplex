using System.ComponentModel;
using System.Management.Automation;
using Docs = Multiplex.Sites.GoogleFlights.GoogleFlightsDocs;

namespace Multiplex.Sites.GoogleFlights.PowerShell;

/// <summary>
/// The commands' shared plumbing: one client for the whole PowerShell session, so the cache, pacing and refusal
/// cool-down carry across commands, and the failures the library classifies turned into PowerShell errors. Flights
/// come listed by <see cref="GoogleFlightsOperations"/>, in the same order as the MCP tools list them (#232); the
/// commands only map their parameters in and the result out.
/// </summary>
public abstract class GoogleFlightsCmdlet : PSCmdlet
{
    private static readonly Lazy<GoogleFlightsClient> SharedClient = new(() => new GoogleFlightsClient(
        // No calendar reader (#466): Google shows its bot check to automated reads of the Date grid and Price graph,
        // so the commands answer "not available" without opening a browser. LocalCalendarPage is the reader to set
        // here again if Google's page ever answers an automated read.
        new GoogleFlightsClientOptions()));
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>The client the commands use; tests replace it.</summary>
    internal static Func<GoogleFlightsClient> ClientFactory { get; set; } = () => SharedClient.Value;

    protected static GoogleFlightsClient Client => ClientFactory();

    /// <summary>What the commands do with the client; flights come listed in the library's one order. Stateless, so one per call.</summary>
    protected static GoogleFlightsOperations Operations => new(Client);

    protected CancellationToken Cancellation => _stopping.Token;

    protected override void StopProcessing() => _stopping.Cancel();

    /// <summary>Runs one library call; a failure becomes an error record that says what to do.</summary>
    protected T? Run<T>(Func<CancellationToken, Task<T>> call, object? target) where T : class
    {
        try
        {
            return call(Cancellation).GetAwaiter().GetResult();
        }
        catch (Exception e) when (GoogleFlightsFailure.Of(e) is { } failure)
        {
            var category = failure.Kind switch
            {
                GoogleFlightsFailureKind.InvalidRequest => ErrorCategory.InvalidArgument,
                GoogleFlightsFailureKind.Throttled => ErrorCategory.ResourceBusy,
                _ => ErrorCategory.ReadError,
            };
            WriteError(new ErrorRecord(failure.Exception, failure.Id, category, target)
            {
                ErrorDetails = failure.RetryAfter is { } retry
                    ? new ErrorDetails($"{failure.Message} Try again after {retry.ToLocalTime():t}.")
                    : null,
            });
        }
        catch (OperationCanceledException) when (Cancellation.IsCancellationRequested)
        {
        }
        return null;
    }

    /// <summary>Writes an object with the result's metadata attached as properties.</summary>
    protected void WriteResult(object value, params (string Name, object? Value)[] notes)
    {
        var pso = PSObject.AsPSObject(value);
        foreach (var (name, note) in notes)
            pso.Properties.Add(new PSNoteProperty(name, note));
        WriteObject(pso);
    }

    /// <summary>Writes every flight listed, in the listing's order, with the search answer's metadata on each.</summary>
    protected void WriteFlights(FlightListing listing)
    {
        var result = listing.Result;
        foreach (var listed in listing.Flights)
        {
            WriteResult(listed.Flight,
                ("Best", listed.Best), ("Leg", result.Leg + 1), ("RetrievedAt", result.RetrievedAt),
                ("FromCache", result.FromCache), ("GoogleFlightsUrl", result.GoogleFlightsUrl));
        }
    }

    protected static DateOnly Date(DateTime value) => DateOnly.FromDateTime(value);
}

[Cmdlet(VerbsCommon.Find, "Flight", DefaultParameterSetName = TripSet)]
[OutputType(typeof(FlightOption))]
[Description(Docs.SearchFlights)]
public sealed class FindFlightCommand : GoogleFlightsCmdlet
{
    private const string TripSet = "Trip";
    private const string MultiCitySet = "MultiCity";

    [Parameter(Mandatory = true, Position = 0, ParameterSetName = TripSet, HelpMessage = Docs.Origin)]
    public string Origin { get; set; } = "";

    [Parameter(Mandatory = true, Position = 1, ParameterSetName = TripSet, HelpMessage = Docs.Destination)]
    public string Destination { get; set; } = "";

    [Parameter(Mandatory = true, Position = 2, ParameterSetName = TripSet, HelpMessage = Docs.DepartureDate)]
    public DateTime DepartureDate { get; set; }

    [Parameter(Position = 3, ParameterSetName = TripSet, HelpMessage = Docs.ReturnDate)]
    public DateTime? ReturnDate { get; set; }

    [Parameter(Mandatory = true, ParameterSetName = MultiCitySet, HelpMessage = Docs.Legs)]
    public string[] Leg { get; set; } = [];

    [Parameter(HelpMessage = Docs.MaxStops)]
    public MaxStops MaxStops { get; set; } = MaxStops.Any;

    [Parameter(HelpMessage = Docs.Airlines)]
    public string[] Airline { get; set; } = [];

    [Parameter(HelpMessage = Docs.Alliances)]
    public Alliance[] Alliance { get; set; } = [];

    [Parameter(HelpMessage = Docs.DepartAfterHour)]
    public int? DepartAfterHour { get; set; }

    [Parameter(HelpMessage = Docs.DepartBeforeHour)]
    public int? DepartBeforeHour { get; set; }

    [Parameter(HelpMessage = Docs.ArriveAfterHour)]
    public int? ArriveAfterHour { get; set; }

    [Parameter(HelpMessage = Docs.ArriveBeforeHour)]
    public int? ArriveBeforeHour { get; set; }

    [Parameter(HelpMessage = Docs.MaxDurationHours)]
    public double? MaxDurationHours { get; set; }

    [Parameter(HelpMessage = Docs.Cabin)]
    public CabinClass Cabin { get; set; } = CabinClass.Economy;

    /// <summary>On unless turned off with <c>-ExcludeBasicEconomy:$false</c> (owner's decision, 2026-11-22).</summary>
    [Parameter(HelpMessage = Docs.ExcludeBasicEconomy)]
    public SwitchParameter ExcludeBasicEconomy { get; set; } = true;

    [Parameter(HelpMessage = Docs.Adults)]
    public int Adults { get; set; } = 1;

    [Parameter(HelpMessage = Docs.Children)]
    public int Children { get; set; }

    [Parameter(HelpMessage = Docs.InfantsOnLap)]
    public int InfantsOnLap { get; set; }

    [Parameter(HelpMessage = Docs.InfantsInSeat)]
    public int InfantsInSeat { get; set; }

    [Parameter(HelpMessage = Docs.MaxPrice)]
    public int? MaxPrice { get; set; }

    [Parameter(HelpMessage = Docs.Sort)]
    public FlightSort SortBy { get; set; } = FlightSort.Best;

    [Parameter(HelpMessage = Docs.Currency)]
    public string? Currency { get; set; }

    [Parameter(HelpMessage = Docs.Region)]
    public string? Region { get; set; }

    [Parameter(HelpMessage = Docs.Verify)]
    public SwitchParameter Verify { get; set; }

    protected override void ProcessRecord()
    {
        var parameters = new SearchParameters
        {
            Origin = ParameterSetName == TripSet ? Origin : null,
            Destination = ParameterSetName == TripSet ? Destination : null,
            DepartureDate = ParameterSetName == TripSet ? Date(DepartureDate) : null,
            ReturnDate = ReturnDate is { } r ? Date(r) : null,
            Legs = ParameterSetName == MultiCitySet ? [.. Leg.Select(SearchParameters.Text.Leg)] : null,
            Stops = MaxStops,
            Airlines = Airline,
            Alliances = Alliance,
            DepartAfterHour = DepartAfterHour,
            DepartBeforeHour = DepartBeforeHour,
            ArriveAfterHour = ArriveAfterHour,
            ArriveBeforeHour = ArriveBeforeHour,
            MaxDurationHours = MaxDurationHours,
            Cabin = Cabin,
            ExcludeBasicEconomy = ExcludeBasicEconomy,
            Adults = Adults,
            Children = Children,
            InfantsOnLap = InfantsOnLap,
            InfantsInSeat = InfantsInSeat,
            MaxPrice = MaxPrice,
            Sort = SortBy,
            Currency = Currency,
            Region = Region,
        };
        if (Run(ct => Operations.SearchFlightsAsync(parameters.ToRequest(), Verify, mostFlights: null, ct), parameters) is { } listing)
            WriteFlights(listing);
    }
}

[Cmdlet(VerbsCommon.Get, "FlightReturn")]
[OutputType(typeof(FlightOption))]
[Description(Docs.GetReturnFlights)]
public sealed class GetFlightReturnCommand : GoogleFlightsCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true, HelpMessage = Docs.Selection)]
    public FlightSelection Selection { get; set; } = null!;

    [Parameter(HelpMessage = Docs.Verify)]
    public SwitchParameter Verify { get; set; }

    protected override void ProcessRecord()
    {
        if (Run(ct => Operations.GetReturnFlightsAsync(Selection, Verify, mostFlights: null, ct), Selection) is { } listing)
            WriteFlights(listing);
    }
}

[Cmdlet(VerbsCommon.Get, "FlightBookingOption")]
[OutputType(typeof(BookingOption))]
[Description(Docs.GetBookingOptions)]
public sealed class GetFlightBookingOptionCommand : GoogleFlightsCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true, HelpMessage = Docs.Selection)]
    public FlightSelection Selection { get; set; } = null!;

    [Parameter(HelpMessage = Docs.Verify)]
    public SwitchParameter Verify { get; set; }

    protected override void ProcessRecord()
    {
        if (Run(ct => Client.GetBookingOptionsAsync(Selection, ct), Selection) is not { } booking)
            return;
        foreach (var option in booking.Options)
            WriteResult(option, ("RetrievedAt", booking.RetrievedAt), ("FromCache", false), ("GoogleFlightsUrl", booking.GoogleFlightsUrl));
    }
}

/// <summary>
/// What the Date grid and Price graph commands share: the route, the departure range and the filters both views take,
/// and how their prices are written.
/// </summary>
public abstract class GoogleFlightsCalendarCmdlet : GoogleFlightsCmdlet
{
    [Parameter(Mandatory = true, Position = 0, HelpMessage = Docs.Origin)]
    public string Origin { get; set; } = "";

    [Parameter(Mandatory = true, Position = 1, HelpMessage = Docs.Destination)]
    public string Destination { get; set; } = "";

    [Parameter(Mandatory = true, Position = 2, HelpMessage = Docs.DepartureDateFrom)]
    public DateTime DepartureFrom { get; set; }

    [Parameter(Mandatory = true, Position = 3, HelpMessage = Docs.DepartureDateTo)]
    public DateTime DepartureTo { get; set; }

    [Parameter(HelpMessage = Docs.MaxStops)]
    public MaxStops MaxStops { get; set; } = MaxStops.Any;

    [Parameter(HelpMessage = Docs.Airlines)]
    public string[] Airline { get; set; } = [];

    [Parameter(HelpMessage = Docs.Cabin)]
    public CabinClass Cabin { get; set; } = CabinClass.Economy;

    [Parameter(HelpMessage = Docs.Adults)]
    public int Adults { get; set; } = 1;

    [Parameter(HelpMessage = Docs.Currency)]
    public string? Currency { get; set; }

    [Parameter(HelpMessage = Docs.Region)]
    public string? Region { get; set; }

    [Parameter(HelpMessage = Docs.Verify)]
    public SwitchParameter Verify { get; set; }

    protected SearchParameters Parameters => new()
    {
        Origin = Origin,
        Destination = Destination,
        Stops = MaxStops,
        Airlines = Airline,
        Cabin = Cabin,
        Adults = Adults,
        Currency = Currency,
        Region = Region,
    };

    protected void WritePrices(PriceCalendar? calendar)
    {
        if (calendar is null)
            return;
        foreach (var price in calendar.Prices)
        {
            WriteResult(price, ("RetrievedAt", calendar.RetrievedAt), ("FromCache", calendar.FromCache),
                ("GoogleFlightsUrl", calendar.GoogleFlightsUrl));
        }
    }
}

[Cmdlet(VerbsCommon.Get, "FlightDateGrid")]
[OutputType(typeof(CalendarPrice))]
[Description(Docs.GetDateGrid)]
public sealed class GetFlightDateGridCommand : GoogleFlightsCalendarCmdlet
{
    [Parameter(Mandatory = true, HelpMessage = Docs.ReturnDateFrom)]
    public DateTime ReturnFrom { get; set; }

    [Parameter(Mandatory = true, HelpMessage = Docs.ReturnDateTo)]
    public DateTime ReturnTo { get; set; }

    protected override void ProcessRecord()
    {
        var parameters = Parameters;
        WritePrices(Run(ct => Client.GetDateGridAsync(
            parameters.ToCalendarRequest(Date(DepartureFrom), Date(DepartureTo), tripLengthDays: null, Date(ReturnFrom), Date(ReturnTo)),
            Verify, ct), parameters));
    }
}

[Cmdlet(VerbsCommon.Get, "FlightPriceGraph")]
[OutputType(typeof(CalendarPrice))]
[Description(Docs.GetPriceGraph)]
public sealed class GetFlightPriceGraphCommand : GoogleFlightsCalendarCmdlet
{
    [Parameter(HelpMessage = Docs.TripLengthDays)]
    public int? TripLengthDays { get; set; }

    protected override void ProcessRecord()
    {
        var parameters = Parameters;
        WritePrices(Run(ct => Client.GetPriceGraphAsync(
            parameters.ToCalendarRequest(Date(DepartureFrom), Date(DepartureTo), TripLengthDays, returnFrom: null, returnTo: null),
            Verify, ct), parameters));
    }
}

[Cmdlet(VerbsCommon.Find, "Airport")]
[OutputType(typeof(Airport))]
[Description(Docs.LookupAirport)]
public sealed class FindAirportCommand : GoogleFlightsCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipeline = true, HelpMessage = Docs.AirportQuery)]
    public string Name { get; set; } = "";

    [Parameter(HelpMessage = Docs.Verify)]
    public SwitchParameter Verify { get; set; }

    protected override void ProcessRecord()
    {
        if (Run(ct => Client.LookupAirportsAsync(Name, Verify, ct), Name) is not { } lookup)
            return;
        foreach (var place in lookup.Places)
        {
            foreach (var airport in place.Airports)
                WriteResult(airport, ("Place", place.Name), ("RetrievedAt", lookup.RetrievedAt), ("FromCache", lookup.FromCache));
        }
    }
}

[Cmdlet(VerbsCommon.Get, "Airline")]
[OutputType(typeof(AirlineInfo))]
[Description(Docs.LookupAirline)]
public sealed class GetAirlineCommand : PSCmdlet
{
    [Parameter(Position = 0, ValueFromPipeline = true, HelpMessage = Docs.AirlineQuery)]
    public string? Name { get; set; }

    [Parameter(HelpMessage = Docs.Verify)]
    public SwitchParameter Verify { get; set; }

    protected override void ProcessRecord()
    {
        foreach (var airline in GoogleFlightsClient.Airlines.Lookup(Name))
            WriteObject(airline);
    }
}

/// <summary>
/// This computer's Chrome or Edge, found and loaded only when a Date grid or Price graph is first asked for (#464), so
/// the browser library never loads for the other commands.
/// </summary>
internal sealed class LocalCalendarPage : IGoogleFlightsCalendarPage
{
    private readonly Lazy<IGoogleFlightsCalendarPage?> _reader = new(Find);

    public Task<CalendarPageResult> ReadAsync(Uri searchPage, CalendarView view, CancellationToken ct) =>
        _reader.Value is { } reader
            ? reader.ReadAsync(searchPage, view, ct)
            : throw new InvalidOperationException("Neither Google Chrome nor Microsoft Edge is installed on this computer");

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static IGoogleFlightsCalendarPage? Find() => Browser.LocalBrowser.CalendarPage();
}
