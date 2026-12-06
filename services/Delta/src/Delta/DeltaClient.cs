using System.ComponentModel;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Multiplex.Sites.Delta;

/// <summary>
/// Delta's reimbursement form over delta.com's own endpoints (docs/protocol.md): plain HTTPS, no browser and no
/// sign-in. Only <see cref="SubmitReimbursementAsync"/> changes anything; it files a real claim with Delta.
/// </summary>
public sealed class DeltaClient : IDisposable
{
    internal const string ReceiptBucket = "commentsandcomplaints-capability-cs-aws-prod";
    private const string FormPage = "reimbursement/";
    private static readonly JsonSerializerOptions s_json = new() { WriteIndented = false };

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly DeltaClientOptions _options;

    /// <summary>A client with its own <see cref="HttpClient"/>.</summary>
    public DeltaClient(DeltaClientOptions? options = null)
        : this(new HttpClient(CreateHandler()), options, ownsHttp: true)
    {
    }

    /// <summary>
    /// The connection the client owns: no cookies, and no redirects, so a receipt never follows a redirect off Delta's
    /// bucket and the form's POST is never silently turned into a GET. A redirect is an error instead.
    /// </summary>
    internal static SocketsHttpHandler CreateHandler() =>
        new() { UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = System.Net.DecompressionMethods.All };

    /// <summary>
    /// A client over <paramref name="http"/>. Its handler must not keep cookies or follow redirects (see
    /// <see cref="CreateHandler"/>). S3 upload URLs are absolute, so <see cref="HttpClient.BaseAddress"/> is ignored.
    /// </summary>
    public DeltaClient(HttpClient http, DeltaClientOptions? options = null) : this(http, options, ownsHttp: false)
    {
    }

    private DeltaClient(HttpClient http, DeltaClientOptions? options, bool ownsHttp)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _ownsHttp = ownsHttp;
        _options = options ?? new DeltaClientOptions();
        if (ownsHttp) _http.Timeout = Timeout.InfiniteTimeSpan;
    }

    private Uri FormUrl => new(_options.BaseAddress, FormPage);

    /// <summary>
    /// Finds a booking by its confirmation number and a passenger's name, as the form's "find my trip" does. No
    /// match is an empty list.
    /// </summary>
    [Description(DeltaDocs.FindTrip)]
    public async Task<IReadOnlyList<Trip>> FindTripAsync(
        string confirmationNumber, string firstName, string lastName, string? ticketNumber = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(confirmationNumber);
        ArgumentException.ThrowIfNullOrWhiteSpace(firstName);
        ArgumentException.ThrowIfNullOrWhiteSpace(lastName);
        var body = new JsonObject
        {
            ["searchType"] = "REC_LOC",
            ["firstName"] = firstName.Trim(),
            ["lastName"] = lastName.Trim(),
            ["ticketNum"] = ReimbursementRules.Digits(ticketNumber),
            ["recordLocatorId"] = confirmationNumber.Trim().ToUpperInvariant(),
            ["passengersReturned"] = "SINGLE",
        };
        using var request = JsonPost("contact-aws/tripSearch", body, ("appid", "DC"), ("channelid", "TRIPSEARCH"),
            ("transactionid", Guid.NewGuid().ToString()));
        using var doc = await SendForJsonAsync(request, DeltaStep.Lookup, ct).ConfigureAwait(false);
        return ParseTrips(doc.RootElement);
    }

    /// <summary>Countries, airlines, frequent flyer programs, phone country codes or cabins, as Delta lists them.</summary>
    public async Task<IReadOnlyList<DeltaOption>> GetOptionsAsync(DeltaOptionType type, CancellationToken ct = default)
    {
        var name = type switch
        {
            DeltaOptionType.Country => "ADDRESSCOUNTRY",
            DeltaOptionType.Airline => "CARRIER",
            DeltaOptionType.LoyaltyProgram => "LOYALTYFFPROGRAM",
            DeltaOptionType.PhoneCountry => "PHONECOUNTRYCODE",
            DeltaOptionType.Cabin => "CABINTYPE",
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };
        using var request = JsonPost("profilebff/utility/getOptionList", new JsonObject { ["optionTypes"] = new JsonArray(name) },
            ("appid", "cus"), ("channelid", "ecom"), ("app-type", "profile-aws"));
        using var doc = await SendForJsonAsync(request, DeltaStep.Lookup, ct).ConfigureAwait(false);
        var root = doc.RootElement;
        if (Str(root, "status") != "SUCCESS" || !root.TryGetProperty("optionList", out var lists) || lists.ValueKind != JsonValueKind.Array)
            throw new DeltaFormatException("Delta's option list did not have the expected shape.");
        foreach (var list in lists.EnumerateArray())
        {
            if (Str(list, "optionType") == name && list.TryGetProperty("optionInfoList", out var items)) return ParseOptions(items);
        }
        return [];
    }

    /// <summary>The states or provinces Delta lists for a country (its address form's choices).</summary>
    [Description(DeltaDocs.States)]
    public async Task<IReadOnlyList<DeltaOption>> GetStatesAsync(string countryCode = "US", CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(countryCode);
        using var request = JsonPost("profilebff/utility/getAddressFields", new JsonObject { ["inputData"] = countryCode.Trim().ToUpperInvariant() },
            ("appid", "cus"), ("channelid", "ecom"), ("app-type", "profile-aws"));
        using var doc = await SendForJsonAsync(request, DeltaStep.Lookup, ct).ConfigureAwait(false);
        var root = doc.RootElement;
        if (Str(root, "status") != "SUCCESS") throw new DeltaFormatException("Delta's address fields did not have the expected shape.");
        if (root.TryGetProperty("countrySubdivisionCode", out var sub) && sub.TryGetProperty("stateProvinceList", out var lists)
            && lists.ValueKind == JsonValueKind.Array)
        {
            var states = new List<DeltaOption>();
            foreach (var list in lists.EnumerateArray())
            {
                if (list.TryGetProperty("optionInfoList", out var items)) states.AddRange(ParseOptions(items));
            }
            return states;
        }
        return [];
    }

    /// <summary>The form's own limits and currencies, from Delta's content for the form.</summary>
    [Description(DeltaDocs.FormLimits)]
    public async Task<ReimbursementFormLimits> GetFormLimitsAsync(CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri(_options.BaseAddress, "content/www/en_US/reimbursement/content-fragments/reimbursement.portaldata.json"));
        AddCommonHeaders(request);
        using var doc = await SendForJsonAsync(request, DeltaStep.Lookup, ct).ConfigureAwait(false);
        try
        {
            var info = doc.RootElement.GetProperty("reimbursement").GetProperty("expenseInformation");
            var files = info.GetProperty("fileSection");
            var currencies = info.GetProperty("currencyList").EnumerateArray().Select(c => c.GetString()).OfType<string>().ToArray();
            return new ReimbursementFormLimits(
                (int)Number(info, "maxExpenseItem", ReimbursementRules.MaxExpenses),
                (long)(Number(files, "maxSize", 20) * 1024 * 1024),
                (long)(Number(files, "cumulativeFileSize", 20) * 1024 * 1024),
                (Str(files, "allowedFileType") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                currencies);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
        {
            throw new DeltaFormatException("Delta's form content did not have the expected shape.", ex);
        }
    }

    /// <summary>
    /// Files a reimbursement request with Delta: uploads each receipt, then submits the form. This opens a real case
    /// with Delta; call it only once the person has agreed to send exactly this request. The request is checked
    /// against the form's rules first, and nothing is sent when it breaks one (<see cref="DeltaValidationException"/>).
    /// </summary>
    /// <param name="progress">Told as each step starts.</param>
    [Description(DeltaDocs.SubmitReimbursement)]
    public async Task<ReimbursementCase> SubmitReimbursementAsync(
        ReimbursementRequest request, IProgress<DeltaStep>? progress = null, CancellationToken ct = default)
    {
        ReimbursementRules.Validate(request);

        progress?.Report(DeltaStep.PrepareUpload);
        var expenses = request.Expenses;
        var slots = await PrepareUploadsAsync(expenses.Count, ct).ConfigureAwait(false);

        progress?.Report(DeltaStep.Upload);
        for (var i = 0; i < expenses.Count; i++)
        {
            var uploadUrl = await DecryptUploadUrlAsync(slots[i].EncryptedUrl, ct).ConfigureAwait(false);
            await UploadAsync(uploadUrl, expenses[i].Receipt, i + 1, ct).ConfigureAwait(false);
        }

        progress?.Report(DeltaStep.Submit);
        var body = BuildSubmitBody(request, slots.Select(s => s.Channel).ToArray(), _options.Clock.GetUtcNow(), FormUrl);
        using var submit = JsonPost("contact-aws/reimbursementform", body, ("appid", "con"), ("channelid", "ecom"),
            ("transactionid", Guid.NewGuid().ToString()));
        JsonDocument doc;
        try
        {
            doc = await SendForJsonAsync(submit, DeltaStep.Submit, ct).ConfigureAwait(false);
        }
        catch (DeltaFormatException ex)
        {
            throw new DeltaServiceException(
                "Delta answered the reimbursement request with something other than its usual answer, so it may have filed it: " +
                "check for Delta's email with a case number before sending it again.", DeltaStep.Submit, 200, ex, mayHaveBeenFiled: true);
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && Str(root, "status") is { } status && status != "SUCCESS")
                throw new DeltaServiceException($"Delta did not accept the reimbursement request: {Describe(root)}", DeltaStep.Submit, 200);
            if (root.ValueKind != JsonValueKind.Object || Str(root, "caseNumber") is not { Length: > 0 } caseNumber)
                throw new DeltaServiceException(
                    $"Delta's answer to the reimbursement request named no case number, so it may have filed it: check for Delta's email " +
                    $"before sending it again. Delta answered: {Describe(root)}", DeltaStep.Submit, 200, mayHaveBeenFiled: true);
            return new ReimbursementCase(caseNumber, Str(root, "caseId") ?? "", Str(root, "emailId"));
        }
    }

    private async Task<IReadOnlyList<(string EncryptedUrl, string Channel)>> PrepareUploadsAsync(int count, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_options.BaseAddress, "generatepresignedurl/getpresignedURL"));
        AddCommonHeaders(request);
        request.Headers.TryAddWithoutValidation("bucketname", ReceiptBucket);
        request.Headers.TryAddWithoutValidation("foldername", "");
        // The page sends the files' own names. Generic names keep a person's file names (which often carry booking
        // references) out of Delta's storage keys; the form ties files to expenses by the tokens returned here.
        request.Headers.TryAddWithoutValidation("object_keys", string.Join(';', Enumerable.Range(1, count).Select(n => $"receipt-{n}")));
        request.Headers.TryAddWithoutValidation("presignedurlcount", count.ToString(CultureInfo.InvariantCulture));
        using var doc = await SendForJsonAsync(request, DeltaStep.PrepareUpload, ct).ConfigureAwait(false);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Array)
            throw new DeltaServiceException($"Delta did not prepare the receipt uploads: {Describe(root)}", DeltaStep.PrepareUpload, 200);
        var slots = new List<(string, string)>();
        foreach (var item in root.EnumerateArray())
        {
            if (Str(item, "status") != "SUCCESS" || Str(item, "url") is not { Length: > 0 } url || Str(item, "channels") is not { Length: > 0 } channel)
                throw new DeltaServiceException("Delta did not prepare an upload for every receipt.", DeltaStep.PrepareUpload, 200);
            slots.Add((url, channel));
        }
        if (slots.Count != count)
            throw new DeltaServiceException($"Delta prepared {slots.Count} uploads for {count} receipts.", DeltaStep.PrepareUpload, 200);
        return slots;
    }

    private async Task<Uri> DecryptUploadUrlAsync(string encryptedUrl, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_options.BaseAddress, "generatepresignedurl/decryption"));
        AddCommonHeaders(request);
        request.Headers.TryAddWithoutValidation("decrypt", encryptedUrl);
        using var doc = await SendForJsonAsync(request, DeltaStep.PrepareUpload, ct).ConfigureAwait(false);
        if (Str(doc.RootElement, "decryption_value") is not { } value || !Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || !IsReceiptStorageHost(uri.Host))
        {
            throw new DeltaFormatException("Delta's upload address was not one of its receipt storage addresses.");
        }
        return uri;
    }

    /// <summary>Only Delta's own receipt bucket: the client never sends a receipt anywhere else.</summary>
    internal static bool IsReceiptStorageHost(string host) =>
        host.Equals(ReceiptBucket + ".s3.amazonaws.com", StringComparison.OrdinalIgnoreCase)
        || (host.StartsWith(ReceiptBucket + ".s3.", StringComparison.OrdinalIgnoreCase)
            && host.EndsWith(".amazonaws.com", StringComparison.OrdinalIgnoreCase));

    private async Task UploadAsync(Uri uploadUrl, Receipt receipt, int number, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, uploadUrl)
        {
            Content = new ReadOnlyMemoryContent(receipt.Content),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(receipt.ContentType);
        request.Headers.TryAddWithoutValidation("origin", Origin);
        request.Headers.TryAddWithoutValidation("referer", Origin + "/");
        request.Headers.UserAgent.ParseAdd(DeltaClientOptions.UserAgent);
        using var response = await SendAsync(request, DeltaStep.Upload, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new DeltaServiceException($"Receipt {number} was not accepted by Delta's storage (HTTP {(int)response.StatusCode}).",
                DeltaStep.Upload, (int)response.StatusCode);
    }

    /// <summary>The body the form posts (docs/protocol.md, "Submit"), with each expense's file named by its upload token.</summary>
    internal static JsonObject BuildSubmitBody(ReimbursementRequest r, IReadOnlyList<string> channels, DateTimeOffset now, Uri formUrl)
    {
        var c = r.Claimant;
        var a = c.Address;
        var f = r.Flight;
        var country = a.CountryCode.Trim().ToUpperInvariant();
        var program = string.IsNullOrWhiteSpace(c.LoyaltyProgramCode) ? "DL" : c.LoyaltyProgramCode.Trim().ToUpperInvariant();
        var skyMiles = (c.SkyMilesNumber ?? "").Trim();
        var carrier = f.CarrierCode.Trim().ToUpperInvariant();
        var flightNumber = FlightNumberOf(f.FlightNumber);
        var utc = now.ToUniversalTime();

        return new JsonObject
        {
            ["customer"] = new JsonObject
            {
                ["name"] = new JsonObject
                {
                    ["firstName"] = c.FirstName.Trim(),
                    ["lastName"] = c.LastName.Trim(),
                    ["middleName"] = (c.MiddleName ?? "").Trim(),
                    ["prefix"] = "",
                    ["suffix"] = "",
                },
                ["emailAddress"] = c.Email.Trim(),
                ["frequentFlyer"] = new JsonObject
                {
                    ["is360"] = false,
                    ["tierLevel"] = "",
                    ["availableMiles"] = "",
                    ["programCode"] = program,
                    ["accountNum"] = skyMiles,
                },
                ["phone"] = new JsonObject
                {
                    ["countryCode"] = string.IsNullOrWhiteSpace(c.PhoneCountryCode) ? country : c.PhoneCountryCode.Trim().ToUpperInvariant(),
                    ["phoneNum"] = ReimbursementRules.Digits(c.PhoneNumber),
                },
                ["mailingAddress"] = new JsonObject
                {
                    ["addressLine1"] = a.Line1.Trim(),
                    ["addressLine2"] = (a.Line2 ?? "").Trim(),
                    ["cityLocalityName"] = a.City.Trim(),
                    ["areaTerritoryPrefecture"] = "",
                    ["countryCode"] = country,
                    ["countrySubdivisionCode"] = a.StateCode.Trim().ToUpperInvariant(),
                    ["districtTownName"] = "",
                    ["postalCode"] = a.PostalCode.Trim(),
                },
            },
            ["commentOrComplaint"] = new JsonObject
            {
                ["isReplyNeeded"] = true,
                ["additionalDetailsText"] = "",
                ["originatingPageUrl"] = formUrl.AbsoluteUri,
                ["submitDate"] = JsDateString(utc),
                ["submitTime"] = JsTimeString(utc),
                ["formLanguage"] = "EN",
                ["fileAttachments"] = new JsonArray(channels.Select(ch => (JsonNode)new JsonObject
                {
                    ["name"] = ch,
                    ["contentType"] = null,
                    ["content"] = null,
                    ["size"] = null,
                }).ToArray()),
                ["levels"] = new JsonArray(new JsonObject { ["level1Category"] = "CP", ["level2Categories"] = new JsonArray("CKI") }),
            },
            ["flights"] = new JsonArray(new JsonObject
            {
                ["flightDepartureDate"] = f.DepartureDate.ToString("MM'/'dd'/'yyyy", CultureInfo.InvariantCulture),
                ["originAirportCode"] = f.OriginAirportCode.Trim().ToUpperInvariant(),
                ["destinationAirportCode"] = f.DestinationAirportCode.Trim().ToUpperInvariant(),
                ["marketingCarrier"] = new JsonObject { ["code"] = carrier, ["flightNum"] = flightNumber },
                ["operatingCarrier"] = new JsonObject { ["code"] = carrier, ["flightNum"] = flightNumber },
                ["recordLocatorId"] = f.ConfirmationNumber.Trim().ToUpperInvariant(),
                ["bookingCabinClass"] = "",
            }),
            ["passengers"] = new JsonArray(new JsonObject
            {
                ["name"] = new JsonObject { ["firstName"] = c.FirstName.Trim(), ["lastName"] = c.LastName.Trim() },
                ["frequentFlyerStatus"] = new JsonObject
                {
                    ["tierLevel"] = "",
                    ["availableMiles"] = "",
                    ["programCode"] = program,
                    ["accountNum"] = skyMiles,
                    ["lifetimeMiles"] = "",
                },
                ["ticketNum"] = ReimbursementRules.Digits(f.TicketNumber),
            }),
            ["passengerSeats"] = new JsonArray(),
            ["reimbursementExpenses"] = new JsonArray(r.Expenses.Select((e, i) => (JsonNode)new JsonObject
            {
                ["attachmentName"] = channels[i],
                ["expenseType"] = e.Type.ToString(),
                ["expenseAmount"] = e.Amount.ToString("0.##", CultureInfo.InvariantCulture),
                ["expenseCurrency"] = e.Currency.Trim().ToUpperInvariant(),
            }).ToArray()),
            ["numberOfPassengersImpacted"] = r.PassengersImpacted.ToString(CultureInfo.InvariantCulture),
            ["caseType"] = "Care Expense",
            ["recipient"] = "PHOENIX",
        };
    }

    /// <summary>JavaScript's <c>Date.toDateString()</c> in UTC, as the form sends it: "Sun Nov 29 2026".</summary>
    internal static string JsDateString(DateTimeOffset utc) =>
        utc.ToString("ddd MMM dd yyyy", CultureInfo.InvariantCulture);

    /// <summary>JavaScript's <c>Date.toTimeString()</c> for a browser set to UTC.</summary>
    internal static string JsTimeString(DateTimeOffset utc) =>
        utc.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " GMT+0000 (Coordinated Universal Time)";

    /// <summary>Delta's trip lookup pads flight numbers ("0065"); its form sends them bare ("65").</summary>
    public static string FlightNumberOf(string flightNumber)
    {
        var trimmed = flightNumber.Trim().TrimStart('0');
        return trimmed.Length == 0 ? "0" : trimmed;
    }

    internal static IReadOnlyList<Trip> ParseTrips(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array) throw new DeltaFormatException("Delta's trip lookup did not answer with a list.");
        var trips = new List<Trip>();
        foreach (var item in root.EnumerateArray())
        {
            if (item.TryGetProperty("errorList", out var errors))
            {
                // CON40000 "No past and future trip found" is Delta's way of saying "no match".
                if (errors.ValueKind == JsonValueKind.Array && errors.EnumerateArray().All(e => Str(e, "code") == "CON40000")) continue;
                throw new DeltaServiceException($"Delta's trip lookup failed: {Describe(errors)}", DeltaStep.Lookup, 200);
            }
            var segments = new List<FlightSegment>();
            if (item.TryGetProperty("flightSegments", out var segs) && segs.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in segs.EnumerateArray())
                {
                    var tickets = s.TryGetProperty("passengers", out var ps) && ps.ValueKind == JsonValueKind.Array
                        ? ps.EnumerateArray().Select(p => Str(p, "ticketNum")).OfType<string>().Where(t => t.Length > 0).ToArray()
                        : [];
                    if (!DateOnly.TryParseExact(Str(s, "flightDepartureDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                        throw new DeltaFormatException("A flight in Delta's trip lookup had no readable departure date.");
                    segments.Add(new FlightSegment(
                        Str(s, "originAirportCode") ?? "",
                        Str(s, "destinationAirportCode") ?? "",
                        date,
                        Str(s, "marketingCarrierCode") ?? "",
                        FlightNumberOf(Str(s, "marketingFlightNum") ?? ""),
                        tickets));
                }
            }
            trips.Add(new Trip(Str(item, "recordLocatorId") ?? "", segments));
        }
        return trips;
    }

    private static IReadOnlyList<DeltaOption> ParseOptions(JsonElement items) =>
        items.ValueKind != JsonValueKind.Array
            ? []
            : items.EnumerateArray()
                .Select(i => (Code: Str(i, "code"), Name: Str(i, "description")))
                .Where(i => i.Code is { Length: > 0 })
                .Select(i => new DeltaOption(i.Code!, i.Name ?? i.Code!))
                .ToArray();

    private const string Origin = "https://www.delta.com";

    private HttpRequestMessage JsonPost(string path, JsonNode body, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_options.BaseAddress, path))
        {
            Content = new StringContent(body.ToJsonString(s_json), Encoding.UTF8, "application/json"),
        };
        AddCommonHeaders(request);
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        return request;
    }

    private void AddCommonHeaders(HttpRequestMessage request)
    {
        request.Headers.UserAgent.ParseAdd(DeltaClientOptions.UserAgent);
        request.Headers.Accept.ParseAdd("application/json, text/plain, */*");
        request.Headers.TryAddWithoutValidation("origin", Origin);
        request.Headers.Referrer = FormUrl;
    }

    private async Task<JsonDocument> SendForJsonAsync(HttpRequestMessage request, DeltaStep step, CancellationToken ct)
    {
        using var response = await SendAsync(request, step, ct).ConfigureAwait(false);
        // The body is already buffered (ResponseContentRead); read it whatever the caller does now, so an answer that
        // arrived is never lost to a late cancellation.
        var text = await response.Content.ReadAsStringAsync(CancellationToken.None).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var code = (int)response.StatusCode;
            // At the submit only a clear refusal (4xx other than 408) means nothing was filed: a 5xx or 408 may come from a
            // gateway in front of a server that did take the claim, and a 3xx may be the redirect that follows a filing.
            var mayHaveFiled = step == DeltaStep.Submit && (code >= 500 || code is >= 300 and < 400 || code == 408);
            var advice = step != DeltaStep.Submit ? " Nothing was filed with Delta."
                : mayHaveFiled ? " Delta may have filed it anyway: check for its email with a case number before sending it again."
                : " Delta refused it, so nothing was filed.";
            throw new DeltaServiceException(
                $"Delta answered HTTP {code} to {request.RequestUri?.AbsolutePath}: {Trim(text)}{advice}", step, code, mayHaveBeenFiled: mayHaveFiled);
        }
        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new DeltaFormatException($"Delta's answer to {request.RequestUri?.AbsolutePath} was not JSON.", ex);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, DeltaStep step, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_options.RequestTimeout);
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException)
        {
            var cancelled = ex is OperationCanceledException && ct.IsCancellationRequested;
            // A caller who cancels before the submit gets a plain cancellation: nothing was filed.
            if (cancelled && step != DeltaStep.Submit) throw;
            // A connection that never opened sent nothing; anything else at the submit may have reached Delta.
            var neverSent = ex is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError };
            var mayHaveFiled = step == DeltaStep.Submit && !neverSent;
            var what = cancelled ? "was cancelled" : ex is OperationCanceledException ? "timed out" : "failed";
            var filed = mayHaveFiled
                ? " The request was sent, so Delta may have filed it: check for its email before sending it again."
                : " Nothing was filed with Delta.";
            throw new DeltaServiceException($"The call to {request.RequestUri?.Host}{request.RequestUri?.AbsolutePath} {what}.{filed}",
                step, null, ex, mayHaveFiled);
        }
    }

    private static string Describe(JsonElement e)
    {
        var text = e.ValueKind == JsonValueKind.Undefined ? "" : e.GetRawText();
        return Trim(text);
    }

    private static string Trim(string text) => text.Length <= 300 ? text : text[..300] + "…";

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double Number(JsonElement e, string name, double fallback)
    {
        if (!e.TryGetProperty(name, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        return v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : fallback;
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}

/// <summary>The lists Delta's <c>getOptionList</c> serves.</summary>
public enum DeltaOptionType
{
    Country,
    Airline,
    LoyaltyProgram,
    PhoneCountry,
    Cabin,
}
