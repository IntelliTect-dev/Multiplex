using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using Multiplex.Server.SignIn;
using Multiplex.Sites.Delta.Shop;
using PuppeteerSharp;

namespace Multiplex.Web.Services.Delta;

/// <summary>Which of Delta's search answers a search reads.</summary>
public enum DeltaPageView
{
    /// <summary>The search results (Delta's <c>x-app-route: search</c> call).</summary>
    Search,

    /// <summary>The price calendar tab of the flexible-dates page (<c>calendar</c>).</summary>
    PriceCalendar,

    /// <summary>The flexible-dates grid (<c>dates</c>).</summary>
    FlexibleDates,
}

/// <summary>Delta's answer to its own page, as the browser received it.</summary>
/// <param name="Json">The answer's body: Delta's GraphQL JSON. Never logged.</param>
/// <param name="AsMember">Whether Delta's page sent the search signed in (a bearer token), not as a guest.</param>
public sealed record DeltaPageAnswer(string Json, bool AsMember, HttpStatusCode Status = HttpStatusCode.OK);

/// <summary>A person's saved Delta SkyMiles browser profile, so a signed-in page searches as the member.</summary>
public sealed record DeltaPageProfile(string Owner, string AccountId);

/// <summary>A search Delta's page could not run, worded for the person.</summary>
public sealed class DeltaPageException(string message) : Exception(message)
{
    /// <summary>Delta's bot shield refused the search (HTTP 444, or its page's error SFAF052_444): searches pause (#509).</summary>
    public bool ShieldRefused { get; init; }

    /// <summary>
    /// The page turn keeps this message and adds its pause to it, instead of replacing it: a refused cancel call must
    /// still say that Delta may have cancelled (#518).
    /// </summary>
    public bool KeepMessage { get; init; }
}

/// <summary>Runs a Delta search the way a person does: in Delta's own page, in the server's browser.</summary>
public interface IDeltaSearchPage
{
    /// <summary>
    /// Fills in Delta's Book a Flight form for <paramref name="search"/>, lets Delta's page send its own search, and returns
    /// the answer for <paramref name="view"/>. With <paramref name="profile"/>, the page runs on that person's saved Delta
    /// browser profile, so a page still signed in searches as the member; without it, on a fresh profile, as a guest.
    /// Throws <see cref="DeltaPageException"/> when Delta's page cannot run the search.
    /// </summary>
    Task<DeltaPageAnswer> ReadAsync(FlightSearch search, DeltaPageView view, DeltaPageProfile? profile, CancellationToken ct);
}

/// <summary>What to set on Delta's Book a Flight form for one search.</summary>
/// <param name="TripType">The Trip Type option's text: <c>One Way</c> or <c>Round Trip</c>.</param>
/// <param name="Dates">The departure date, then the return date for a round trip, as the date picker labels them.</param>
/// <param name="BrandLabel">The "Best Fares For" option's text.</param>
public sealed record DeltaFormPlan(
    string TripType,
    string Origin,
    string Destination,
    IReadOnlyList<string> Dates,
    int Passengers,
    bool ShopWithMiles,
    bool FlexibleDates,
    bool IncludeBasic,
    bool RefundableOnly,
    bool NonstopOnly,
    string BrandLabel)
{
    /// <summary>The form for <paramref name="search"/> and <paramref name="view"/>; throws for a search the form cannot take.</summary>
    public static DeltaFormPlan For(FlightSearch search, DeltaPageView view)
    {
        ArgumentNullException.ThrowIfNull(search);
        DeltaShop.Validate(search);
        if (search.Kind == TripKind.MultiCity)
            throw new DeltaPageException("Delta search here takes one-way and round trips only, not multi-city yet. Nothing was sent to Delta.");
        if (search.Page != 1)
            throw new DeltaPageException("Delta's page shows the first page of results only here; search again with page 1. Nothing was sent to Delta.");
        var first = search.Legs[0];
        var dates = search.Legs.Select(l => l.Date.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture)).ToList();
        var brand = search.Brand.Trim().ToUpperInvariant();
        // Basic Economy is not one of the form's "Best Fares For" choices: it is Main with Include Basic ticked.
        var basic = search.IncludeBasic || brand == "BE";
        return new DeltaFormPlan(
            search.Kind == TripKind.RoundTrip ? "Round Trip" : "One Way",
            first.Origin.Trim().ToUpperInvariant(),
            first.Destination.Trim().ToUpperInvariant(),
            dates,
            search.Adults,
            search.PriceIn == PriceIn.Miles,
            view != DeltaPageView.Search,
            basic,
            search.RefundableOnly,
            search.NonstopOnly,
            DeltaShop.BrandNames[brand == "BE" ? "MAIN" : brand]);
    }
}

/// <summary>
/// Delta search in the server's browser (#496; browser use approved by the owner for Delta search on 2026-12-23, N121
/// option 1). Delta's bot shield answers 444 to a search the server sends over plain HTTPS, signed in or not. So nothing
/// here builds Delta's search request: this opens Delta's Book a Flight page in a real Chrome with a window (no headless
/// browser, no changed user agent, no copied cookies, nothing added to hide what it is), fills in Delta's own form,
/// presses Find Flights, and reads the answer Delta's page gets back from the browser's network events. One search runs
/// at a time. The answer's content is never logged.
/// </summary>
public sealed class DeltaSearchPage(SiteBrowserManager browsers, ILogger<DeltaSearchPage> log) : IDeltaSearchPage
{
    public static readonly Uri BookAFlight = new("https://www.delta.com/flightsearch/book-a-flight");

    /// <summary>How long one search may take, from opening the page to Delta's answer.</summary>
    public static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(150);

    /// <summary>A desktop window: the form's ids and choices are those of Delta's desktop layout (the sign-in's is a phone's).</summary>
    internal static readonly ViewPortOptions Viewport = new() { Width = 1366, Height = 900 };

    private static readonly TimeSpan StepPause = TimeSpan.FromMilliseconds(700);
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    public async Task<DeltaPageAnswer> ReadAsync(FlightSearch search, DeltaPageView view, DeltaPageProfile? profile, CancellationToken ct)
    {
        var plan = DeltaFormPlan.For(search, view);
        await _oneAtATime.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(SearchTimeout);
            var step = new Step();
            try
            {
                return await RunAsync(plan, view, profile, step, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("Delta's search page timed out while {Step}.", step.Now);
                throw new DeltaPageException(
                    $"Delta's page did not answer the search within two and a half minutes (it stopped while {step.Now}); try again.");
            }
            catch (PuppeteerException e)
            {
                log.LogWarning("Delta's search page failed ({Error}).", e.GetType().Name);
                throw new DeltaPageException("Delta's page could not run the search just now; try again in a few minutes.");
            }
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    /// <summary>What the search was doing, for the message when it runs out of time.</summary>
    internal sealed class Step
    {
        public string Now { get; set; } = "starting the browser";
    }

    private async Task<DeltaPageAnswer> RunAsync(DeltaFormPlan plan, DeltaPageView view, DeltaPageProfile? profile, Step step,
        CancellationToken ct)
    {
        var answer = await new DeltaBrowser(browsers).RunAsync(profile, "search", (page, token) => SearchAsync(page, plan, view, step, token), ct)
            .ConfigureAwait(false);
        log.LogInformation("Delta's page answered a {View} search ({As}).", view, answer.AsMember ? "signed in" : "as a guest");
        return answer;
    }

    /// <summary>Delta's search call, the one its pages make (<c>POST offer-api-prd.delta.com/prd/rm-offer-gql</c>).</summary>
    internal static bool IsSearchCall(string url, string method) =>
        method.Equals("POST", StringComparison.OrdinalIgnoreCase)
        && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Equals(DeltaShop.Endpoint.Host, StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.Equals(DeltaShop.Endpoint.AbsolutePath, StringComparison.Ordinal);

    /// <summary>The <c>x-app-route</c> Delta's page sends for each view.</summary>
    internal static string RouteOf(DeltaPageView view) => view switch
    {
        DeltaPageView.Search => "search",
        DeltaPageView.PriceCalendar => "calendar",
        _ => "dates",
    };

    /// <summary>Whether the page sent its search signed in: Delta's page sends <c>Bearer</c> for a member, <c>GUEST</c> otherwise.</summary>
    internal static bool SentAsMember(IEnumerable<KeyValuePair<string, string>>? headers) =>
        headers is not null && headers.Any(h => h.Key.Equals("authorization", StringComparison.OrdinalIgnoreCase)
                                                && h.Value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase));

    private async Task<DeltaPageAnswer> SearchAsync(IPage page, DeltaFormPlan plan, DeltaPageView view, Step step, CancellationToken ct)
    {
        var answers = new Answers(log);
        page.Response += answers.OnResponse;
        try
        {
            step.Now = "opening Delta's Book a Flight page";
            await OpenAsync(page, BookAFlight, ct).ConfigureAwait(false);
            await WaitForAsync(page, "!!document.getElementById('findFilghtsCta')", ct).ConfigureAwait(false);
            step.Now = "filling in Delta's form";
            await FillAsync(page, plan, ct).ConfigureAwait(false);
            await EvalAsync(page, "document.getElementById('findFilghtsCta').click(), true", ct).ConfigureAwait(false);
            step.Now = "waiting for Delta's answer";

            if (view == DeltaPageView.Search)
            {
                // A miles search goes through Delta's flexible-dates page first, with the asked dates chosen: continue.
                var first = await AnswerAsync(page, answers, ["search", "dates"], ct).ConfigureAwait(false);
                if (first.Route == "dates")
                {
                    step.Now = "continuing from Delta's flexible-dates page";
                    await WaitForAsync(page, "!!document.querySelector('.flex-dates-continue-btn')", ct).ConfigureAwait(false);
                    await EvalAsync(page, "document.querySelector('.flex-dates-continue-btn').click(), true", ct).ConfigureAwait(false);
                    first = await AnswerAsync(page, answers, ["search"], ct).ConfigureAwait(false);
                }
                return first.Answer;
            }

            var answer = (await AnswerAsync(page, answers, ["dates"], ct).ConfigureAwait(false)).Answer;
            if (view == DeltaPageView.PriceCalendar)
            {
                step.Now = "opening Delta's price calendar";
                await WaitForAsync(page, "!!document.getElementById('tab1')", ct).ConfigureAwait(false);
                await EvalAsync(page, "document.getElementById('tab1').click(), true", ct).ConfigureAwait(false);
                answer = (await AnswerAsync(page, answers, ["calendar"], ct).ConfigureAwait(false)).Answer;
            }
            if (plan.NonstopOnly)
            {
                // The page's own Non Stop switch asks Delta again, for nonstop flights only.
                step.Now = "switching to nonstop flights";
                const string nonstop = "[aria-label=\"Show only Non Stop\"]";
                var state = await EvalAsync(page, SwitchScript(nonstop), ct).ConfigureAwait(false);
                if (state is not ("on" or "off"))
                    throw new DeltaPageException("Delta's page has no Non Stop switch just now; search again without nonstop_only.");
                if (state == "off")
                {
                    await EvalAsync(page, ClickScript(nonstop), ct).ConfigureAwait(false);
                    answer = (await AnswerAsync(page, answers, [RouteOf(view)], ct).ConfigureAwait(false)).Answer;
                }
            }
            return answer;
        }
        finally
        {
            page.Response -= answers.OnResponse;
        }
    }

    private static async Task FillAsync(IPage page, DeltaFormPlan plan, CancellationToken ct)
    {
        await PickAsync(page, "[aria-label^=\"Trip Type\"]", plan.TripType, ct).ConfigureAwait(false);
        await AirportAsync(page, "origin", plan.Origin, ct).ConfigureAwait(false);
        await AirportAsync(page, "destination", plan.Destination, ct).ConfigureAwait(false);

        await EvalAsync(page, ClickScript("[aria-label^=\"Flight Date Field\"]"), ct).ConfigureAwait(false);
        foreach (var date in plan.Dates)
        {
            var result = "";
            for (var i = 0; i < 14 && result is not ("clicked" or "no-next" or "unavailable"); i++)
            {
                result = await EvalAsync(page, DateScript(date), ct).ConfigureAwait(false);
                await Task.Delay(StepPause, ct).ConfigureAwait(false);
            }
            if (result != "clicked") throw new DeltaPageException($"Delta's date picker does not offer {date}; Delta sells flights up to about a year ahead.");
        }
        await EvalAsync(page, ButtonByTextScript("Done"), ct).ConfigureAwait(false);
        await Task.Delay(StepPause, ct).ConfigureAwait(false);

        // Always set, never assumed: a saved profile's page may remember the last search's choices.
        await PickAsync(page, "[aria-label^=\"Passenger Count\"]", PassengerChoices(plan.Passengers), ct).ConfigureAwait(false);
        await CheckAsync(page, "shopWithMiles", plan.ShopWithMiles, ct).ConfigureAwait(false);
        await CheckAsync(page, "flexibleDate", plan.FlexibleDates, ct).ConfigureAwait(false);
        await CheckAsync(page, "basicFaresField", plan.IncludeBasic, ct).ConfigureAwait(false);
        await CheckAsync(page, "showExtraFareOnly", plan.RefundableOnly, ct).ConfigureAwait(false);
        await PickAsync(page, "[aria-label^=\"Best Fares For\"]", plan.BrandLabel, ct).ConfigureAwait(false);
    }

    private static async Task AirportAsync(IPage page, string which, string code, CancellationToken ct)
    {
        // Picking the origin may open the destination's search box by itself: open it only when no box is showing.
        if (await EvalAsync(page, $"{VisibleSearchBox}.length > 0", ct).ConfigureAwait(false) is not ("True" or "true"))
            await EvalAsync(page, ClickScript($"button[id$=\"-{which}-button\"]"), ct).ConfigureAwait(false);
        await WaitForAsync(page, $"{VisibleSearchBox}.length > 0", ct).ConfigureAwait(false);
        await EvalAsync(page, $"(() => {{ const i = {VisibleSearchBox}[0]; i.focus(); i.select(); return 'ok'; }})()", ct).ConfigureAwait(false);
        await page.Keyboard.TypeAsync(code).WaitAsync(ct).ConfigureAwait(false);
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(StepPause, ct).ConfigureAwait(false);
            if (await EvalAsync(page, OptionScript(code + " ", startsWith: true), ct).ConfigureAwait(false) == "clicked")
            {
                await Task.Delay(StepPause, ct).ConfigureAwait(false);
                return;
            }
        }
        throw new DeltaPageException($"Delta's page does not know the airport {code}.");
    }

    /// <summary>The airport search boxes Delta's route picker shows.</summary>
    private const string VisibleSearchBox = "[...document.querySelectorAll('input[id^=\"predictive_search_\"]')].filter(x => x.offsetParent !== null)";

    /// <summary>The texts Delta's passenger box may show for <paramref name="count"/>: "2", "2 Passengers", "1 Passenger".</summary>
    internal static string[] PassengerChoices(int count)
    {
        var n = count.ToString(CultureInfo.InvariantCulture);
        return [n, n + (count == 1 ? " Passenger" : " Passengers")];
    }

    private static Task PickAsync(IPage page, string box, string option, CancellationToken ct) => PickAsync(page, box, [option], ct);

    /// <summary>Opens a select box and chooses the option whose text is one of <paramref name="options"/>, unless it is chosen already.</summary>
    private static async Task PickAsync(IPage page, string box, IReadOnlyList<string> options, CancellationToken ct)
    {
        var current = await EvalAsync(page, $"(() => {{ const b = document.querySelector({Js(box)}); return b ? (b.getAttribute('aria-label') || '') : ''; }})()", ct).ConfigureAwait(false);
        if (options.Any(o => current.EndsWith(", " + o, StringComparison.Ordinal))) return;
        await EvalAsync(page, ClickScript(box), ct).ConfigureAwait(false);
        for (var i = 0; i < 10; i++)
        {
            await Task.Delay(StepPause, ct).ConfigureAwait(false);
            foreach (var option in options)
                if (await EvalAsync(page, OptionScript(option, startsWith: false), ct).ConfigureAwait(false) == "clicked") return;
        }
        throw new DeltaPageException($"Delta's form has no \"{options[0]}\" choice just now. Nothing was searched.");
    }

    /// <summary>Sets one of the form's check boxes; a box the page no longer has stops the search, so no choice is lost silently.</summary>
    private static async Task CheckAsync(IPage page, string id, bool on, CancellationToken ct)
    {
        var result = await EvalAsync(page, $"(() => {{ const c = document.getElementById({Js(id)}); if (!c) return 'none'; if (c.checked !== {(on ? "true" : "false")}) c.click(); return c.checked === {(on ? "true" : "false")} ? 'ok' : 'stuck'; }})()", ct).ConfigureAwait(false);
        // A box the page does not show is off: that is only a problem when the search needs it on.
        if (result == "ok" || (result == "none" && !on)) return;
        throw new DeltaPageException($"Delta's form changed: its \"{id}\" choice could not be set. Nothing was searched.");
    }

    /// <summary>Whether a switch reads as on: <c>aria-checked</c>, <c>aria-pressed</c> or a check box inside it.</summary>
    internal static string SwitchScript(string selector) =>
        $"(() => {{ const e = [...document.querySelectorAll({Js(selector)})].find(x => x.offsetParent !== null); if (!e) return 'none'; " +
        "const i = e.querySelector('input'); " +
        "return (e.getAttribute('aria-checked') === 'true' || e.getAttribute('aria-pressed') === 'true' || (i && i.checked)) ? 'on' : 'off'; })()";

    private static string Js(string text) => JsonSerializer.Serialize(text);

    internal static string ClickScript(string selector) =>
        $"(() => {{ const e = [...document.querySelectorAll({Js(selector)})].find(x => x.offsetParent !== null); if (!e) return 'none'; e.click(); return 'clicked'; }})()";

    /// <summary>Clicks the shown list option whose text is <paramref name="text"/> (", selected" aside), or starts with it.</summary>
    internal static string OptionScript(string text, bool startsWith) =>
        $"(() => {{ const want = {Js(text)}; const e = [...document.querySelectorAll('li')].find(x => {{ if (x.offsetParent === null) return false; "
        + "const t = (x.innerText || '').trim().replace(/\\s+/g, ' ').replace(/ ?, selected$/, ''); "
        + (startsWith ? "return (t + ' ').startsWith(want);" : "return t === want;")
        + " }); if (!e) return 'none'; e.click(); return 'clicked'; })()";

    internal static string ButtonByTextScript(string text) =>
        $"(() => {{ const b = [...document.querySelectorAll('button')].find(x => x.offsetParent !== null && (x.innerText || '').trim() === {Js(text)}); if (!b) return 'none'; b.click(); return 'clicked'; }})()";

    /// <summary>Clicks the day labelled <paramref name="label"/>, or the picker's next month while that day is not shown yet.</summary>
    internal static string DateScript(string label) =>
        $"(() => {{ const want = {Js(label)}; const days = [...document.querySelectorAll('button')].filter(b => b.offsetParent !== null); "
        + "const d = days.find(b => { const a = b.getAttribute('aria-label') || ''; return a === want || a.startsWith(want + ','); }); "
        + "if (d) { if ((d.getAttribute('aria-label') || '').includes('unavailable')) return 'unavailable'; d.click(); return 'clicked'; } "
        + "const n = days.find(b => /^Next month/.test(b.getAttribute('aria-label') || '')); "
        + "if (!n || /unavailable/.test(n.getAttribute('aria-label') || '')) return 'no-next'; n.click(); return 'next'; })()";

    /// <summary>Opens <paramref name="url"/>; throws a shield refusal when Delta's bot shield answers instead of the page.</summary>
    internal static async Task OpenAsync(IPage page, Uri url, CancellationToken ct)
    {
        var opened = await page.GoToAsync(url.AbsoluteUri, WaitUntilNavigation.DOMContentLoaded).WaitAsync(ct).ConfigureAwait(false);
        if (opened is { Status: (HttpStatusCode)444 or HttpStatusCode.Forbidden } || await TitleAsync(page) == "Access Denied")
            throw new DeltaPageException("Delta's bot shield refused the server's browser just now; try again later.") { ShieldRefused = true };
    }

    internal static async Task<string> EvalAsync(IPage page, string script, CancellationToken ct)
    {
        try
        {
            var value = await page.EvaluateExpressionAsync<JsonElement?>(script).WaitAsync(ct).ConfigureAwait(false);
            return value is { ValueKind: JsonValueKind.String } s ? s.GetString() ?? "" : value?.ToString() ?? "";
        }
        catch (EvaluationFailedException)
        {
            // The page was between documents; the caller looks again.
            return "";
        }
    }

    private static async Task<string> TitleAsync(IPage page)
    {
        try
        {
            return await page.GetTitleAsync().ConfigureAwait(false);
        }
        catch (PuppeteerException)
        {
            return "";
        }
    }

    /// <summary>
    /// The next of Delta's answers for <paramref name="routes"/>, reading the page's text every
    /// <see cref="ErrorPoll"/> while it waits: Delta may show its rapid-search error without answering the call (#509).
    /// <paramref name="check"/> runs at each of those reads, and throws to end the wait when no answer can come any more.
    /// </summary>
    internal static Task<(string Route, DeltaPageAnswer Answer)> AnswerAsync(IPage page, Answers answers, IReadOnlyCollection<string> routes,
        CancellationToken ct, Action? check = null) =>
        NextOrRefusedAsync(answers, routes, token =>
        {
            check?.Invoke();
            return PageTextAsync(page, token);
        }, ErrorPoll, ct);

    /// <summary>The page's text; empty while the page is between documents (Delta's page moves on after Find Flights).</summary>
    private static async Task<string> PageTextAsync(IPage page, CancellationToken ct)
    {
        try
        {
            return await EvalAsync(page, "document.body ? document.body.innerText : ''", ct).ConfigureAwait(false);
        }
        catch (PuppeteerException)
        {
            return "";
        }
    }

    internal static readonly TimeSpan ErrorPoll = TimeSpan.FromSeconds(3);

    internal static async Task<(string Route, DeltaPageAnswer Answer)> NextOrRefusedAsync(Answers answers, IReadOnlyCollection<string> routes,
        Func<CancellationToken, Task<string>> pageText, TimeSpan poll, CancellationToken ct)
    {
        while (true)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(poll);
            try
            {
                return await answers.NextAsync(routes, wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (ShowsRapidSearchError(await pageText(ct).ConfigureAwait(false)))
                    throw new DeltaPageException($"Delta's page shows its error {RapidSearchError}: it refuses rapid searches.") { ShieldRefused = true };
            }
        }
    }

    /// <summary>The error Delta's page shows when it stops answering rapid searches (#509).</summary>
    internal const string RapidSearchError = "SFAF052_444";

    /// <summary>Whether the page's text is Delta's refusal of rapid searches.</summary>
    internal static bool ShowsRapidSearchError(string? pageText) =>
        pageText is not null && pageText.Contains(RapidSearchError, StringComparison.OrdinalIgnoreCase);

    internal static async Task WaitForAsync(IPage page, string condition, CancellationToken ct)
    {
        for (var i = 0; i < 60; i++)
        {
            if (await EvalAsync(page, condition, ct).ConfigureAwait(false) is "True" or "true") return;
            if (ShowsRapidSearchError(await EvalAsync(page, "document.body ? document.body.innerText : ''", ct).ConfigureAwait(false)))
                throw new DeltaPageException($"Delta's page shows its error {RapidSearchError}: it refuses rapid searches.") { ShieldRefused = true };
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
        }
        throw new DeltaPageException("Delta's page did not finish loading; try again in a few minutes.");
    }

    /// <summary>Delta's answers to its page's search calls, in the order they arrive, with their route.</summary>
    internal sealed class Answers(ILogger? log = null, Answers.Classifier? read = null)
    {
        /// <summary>What one response in the page is, or null when it is not a call the page waits for.</summary>
        internal delegate (string Route, bool Refused, bool AsMember)? Classifier(string url, string method, HttpStatusCode status,
            IEnumerable<KeyValuePair<string, string>>? headers);

        private readonly Channel<(string Route, Task<DeltaPageAnswer?> Answer)> _queue = Channel.CreateUnbounded<(string, Task<DeltaPageAnswer?>)>();

        public void OnResponse(object? sender, ResponseCreatedEventArgs e)
        {
            try
            {
                var request = e.Response.Request;
                if ((read ?? Read)(e.Response.Url, request.Method.ToString(), e.Response.Status, request.Headers) is not { } seen) return;
                log?.LogInformation("Delta answered its page's {Route} call ({As}) with HTTP {Status}.", seen.Route, seen.AsMember ? "signed in" : "as a guest",
                    (int)e.Response.Status);
                Add(seen.Route, seen.Refused ? Task.FromResult<DeltaPageAnswer?>(null) : ReadAsync(e.Response, seen.AsMember));
            }
            catch (Exception)
            {
                // An event handler must not throw: a later answer may still come, until the deadline.
            }
        }

        private static async Task<DeltaPageAnswer?> ReadAsync(IResponse response, bool asMember)
        {
            string body;
            try
            {
                body = await response.TextAsync().ConfigureAwait(false);
            }
            catch (Exception) when ((int)response.Status >= 400)
            {
                // A failed answer still counts, so the page reports the failure rather than waiting out its deadline.
                body = "";
            }
            return new DeltaPageAnswer(body, asMember, response.Status);
        }

        /// <summary>
        /// What one response in the page is: null when it is not Delta's search call; else its route (the page's
        /// <c>x-app-route</c>), whether the bot shield refused it (444 or 403), and whether the page sent it signed in.
        /// </summary>
        internal static (string Route, bool Refused, bool AsMember)? Read(string url, string method, HttpStatusCode status,
            IEnumerable<KeyValuePair<string, string>>? headers)
        {
            if (!IsSearchCall(url, method)) return null;
            var route = headers?.FirstOrDefault(h => h.Key.Equals("x-app-route", StringComparison.OrdinalIgnoreCase)).Value ?? "";
            return (route, status is (HttpStatusCode)444 or HttpStatusCode.Forbidden, SentAsMember(headers));
        }

        /// <summary>One of Delta's answers; null when the bot shield refused the call.</summary>
        internal void Add(string route, DeltaPageAnswer? answer) => Add(route, Task.FromResult(answer));

        /// <summary>
        /// An answer whose body is still being read. It takes its place now, so an answer that needs no reading, such
        /// as a refusal, cannot overtake it and be skipped as another route's (#575).
        /// </summary>
        internal void Add(string route, Task<DeltaPageAnswer?> answer) => _queue.Writer.TryWrite((route, answer));

        /// <summary>The next answer for one of <paramref name="routes"/>; others are skipped.</summary>
        public async Task<(string Route, DeltaPageAnswer Answer)> NextAsync(IReadOnlyCollection<string> routes, CancellationToken ct)
        {
            while (true)
            {
                await _queue.Reader.WaitToReadAsync(ct).ConfigureAwait(false);
                if (!_queue.Reader.TryPeek(out var next)) continue;
                var (route, reading) = next;
                DeltaPageAnswer? answer = null;
                var gone = false;
                if (routes.Contains(route))
                {
                    try
                    {
                        // Peeked, not taken: when the wait is cancelled, the answer stays first in the queue.
                        answer = await reading.WaitAsync(ct).ConfigureAwait(false);
                    }
                    catch (Exception) when (!ct.IsCancellationRequested)
                    {
                        // The body was gone (the page moved on): a later answer may still come, until the deadline.
                        gone = true;
                    }
                }
                _queue.Reader.TryRead(out _);
                if (gone || !routes.Contains(route)) continue;
                return answer is null
                    ? throw new DeltaPageException("Delta's bot shield refused the server's browser just now; try again later.") { ShieldRefused = true }
                    : (route, answer);
            }
        }
    }
}
