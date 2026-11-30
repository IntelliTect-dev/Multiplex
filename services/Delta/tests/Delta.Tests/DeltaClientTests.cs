using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;

namespace Multiplex.Sites.Delta.Tests;

public sealed class DeltaClientTests
{
    private readonly FakeDelta _delta = new();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 29, 21, 0, 41, TimeSpan.Zero));

    private DeltaClient Client(TimeSpan? timeout = null) => new(new HttpClient(_delta),
        new DeltaClientOptions { Clock = _clock, RequestTimeout = timeout ?? TimeSpan.FromSeconds(30) });

    [Fact]
    public async Task Submit_uploads_each_receipt_to_its_own_upload_url_then_files_the_form_naming_files_by_their_tokens()
    {
        var result = await Client().SubmitReimbursementAsync(Requests.Valid(expenses: 2));

        Assert.Equal(new ReimbursementCase("12345678", "500AB00000abcdeFAA", "pat@example.com"), result);
        var paths = _delta.Requests.Select(r => $"{r.Method} {r.Uri.Host}{r.Uri.AbsolutePath}").ToArray();
        Assert.Equal(
        [
            "GET www.delta.com/generatepresignedurl/getpresignedURL",
            "GET www.delta.com/generatepresignedurl/decryption",
            $"PUT {FakeDelta.S3Host}/receipt-0-comprod-1700000000000abc",
            "GET www.delta.com/generatepresignedurl/decryption",
            $"PUT {FakeDelta.S3Host}/receipt-1-comprod-1700000000000abc",
            "POST www.delta.com/contact-aws/reimbursementform",
        ], paths);

        var presign = _delta.To("/getpresignedURL").Single();
        Assert.Equal("2", presign.Headers["presignedurlcount"]);
        Assert.Equal("receipt-1;receipt-2", presign.Headers["object_keys"]);
        Assert.Equal(DeltaClient.ReceiptBucket, presign.Headers["bucketname"]);

        var puts = _delta.Requests.Where(r => r.Method == HttpMethod.Put).ToArray();
        Assert.Equal("%PDF-1.4 receipt 0", Encoding.ASCII.GetString(puts[0].Body));
        Assert.Equal("%PDF-1.4 receipt 1", Encoding.ASCII.GetString(puts[1].Body));
        Assert.All(puts, p => Assert.Equal("application/pdf", p.ContentType));

        var body = _delta.SubmitBody;
        var files = body["commentOrComplaint"]!["fileAttachments"]!.AsArray();
        Assert.Equal(["CHANNEL-TOKEN-0", "CHANNEL-TOKEN-1"], files.Select(f => (string)f!["name"]!).ToArray());
        var expenses = body["reimbursementExpenses"]!.AsArray();
        Assert.Equal(["CHANNEL-TOKEN-0", "CHANNEL-TOKEN-1"], expenses.Select(e => (string)e!["attachmentName"]!).ToArray());
        Assert.Equal(["Hotel", "Meal"], expenses.Select(e => (string)e!["expenseType"]!).ToArray());
        Assert.Equal(["189", "23.5"], expenses.Select(e => (string)e!["expenseAmount"]!).ToArray());
        Assert.Equal(["USD", "USD"], expenses.Select(e => (string)e!["expenseCurrency"]!).ToArray());
    }

    [Fact]
    public async Task Submit_body_matches_the_form_the_page_posts()
    {
        await Client().SubmitReimbursementAsync(Requests.Valid(expenses: 1));
        var body = _delta.SubmitBody;

        var customer = body["customer"]!;
        Assert.Equal("Pat", (string)customer["name"]!["firstName"]!);
        Assert.Equal("pat@example.com", (string)customer["emailAddress"]!);
        Assert.Equal("1234567890", (string)customer["frequentFlyer"]!["accountNum"]!);
        Assert.Equal("DL", (string)customer["frequentFlyer"]!["programCode"]!);
        Assert.Equal("2065550100", (string)customer["phone"]!["phoneNum"]!);
        Assert.Equal("US", (string)customer["phone"]!["countryCode"]!);
        Assert.Equal("WA", (string)customer["mailingAddress"]!["countrySubdivisionCode"]!);
        Assert.Equal("", (string)customer["mailingAddress"]!["addressLine2"]!);

        var complaint = body["commentOrComplaint"]!;
        Assert.Equal("Sun Nov 29 2026", (string)complaint["submitDate"]!);
        Assert.Equal("21:00:41 GMT+0000 (Coordinated Universal Time)", (string)complaint["submitTime"]!);
        Assert.Equal("https://www.delta.com/reimbursement/", (string)complaint["originatingPageUrl"]!);
        Assert.Equal("CP", (string)complaint["levels"]![0]!["level1Category"]!);
        Assert.Equal("CKI", (string)complaint["levels"]![0]!["level2Categories"]![0]!);
        Assert.Null(complaint["fileAttachments"]![0]!["content"]);

        var flight = body["flights"]![0]!;
        Assert.Equal("05/01/2026", (string)flight["flightDepartureDate"]!);
        Assert.Equal("LAX", (string)flight["originAirportCode"]!);
        Assert.Equal("ABC123", (string)flight["recordLocatorId"]!);
        Assert.Equal("123", (string)flight["marketingCarrier"]!["flightNum"]!);
        Assert.Equal("DL", (string)flight["operatingCarrier"]!["code"]!);
        Assert.Equal("0061234567890", (string)body["passengers"]![0]!["ticketNum"]!);

        Assert.Equal("1", (string)body["numberOfPassengersImpacted"]!);
        Assert.Equal("Care Expense", (string)body["caseType"]!);
        Assert.Equal("PHOENIX", (string)body["recipient"]!);

        var submit = _delta.To("/reimbursementform").Single();
        Assert.Equal("con", submit.Headers["appid"]);
        Assert.Equal("ecom", submit.Headers["channelid"]);
        Assert.True(Guid.TryParse(submit.Headers["transactionid"], out _));
        Assert.StartsWith("Multiplex-Delta/", submit.Headers["user-agent"]);
        Assert.DoesNotContain("cookie", submit.Headers.Keys);
        Assert.DoesNotContain("authorization", submit.Headers.Keys);
    }

    [Fact]
    public async Task An_invalid_request_sends_nothing()
    {
        var bad = Requests.Valid() with { Flight = Requests.Valid().Flight with { ConfirmationNumber = "12" } };

        var ex = await Assert.ThrowsAsync<DeltaValidationException>(() => Client().SubmitReimbursementAsync(bad));

        Assert.Contains(ex.Problems, p => p.Contains("confirmation number"));
        Assert.Empty(_delta.Requests);
    }

    [Fact]
    public async Task An_upload_address_outside_Deltas_receipt_storage_is_refused_and_nothing_is_uploaded_or_filed()
    {
        _delta.UploadUrlFor = _ => "https://attacker.example.com/steal";

        await Assert.ThrowsAsync<DeltaFormatException>(() => Client().SubmitReimbursementAsync(Requests.Valid()));

        Assert.DoesNotContain(_delta.Requests, r => r.Method == HttpMethod.Put);
        Assert.Empty(_delta.To("/reimbursementform"));
    }

    [Fact]
    public async Task A_failed_upload_stops_before_the_form_is_filed()
    {
        _delta.UploadStatus = HttpStatusCode.Forbidden;

        var ex = await Assert.ThrowsAsync<DeltaServiceException>(() => Client().SubmitReimbursementAsync(Requests.Valid()));

        Assert.Equal(DeltaStep.Upload, ex.Step);
        Assert.Equal(403, ex.StatusCode);
        Assert.False(ex.MayHaveBeenFiled);
        Assert.Empty(_delta.To("/reimbursementform"));
    }

    [Fact]
    public async Task A_submit_Delta_does_not_accept_is_an_error_not_a_case()
    {
        _delta.SubmitAnswer = """{"status":"FAILURE","errorList":[{"code":"X1","message":"bad"}]}""";

        var ex = await Assert.ThrowsAsync<DeltaServiceException>(() => Client().SubmitReimbursementAsync(Requests.Valid()));

        Assert.Equal(DeltaStep.Submit, ex.Step);
        Assert.False(ex.MayHaveBeenFiled);
        Assert.Contains("FAILURE", ex.Message);
    }

    [Fact]
    public async Task A_submit_that_times_out_after_it_was_sent_says_the_claim_may_have_been_filed()
    {
        _delta.SubmitHangs = true;

        var ex = await Assert.ThrowsAsync<DeltaServiceException>(
            () => Client(timeout: TimeSpan.FromMilliseconds(200)).SubmitReimbursementAsync(Requests.Valid()));

        Assert.Equal(DeltaStep.Submit, ex.Step);
        Assert.True(ex.MayHaveBeenFiled);
        Assert.Contains("may have filed it", ex.Message);
    }

    [Theory]
    [InlineData(502)]
    [InlineData(504)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(408)]
    public async Task A_server_error_timeout_or_redirect_at_the_submit_may_have_filed_the_claim(int status)
    {
        _delta.SubmitStatus = (HttpStatusCode)status;

        var ex = await Assert.ThrowsAsync<DeltaServiceException>(() => Client().SubmitReimbursementAsync(Requests.Valid()));

        Assert.Equal(DeltaStep.Submit, ex.Step);
        Assert.True(ex.MayHaveBeenFiled);
    }

    [Fact]
    public async Task A_client_error_at_the_submit_filed_nothing()
    {
        _delta.SubmitStatus = HttpStatusCode.BadRequest;

        var ex = await Assert.ThrowsAsync<DeltaServiceException>(() => Client().SubmitReimbursementAsync(Requests.Valid()));

        Assert.False(ex.MayHaveBeenFiled);
    }

    [Theory]
    [InlineData("<html>not json</html>")]
    [InlineData("""{"status":"SUCCESS","caseId":"500AB00000abcdeFAA"}""")]
    public async Task An_unreadable_or_incomplete_success_at_the_submit_may_have_filed_the_claim(string answer)
    {
        _delta.SubmitAnswer = answer;

        var ex = await Assert.ThrowsAsync<DeltaServiceException>(() => Client().SubmitReimbursementAsync(Requests.Valid()));

        Assert.Equal(DeltaStep.Submit, ex.Step);
        Assert.True(ex.MayHaveBeenFiled);
    }

    [Fact]
    public async Task Cancelling_during_the_submit_says_the_claim_may_have_been_filed()
    {
        _delta.SubmitHangs = true;
        using var cts = new CancellationTokenSource();
        _delta.OnSubmitStarted = cts.Cancel;

        var ex = await Assert.ThrowsAsync<DeltaServiceException>(() => Client().SubmitReimbursementAsync(Requests.Valid(), ct: cts.Token));

        Assert.True(ex.MayHaveBeenFiled);
    }

    [Fact]
    public async Task A_connection_that_never_opened_at_the_submit_filed_nothing()
    {
        _delta.SubmitConnectFails = true;

        var ex = await Assert.ThrowsAsync<DeltaServiceException>(() => Client().SubmitReimbursementAsync(Requests.Valid()));

        Assert.Equal(DeltaStep.Submit, ex.Step);
        Assert.False(ex.MayHaveBeenFiled);
    }

    [Fact]
    public async Task A_plain_http_upload_address_is_refused()
    {
        _delta.UploadUrlFor = _ => $"http://{FakeDelta.S3Host}/receipt?X-Amz-Expires=300";

        await Assert.ThrowsAsync<DeltaFormatException>(() => Client().SubmitReimbursementAsync(Requests.Valid()));

        Assert.DoesNotContain(_delta.Requests, r => r.Method == HttpMethod.Put);
    }

    [Fact]
    public async Task A_redirect_from_the_receipt_storage_is_not_followed()
    {
        _delta.UploadRedirectsTo = "https://attacker.example.com/steal";

        var ex = await Assert.ThrowsAsync<DeltaServiceException>(() => Client().SubmitReimbursementAsync(Requests.Valid()));

        Assert.Equal(DeltaStep.Upload, ex.Step);
        Assert.Equal(307, ex.StatusCode);
        Assert.DoesNotContain(_delta.Requests, r => r.Uri.Host == "attacker.example.com");
        Assert.Empty(_delta.To("/reimbursementform"));
    }

    [Fact]
    public void The_clients_own_connection_never_follows_redirects()
    {
        using var handler = DeltaClient.CreateHandler();

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
    }

    [Fact]
    public async Task Find_trip_sends_the_anonymous_lookup_and_reads_the_flights()
    {
        var trips = await Client().FindTripAsync(" abc123 ", "Pat", "Doe", "006-1234567890");

        var trip = Assert.Single(trips);
        Assert.Equal("ABC123", trip.ConfirmationNumber);
        var segment = Assert.Single(trip.Segments);
        Assert.Equal(("LAX", "SEA", new DateOnly(2026, 5, 1), "DL", "123"),
            (segment.OriginAirportCode, segment.DestinationAirportCode, segment.DepartureDate, segment.CarrierCode, segment.FlightNumber));
        Assert.Equal(["0061234567890"], segment.TicketNumbers);

        var sent = JsonNode.Parse(Encoding.UTF8.GetString(_delta.To("/tripSearch").Single().Body))!;
        Assert.Equal("REC_LOC", (string)sent["searchType"]!);
        Assert.Equal("ABC123", (string)sent["recordLocatorId"]!);
        Assert.Equal("0061234567890", (string)sent["ticketNum"]!);
        Assert.Equal("TRIPSEARCH", _delta.To("/tripSearch").Single().Headers["channelid"]);
    }

    [Fact]
    public async Task Find_trip_with_no_match_is_an_empty_list()
    {
        _delta.TripAnswer = """[{"errorList":[{"code":"CON40000","message":"No past and future trip found"}]}]""";

        Assert.Empty(await Client().FindTripAsync("ZZZZZZ", "Pat", "Doe"));
    }

    [Fact]
    public async Task Find_trip_with_another_error_raises_it()
    {
        _delta.TripAnswer = """[{"errorList":[{"code":"CON50000","message":"Service unavailable"}]}]""";

        var ex = await Assert.ThrowsAsync<DeltaServiceException>(() => Client().FindTripAsync("ABC123", "Pat", "Doe"));
        Assert.Contains("CON50000", ex.Message);
    }

    [Fact]
    public async Task Options_states_and_limits_come_from_Delta()
    {
        var client = Client();

        Assert.Equal([new DeltaOption("DL", "Delta Air Lines"), new DeltaOption("KL", "KLM")], await client.GetOptionsAsync(DeltaOptionType.Airline));
        Assert.Equal("CARRIER", (string)JsonNode.Parse(Encoding.UTF8.GetString(_delta.To("/getOptionList").Single().Body))!["optionTypes"]![0]!);
        Assert.Equal([new DeltaOption("WA", "Washington"), new DeltaOption("OR", "Oregon")], await client.GetStatesAsync("us"));
        var limits = await client.GetFormLimitsAsync();
        Assert.Equal(10, limits.MaxExpenses);
        Assert.Equal(20L * 1024 * 1024, limits.MaxFileBytes);
        Assert.Equal(["jpeg", "jpg", "png", "pdf"], limits.AllowedFileTypes);
        Assert.Equal(["USD", "CAD", "EUR"], limits.Currencies);
    }

    [Fact]
    public void The_user_agent_names_the_project_but_holds_no_link_which_Deltas_firewall_refuses()
    {
        Assert.StartsWith("Multiplex-Delta/", DeltaClientOptions.UserAgent);
        Assert.DoesNotContain("http", DeltaClientOptions.UserAgent, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("://", DeltaClientOptions.UserAgent);
    }

    [Theory]
    [InlineData("commentsandcomplaints-capability-cs-aws-prod.s3.amazonaws.com", true)]
    [InlineData("commentsandcomplaints-capability-cs-aws-prod.s3.us-east-1.amazonaws.com", true)]
    [InlineData("other-bucket.s3.amazonaws.com", false)]
    [InlineData("commentsandcomplaints-capability-cs-aws-prod.s3.amazonaws.com.evil.example", false)]
    public void Receipts_go_only_to_Deltas_receipt_bucket(string host, bool allowed) =>
        Assert.Equal(allowed, DeltaClient.IsReceiptStorageHost(host));
}
