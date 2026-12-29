using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Multiplex.Sites.Delta.Tests;

/// <summary>
/// A stand-in for delta.com and its receipt storage, shaped like the 2026-11-29 capture (docs/protocol.md). Every
/// value is invented: the capture holds real booking data and none of it is copied here.
/// </summary>
public sealed class FakeDelta : HttpMessageHandler
{
    public const string S3Host = "commentsandcomplaints-capability-cs-aws-prod.s3.amazonaws.com";

    public List<Recorded> Requests { get; } = [];

    /// <summary>The upload URL each decrypt returns, by encrypted value; tests may point one elsewhere.</summary>
    public Func<string, string> UploadUrlFor { get; set; } = enc => $"https://{S3Host}/receipt-{enc[^1]}-comprod-1700000000000abc?X-Amz-Expires=300&X-Amz-Signature=fake";

    public HttpStatusCode UploadStatus { get; set; } = HttpStatusCode.OK;

    public string SubmitAnswer { get; set; } =
        """{"caseId":"500AB00000abcdeFAA","caseNumber":"12345678","emailId":"pat@example.com","firstName":"Pat","lastName":"Doe","status":"SUCCESS"}""";

    public string TripAnswer { get; set; } =
        """[{"recordLocatorId":"ABC123","flightSegments":[{"segmentId":"01","legId":"01","originAirportCode":"LAX","destinationAirportCode":"SEA","flightDepartureDate":"2026-05-01","marketingCarrierCode":"DL","marketingFlightNum":"0123","passengers":[{"ticketNum":"0061234567890"}]}]}]""";

    /// <summary>Makes the submit hang until cancelled, as a call that times out after it was sent.</summary>
    public bool SubmitHangs { get; set; }

    /// <summary>Called once the submit has arrived, before it is answered.</summary>
    public Action? OnSubmitStarted { get; set; }

    public HttpStatusCode SubmitStatus { get; set; } = HttpStatusCode.OK;

    /// <summary>Makes the submit fail as a connection that never opened (nothing reached Delta).</summary>
    public bool SubmitConnectFails { get; set; }

    /// <summary>Makes the receipt storage answer 307 to this address instead of storing the file.</summary>
    public string? UploadRedirectsTo { get; set; }

    public sealed record Recorded(HttpMethod Method, Uri Uri, Dictionary<string, string> Headers, byte[] Body, string? ContentType);

    public IEnumerable<Recorded> To(string pathEnd) => Requests.Where(r => r.Uri.AbsolutePath.EndsWith(pathEnd, StringComparison.Ordinal));

    public JsonObject SubmitBody => (JsonObject)JsonNode.Parse(Encoding.UTF8.GetString(To("/contact-aws/reimbursementform").Single().Body))!;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); // as the real handler does
        var headers = request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(",", h.Value));
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
        Requests.Add(new Recorded(request.Method, request.RequestUri!, headers, body, request.Content?.Headers.ContentType?.MediaType));
        var path = request.RequestUri!.AbsolutePath;

        if (request.RequestUri.Host == S3Host)
        {
            if (UploadRedirectsTo is { } target)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect) { Content = new StringContent("") };
                redirect.Headers.Location = new Uri(target);
                return redirect;
            }
            return new HttpResponseMessage(UploadStatus) { Content = new StringContent("") };
        }

        switch (path)
        {
            case "/generatepresignedurl/getpresignedURL":
                var count = int.Parse(headers["presignedurlcount"]);
                var slots = new JsonArray();
                for (var i = 0; i < count; i++)
                    slots.Add(new JsonObject { ["url"] = $"ENCRYPTED{i}", ["channels"] = $"CHANNEL-TOKEN-{i}", ["status"] = "SUCCESS" });
                return Json(slots.ToJsonString());
            case "/generatepresignedurl/decryption":
                return Json(new JsonObject { ["decryption_value"] = UploadUrlFor(headers["decrypt"]) }.ToJsonString());
            case "/contact-aws/reimbursementform":
                if (SubmitConnectFails)
                    throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused");
                OnSubmitStarted?.Invoke();
                if (SubmitHangs) await Task.Delay(Timeout.Infinite, ct);
                if (SubmitStatus != HttpStatusCode.OK)
                    return new HttpResponseMessage(SubmitStatus) { Content = new StringContent("upstream error") };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SubmitAnswer, Encoding.UTF8, "application/json") };
            case "/contact-aws/tripSearch":
                return Json(TripAnswer);
            case "/profilebff/utility/getOptionList":
                return Json("""{"status":"SUCCESS","optionList":[{"optionType":"CARRIER","optionInfoList":[{"code":"DL","description":"Delta Air Lines"},{"code":"KL","description":"KLM"}]}]}""");
            case "/profilebff/utility/getAddressFields":
                return Json("""{"status":"SUCCESS","countryCode":"US","countrySubdivisionCode":{"basicFormat":{"label":"State/Province"},"stateProvinceList":[{"optionInfoList":[{"code":"WA","description":"Washington"},{"code":"OR","description":"Oregon"}]}]}}""");
            case "/content/www/en_US/reimbursement/content-fragments/reimbursement.portaldata.json":
                return Json("""{"reimbursement":{"expenseInformation":{"currencyList":["USD","CAD","EUR"],"maxExpenseItem":"10.0","fileSection":{"maxSize":"20","cumulativeFileSize":"20.0","allowedFileType":"jpeg,jpg,png,pdf"}}}}""");
            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("not found") };
        }
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

internal static class Requests
{
    public static ReimbursementRequest Valid(int expenses = 2) => new(
        new Claimant("Pat", "Doe", "pat@example.com", "(206) 555-0100",
            new MailingAddress("1 Main St", null, "Seattle", "wa", "98101"), SkyMilesNumber: "1234567890"),
        new DisruptedFlight("abc123", new DateOnly(2026, 5, 1), "lax", "SEA", "0123", TicketNumber: "006 1234567890"),
        Enumerable.Range(0, expenses).Select(i => new Expense(
            i % 2 == 0 ? ExpenseType.Hotel : ExpenseType.Meal,
            i % 2 == 0 ? 189m : 23.5m,
            "usd",
            new Receipt($"receipt {i}.pdf", Encoding.ASCII.GetBytes($"%PDF-1.4 receipt {i}")))).ToArray());
}
