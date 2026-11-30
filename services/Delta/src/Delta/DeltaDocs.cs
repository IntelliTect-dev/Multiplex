namespace Multiplex.Sites.Delta;

/// <summary>
/// The descriptions the MCP tools and the PowerShell commands share, so both say the same thing.
/// </summary>
public static class DeltaDocs
{
    public const string FindTrip =
        "Finds a Delta booking by its confirmation number and a passenger's name, as Delta's reimbursement form does, " +
        "and lists its flights (date, airports, flight number, ticket numbers). Use it to fill in the flight for " +
        "delta_request_reimbursement. Needs no Delta sign-in. An empty list means Delta found no such booking.";

    public const string FormOptions =
        "What Delta's reimbursement form accepts: expense types, currencies, the most expenses per request, file " +
        "types and sizes, and the state or province codes for a country. Read-only.";

    public const string RequestReimbursement =
        "Asks Delta to reimburse expenses caused by a disrupted Delta flight (a hotel, meals, transportation), with one " +
        "receipt file per expense, through Delta's own reimbursement form at delta.com/reimbursement. This files a REAL " +
        "claim with Delta, which opens a case and writes to the email address. Needs no Delta sign-in. Delta's form is " +
        "for US and Canadian residents only. Up to 10 expenses; each receipt is jpeg, jpg, png, pdf, ppt, pptx, csv, " +
        "docx, doc, xlsx or xls, at most 20 MB, and at most 20 MB for all receipts together. Two-step: the first call " +
        "(no confirm_token) checks everything, uploads nothing and returns a preview plus a confirm_token; show the " +
        "preview to the person, and only if they agree, call again with exactly the same arguments plus the token. " +
        "Never send the same request twice: if a result says Delta may have filed it, tell the person to check their " +
        "email for Delta's case number instead.";

    public const string ConfirmationNumber = "The six-character booking reference (confirmation number), such as ABC123.";
    public const string FirstName = "The passenger's first name, as on the booking.";
    public const string LastName = "The passenger's last name, as on the booking.";
    public const string MiddleName = "The passenger's middle name, when they have one.";
    public const string TicketNumber = "The 13-digit ticket number, starting 006 for Delta tickets. Optional; drop a 14th digit.";
    public const string Email = "Where Delta should write about the case.";
    public const string PhoneNumber = "A phone number, digits only (4 to 23).";
    public const string PhoneCountry = "The phone's country as a two-letter code. Defaults to the address's country.";
    public const string AddressLine1 = "Street address, at most 40 characters.";
    public const string AddressLine2 = "Apartment, suite and so on, at most 40 characters.";
    public const string City = "City, at most 40 characters.";
    public const string State = "The two-letter state or province code, such as WA or BC (see delta_reimbursement_form_options).";
    public const string PostalCode = "ZIP or postal code.";
    public const string Country = "US or CA: Delta's form is for US and Canadian residents only.";
    public const string SkyMilesNumber = "The SkyMiles (or partner frequent flyer) number, when the person has one.";
    public const string LoyaltyProgram = "The frequent flyer program the number belongs to. DL (SkyMiles) by default.";
    public const string FlightDate = "The disrupted flight's departure date, yyyy-MM-dd.";
    public const string Origin = "The disrupted flight's departure airport, a three-letter code such as LAX.";
    public const string Destination = "The disrupted flight's arrival airport, a three-letter code such as SEA.";
    public const string FlightNumber = "The flight number without the airline code, such as 123.";
    public const string Airline = "The airline code that sold the flight. DL by default.";
    public const string PassengersAffected = "How many passengers were affected, 1 to 9. 1 by default.";
    public const string Expenses =
        "One entry per expense, 1 to 10, each with its own receipt: type (Hotel, Transportation or Meal), amount " +
        "(positive, at most two decimals), currency (three letters, such as USD), file_name (with its extension) and " +
        "content_base64 (the receipt file's bytes, base64-encoded).";
    public const string CountryForStates = "The country whose states or provinces to list: US or CA. US by default.";
}
