namespace Multiplex.Sites.Delta;

/// <summary>What Delta's form reimburses. The names are the values Delta's form sends.</summary>
public enum ExpenseType
{
    Hotel,
    Transportation,
    Meal,
}

/// <summary>A receipt file. Delta accepts jpeg, jpg, png, pdf, ppt, pptx, csv, docx, doc, xlsx and xls.</summary>
public sealed record Receipt(string FileName, ReadOnlyMemory<byte> Content)
{
    /// <summary>The content type the file is uploaded with, from its extension.</summary>
    public string ContentType => ReimbursementRules.ContentTypeOf(FileName) ?? "application/octet-stream";
}

/// <summary>One expense and the receipt that proves it.</summary>
/// <param name="Amount">Positive, with at most two decimal places.</param>
/// <param name="Currency">An ISO 4217 code from Delta's list, such as USD.</param>
public sealed record Expense(ExpenseType Type, decimal Amount, string Currency, Receipt Receipt);

/// <summary>A postal address. Delta's form takes US and Canadian residents only.</summary>
/// <param name="StateCode">The two-letter state or province code.</param>
/// <param name="CountryCode">US or CA.</param>
public sealed record MailingAddress(string Line1, string? Line2, string City, string StateCode, string PostalCode, string CountryCode = "US");

/// <summary>The person asking to be reimbursed. Delta writes back to the email address.</summary>
/// <param name="PhoneNumber">Digits only, 4 to 23 of them (Delta's own rule).</param>
/// <param name="PhoneCountryCode">The phone's country, as a two-letter code. Defaults to the address's country.</param>
/// <param name="SkyMilesNumber">Optional: the frequent flyer number, which Delta uses to find the account.</param>
/// <param name="LoyaltyProgramCode">The frequent flyer program the number belongs to; DL (SkyMiles) by default.</param>
public sealed record Claimant(
    string FirstName,
    string LastName,
    string Email,
    string PhoneNumber,
    MailingAddress Address,
    string? MiddleName = null,
    string? PhoneCountryCode = null,
    string? SkyMilesNumber = null,
    string LoyaltyProgramCode = "DL");

/// <summary>The disrupted flight.</summary>
/// <param name="ConfirmationNumber">The six-character booking reference.</param>
/// <param name="TicketNumber">The 13-digit ticket number, when known.</param>
/// <param name="CarrierCode">The airline that sold the flight; DL by default.</param>
/// <param name="FlightNumber">The flight number without the airline code, such as 123.</param>
public sealed record DisruptedFlight(
    string ConfirmationNumber,
    DateOnly DepartureDate,
    string OriginAirportCode,
    string DestinationAirportCode,
    string FlightNumber,
    string CarrierCode = "DL",
    string? TicketNumber = null);

/// <summary>Everything Delta's reimbursement form asks for.</summary>
/// <param name="PassengersImpacted">1 to 9.</param>
/// <param name="Expenses">1 to 10, each with its own receipt.</param>
public sealed record ReimbursementRequest(Claimant Claimant, DisruptedFlight Flight, IReadOnlyList<Expense> Expenses, int PassengersImpacted = 1);

/// <summary>Delta's answer to a filed request: the case it opened.</summary>
/// <param name="CaseNumber">The number Delta shows the person and quotes in its emails.</param>
/// <param name="CaseId">Delta's internal id for the case.</param>
/// <param name="Email">Where Delta says it will write.</param>
public sealed record ReimbursementCase(string CaseNumber, string CaseId, string? Email);

/// <summary>A booking found by its confirmation number.</summary>
public sealed record Trip(string ConfirmationNumber, IReadOnlyList<FlightSegment> Segments);

/// <summary>One flight of a booking, as Delta's trip lookup gives it.</summary>
public sealed record FlightSegment(
    string OriginAirportCode,
    string DestinationAirportCode,
    DateOnly DepartureDate,
    string CarrierCode,
    string FlightNumber,
    IReadOnlyList<string> TicketNumbers);

/// <summary>A code and what Delta calls it (a country, state, airline or currency).</summary>
public sealed record DeltaOption(string Code, string Name);

/// <summary>What Delta's form accepts, read from Delta's own content (docs/protocol.md).</summary>
public sealed record ReimbursementFormLimits(
    int MaxExpenses,
    long MaxFileBytes,
    long MaxTotalBytes,
    IReadOnlyList<string> AllowedFileTypes,
    IReadOnlyList<string> Currencies);
