using System.ComponentModel;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Multiplex.Sites.Delta;
using Multiplex.Server.Mcp;
using Docs = Multiplex.Sites.Delta.DeltaDocs;

namespace Multiplex.Web.Services.Delta;

/// <summary>
/// Delta at <c>/delta/mcp</c>: thin wrappers over the Delta library, which the PowerShell commands share. The library
/// reads the arguments (<see cref="ReimbursementInput"/>), builds the preview (<see cref="ReimbursementPreview"/>),
/// words the errors (<see cref="DeltaFailure"/>) and describes the tools (<see cref="DeltaDocs"/>); this class maps
/// arguments in and JSON out, and runs the confirm step. No tool here needs a Delta sign-in: the reimbursement form never uses one, and
/// the searches and the trip lookup run as a guest, or as the person while they are signed in, in Delta's own page in the server's browser (<see cref="DeltaSearch"/>, #496).
/// <c>delta_request_reimbursement</c> files a real claim, so it takes the confirm step (<see cref="ConfirmTokens"/>).
/// </summary>
[McpServerToolType]
[McpEndpoint(DeltaServiceRegistration.Slug)]
public sealed class DeltaTools(DeltaClient client, ConfirmTokens confirmTokens, IHttpContextAccessor httpContext, IDeltaSearchPage searchPage,
    IDeltaTripPage tripPage)
{
    /// <summary>The person's saved Delta profile when they are signed in to Delta; null searches as a guest.</summary>
    private DeltaPageProfile? Profile() => DeltaServiceRegistration.ProfileOf(httpContext.HttpContext?.User);

    internal const string RequestTool = "delta_request_reimbursement";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    [McpServerTool(Name = "delta_search_flights", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.SearchFlights)]
    public Task<string> SearchFlights(
        [Description(Docs.Flights)] SearchLegInput[] flights,
        [Description(Docs.PriceInMiles)] bool price_in_miles = false,
        [Description(Docs.Adults)] int adults = 1,
        [Description(Docs.Brand)] string brand = "MAIN",
        [Description(Docs.IncludeBasic)] bool include_basic = false,
        [Description(Docs.RefundableOnly)] bool refundable_only = false,
        [Description(Docs.NonstopOnly)] bool nonstop_only = false,
        [Description(Docs.ResultsPage)] int page = 1,
        CancellationToken ct = default) =>
        DeltaSearch.FlightsAsync(searchPage,
            DeltaSearch.Build(flights, price_in_miles, adults, brand, include_basic, refundable_only, nonstop_only, page), Profile(), ct);

    [McpServerTool(Name = "delta_price_calendar", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.PriceCalendar)]
    public Task<string> PriceCalendar(
        [Description(Docs.Flights)] SearchLegInput[] flights,
        [Description(Docs.PriceInMiles)] bool price_in_miles = false,
        [Description(Docs.Brand)] string brand = "MAIN",
        [Description(Docs.IncludeBasic)] bool include_basic = false,
        [Description(Docs.NonstopOnly)] bool nonstop_only = false,
        CancellationToken ct = default) =>
        DeltaSearch.CalendarAsync(searchPage, DeltaSearch.Build(flights, price_in_miles, 1, brand, include_basic, false, nonstop_only, 1), Profile(), ct);

    [McpServerTool(Name = "delta_flexible_dates", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.FlexibleDates)]
    public Task<string> FlexibleDates(
        [Description(Docs.Flights)] SearchLegInput[] flights,
        [Description(Docs.PriceInMiles)] bool price_in_miles = false,
        [Description(Docs.Brand)] string brand = "MAIN",
        [Description(Docs.IncludeBasic)] bool include_basic = false,
        [Description(Docs.NonstopOnly)] bool nonstop_only = false,
        CancellationToken ct = default) =>
        DeltaSearch.FlexibleDatesAsync(searchPage, DeltaSearch.Build(flights, price_in_miles, 1, brand, include_basic, false, nonstop_only, 1), Profile(), ct);

    [McpServerTool(Name = "delta_find_trip", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.FindTrip)]
    public Task<string> FindTrip(
        [Description(Docs.ConfirmationNumber)] string confirmation_number,
        [Description(Docs.FirstName)] string first_name,
        [Description(Docs.LastName)] string last_name,
        [Description(Docs.TicketNumber)] string? ticket_number = null,
        CancellationToken ct = default) =>
        RunAsync(async () =>
        {
            var trips = await client.FindTripAsync(confirmation_number, first_name, last_name, ticket_number, ct).ConfigureAwait(false);
            return Serialize(new
            {
                found = trips.Count,
                trips = trips.Select(t => new
                {
                    confirmation_number = t.ConfirmationNumber,
                    flights = t.Segments.Select(s => new
                    {
                        date = s.DepartureDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        origin = s.OriginAirportCode,
                        destination = s.DestinationAirportCode,
                        airline = s.CarrierCode,
                        flight_number = s.FlightNumber,
                        ticket_numbers = s.TicketNumbers,
                    }),
                }),
            });
        });

    [McpServerTool(Name = "delta_get_trip", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.GetTrip)]
    public Task<string> GetTrip(
        [Description(Docs.ConfirmationNumber)] string confirmation_number,
        [Description(Docs.FirstName)] string first_name,
        [Description(Docs.LastName)] string last_name,
        CancellationToken ct = default) =>
        DeltaTripAnswers.TripAsync(tripPage, confirmation_number, first_name, last_name, Profile(), ct);

    [McpServerTool(Name = "delta_reimbursement_form_options", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.FormOptions)]
    public Task<string> FormOptions(
        [Description(Docs.CountryForStates)] string country = "US",
        CancellationToken ct = default) =>
        RunAsync(async () =>
        {
            var limits = await client.GetFormLimitsAsync(ct).ConfigureAwait(false);
            var states = await client.GetStatesAsync(country, ct).ConfigureAwait(false);
            return Serialize(new
            {
                expense_types = Enum.GetNames<ExpenseType>(),
                max_expenses = limits.MaxExpenses,
                max_file_megabytes = limits.MaxFileBytes / (1024 * 1024),
                max_total_megabytes = limits.MaxTotalBytes / (1024 * 1024),
                file_types = limits.AllowedFileTypes,
                residence_countries = new[] { "US", "CA" },
                states = states.Select(s => new { code = s.Code, name = s.Name }),
                currencies = limits.Currencies,
            });
        });

    [McpServerTool(Name = RequestTool, ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description(Docs.RequestReimbursement)]
    public Task<string> RequestReimbursement(
        [Description(Docs.FirstName)] string first_name,
        [Description(Docs.LastName)] string last_name,
        [Description(Docs.Email)] string email,
        [Description(Docs.PhoneNumber)] string phone_number,
        [Description(Docs.AddressLine1)] string address_line1,
        [Description(Docs.City)] string city,
        [Description(Docs.State)] string state,
        [Description(Docs.PostalCode)] string postal_code,
        [Description(Docs.ConfirmationNumber)] string confirmation_number,
        [Description(Docs.FlightDate)] string flight_date,
        [Description(Docs.Origin)] string origin,
        [Description(Docs.Destination)] string destination,
        [Description(Docs.FlightNumber)] string flight_number,
        [Description(Docs.Expenses)] ExpenseInput[] expenses,
        [Description(Docs.Country)] string country = "US",
        [Description(Docs.AddressLine2)] string? address_line2 = null,
        [Description(Docs.MiddleName)] string? middle_name = null,
        [Description(Docs.PhoneCountry)] string? phone_country = null,
        [Description(Docs.SkyMilesNumber)] string? skymiles_number = null,
        [Description(Docs.TicketNumber)] string? ticket_number = null,
        [Description(Docs.Airline)] string airline = "DL",
        [Description(Docs.PassengersAffected)] int passengers_affected = 1,
        [Description(Docs.ConfirmToken)] string? confirm_token = null,
        CancellationToken ct = default) =>
        RunAsync(async () =>
        {
            var request = new ReimbursementRequest(
                new Claimant(first_name, last_name, email, phone_number,
                    new MailingAddress(address_line1, address_line2, city, state, postal_code, country),
                    middle_name, phone_country, skymiles_number),
                new DisruptedFlight(confirmation_number, ReimbursementInput.ParseFlightDate(flight_date), origin, destination, flight_number, airline, ticket_number),
                (expenses ?? []).Select((e, i) => e.ToExpense(i + 1)).ToArray(),
                passengers_affected);
            var preview = ReimbursementPreview.For(request);

            var arguments = new Dictionary<string, string?>
            {
                ["first_name"] = first_name, ["last_name"] = last_name, ["middle_name"] = middle_name, ["email"] = email,
                ["phone_number"] = phone_number, ["phone_country"] = phone_country, ["address_line1"] = address_line1,
                ["address_line2"] = address_line2, ["city"] = city, ["state"] = state, ["postal_code"] = postal_code,
                ["country"] = country, ["skymiles_number"] = skymiles_number, ["confirmation_number"] = confirmation_number,
                ["ticket_number"] = ticket_number, ["flight_date"] = flight_date, ["origin"] = origin,
                ["destination"] = destination, ["flight_number"] = flight_number, ["airline"] = airline,
                ["passengers_affected"] = passengers_affected.ToString(CultureInfo.InvariantCulture),
                // The token binds each receipt by its SHA-256, not its bytes: the same request, the same files.
                ["expenses"] = JsonSerializer.Serialize(request.Expenses.Select(e => new
                {
                    type = e.Type.ToString(),
                    amount = e.Amount.ToString(CultureInfo.InvariantCulture),
                    currency = e.Currency,
                    file_name = e.Receipt.FileName,
                    sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(e.Receipt.Content.Span)),
                })),
            };
            var caller = CallerKey();

            if (string.IsNullOrWhiteSpace(confirm_token))
            {
                return Serialize(new
                {
                    confirmation_required = true,
                    nothing_sent = true,
                    preview,
                    confirm_token = confirmTokens.Issue(caller, RequestTool, arguments),
                    expires_in_seconds = (int)ConfirmTokens.Lifetime.TotalSeconds,
                    next_step = $"Show the preview to the person and ask whether to file it with Delta. Only if they agree, call {RequestTool} again with exactly the same arguments plus this confirm_token.",
                });
            }

            confirmTokens.Redeem(confirm_token, caller, RequestTool, arguments);
            var filed = await client.SubmitReimbursementAsync(request, ct: ct).ConfigureAwait(false);
            return Serialize(new
            {
                filed = true,
                case_number = filed.CaseNumber,
                case_id = filed.CaseId,
                delta_writes_to = filed.Email,
                message = $"Delta opened case {filed.CaseNumber} and will write to {filed.Email ?? request.Claimant.Email}. Do not file this request again.",
            });
        });

    /// <summary>
    /// Whom a confirm token belongs to: the Multiplex person calling. A call from this machine without a token has
    /// no person (the host's own exemption), and shares one key.
    /// </summary>
    private string CallerKey() =>
        httpContext.HttpContext?.User.FindFirst(SiteClaims.Owner)?.Value is { Length: > 0 } owner ? owner : "local";

    private static string Serialize(object value) => JsonSerializer.Serialize(value, Json);

    /// <summary>Reports a failed Delta call as a tool error, in the words every Delta front end uses (<see cref="DeltaFailure"/>).</summary>
    private static async Task<string> RunAsync(Func<Task<string>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Exception e) when (DeltaFailure.From(e) is { } failure)
        {
            throw new McpException(failure.Message);
        }
    }
}

/// <summary>One expense as a tool caller sends it; <see cref="ReimbursementInput"/> reads it.</summary>
public sealed class ExpenseInput
{
    [Description(Docs.ExpenseType)]
    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [Description(Docs.ExpenseAmount)]
    [JsonPropertyName("amount")]
    public decimal Amount { get; set; }

    [Description(Docs.ExpenseCurrency)]
    [JsonPropertyName("currency")]
    public string Currency { get; set; } = "USD";

    [Description(Docs.ReceiptFileName)]
    [JsonPropertyName("file_name")]
    public string FileName { get; set; } = "";

    [Description(Docs.ReceiptContentBase64)]
    [JsonPropertyName("content_base64")]
    public string ContentBase64 { get; set; } = "";

    internal Expense ToExpense(int number) => ReimbursementInput.ParseExpense(number, Type, Amount, Currency, FileName, ContentBase64);
}
