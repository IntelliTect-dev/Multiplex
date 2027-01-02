using System.Net;
using System.Text.Json;
using Multiplex.Sites.Delta.Cancel;
using Multiplex.Sites.Delta.Tests;
using Multiplex.Web.Services.Delta;
using PuppeteerSharp;

namespace Multiplex.Tests.Services.Delta;

/// <summary>
/// The trip lookup, the list and the cancel preview in a real browser (#569), against a fake delta.com served by request
/// interception. The fake keeps Delta's rules as its recorded page scripts show them: the trip details page looks up what
/// the Find Trip page stored, takes only an encrypted number from its address, and so does the cancel page; the upcoming
/// trips page sends a signed-out person to Find Trip. Every value is invented, and no request reaches delta.com.
/// </summary>
public sealed class DeltaTripBrowserTests : IAsyncLifetime
{
    private const string Found = "ZZZ999";

    private const string TripDetailsHtml = """
        <html><body><script>
        (async () => {
          const stored = JSON.parse(sessionStorage.getItem('trip_request') || 'null');
          const q = new URLSearchParams(location.search);
          if (stored && stored.recordLocator === 'NOCALL') { location.href = '/my-trips/search?errorCodes=X'; return; }
          const body = stored ? { confirmationNum: stored.recordLocator, givenNames: stored.firstName, surname: stored.lastName }
                              : { encryptedConfirmationNum: q.get('recordLocator'), givenNames: q.get('firstName'), surname: q.get('lastName') };
          const api = 'https://mytrips-api.delta.com/v1/';
          const r = await fetch(api + 'mytrips/travelreservations', { method: 'POST', body: JSON.stringify(body) });
          const trip = r.ok ? await r.json() : null;
          if (!trip || !trip.travelReservations.length) { setTimeout(() => location.href = '/my-trips/search?errorCodes=X', 300); return; }
          await fetch(api + 'encrypt/r-1', { method: 'POST', body: '{}' });
        })();
        </script></body></html>
        """;

    private const string CancelHtml = """
        <html><body><script>
        const q = new URLSearchParams(location.search);
        fetch('/newtripcancel/orders', { method: 'POST',
          body: JSON.stringify({ firstName: q.get('firstname'), lastName: q.get('lastname'), mockResponse: false, recordLocator: q.get('recordlocator') }) });
        </script></body></html>
        """;

    private static readonly string Booking = TripFixtures.Booking.Replace("ABC123", Found, StringComparison.Ordinal);

    private readonly List<(string Path, string Body)> _posts = [];
    private IBrowser _browser = null!;
    private IPage _page = null!;
    private bool _signedIn;
    private ResponseData _encrypted = Json(CancelFixtures.Encrypted);

    public async Task InitializeAsync()
    {
        if (ChromiumLocator.Path is null) return;
        _browser = await Puppeteer.LaunchAsync(new LaunchOptions
        {
            HeadlessMode = HeadlessMode.True,
            ExecutablePath = ChromiumLocator.Path,
            Args = ["--no-first-run", "--no-default-browser-check"],
        });
        _page = (await _browser.PagesAsync()).First();
        await _page.SetRequestInterceptionAsync(true);
        _page.Request += async (_, e) => await e.Request.RespondAsync(Answer(new Uri(e.Request.Url), e.Request.Method.ToString(), e.Request.PostData?.ToString() ?? ""));
    }

    public async Task DisposeAsync()
    {
        if (_browser is null) return;
        await _browser.CloseAsync();
        await _browser.DisposeAsync();
    }

    private ResponseData Answer(Uri url, string method, string body)
    {
        if (method.Equals("POST", StringComparison.OrdinalIgnoreCase))
            lock (_posts) _posts.Add((url.AbsolutePath, body));
        return (url.Host, url.AbsolutePath) switch
        {
            ("www.delta.com", "/my-trips/search") => Html("<html><body>Find Your Trip</body></html>"),
            ("www.delta.com", "/my-trips/trip-details") => Html(TripDetailsHtml),
            ("www.delta.com", "/my-trips/upcoming-trips") => Html(_signedIn
                ? "<html><body><script>fetch('https://mytrips-api.delta.com/v1/mytrips/travelreservations', { method: 'POST', body: '{\"using\":\"LOYALTYNUM\"}' })</script></body></html>"
                : "<html><body><script>window.location.href = '/my-trips/search'</script></body></html>"),
            ("www.delta.com", "/cancel-trip") => Html(CancelHtml),
            ("mytrips-api.delta.com", "/v1/mytrips/travelreservations") => Trips(body),
            ("mytrips-api.delta.com", "/v1/encrypt/r-1") => _encrypted,
            ("www.delta.com", "/newtripcancel/orders") => Json(Value(body, "recordLocator") == CancelFixtures.Link.Locator
                ? CancelFixtures.Orders
                : """{"status":"no booking"}"""),
            _ => new ResponseData { Status = HttpStatusCode.NotFound, Body = "" },
        };
    }

    private static ResponseData Trips(string body) =>
        body.Contains("LOYALTYNUM", StringComparison.Ordinal) ? Json(DeltaTripToolsTests.FakeTripPage.List)
        : Value(body, "confirmationNum") is { } plain ? Json(plain == Found ? Booking : """{"travelReservationRequest":{"using":"CONF"},"travelReservations":[]}""", HttpStatusCode.Created)
        : Json("", HttpStatusCode.InternalServerError); // a plain number where Delta wants its encrypted one

    private static ResponseData Html(string body) => new() { Status = HttpStatusCode.OK, ContentType = "text/html", Body = body };

    private static ResponseData Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new()
    {
        Status = status,
        ContentType = "application/json",
        Headers = new Dictionary<string, object> { ["Access-Control-Allow-Origin"] = "*" },
        Body = body,
    };

    private static string? Value(string json, string name) =>
        JsonDocument.Parse(json).RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;

    /// <summary>Runs one of the page reads as the services do, with the answers the cancel page's classifier picks out.</summary>
    private async Task<T> RunAsync<T>(Func<DeltaSearchPage.Answers, CancellationToken, Task<T>> read)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var answers = new DeltaSearchPage.Answers(null, DeltaCancelPage.Read);
        _page.Response += answers.OnResponse;
        try
        {
            return await read(answers, deadline.Token);
        }
        finally
        {
            _page.Response -= answers.OnResponse;
        }
    }

    [ChromiumFact]
    public async Task A_lookup_sends_the_plain_number_as_Deltas_Find_Trip_page_does()
    {
        var answer = await RunAsync((answers, ct) => DeltaTripPage.LookUpAsync(_page, answers, Found, " Mary \"Ann\" ", "O'Neil", ct));

        Assert.Contains(Found, answer.Json, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Created, answer.Status);
        var sent = JsonDocument.Parse(_posts.First(p => p.Path.EndsWith("/travelreservations", StringComparison.Ordinal)).Body).RootElement;
        Assert.Equal((Found, "Mary \"Ann\"", "O'Neil"), (sent.GetProperty("confirmationNum").GetString(), sent.GetProperty("givenNames").GetString(),
            sent.GetProperty("surname").GetString()));
    }

    [ChromiumFact]
    public async Task The_cancel_preview_opens_with_Deltas_encrypted_number_and_cancels_nothing()
    {
        var (preview, link) = await RunAsync((answers, ct) => DeltaCancelPage.OpenPreviewAsync(_page, answers, Found, "Alex", "Sample", ct));

        using var orders = JsonDocument.Parse(preview.Json);
        Assert.Equal(Found, DeltaCancel.Preview(orders.RootElement).Confirmation);
        Assert.Equal(CancelFixtures.Link, link);
        Assert.DoesNotContain(_posts, p => p.Path == DeltaCancelPage.Cancel.AbsolutePath);
    }

    [ChromiumFact]
    public async Task A_cancel_preview_of_a_booking_Delta_does_not_find_opens_no_cancel_page()
    {
        var e = await Assert.ThrowsAsync<DeltaPageException>(() =>
            RunAsync((answers, ct) => DeltaCancelPage.OpenPreviewAsync(_page, answers, "AAA111", "Alex", "Sample", ct)));

        Assert.Contains("Delta found no booking", e.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was cancelled", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_posts, p => p.Path == DeltaCancelPage.Orders.AbsolutePath);
    }

    [ChromiumFact]
    public async Task A_lookup_Delta_sends_back_to_its_form_ends_at_once_and_cancels_nothing()
    {
        var e = await Assert.ThrowsAsync<DeltaPageException>(() =>
            RunAsync((answers, ct) => DeltaCancelPage.OpenPreviewAsync(_page, answers, "NOCALL", "Alex", "Sample", ct)));

        Assert.Contains("went back to its Find Trip form", e.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was cancelled", e.Message, StringComparison.Ordinal);
        Assert.Empty(_posts);
    }

    [ChromiumTheory]
    [InlineData(500, false)]
    [InlineData(444, true)]
    public async Task Without_Deltas_encrypted_number_no_cancel_page_opens(int status, bool refused)
    {
        _encrypted = Json("", (HttpStatusCode)status);

        var e = await Assert.ThrowsAsync<DeltaPageException>(() =>
            RunAsync((answers, ct) => DeltaCancelPage.OpenPreviewAsync(_page, answers, Found, "Alex", "Sample", ct)));

        Assert.Equal(refused, e.ShieldRefused);
        Assert.DoesNotContain(_posts, p => p.Path == DeltaCancelPage.Orders.AbsolutePath);
    }

    [ChromiumFact]
    public async Task A_signed_out_person_is_told_so_at_once_when_listing_trips()
    {
        var e = await Assert.ThrowsAsync<DeltaPageException>(() => RunAsync((answers, ct) => DeltaTripPage.ListAsync(_page, answers, ct)));

        Assert.Contains("signed you out", e.Message, StringComparison.Ordinal);
        Assert.Contains("Reconnect", e.Message, StringComparison.Ordinal);
        Assert.Empty(_posts);
    }

    [ChromiumFact]
    public async Task A_signed_in_persons_trips_are_listed()
    {
        _signedIn = true;

        var answer = await RunAsync((answers, ct) => DeltaTripPage.ListAsync(_page, answers, ct));

        Assert.Equal(DeltaTripToolsTests.FakeTripPage.List, answer.Json);
    }
}
