using System.Text.RegularExpressions;

namespace Multiplex.Sites.Delta;

/// <summary>
/// The rules Delta's form applies before it lets a person submit (its script and content, docs/protocol.md). The
/// client checks them first so a bad request never reaches Delta, and never leaves receipts uploaded for nothing.
/// </summary>
public static partial class ReimbursementRules
{
    public const int MaxExpenses = 10;
    public const long MaxFileBytes = 20L * 1024 * 1024;
    public const long MaxTotalBytes = 20L * 1024 * 1024;
    public const int MaxPassengers = 9;

    private static readonly Dictionary<string, string> s_contentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpeg"] = "image/jpeg",
        [".jpg"] = "image/jpeg",
        [".png"] = "image/png",
        [".pdf"] = "application/pdf",
        [".ppt"] = "application/vnd.ms-powerpoint",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".csv"] = "text/csv",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".doc"] = "application/msword",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".xls"] = "application/vnd.ms-excel",
    };

    /// <summary>The file types Delta accepts, as its form lists them.</summary>
    public static IReadOnlyList<string> AllowedFileTypes { get; } = ["jpeg", "jpg", "png", "pdf", "ppt", "pptx", "csv", "docx", "doc", "xlsx", "xls"];

    /// <summary>The content type for a file Delta accepts, or <c>null</c> for any other file.</summary>
    public static string? ContentTypeOf(string fileName) =>
        s_contentTypes.TryGetValue(Path.GetExtension(fileName ?? ""), out var type) ? type : null;

    /// <summary>Every rule the request breaks, one sentence each; empty when it is valid.</summary>
    public static IReadOnlyList<string> Check(ReimbursementRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var problems = new List<string>();
        CheckClaimant(request.Claimant, problems);
        CheckFlight(request.Flight, problems);
        CheckExpenses(request.Expenses, problems);
        if (request.PassengersImpacted is < 1 or > MaxPassengers)
            problems.Add($"The number of passengers affected must be 1 to {MaxPassengers}.");
        return problems;
    }

    /// <summary>Throws <see cref="DeltaValidationException"/> listing every problem, when there is one.</summary>
    public static void Validate(ReimbursementRequest request)
    {
        var problems = Check(request);
        if (problems.Count > 0) throw new DeltaValidationException(problems);
    }

    private static void CheckClaimant(Claimant? c, List<string> problems)
    {
        if (c is null)
        {
            problems.Add("The person asking to be reimbursed is missing.");
            return;
        }
        Required(c.FirstName, "first name", problems);
        Required(c.LastName, "last name", problems);
        if (string.IsNullOrWhiteSpace(c.Email) || !EmailPattern().IsMatch(c.Email.Trim()))
            problems.Add("The email address is not valid; Delta writes back to it.");
        if (!PhonePattern().IsMatch(Digits(c.PhoneNumber)))
            problems.Add("The phone number must have 4 to 23 digits.");
        if (c.SkyMilesNumber is { } sky && sky.Trim().Length > 0 && !SkyMilesPattern().IsMatch(sky.Trim()))
            problems.Add("The SkyMiles number must be digits only.");
        if (c.PhoneCountryCode is { } phoneCountry && phoneCountry.Trim().Length > 0 && !CountryPattern().IsMatch(phoneCountry.Trim()))
            problems.Add("The phone's country must be a two-letter code, such as US.");
        if (!CarrierPattern().IsMatch((c.LoyaltyProgramCode ?? "DL").Trim()))
            problems.Add("The frequent flyer program must be its two-character airline code, such as DL.");
        var a = c.Address;
        if (a is null)
        {
            problems.Add("The mailing address is missing.");
            return;
        }
        Required(a.Line1, "address line 1", problems);
        Required(a.City, "city", problems);
        Required(a.PostalCode, "postal code", problems);
        if (string.IsNullOrWhiteSpace(a.StateCode) || a.StateCode.Trim().Length != 2)
            problems.Add("The state or province must be its two-letter code, such as WA or BC.");
        var country = (a.CountryCode ?? "").Trim().ToUpperInvariant();
        if (country is not ("US" or "CA"))
            problems.Add("Delta's reimbursement form is for US and Canadian residents only: the address's country must be US or CA.");
        foreach (var (value, label) in new[] { (a.Line1, "Address line 1"), (a.Line2, "Address line 2"), (a.City, "The city") })
        {
            if (value is { Length: > 40 }) problems.Add($"{label} is longer than Delta's 40 characters.");
        }
    }

    private static void CheckFlight(DisruptedFlight? f, List<string> problems)
    {
        if (f is null)
        {
            problems.Add("The flight is missing.");
            return;
        }
        if (!ConfirmationPattern().IsMatch((f.ConfirmationNumber ?? "").Trim()))
            problems.Add("The confirmation number must be the six letters and digits of the booking reference.");
        if (f.TicketNumber is { } ticket && ticket.Trim().Length > 0 && !TicketPattern().IsMatch(Digits(ticket)))
            problems.Add("The ticket number must be 13 digits (drop a 14th digit, as Delta's form says).");
        if (!AirportPattern().IsMatch((f.OriginAirportCode ?? "").Trim()))
            problems.Add("The origin must be a three-letter airport code.");
        if (!AirportPattern().IsMatch((f.DestinationAirportCode ?? "").Trim()))
            problems.Add("The destination must be a three-letter airport code.");
        if (!FlightNumberPattern().IsMatch((f.FlightNumber ?? "").Trim()))
            problems.Add("The flight number must be 1 to 4 digits, without the airline code.");
        if (!CarrierPattern().IsMatch((f.CarrierCode ?? "").Trim()))
            problems.Add("The airline must be its two-character code, such as DL.");
    }

    private static void CheckExpenses(IReadOnlyList<Expense>? expenses, List<string> problems)
    {
        if (expenses is null || expenses.Count == 0)
        {
            problems.Add("At least one expense, with its receipt, is needed.");
            return;
        }
        if (expenses.Count > MaxExpenses) problems.Add($"Delta takes at most {MaxExpenses} expenses in one request.");
        long total = 0;
        for (var i = 0; i < expenses.Count; i++)
        {
            var e = expenses[i];
            var n = i + 1;
            if (e is null)
            {
                problems.Add($"Expense {n} is missing.");
                continue;
            }
            if (e.Amount <= 0 || decimal.Round(e.Amount, 2) != e.Amount)
                problems.Add($"Expense {n}: the amount must be more than zero, with at most two decimal places.");
            if (!CurrencyPattern().IsMatch((e.Currency ?? "").Trim()))
                problems.Add($"Expense {n}: the currency must be a three-letter code, such as USD.");
            if (e.Receipt is null)
            {
                problems.Add($"Expense {n}: the receipt is missing; Delta needs one for each expense.");
                continue;
            }
            if (string.IsNullOrWhiteSpace(e.Receipt.FileName) || ContentTypeOf(e.Receipt.FileName) is null)
                problems.Add($"Expense {n}: \"{e.Receipt.FileName}\" is not a file type Delta accepts ({string.Join(", ", AllowedFileTypes)}).");
            if (e.Receipt.Content.Length == 0) problems.Add($"Expense {n}: the receipt file is empty.");
            if (e.Receipt.Content.Length > MaxFileBytes) problems.Add($"Expense {n}: the receipt is larger than Delta's 20 MB.");
            total += e.Receipt.Content.Length;
        }
        if (total > MaxTotalBytes) problems.Add("The receipts add up to more than Delta's 20 MB for all files together.");
    }

    private static void Required(string? value, string label, List<string> problems)
    {
        if (string.IsNullOrWhiteSpace(value)) problems.Add($"The {label} is missing.");
    }

    internal static string Digits(string? value) => new((value ?? "").Where(char.IsAsciiDigit).ToArray());

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex EmailPattern();

    [GeneratedRegex("^[0-9]{4,23}$")]
    private static partial Regex PhonePattern();

    [GeneratedRegex("^[0-9]{4,20}$")]
    private static partial Regex SkyMilesPattern();

    [GeneratedRegex("^[A-Za-z0-9]{6}$")]
    private static partial Regex ConfirmationPattern();

    [GeneratedRegex("^[0-9]{13}$")]
    private static partial Regex TicketPattern();

    [GeneratedRegex("^[A-Za-z]{3}$")]
    private static partial Regex AirportPattern();

    [GeneratedRegex("^[0-9]{1,4}$")]
    private static partial Regex FlightNumberPattern();

    [GeneratedRegex("^[A-Za-z0-9]{2}$")]
    private static partial Regex CarrierPattern();

    [GeneratedRegex("^[A-Za-z]{3}$")]
    private static partial Regex CurrencyPattern();

    [GeneratedRegex("^[A-Za-z]{2}$")]
    private static partial Regex CountryPattern();
}
