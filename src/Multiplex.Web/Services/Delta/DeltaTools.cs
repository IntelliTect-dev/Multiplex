using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Multiplex.Sites.Delta;
using Multiplex.Web.Mcp;
using Docs = Multiplex.Sites.Delta.DeltaDocs;

namespace Multiplex.Web.Services.Delta;

/// <summary>
/// Delta at <c>/delta/mcp</c>: thin wrappers over <see cref="DeltaClient"/>, with the descriptions the PowerShell
/// commands share (<see cref="DeltaDocs"/>). No Delta sign-in: the reimbursement form works without one.
/// <c>delta_request_reimbursement</c> files a real claim, so it takes the confirm step (<see cref="ConfirmTokens"/>).
/// </summary>
[McpServerToolType]
[McpEndpoint(DeltaServiceRegistration.Slug)]
public sealed class DeltaTools(DeltaClient client, ConfirmTokens confirmTokens, IHttpContextAccessor httpContext)
{
    internal const string RequestTool = "delta_request_reimbursement";

    private const string ConfirmTokenHelp =
        "Leave empty on the first call: nothing is sent to Delta and you get a preview plus a confirm_token. Show the " +
        "preview to the person; only if they agree, call again with exactly the same arguments and that confirm_token " +
        "(valid 5 minutes).";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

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
        [Description(ConfirmTokenHelp)] string? confirm_token = null,
        CancellationToken ct = default) =>
        RunAsync(async () =>
        {
            var request = new ReimbursementRequest(
                new Claimant(first_name, last_name, email, phone_number,
                    new MailingAddress(address_line1, address_line2, city, state, postal_code, country),
                    middle_name, phone_country, skymiles_number),
                new DisruptedFlight(confirmation_number, ParseDate(flight_date), origin, destination, flight_number, airline, ticket_number),
                (expenses ?? []).Select((e, i) => e.ToExpense(i + 1)).ToArray(),
                passengers_affected);
            ReimbursementRules.Validate(request);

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
                    preview = Preview(request),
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

    /// <summary>What the person agrees to: every value that goes to Delta, and each receipt by name and size.</summary>
    internal static string Preview(ReimbursementRequest r)
    {
        var c = r.Claimant;
        var a = c.Address;
        var f = r.Flight;
        var text = new StringBuilder();
        text.AppendLine("Will file this reimbursement request with Delta (a real claim; Delta opens a case and writes to the email address):");
        text.AppendLine(CultureInfo.InvariantCulture, $"- From: {string.Join(' ', new[] { c.FirstName, c.MiddleName, c.LastName }.Where(n => !string.IsNullOrWhiteSpace(n)))}, {c.Email}, phone {c.PhoneNumber}");
        text.AppendLine(CultureInfo.InvariantCulture, $"- Address: {a.Line1}{(string.IsNullOrWhiteSpace(a.Line2) ? "" : ", " + a.Line2)}, {a.City}, {a.StateCode.ToUpperInvariant()} {a.PostalCode}, {a.CountryCode.ToUpperInvariant()}");
        if (!string.IsNullOrWhiteSpace(c.SkyMilesNumber)) text.AppendLine(CultureInfo.InvariantCulture, $"- Frequent flyer: {c.LoyaltyProgramCode} {c.SkyMilesNumber}");
        text.AppendLine(CultureInfo.InvariantCulture,
            $"- Flight: {f.CarrierCode.ToUpperInvariant()} {DeltaClient.FlightNumberOf(f.FlightNumber)} {f.OriginAirportCode.ToUpperInvariant()} to {f.DestinationAirportCode.ToUpperInvariant()} on {f.DepartureDate:yyyy-MM-dd}, confirmation {f.ConfirmationNumber.ToUpperInvariant()}{(string.IsNullOrWhiteSpace(f.TicketNumber) ? "" : ", ticket " + f.TicketNumber)}");
        text.AppendLine(CultureInfo.InvariantCulture, $"- Passengers affected: {r.PassengersImpacted}");
        text.AppendLine(CultureInfo.InvariantCulture, $"- Expenses ({r.Expenses.Count}):");
        foreach (var (e, i) in r.Expenses.Select((e, i) => (e, i)))
        {
            text.AppendLine(CultureInfo.InvariantCulture,
                $"  {i + 1}. {e.Type} {e.Amount.ToString("0.##", CultureInfo.InvariantCulture)} {e.Currency.ToUpperInvariant()}, receipt \"{e.Receipt.FileName}\" ({Size(e.Receipt.Content.Length)})");
        }
        foreach (var total in r.Expenses.GroupBy(e => e.Currency.ToUpperInvariant()))
            text.AppendLine(CultureInfo.InvariantCulture, $"- Total {total.Key}: {total.Sum(e => e.Amount).ToString("0.##", CultureInfo.InvariantCulture)}");
        return text.ToString().TrimEnd();
    }

    private static string Size(long bytes) =>
        bytes >= 1024 * 1024 ? $"{bytes / (1024.0 * 1024):0.0} MB" : $"{Math.Max(1, (bytes + 512) / 1024)} KB";

    /// <summary>
    /// Whom a confirm token belongs to: the Multiplex person calling. A call from this machine without a token has
    /// no person (the host's own exemption), and shares one key.
    /// </summary>
    private string CallerKey() =>
        httpContext.HttpContext?.User.FindFirst(SiteClaims.Owner)?.Value is { Length: > 0 } owner ? owner : "local";

    private static DateOnly ParseDate(string value) =>
        DateOnly.TryParseExact((value ?? "").Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : throw new ArgumentException($"flight_date \"{value}\" is not a date in the form yyyy-MM-dd.");

    private static string Serialize(object value) => JsonSerializer.Serialize(value, Json);

    /// <summary>Turns the client's errors into tool errors whose message the AI can act on.</summary>
    private static async Task<string> RunAsync(Func<Task<string>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (ArgumentException e)
        {
            throw new McpException(e.Message);
        }
        catch (DeltaValidationException e)
        {
            throw new McpException(e.Message + " Nothing was sent to Delta; fix these and call again.");
        }
        catch (DeltaServiceException e) when (e.MayHaveBeenFiled)
        {
            throw new McpException(e.Message + " Do not call again; tell the person to look for Delta's email with a case number.");
        }
        catch (DeltaException e)
        {
            throw new McpException(e.Message);
        }
    }
}

/// <summary>One expense as a tool caller sends it.</summary>
public sealed class ExpenseInput
{
    [Description("Hotel, Transportation or Meal.")]
    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [Description("The amount, positive, with at most two decimal places.")]
    [JsonPropertyName("amount")]
    public decimal Amount { get; set; }

    [Description("Three-letter currency code, such as USD.")]
    [JsonPropertyName("currency")]
    public string Currency { get; set; } = "USD";

    [Description("The receipt's file name, with its extension (pdf, jpg, png, ...).")]
    [JsonPropertyName("file_name")]
    public string FileName { get; set; } = "";

    [Description("The receipt file's bytes, base64-encoded.")]
    [JsonPropertyName("content_base64")]
    public string ContentBase64 { get; set; } = "";

    /// <summary>The longest base64 a receipt Delta could accept can be (its 20 MB per file); longer is refused before decoding.</summary>
    public const int MaxBase64Length = (int)((ReimbursementRules.MaxFileBytes + 2) / 3 * 4);

    internal Expense ToExpense(int number)
    {
        var name = Enum.GetNames<ExpenseType>().FirstOrDefault(n => n.Equals((Type ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Expense {number}: type \"{Type}\" must be Hotel, Transportation or Meal.");
        var type = Enum.Parse<ExpenseType>(name);
        if ((ContentBase64 ?? "").Length > MaxBase64Length + 8)
            throw new ArgumentException($"Expense {number}: the receipt is larger than Delta's 20 MB. Nothing was sent to Delta.");
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String((ContentBase64 ?? "").Trim());
        }
        catch (FormatException)
        {
            throw new ArgumentException($"Expense {number}: content_base64 is not valid base64.");
        }
        return new Expense(type, Amount, Currency ?? "", new Receipt(FileName ?? "", bytes));
    }
}
