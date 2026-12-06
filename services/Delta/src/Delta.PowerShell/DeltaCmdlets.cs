using System.ComponentModel;
using System.Management.Automation;
using Docs = Multiplex.Sites.Delta.DeltaDocs;

namespace Multiplex.Sites.Delta.PowerShell;

/// <summary>
/// The commands' shared plumbing: one client per session, and a failed call as a PowerShell error, in the words every
/// Delta front end uses (<see cref="DeltaFailure"/>).
/// </summary>
public abstract class DeltaCmdlet : PSCmdlet
{
    private static readonly Lazy<DeltaClient> SharedClient = new(() => new DeltaClient());
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>The client the commands use; tests replace it.</summary>
    internal static Func<DeltaClient> ClientFactory { get; set; } = () => SharedClient.Value;

    protected static DeltaClient Client => ClientFactory();

    protected CancellationToken Cancellation => _stopping.Token;

    protected override void StopProcessing() => _stopping.Cancel();

    /// <summary>Runs one client call; a failure becomes an error record that says what happened.</summary>
    protected T? Run<T>(Func<CancellationToken, Task<T>> call, object? target) where T : class =>
        Run(() => call(Cancellation).GetAwaiter().GetResult(), target);

    /// <summary>Runs one Delta library call; a failure becomes an error record that says what happened.</summary>
    protected T? Run<T>(Func<T> call, object? target) where T : class
    {
        try
        {
            return call();
        }
        catch (OperationCanceledException) when (Cancellation.IsCancellationRequested)
        {
        }
        catch (Exception e) when (DeltaFailure.From(e) is { } failure)
        {
            WriteError(new ErrorRecord(e, failure.Id, CategoryOf(failure.Kind), target) { ErrorDetails = new ErrorDetails(failure.Message) });
        }
        return null;
    }

    private static ErrorCategory CategoryOf(DeltaFailureKind kind) => kind switch
    {
        DeltaFailureKind.InvalidArgument => ErrorCategory.InvalidArgument,
        DeltaFailureKind.InvalidRequest => ErrorCategory.InvalidData,
        DeltaFailureKind.MayHaveBeenFiled => ErrorCategory.OperationTimeout,
        DeltaFailureKind.ServiceFailed => ErrorCategory.InvalidResult,
        _ => ErrorCategory.ReadError,
    };
}

[Cmdlet(VerbsCommon.Find, "DeltaTrip")]
[OutputType(typeof(Trip))]
[Description(Docs.FindTrip)]
public sealed class FindDeltaTripCommand : DeltaCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true, HelpMessage = Docs.ConfirmationNumber)]
    public string ConfirmationNumber { get; set; } = "";

    [Parameter(Mandatory = true, Position = 1, HelpMessage = Docs.FirstName)]
    public string FirstName { get; set; } = "";

    [Parameter(Mandatory = true, Position = 2, HelpMessage = Docs.LastName)]
    public string LastName { get; set; } = "";

    [Parameter(HelpMessage = Docs.TicketNumber)]
    public string? TicketNumber { get; set; }

    protected override void ProcessRecord()
    {
        var trips = Run<IReadOnlyList<Trip>>(ct => Client.FindTripAsync(ConfirmationNumber, FirstName, LastName, TicketNumber, ct), ConfirmationNumber);
        if (trips is null) return;
        foreach (var trip in trips) WriteObject(trip);
    }
}

[Cmdlet(VerbsCommon.Get, "DeltaReimbursementOption")]
[OutputType(typeof(PSObject))]
[Description(Docs.FormOptions)]
public sealed class GetDeltaReimbursementOptionCommand : DeltaCmdlet
{
    [Parameter(Position = 0, HelpMessage = Docs.CountryForStates)]
    [ValidateSet("US", "CA")]
    public string Country { get; set; } = "US";

    protected override void ProcessRecord()
    {
        var limits = Run(ct => Client.GetFormLimitsAsync(ct), Country);
        var states = Run(ct => Client.GetStatesAsync(Country, ct), Country);
        if (limits is null || states is null) return;
        var result = new PSObject();
        result.Properties.Add(new PSNoteProperty("ExpenseTypes", Enum.GetNames<ExpenseType>()));
        result.Properties.Add(new PSNoteProperty("MaxExpenses", limits.MaxExpenses));
        result.Properties.Add(new PSNoteProperty("MaxFileBytes", limits.MaxFileBytes));
        result.Properties.Add(new PSNoteProperty("MaxTotalBytes", limits.MaxTotalBytes));
        result.Properties.Add(new PSNoteProperty("FileTypes", limits.AllowedFileTypes));
        result.Properties.Add(new PSNoteProperty("Currencies", limits.Currencies));
        result.Properties.Add(new PSNoteProperty("States", states));
        WriteObject(result);
    }
}

[Cmdlet(VerbsCommon.New, "DeltaExpense")]
[OutputType(typeof(Expense))]
[Description(Docs.NewExpenseCommand)]
public sealed class NewDeltaExpenseCommand : PSCmdlet
{
    [Parameter(Mandatory = true, Position = 0, HelpMessage = Docs.ExpenseType)]
    public ExpenseType Type { get; set; }

    [Parameter(Mandatory = true, Position = 1, HelpMessage = Docs.ExpenseAmount)]
    public decimal Amount { get; set; }

    [Parameter(Mandatory = true, Position = 2, ValueFromPipelineByPropertyName = true, HelpMessage = Docs.ReceiptPath)]
    [Alias("FullName")]
    public string Path { get; set; } = "";

    [Parameter(HelpMessage = Docs.ExpenseCurrencyCommand)]
    public string Currency { get; set; } = "USD";

    protected override void ProcessRecord()
    {
        var file = SessionState.Path.GetUnresolvedProviderPathFromPSPath(Path);
        if (!File.Exists(file))
        {
            WriteError(new ErrorRecord(new FileNotFoundException($"No receipt file at {file}.", file), "ReceiptNotFound", ErrorCategory.ObjectNotFound, Path));
            return;
        }
        WriteObject(new Expense(Type, Amount, Currency, new Receipt(System.IO.Path.GetFileName(file), File.ReadAllBytes(file))));
    }
}

[Cmdlet(VerbsLifecycle.Request, "DeltaReimbursement", SupportsShouldProcess = true, ConfirmImpact = ConfirmImpact.High)]
[OutputType(typeof(ReimbursementCase))]
[Description(Docs.RequestReimbursementCommand)]
public sealed class RequestDeltaReimbursementCommand : DeltaCmdlet
{
    [Parameter(Mandatory = true, HelpMessage = Docs.FirstName)] public string FirstName { get; set; } = "";
    [Parameter(Mandatory = true, HelpMessage = Docs.LastName)] public string LastName { get; set; } = "";
    [Parameter(Mandatory = true, HelpMessage = Docs.Email)] public string Email { get; set; } = "";
    [Parameter(Mandatory = true, HelpMessage = Docs.PhoneNumber)] public string PhoneNumber { get; set; } = "";
    [Parameter(Mandatory = true, HelpMessage = Docs.AddressLine1)] public string AddressLine1 { get; set; } = "";
    [Parameter(Mandatory = true, HelpMessage = Docs.City)] public string City { get; set; } = "";
    [Parameter(Mandatory = true, HelpMessage = Docs.State)] public string State { get; set; } = "";
    [Parameter(Mandatory = true, HelpMessage = Docs.PostalCode)] public string PostalCode { get; set; } = "";
    [Parameter(Mandatory = true, HelpMessage = Docs.ConfirmationNumber)] public string ConfirmationNumber { get; set; } = "";
    [Parameter(Mandatory = true, HelpMessage = Docs.FlightDate)] public DateTime FlightDate { get; set; }
    [Parameter(Mandatory = true, HelpMessage = Docs.Origin)] public string Origin { get; set; } = "";
    [Parameter(Mandatory = true, HelpMessage = Docs.Destination)] public string Destination { get; set; } = "";
    [Parameter(Mandatory = true, HelpMessage = Docs.FlightNumber)] public string FlightNumber { get; set; } = "";
    [Parameter(Mandatory = true, HelpMessage = Docs.ExpenseObjects)] public Expense[] Expense { get; set; } = [];
    [Parameter(HelpMessage = Docs.Country)][ValidateSet("US", "CA")] public string Country { get; set; } = "US";
    [Parameter(HelpMessage = Docs.AddressLine2)] public string? AddressLine2 { get; set; }
    [Parameter(HelpMessage = Docs.MiddleName)] public string? MiddleName { get; set; }
    [Parameter(HelpMessage = Docs.PhoneCountry)] public string? PhoneCountry { get; set; }
    [Parameter(HelpMessage = Docs.SkyMilesNumber)] public string? SkyMilesNumber { get; set; }
    [Parameter(HelpMessage = Docs.TicketNumber)] public string? TicketNumber { get; set; }
    [Parameter(HelpMessage = Docs.Airline)] public string Airline { get; set; } = "DL";
    [Parameter(HelpMessage = Docs.PassengersAffected)][ValidateRange(1, 9)] public int PassengersAffected { get; set; } = 1;

    protected override void ProcessRecord()
    {
        var request = new ReimbursementRequest(
            new Claimant(FirstName, LastName, Email, PhoneNumber, new MailingAddress(AddressLine1, AddressLine2, City, State, PostalCode, Country),
                MiddleName, PhoneCountry, SkyMilesNumber),
            new DisruptedFlight(ConfirmationNumber, DateOnly.FromDateTime(FlightDate), Origin, Destination, FlightNumber, Airline, TicketNumber),
            Expense,
            PassengersAffected);
        var preview = Run(() => ReimbursementPreview.For(request), ConfirmationNumber);
        if (preview is null) return;
        // -WhatIf prints the preview; the confirm prompt shows it and asks.
        if (!ShouldProcess(preview, preview + Environment.NewLine + "File it with Delta?", "File a reimbursement request with Delta")) return;
        var filed = Run(ct => Client.SubmitReimbursementAsync(request, ct: ct), ConfirmationNumber);
        if (filed is not null) WriteObject(filed);
    }
}
