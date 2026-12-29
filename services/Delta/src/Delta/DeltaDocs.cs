namespace Multiplex.Sites.Delta;

/// <summary>
/// Every description the MCP tools and the PowerShell commands show, so both say the same thing. A host defines no
/// description text of its own (#305): host-only text, such as the confirm step's token, is here too.
/// </summary>
public static class DeltaDocs
{
    // Which connector answers a flight question is the owner's decision (#492); GoogleFlightsDocs and TripItDocs say the same.
    private const string FlexibleDatesRouting =
        " For prices in miles, or Delta alone, use this first. For cash fares, use the Google Flights connector's " +
        "get_date_grid or get_price_graph first when it is connected and they are available, because they cover every " +
        "airline; when they are not available, use this and say that it covers Delta only.";

    public const string FindTrip =
        "Finds a Delta booking by its confirmation number and a passenger's name, as Delta's reimbursement form does, " +
        "and lists its flights (date, airports, flight number, ticket numbers). Use it to fill in the flight for " +
        "delta_request_reimbursement. Needs no Delta sign-in. An empty list means Delta found no such booking. " +
        "When the person asks about a trip by its confirmation number, check TripIt too when it is connected " +
        "(tripit_get_upcoming_itinerary lists confirmation numbers). For a Delta itinerary Delta's details win; tell the " +
        "person about every difference between the two.";

    private const string Trip =
        "Shows one Delta booking as Delta's My Trips page does: each flight with its flight number, operating airline, " +
        "airports, scheduled local departure and arrival, through-flight stops, cabin, fare basis (its first letter is " +
        "the booking class), aircraft, terminals and status; and each passenger's ticket numbers, seat on each flight " +
        "and check-in status. Give the confirmation number and one passenger's first and last name as on the ticket. " +
        "It opens Delta's trip page in the server's browser, as a person would, so it takes about a minute. Read-only: " +
        "it changes nothing. found is false when Delta has no booking with that number and name. For the flights and " +
        "ticket numbers alone (to file a reimbursement), delta_find_trip is quicker.";
    public const string GetTrip = Trip + " Needs no Delta sign-in.";
    public const string SkyMilesGetTrip = Trip + " Runs on the person's saved Delta browser profile.";
    public const string SkyMilesListTrips =
        "Lists the signed-in person's upcoming Delta trips, as Delta's My Trips page does: each trip's confirmation " +
        "number, first departure airport and scheduled local departure. Use delta_skymiles_get_trip with a confirmation " +
        "number for its flights, seats and tickets. Opens Delta's page on the person's saved Delta browser profile, so " +
        "it takes about a minute, and needs Delta to still have them signed in (about 30 minutes after they connect). " +
        "Read-only.";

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

    public const string SkyMilesPrepareBooking =
        "Prepares a Delta booking from a Google Flights \"Book with Delta\" link, without booking: opens the link in " +
        "Delta's own page on the person's saved Delta browser profile and stops at Delta's trip summary. Returns each " +
        "flight (number, operating airline, times, booking class, brand, aircraft), the fare basis, whether the fare is " +
        "refundable or changeable, seats left at this price, the total with base fare and taxes, any change from the " +
        "price Google showed, and the link for the person to open in their own browser to choose seats and pay. " +
        "Nothing is bought, paid or changed; like any visit to the link, Delta's page starts a shopping cart. Takes about a minute, and needs Delta to still have the person signed in.";

    public const string DeltaLink =
        "The delta.com address that Google Flights' \"Book with Delta\" button opens, starting " +
        "https://www.delta.com/flight-search/search and listing each flight (itinSegment).";

    public const string SkyMilesPreviewCancel =
        "Shows what cancelling a Delta booking would do, without cancelling: opens Delta's cancel page on the person's " +
        "saved Delta browser profile and reads its preview. Returns the flights, the passengers, whether the fare is " +
        "refundable or in the risk-free window, the total refund, and each refund option Delta offers (eCredit, or back " +
        "to the card), with amounts, fees, eCredit expiry and where the money goes, each with a one-time confirm_token " +
        "(5 minutes). Nothing is cancelled. Show the preview to the person before any cancel.";

    public const string SkyMilesCancelTrip =
        "Beta: built from recordings and replay tests, not yet proven live. CANCELS a Delta booking for real, through " +
        "Delta's own cancel call. Call it ONLY after the person has seen " +
        "delta_skymiles_preview_cancel's preview and said yes in the chat to one refund option. Needs that option's " +
        "confirm_token from the preview (valid 5 minutes, usable once). It reopens Delta's cancel page first and sends " +
        "nothing if the booking, the option or any amount has changed since the preview. Never call it on your own " +
        "initiative, to test, or to retry a failed cancel: when a result says Delta may have cancelled, have the person " +
        "check the booking on delta.com.";

    public const string RefundOption =
        "The refund option the person chose from the preview, such as ECREDIT or REFUND_TO_OFOP (back to the card).";

    public const string CancelConfirmToken =
        "The confirm_token the preview gave for the chosen refund option. Use it only after the person said yes in the chat.";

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

    public const string ConfirmToken =
        "Leave empty on the first call: nothing is sent to Delta and you get a preview plus a confirm_token. Show the " +
        "preview to the person; only if they agree, call again with exactly the same arguments and that confirm_token " +
        "(valid 5 minutes).";

    // One expense, as delta_request_reimbursement's expenses entries and New-DeltaExpense take it.
    public const string ExpenseType = "Hotel, Transportation or Meal.";
    public const string ExpenseAmount = "The amount, positive, with at most two decimal places.";
    public const string ExpenseCurrency = "Three-letter currency code, such as USD.";
    public const string ReceiptFileName = "The receipt's file name, with its extension (pdf, jpg, png, ...).";
    public const string ReceiptContentBase64 = "The receipt file's bytes, base64-encoded.";

    // The client's own wording, where a client method does only part of what a tool does.
    public const string States =
        "The state or province codes Delta's reimbursement form takes for a country code (US by default; the form " +
        "is for US and CA residents). Read-only.";
    public const string FormLimits =
        "What Delta's reimbursement form accepts: currencies, the most expenses per request, and receipt file types and " +
        "sizes. Read-only.";
    public const string SubmitReimbursement =
        "Files a REAL reimbursement claim with Delta through its own form: checks the request first and sends nothing " +
        "when a rule is broken, then uploads each receipt, opens a case and returns its number; Delta writes to the " +
        "claimant's email address. There is no confirm step here, so confirm with the person first. Never send the " +
        "same request twice: when the error says Delta may have filed it, have the person check their email instead.";

    // The PowerShell commands' own wording, where a command differs from the tool.
    public const string NewExpenseCommand =
        "Makes one expense, with its receipt file, for Request-DeltaReimbursement -Expense. Reads the file; sends nothing.";
    public const string ExpenseCurrencyCommand = "Three-letter currency code. USD by default.";
    public const string ReceiptPath =
        "The receipt file: jpeg, jpg, png, pdf, ppt, pptx, csv, docx, doc, xlsx or xls, at most 20 MB.";
    public const string RequestReimbursementCommand =
        "Asks Delta to reimburse expenses caused by a disrupted Delta flight, with one receipt per expense (make them " +
        "with New-DeltaExpense), through Delta's own reimbursement form. This files a REAL claim with Delta, which opens " +
        "a case and writes to the email address. -WhatIf shows what would be filed and sends nothing; the command asks " +
        "before filing unless -Confirm:$false is given, which a non-interactive session needs. Needs no Delta sign-in; " +
        "Delta's form is for US and Canadian residents only.";
    public const string ExpenseObjects = "The expenses, 1 to 10, each made with New-DeltaExpense.";

    // The SkyMiles (signed-in) connector, delta-skymiles (#343).
    public const string SkyMilesAccount =
        "The signed-in person's Delta SkyMiles account: SkyMiles number, name, miles balance, Medallion status and " +
        "tier code, Medallion qualifying miles, Million Miler, member since, home airport, co-brand cards and Sky Club " +
        "membership. Read-only.";
    // Flight search, on both connectors (#496): Delta's own page, in the server's browser.
    private const string InDeltasPage =
        " It runs in Delta's own Book a Flight page in the server's browser, as a person would, so it takes about a " +
        "minute. One-way and round trips only (not multi-city yet). Read-only. Delta refuses rapid searches, so the " +
        "server runs one Delta search every 30 seconds at most and 6 in 10 minutes, and stops for 30 minutes when Delta " +
        "refuses: search few dates, and use the price calendar or flexible dates instead of many single-day searches.";
    private const string Search =
        "Searches Delta flights as delta.com does: one way (one flight) or round trip (two " +
        "flights, the second back to the first's origin). Prices in cash or in SkyMiles (award fares, with taxes in " +
        "cash). Basic Economy and refundable-only are off unless asked. For each itinerary it lists the flights and the " +
        "fare in each cabin brand (Main, Comfort, First, Premium Select, Delta One) with seats left, booking classes, " +
        "refundability and whether a Global or Regional Upgrade Certificate can be used, where Delta shows it." + InDeltasPage +
        " For cash fares and to compare airlines, use the Google Flights connector's search_flights when it is " +
        "connected. A Delta flight is bought from Delta itself (delta.com).";
    private const string Calendar =
        "Delta's price calendar: the lowest fare for each day over about five weeks around the " +
        "search's dates, in cash or miles, as delta.com shows it. Use it to find the cheapest day, or award availability " +
        "across days." + InDeltasPage + FlexibleDatesRouting;
    private const string Flexible =
        "Delta's \"My dates are flexible\" grid: each outbound day within 3 days of the first " +
        "flight's date against each return day around the second's, with the lowest fare of each pair, in cash or miles." +
        InDeltasPage + FlexibleDatesRouting;
    private const string AsTheMember =
        " It searches in the person's saved Delta browser profile: while Delta still has them signed in (about 30 " +
        "minutes after they connect), Delta prices as the member, with Medallion pricing and upgrade-certificate data; " +
        "after that, as a guest. The answer's priced_as says which. Certificate status is real only when priced_as is " +
        "member: as a guest it reads None.";
    private const string AsAGuest =
        " It needs no Delta sign-in: Delta prices as for a guest, and shows no upgrade-certificate (GUC/RUC) offers to a " +
        "guest, so certificate status reads None; check certificates with the Delta SkyMiles connector, signed in.";
    public const string SearchFlights = Search + AsAGuest +
        " Use it for prices in miles, award seats and searches of Delta alone.";
    public const string PriceCalendar = Calendar + AsAGuest;
    public const string FlexibleDates = Flexible + AsAGuest;
    public const string SkyMilesSearchFlights = Search + AsTheMember +
        " Use it for prices in miles, award seats, upgrade certificates (GUC or RUC) and searches of Delta alone.";
    public const string SkyMilesPriceCalendar = Calendar + AsTheMember;
    public const string SkyMilesFlexibleDates = Flexible + AsTheMember;
    public const string Flights =
        "The flights, in order: each with origin, destination (three-letter airport codes) and date (yyyy-MM-dd). One " +
        "for one way; two, the second returning to the first's origin, for a round trip.";
    public const string SearchOrigin = "Where the flight leaves from: a three-letter airport code such as SEA.";
    public const string SearchDestination = "Where the flight goes: a three-letter airport code such as ICN.";
    public const string SearchDate = "The day the flight leaves, yyyy-MM-dd.";
    public const string PriceInMiles = "Price in SkyMiles (award fares) instead of cash. False by default.";
    public const string Adults = "How many adults, 1 to 9. 1 by default.";
    public const string Brand =
        "The cabin brand to sort and price by: MAIN (Main), DCP (Comfort), FIRST (First), DPPS (Premium Select) or D1 " +
        "(Delta One). MAIN by default.";
    public const string IncludeBasic = "Also show Basic Economy fares. False by default.";
    public const string RefundableOnly = "Only refundable fares. False by default.";
    public const string NonstopOnly = "Only nonstop flights. False by default.";
    public const string ResultsPage = "The page of results. Only 1, the first page, for now. 1 by default.";
}
