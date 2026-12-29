using System.Net;
using Multiplex.Sites.GoogleFlights;
using Multiplex.Sites.GoogleFlights.Browser;
using PuppeteerSharp;

namespace Multiplex.Tests.Services.GoogleFlights;

/// <summary>
/// Reading the Date grid and Price graph in the browser (#464): Google refuses the calendar requests without the page's
/// own token, so the service lets Google's own search page ask (its Date grid or Price graph button) and reads that
/// answer. Here a fake www.google.com, served by request interception, stands in for Google; every value is invented.
/// </summary>
public sealed class BrowserCalendarPageTests : IAsyncLifetime
{
    private static readonly Uri SearchPage = new("https://www.google.com/travel/flights/search?tfs=fake&hl=en-US&gl=US&curr=USD");
    private const string GridBody = ")]}'\n\n[[\"wrb.fr\",null,\"[null,[[\\\"2026-12-12\\\",\\\"2026-12-19\\\",[[null,250],\\\"x\\\"]]]]\"]]\n";
    private const string GraphBody = ")]}'\n\n[[\"wrb.fr\",null,\"[null,[[\\\"2026-12-10\\\",\\\"2026-12-17\\\",[[null,199],\\\"y\\\"]]]]\"]]\n";

    private IBrowser _browser = null!;
    private IPage _page = null!;
    private readonly List<string> _requested = [];

    private string _searchHtml = SearchHtml(withButtons: true);
    private HttpStatusCode _gridStatus = HttpStatusCode.OK;
    private HttpStatusCode _searchStatus = HttpStatusCode.OK;
    private int _gridRequests;

    private string CountGridRequest() { Interlocked.Increment(ref _gridRequests); return GridBody; }

    /// <summary>A search page with, perhaps, the page's two view buttons; each, pressed, asks for its view.</summary>
    private static string SearchHtml(bool withButtons) =>
        $$"""
        <html><body>
        <script>
        const base = '/_/FlightsFrontendUi/data/travel.frontend.flights.FlightsFrontendService/';
        function view(rpc) { fetch(base + rpc + '?f.sid=fake', { method: 'POST', body: 'f.req=fake' }).then(r => r.text()); }
        </script>
        {{(withButtons ? """
            <div role="button" onclick="view('GetCalendarGrid')"><span>Date grid</span></div>
            <button aria-label="Price graph" onclick="view('GetCalendarGraph')"><svg></svg></button>
            """ : "<p>No flights</p>")}}
        </body></html>
        """;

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
        _page.Request += async (_, e) =>
        {
            var url = new Uri(e.Request.Url);
            lock (_requested) _requested.Add(url.AbsolutePath);
            var answer = url switch
            {
                { Host: "www.google.com", AbsolutePath: "/travel/flights/search" } =>
                    new ResponseData { Status = _searchStatus, ContentType = "text/html", Body = _searchHtml },
                { Host: "www.google.com" } when url.AbsolutePath == CalendarPageSigns.AnswerPath(CalendarView.DateGrid) =>
                    new ResponseData { Status = _gridStatus, Body = CountGridRequest() },
                { Host: "www.google.com" } when url.AbsolutePath == CalendarPageSigns.AnswerPath(CalendarView.PriceGraph) =>
                    new ResponseData { Status = HttpStatusCode.OK, Body = GraphBody },
                { Host: "www.google.com", AbsolutePath: "/sorry/index" } =>
                    new ResponseData { Status = HttpStatusCode.OK, ContentType = "text/html", Body = "<html><body>unusual traffic</body></html>" },
                _ => new ResponseData { Status = HttpStatusCode.NotFound, Body = "" },
            };
            await e.Request.RespondAsync(answer);
        };
    }

    public async Task DisposeAsync()
    {
        if (_browser is null) return;
        await _page.CloseAsync();
        await _browser.CloseAsync();
        await _browser.DisposeAsync();
    }

    private Task<CalendarPageResult> ReadAsync(CalendarView view, Uri? page = null, int buttonSeconds = 10) =>
        BrowserCalendarPage.ReadAsync(_page, page ?? SearchPage, view, TimeSpan.FromSeconds(buttonSeconds), TimeSpan.FromSeconds(10),
            new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token);

    [ChromiumFact]
    public async Task The_date_grid_button_is_pressed_and_the_answer_Googles_own_page_gets_is_read()
    {
        var result = await ReadAsync(CalendarView.DateGrid);

        Assert.Equal(CalendarPageOutcome.Answered, result.Outcome);
        Assert.Equal(GridBody, result.Body);
        Assert.Single(_requested, p => p == CalendarPageSigns.AnswerPath(CalendarView.DateGrid));
        Assert.DoesNotContain(CalendarPageSigns.AnswerPath(CalendarView.PriceGraph), _requested);
    }

    [ChromiumFact]
    public async Task The_price_graph_button_found_by_its_label_gives_the_graph()
    {
        var result = await ReadAsync(CalendarView.PriceGraph);

        Assert.Equal(CalendarPageOutcome.Answered, result.Outcome);
        Assert.Equal(GraphBody, result.Body);
    }

    [ChromiumFact]
    public async Task A_page_without_the_button_is_not_shown_and_asks_for_nothing()
    {
        _searchHtml = SearchHtml(withButtons: false);

        var result = await ReadAsync(CalendarView.DateGrid, buttonSeconds: 2);

        Assert.Equal(CalendarPageOutcome.NotShown, result.Outcome);
        Assert.Null(result.Body);
        Assert.DoesNotContain(CalendarPageSigns.AnswerPath(CalendarView.DateGrid), _requested);
    }

    [ChromiumFact]
    public async Task A_bot_check_is_reported_and_no_button_is_pressed()
    {
        var result = await ReadAsync(CalendarView.DateGrid, new Uri("https://www.google.com/sorry/index?continue=x"));

        Assert.Equal(CalendarPageOutcome.Challenged, result.Outcome);
        Assert.DoesNotContain(CalendarPageSigns.AnswerPath(CalendarView.DateGrid), _requested);
    }

    [ChromiumFact]
    public async Task A_refusal_of_the_views_request_is_reported_as_a_refusal()
    {
        _gridStatus = HttpStatusCode.TooManyRequests;

        var result = await ReadAsync(CalendarView.DateGrid);

        Assert.Equal(CalendarPageOutcome.Refused, result.Outcome);
    }

    [ChromiumFact]
    public async Task A_refused_search_page_is_reported_as_a_refusal()
    {
        _searchStatus = HttpStatusCode.Forbidden;

        var result = await ReadAsync(CalendarView.DateGrid, buttonSeconds: 3);

        Assert.Equal(CalendarPageOutcome.Refused, result.Outcome);
    }

    [ChromiumFact]
    public async Task A_press_before_the_pages_script_is_ready_is_pressed_again()
    {
        // The button is drawn at once, but its handler is attached only after two seconds: the first press asks nothing.
        _searchHtml = $$"""
            <html><body>
            <div role="button" id="grid"><span>Date grid</span></div>
            <script>
            setTimeout(() => document.getElementById('grid').onclick = () =>
              fetch('{{CalendarPageSigns.AnswerPath(CalendarView.DateGrid)}}?f.sid=fake', { method: 'POST', body: 'x' }), 2000);
            </script>
            </body></html>
            """;

        var result = await ReadAsync(CalendarView.DateGrid, buttonSeconds: 15);

        Assert.Equal(CalendarPageOutcome.Answered, result.Outcome);
        Assert.Equal(1, _gridRequests);
    }

    [ChromiumFact]
    public async Task The_whole_read_answers_through_the_client_with_prices()
    {
        // The reader in the client, as the server and the PowerShell module use it: its own browser, closed afterwards.
        var closed = 0;
        var reader = new BrowserCalendarPage(async _ =>
        {
            var browser = await Puppeteer.LaunchAsync(new LaunchOptions
            {
                HeadlessMode = HeadlessMode.True,
                ExecutablePath = ChromiumLocator.Path,
                Args = ["--no-first-run", "--no-default-browser-check"],
            });
            browser.TargetCreated += async (_, e) =>
            {
                if (await e.Target.PageAsync() is not { } page) return;
                await page.SetRequestInterceptionAsync(true);
                page.Request += async (_, r) => await r.Request.RespondAsync(new Uri(r.Request.Url).AbsolutePath switch
                {
                    "/travel/flights/search" => new ResponseData { Status = HttpStatusCode.OK, ContentType = "text/html", Body = SearchHtml(withButtons: true) },
                    var p when p == CalendarPageSigns.AnswerPath(CalendarView.DateGrid) => new ResponseData { Status = HttpStatusCode.OK, Body = GridBody },
                    _ => new ResponseData { Status = HttpStatusCode.NotFound, Body = "" },
                });
            };
            return new OpenBrowser(browser, async () =>
            {
                Interlocked.Increment(ref closed);
                await browser.CloseAsync();
                await browser.DisposeAsync();
            });
        });
        using var client = new GoogleFlightsClient(new GoogleFlightsClientOptions { CalendarPage = reader, MaxRetries = 0 }, new RecordedDay());

        var grid = await client.GetDateGridAsync(new CalendarRequest(
            FlightSearchRequest.RoundTrip("SEA", "DEN", new DateOnly(2026, 12, 15), new DateOnly(2026, 12, 22)),
            new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 18))
        {
            ReturnFrom = new DateOnly(2026, 12, 19),
            ReturnTo = new DateOnly(2026, 12, 25),
        });

        var price = Assert.Single(grid.Prices);
        Assert.Equal(new CalendarPrice(new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 19), new Money(250m, "USD")), price);
        Assert.Equal(1, closed);
    }
}
