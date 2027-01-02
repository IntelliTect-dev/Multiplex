using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Multiplex.Sites.GoogleTakeout;
using Multiplex.Sites.GoogleTakeout.Tests;
using Multiplex.Web.Services.GoogleTakeout;
using PuppeteerSharp;

namespace Multiplex.Tests.Services.GoogleTakeout;

/// <summary>
/// Starting an export in a real browser, on a stand-in for Takeout's form with the parts the real one was seen to have.
/// Every request is answered here, so nothing reaches Google.
/// </summary>
public sealed class GoogleTakeoutCreateFormTests : IAsyncLifetime
{
    private readonly ConcurrentQueue<string> _left = new();
    private IBrowser? _browser;
    private IPage _page = null!;

    /// <summary>How the stand-in differs from a good form; script that runs at its end.</summary>
    private string _twist = "";
    private string? _email = FakeGoogleTakeout.Email;
    private Func<ResponseData?> _answer = () => Good();

    /// <summary>Google answers nothing in time. A sleep in the request handler would hold up the browser's other messages too (#575).</summary>
    private bool _silent;

    public async Task InitializeAsync()
    {
        if (ChromiumLocator.Path is null) return;
        _browser = await Puppeteer.LaunchAsync(new LaunchOptions
        {
            HeadlessMode = HeadlessMode.True,
            ExecutablePath = ChromiumLocator.Path,
            // Also what a page's requests do not cover, such as an early connection: no name resolves, and no proxy is used.
            Args = ["--no-first-run", "--no-default-browser-check", "--no-proxy-server", "--host-resolver-rules=\"MAP * ~NOTFOUND\""],
        });
        _page = await _browser.NewPageAsync();
        await _page.SetViewportAsync(GoogleTakeoutCreatePage.Viewport);
        await _page.SetCookieAsync(
            new CookieParam { Name = "SID", Value = "fake-sid", Domain = ".google.com", Path = "/", Secure = true },
            new CookieParam { Name = "SAPISID", Value = "fake-sapisid", Domain = ".google.com", Path = "/", Secure = true });
    }

    public async Task DisposeAsync()
    {
        if (_browser is not null) await _browser.DisposeAsync();
    }

    /// <summary>Runs when the form posts something that is not one of its usual calls.</summary>
    private Action _onOther = () => { };

    private static ResponseData Good()
    {
        var export = FakeGoogleTakeout.Export(FakeGoogleTakeout.Running, progress: 0, running: true, finished: null, bytes: 0);
        return Answer(JsonSerializer.Serialize(new object[] { "ac.t.star", export }));
    }

    private static ResponseData Answer(string? payload) => new()
    {
        Status = HttpStatusCode.OK,
        ContentType = "application/json",
        Body = FakeGoogleTakeout.Answer("U5lrKc", payload).Content.ReadAsStringAsync().Result,
    };

    /// <summary>Answers a request the form let out, as the site would.</summary>
    private async Task SiteAsync(IRequest request)
    {
        var url = new Uri(request.Url);
        if (url.Host == "accounts.google.com")
        {
            await request.RespondAsync(new ResponseData { ContentType = "text/html", Body = "<p>Sign in</p>" });
        }
        else if (url.AbsolutePath.StartsWith("/settings/takeout/custom/", StringComparison.Ordinal))
        {
            await request.RespondAsync(new ResponseData { ContentType = "text/html", Body = Form(url.Segments[^1].Split(',')) });
        }
        else if (url.AbsolutePath.EndsWith("/batchexecute", StringComparison.Ordinal))
        {
            _left.Enqueue(request.PostData?.ToString() ?? "");
            if (_silent) return;
            if (_answer() is { } answer) await request.RespondAsync(answer);
            else await request.AbortAsync();
        }
        else
        {
            await request.RespondAsync(new ResponseData { Status = HttpStatusCode.NotFound, Body = "" });
            if (request.Method == HttpMethod.Post) _onOther();
        }
    }

    private string Form(string[] ids)
    {
        string[] known = ["contacts", "photos", "tasks"];
        var ticked = known.Intersect(ids).ToList();
        // As the real form does when it knows none of the ids.
        if (ticked.Count == 0) ticked = [.. known];
        var rows = string.Concat(known.Select(id =>
            $"<div data-id='{id}' data-enabled='true' data-is-visible='{(ticked.Contains(id) ? "true" : "false")}'{(ticked.Contains(id) ? "" : " style='display:none'")}>" +
            $"<input type='checkbox' aria-label='Select {id}'{(ticked.Contains(id) ? " checked" : "")}></div>"));
        var identity = _email is null ? "" : $",\"oPEP7c\":\"{_email}\"";
        return $$"""
            <!doctype html><html><head><script>window.WIZ_global_data = {"SNlM0e":"x"{{identity}}};</script></head><body>
            <div id="one">{{rows}}<button aria-label="Next step"><span aria-hidden="true">Next step</span></button></div>
            <div id="two" style="display:none">
              <div role="combobox" aria-label="File size select" aria-expanded="false"><span>2 GB</span></div>
              <ul id="sizes" role="listbox" style="display:none">
                <li role="option" aria-selected="true" data-value="2147483648">2 GB</li>
                <li role="option" aria-selected="false" data-value="53687091200">50 GB</li>
              </ul>
              <button><span>Create export</span></button>
            </div>
            <script>
              const $ = s => document.querySelector(s);
              let products = () => [...document.querySelectorAll('[data-id]')].filter(r => r.querySelector('input').checked).map(r => [r.dataset.id]);
              let kind = 'ac.t.st', rpc = 'U5lrKc', destination = 5, presses = 1, address = null;
              $('[aria-label="Next step"]').onclick = () => { $('#one').style.display = 'none'; $('#two').style.display = ''; };
              $('[role=combobox]').onclick = () => { $('#sizes').style.display = ''; };
              for (const li of document.querySelectorAll('li')) li.onclick = () => {
                document.querySelectorAll('li').forEach(o => o.setAttribute('aria-selected', String(o === li)));
                $('#sizes').style.display = 'none';
              };
              $('#two button').onclick = () => {
                const size = Number($('li[aria-selected=true]').dataset.value);
                const call = JSON.stringify([kind, [products(), 'ZIP', null, destination, null, size, 1, null, 1, null, '0'], null, 'fake-bot-check-token']);
                const body = new URLSearchParams({ 'f.req': JSON.stringify([[[rpc, call, null, 'generic']]]), at: 'x' });
                for (let i = 0; i < presses; i++) fetch('/_/TakeoutUi/data/batchexecute?rpcids=' + (address ?? rpc), { method: 'POST', body }).catch(() => {});
              };
              {{_twist}}
            </script></body></html>
            """;
    }

    private Task<TakeoutExport> CreateAsync(string[]? ids = null, CancellationToken ct = default) =>
        new GoogleTakeoutCreateForm(_page, new GoogleTakeoutSignInDefinition(), TimeProvider.System, NullLogger.Instance)
        {
            Pass = SiteAsync,
            StepTimeout = TimeSpan.FromSeconds(3),
            AnswerTimeout = TimeSpan.FromSeconds(3),
        }.CreateAsync(FakeGoogleTakeout.Email, TakeoutExportRequest.Of(ids ?? ["tasks", "contacts"], 50), ct);

    [ChromiumFact]
    public async Task It_starts_what_was_asked_and_returns_the_export()
    {
        var export = await CreateAsync();

        Assert.Equal((FakeGoogleTakeout.Running, TakeoutExportStatus.InProgress), (export.ExportId, export.Status));
        Assert.True(GoogleTakeoutCreate.IsWhatWasAsked(Assert.Single(_left), TakeoutExportRequest.Of(["contacts", "tasks"], 50)));
    }

    [ChromiumTheory]
    [InlineData("destination = 1;", "other than what was confirmed")]
    [InlineData("rpc = address = 'newId1';", "other than what was confirmed")]
    [InlineData("rpc = address = 'newId1'; kind = 'ac.t.new';", "did not send the request")]
    [InlineData("$('li[data-value=\"53687091200\"]').addEventListener('click', () => $('#two button').onclick());", "other than what was confirmed")]
    [InlineData("rpc = 'hrIifb';", "other than what was confirmed")]
    [InlineData("products = () => [['tasks'], ['contacts'], ['photos']];", "other than what was confirmed")]
    [InlineData("$('#two button').onclick = () => {};", "did not send the request")]
    [InlineData("$('li[data-value=\"53687091200\"]').remove();", "did not offer the file size")]
    [InlineData("$('[data-id=tasks] input').checked = false;", "did not tick exactly")]
    [InlineData("$('#two button').onclick = () => { location.href = 'https://accounts.google.com/v3/signin/challenge/pk'; };", "only the person can do")]
    public async Task Anything_else_starts_nothing(string twist, string said)
    {
        _twist = twist;

        var error = await Assert.ThrowsAsync<GoogleTakeoutNotStartedException>(() => CreateAsync());

        Assert.Contains(said, error.Message);
        Assert.Empty(_left);
    }

    [ChromiumFact]
    public async Task A_product_the_form_does_not_know_does_not_start_everything()
    {
        Assert.Contains("did not tick exactly", (await Assert.ThrowsAsync<GoogleTakeoutNotStartedException>(() => CreateAsync(["notaproduct"]))).Message);
        Assert.Empty(_left);
    }

    [ChromiumFact]
    public async Task Another_account_starts_nothing()
    {
        _email = "other@example.test";

        Assert.Contains("another account", (await Assert.ThrowsAsync<GoogleTakeoutNotStartedException>(() => CreateAsync())).Message);
        Assert.Empty(_left);
    }

    [ChromiumFact]
    public async Task A_second_request_from_the_form_is_held_back()
    {
        _twist = "presses = 3;";

        await CreateAsync();

        Assert.Single(_left);
    }

    [ChromiumFact]
    public async Task Only_known_reads_leave_once_the_button_is_pressed()
    {
        _twist = """
            const start = $('#two button').onclick;
            const read = (address, id) => fetch('/_/TakeoutUi/data/batchexecute?rpcids=' + address,
              { method: 'POST', body: new URLSearchParams({ 'f.req': JSON.stringify([[[id, '[]', null, 'generic']]]) }) }).catch(() => {});
            read('newId1', 'newId1');
            $('#two button').onclick = async () => { await read('RN3tcc', 'RN3tcc'); await read('RN3tcc', 'newId2'); await read('newId3', 'newId3'); start(); };
            """;

        await CreateAsync();

        Assert.Equal(["newId1", "RN3tcc", "U5lrKc"], _left.Select(form => new[] { "newId1", "newId2", "newId3", "RN3tcc", "U5lrKc" }.Single(form.Contains)));
    }

    [ChromiumTheory]
    [InlineData("", false)]
    [InlineData("", true)]
    [InlineData("destination = 1; start();", false)]
    public async Task Something_else_sent_to_Takeout_after_the_press_may_have_started_it(string then, bool givesUp)
    {
        using var stop = new CancellationTokenSource();
        _onOther = () => { if (givesUp) stop.Cancel(); };
        _twist = $$"""
            const start = $('#two button').onclick;
            $('#two button').onclick = async () => { await fetch('/settings/takeout/start', { method: 'POST', body: 'x' }); {{then}} };
            """;

        await Assert.ThrowsAsync<GoogleTakeoutStartUncheckedException>(() => CreateAsync(ct: stop.Token));
        Assert.Empty(_left);
    }

    [ChromiumFact]
    public async Task Nothing_leaves_for_Takeout_once_nothing_was_started_is_told()
    {
        var left = false;
        _onOther = () => left = true;
        _twist = """
            const start = $('#two button').onclick;
            destination = 1;
            $('#two button').onclick = () => { start(); setTimeout(() => fetch('/settings/takeout/start', { method: 'POST', body: 'x' }).catch(() => { document.title = 'stopped'; }), 500); };
            """;

        await Assert.ThrowsAsync<GoogleTakeoutNotStartedException>(() => CreateAsync());

        await _page.WaitForFunctionAsync("() => document.title === 'stopped'", new WaitForFunctionOptions { Timeout = 5000 });
        Assert.False(left);
    }

    [ChromiumFact]
    public async Task Giving_up_after_it_left_says_it_may_have_started()
    {
        using var stop = new CancellationTokenSource();
        _answer = () =>
        {
            stop.Cancel();
            Thread.Sleep(500);
            return Good();
        };

        await Assert.ThrowsAsync<GoogleTakeoutStartUncheckedException>(() => CreateAsync(ct: stop.Token));
    }

    [ChromiumTheory]
    [InlineData("lost")]
    [InlineData("failed")]
    [InlineData("other")]
    [InlineData("an error of Google's")]
    [InlineData("late")]
    public async Task No_usable_answer_after_it_left_says_it_may_have_started(string how)
    {
        _answer = () => how switch
        {
            "lost" => null,
            "failed" => new ResponseData { Status = HttpStatusCode.BadGateway, Body = "" },
            "an error of Google's" => Answer(null),
            _ => Answer("""["ac.t.other"]"""),
        };

        _silent = how == "late";

        await Assert.ThrowsAsync<GoogleTakeoutStartUncheckedException>(() => CreateAsync());
        Assert.Single(_left);
    }
}
