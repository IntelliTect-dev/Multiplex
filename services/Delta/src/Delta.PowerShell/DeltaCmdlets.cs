using System.ComponentModel;
using System.Management.Automation;
using Docs = Multiplex.Sites.Delta.DeltaDocs;

namespace Multiplex.Sites.Delta.PowerShell;

/// <summary>The commands' shared plumbing: one client per session, and the client's errors as PowerShell errors.</summary>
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
    protected T? Run<T>(Func<CancellationToken, Task<T>> call, object? target) where T : class
    {
        try
        {
            return call(Cancellation).GetAwaiter().GetResult();
        }
        catch (ArgumentException e)
        {
            WriteError(new ErrorRecord(e, "InvalidArgument", ErrorCategory.InvalidArgument, target));
        }
        catch (DeltaValidationException e)
        {
            WriteError(new ErrorRecord(e, "DeltaInvalidRequest", ErrorCategory.InvalidData, target)
            {
                ErrorDetails = new ErrorDetails("Nothing was sent to Delta. " + string.Join(" ", e.Problems)),
            });
        }
        catch (DeltaServiceException e)
        {
            WriteError(new ErrorRecord(e, $"Delta{e.Step}Failed", e.MayHaveBeenFiled ? ErrorCategory.OperationTimeout : ErrorCategory.InvalidResult, target));
        }
        catch (DeltaException e)
        {
            WriteError(new ErrorRecord(e, e.GetType().Name, ErrorCategory.ReadError, target));
        }
        catch (OperationCanceledException) when (Cancellation.IsCancellationRequested)
        {
        }
        return null;
    }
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
[Description("Makes one expense, with its receipt file, for Request-DeltaReimbursement -Expense. Reads the file; sends nothing.")]
public sealed class NewDeltaExpenseCommand : PSCmdlet
{
    [Parameter(Mandatory = true, Position = 0, HelpMessage = "Hotel, Transportation or Meal.")]
    public ExpenseType Type { get; set; }

    [Parameter(Mandatory = true, Position = 1, HelpMessage = "The amount, positive, with at most two decimal places.")]
    public decimal Amount { get; set; }

    [Parameter(Mandatory = true, Position = 2, ValueFromPipelineByPropertyName = true, HelpMessage = "The receipt file: jpeg, jpg, png, pdf, ppt, pptx, csv, docx, doc, xlsx or xls, at most 20 MB.")]
    [Alias("FullName")]
    public string Path { get; set; } = "";

    [Parameter(HelpMessage = "Three-letter currency code. USD by default.")]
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
[Description(
    "Asks Delta to reimburse expenses caused by a disrupted Delta flight, with one receipt per expense (make them " +
    "with New-DeltaExpense), through Delta's own reimbursement form. This files a REAL claim with Delta, which opens " +
    "a case and writes to the email address. -WhatIf shows what would be filed and sends nothing; the command asks " +
    "before filing unless -Confirm:$false is given, which a non-interactive session needs. Needs no Delta sign-in; " +
    "Delta's form is for US and Canadian residents only.")]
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
    [Parameter(Mandatory = true, HelpMessage = "The expenses, 1 to 10, each made with New-DeltaExpense.")] public Expense[] Expense { get; set; } = [];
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
        var problems = ReimbursementRules.Check(request);
        if (problems.Count > 0)
        {
            var e = new DeltaValidationException(problems);
            WriteError(new ErrorRecord(e, "DeltaInvalidRequest", ErrorCategory.InvalidData, ConfirmationNumber)
            {
                ErrorDetails = new ErrorDetails("Nothing was sent to Delta. " + string.Join(" ", problems)),
            });
            return;
        }
        var total = string.Join(", ", Expense.GroupBy(x => x.Currency.ToUpperInvariant()).Select(g => $"{g.Sum(x => x.Amount):0.##} {g.Key}"));
        var what = $"{Expense.Length} expense(s) totalling {total} for {Airline.ToUpperInvariant()} {DeltaClient.FlightNumberOf(FlightNumber)} " +
                   $"{Origin.ToUpperInvariant()}-{Destination.ToUpperInvariant()} on {FlightDate:yyyy-MM-dd}, confirmation {ConfirmationNumber.ToUpperInvariant()}; Delta writes to {Email}";
        if (!ShouldProcess(what, "File a reimbursement request with Delta")) return;
        var filed = Run(ct => Client.SubmitReimbursementAsync(request, ct: ct), ConfirmationNumber);
        if (filed is not null) WriteObject(filed);
    }
}
