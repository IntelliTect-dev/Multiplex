using System.Text.Json;
using Multiplex.Server.SignIn;
using Multiplex.Sites.GoogleTakeout;
using PuppeteerSharp;

namespace Multiplex.Web.Services.GoogleTakeout;

/// <summary>
/// Google's own Takeout form in the server's windowed Chrome, on the person's saved Google profile (#558). It opens the
/// form with the products already ticked, sets the file size, and presses Create export once. Every request to start an
/// export is held in the browser until it is read: only one, and only exactly what the person confirmed, gets out.
/// </summary>
public sealed class GoogleTakeoutCreatePage(SiteBrowserManager browsers, GoogleTakeoutSignInDefinition signIn, TimeProvider time, ILogger<GoogleTakeoutCreatePage> log)
    : IGoogleTakeoutCreatePage
{
    /// <summary>A desktop window: the form was recorded in its desktop layout.</summary>
    internal static readonly ViewPortOptions Viewport = new() { Width = 1366, Height = 900 };

    /// <summary>Google's bot check may treat a headless Chrome differently, and running one would hide what the browser is.</summary>
    public bool Available => !browsers.IsHeadless(GoogleTakeoutServiceRegistration.Slug);

    public async Task<TakeoutExport> CreateAsync(string owner, string accountId, TakeoutExportRequest request, CancellationToken ct)
    {
        const string slug = GoogleTakeoutServiceRegistration.Slug;
        if (!Available) throw new GoogleTakeoutNotStartedException("This server runs its browser without a window, so it cannot start an export.");
        // One Chrome at a time on the account's profile, as the session refresher uses it.
        using var held = await browsers.LockAccountAsync(owner, slug, accountId, ct).ConfigureAwait(false);
        var profile = browsers.Paths.AccountProfile(owner, slug, accountId);
        if (!Directory.Exists(profile))
            throw new GoogleTakeoutNotStartedException("This server keeps no browser profile for this Google account. Reconnect the Google Takeout connector to sign in.");

        IBrowser browser;
        try
        {
            browser = await browsers.LaunchAsync(slug, profile, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Google Takeout: the browser could not be started ({Error}).", ex.GetType().Name);
            throw new GoogleTakeoutNotStartedException("The server's browser could not be started.");
        }
        try
        {
            var page = await browser.NewPageAsync().WaitAsync(ct).ConfigureAwait(false);
            await page.SetViewportAsync(Viewport).WaitAsync(ct).ConfigureAwait(false);
            return await new GoogleTakeoutCreateForm(page, signIn, time, log).CreateAsync(accountId, request, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not SiteException && !ct.IsCancellationRequested)
        {
            log.LogWarning("Google Takeout: the browser failed before the export was asked for ({Error}).", ex.GetType().Name);
            throw new GoogleTakeoutNotStartedException("The server's browser failed on Google's page.");
        }
        finally
        {
            await browsers.CloseAsync(browser).ConfigureAwait(false);
        }
    }
}

public static class GoogleTakeoutCreatePageRegistration
{
    /// <summary>Gives Google Takeout the host's browser; call it before the providers register, whose stand-in it replaces.</summary>
    public static IServiceCollection AddGoogleTakeoutCreatePage(this IServiceCollection services) =>
        services.AddSingleton<IGoogleTakeoutCreatePage>(sp => new GoogleTakeoutCreatePage(sp.GetRequiredService<SiteBrowserManager>(),
            new GoogleTakeoutSignInDefinition(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<GoogleTakeoutCreatePage>>()));
}

/// <summary>One visit to Takeout's form, in one page that nothing else uses.</summary>
internal sealed class GoogleTakeoutCreateForm(IPage page, GoogleTakeoutSignInDefinition signIn, TimeProvider time, ILogger log)
{
    /// <summary>How long Google's page may take for each step before the request is sent.</summary>
    public TimeSpan StepTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long Google may take to answer the request.</summary>
    public TimeSpan AnswerTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>What to do with a request that may leave; tests answer it themselves.</summary>
    public Func<IRequest, Task> Pass { get; init; } = r => r.ContinueAsync();

    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);

    /// <summary>The products ticked in the rows the form shows, as JSON.</summary>
    internal const string TickedScript =
        """
        () => JSON.stringify([...document.querySelectorAll('div[data-id][data-is-visible]')]
          .filter(row => row.getClientRects().length && row.querySelector('input[type=checkbox]')?.checked)
          .map(row => row.dataset.id))
        """;

    private const string NextStep = "button[aria-label=\"Next step\"]";
    private const string SizeBox = "[role=combobox][aria-label=\"File size select\"]";

    /// <summary>The one visible Create export button, which has no label of its own.</summary>
    private const string CreateScript =
        "() => [...document.querySelectorAll('button')].find(b => b.innerText.trim() === 'Create export' && b.getClientRects().length && !b.disabled) ?? null";

    // Whether a request to start an export has left the page, was held back, or neither yet. It changes once.
    private const int Waiting = 0, Left = 1, Closed = 2;
    private volatile int _state = Waiting;

    private readonly TaskCompletionSource<TakeoutExport> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile IRequest? _sent;

    /// <summary>Whether Create export was pressed: only from then on may a request to start an export leave.</summary>
    private volatile bool _pressed;

    /// <summary>Whether the page sent Takeout something else after that press, which could be a start of a new kind.</summary>
    private volatile bool _unread;

    public static Uri Address(TakeoutExportRequest request) =>
        new($"{GoogleTakeoutClient.WebOrigin}/settings/takeout/custom/{string.Join(',', request.ProductIds)}?hl=en");

    public async Task<TakeoutExport> CreateAsync(string accountId, TakeoutExportRequest request, CancellationToken ct)
    {
        // A failure after the request left is seen here or not at all; do not let it go unobserved.
        _ = _answer.Task.ContinueWith(static t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        // A service worker's own requests would not be held.
        await page.SetBypassServiceWorkerAsync(true).WaitAsync(ct).ConfigureAwait(false);
        await page.SetRequestInterceptionAsync(true).WaitAsync(ct).ConfigureAwait(false);
        page.Request += OnRequest;
        page.Response += OnResponse;
        page.RequestFailed += OnRequestFailed;
        try
        {
            await PrepareAsync(accountId, request, ct).ConfigureAwait(false);
            var create = await WaitAsync(async () => await page.EvaluateFunctionHandleAsync(CreateScript).ConfigureAwait(false) as IElementHandle,
                "Google's form did not show its Create export button.", ct).ConfigureAwait(false);
            _pressed = true;
            await create.ClickAsync().WaitAsync(ct).ConfigureAwait(false);
            return await AnswerAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not GoogleTakeoutStartUncheckedException && (Interlocked.CompareExchange(ref _state, Closed, Waiting) == Left || _unread))
        {
            // The one place that decides: once a start, or something unread, was out, no failure may say that nothing started.
            log.LogWarning("Google Takeout: a started export could not be followed ({Error}).", ex.GetType().Name);
            throw new GoogleTakeoutStartUncheckedException();
        }
        finally
        {
            // The handlers stay on until the browser closes, so a late request is still held back.
            Interlocked.CompareExchange(ref _state, Closed, Waiting);
        }

        async void OnRequest(object? sender, RequestEventArgs e)
        {
            try
            {
                if (!GoogleTakeoutCreate.IsCall(e.Request.Url))
                {
                    if (_pressed && e.Request.Method != HttpMethod.Get && e.Request.Url.StartsWith(GoogleTakeoutClient.WebOrigin + "/", StringComparison.Ordinal))
                    {
                        // Set before the state is read, so that an outcome decided at this moment sees it or stops it.
                        _unread = true;
                        Interlocked.MemoryBarrier();
                        if (_state == Closed)
                        {
                            // "Nothing was started" is already told, so it must stay true.
                            await e.Request.AbortAsync().ConfigureAwait(false);
                            return;
                        }
                    }
                    await Pass(e.Request).ConfigureAwait(false);
                    return;
                }
                var form = e.Request.PostData?.ToString() ?? (e.Request.HasPostData ? await e.Request.FetchPostDataAsync().ConfigureAwait(false) : null);
                if (!GoogleTakeoutCreate.MayStart(e.Request.Url, form))
                {
                    // Once Create export is pressed, a call nobody has seen could be a start under a new name.
                    if (!_pressed || GoogleTakeoutCreate.IsKnownRead(e.Request.Url, form)) await Pass(e.Request).ConfigureAwait(false);
                    else await e.Request.AbortAsync().ConfigureAwait(false);
                    return;
                }
                if (_pressed && GoogleTakeoutCreate.IsWhatWasAsked(form, request) && Interlocked.CompareExchange(ref _state, Left, Waiting) == Waiting)
                {
                    _sent = e.Request;
                    log.LogWarning("Google Takeout: sending one confirmed request to start an export.");
                    await Pass(e.Request).ConfigureAwait(false);
                    return;
                }
                await e.Request.AbortAsync().ConfigureAwait(false);
                if (Interlocked.CompareExchange(ref _state, Closed, Waiting) == Waiting)
                    _answer.TrySetException(new GoogleTakeoutNotStartedException("Google's form was about to send something other than what was confirmed, so it was stopped."));
            }
            catch (Exception ex)
            {
                // Unreadable, or the page or the browser is gone. The deadline reports it, by whether the request had left.
                log.LogDebug("Google Takeout: a request could not be handled ({Error}).", ex.GetType().Name);
            }
        }

        async void OnResponse(object? sender, ResponseCreatedEventArgs e)
        {
            if (!ReferenceEquals(e.Response.Request, _sent)) return;
            try
            {
                if (!e.Response.Ok) throw new GoogleTakeoutStartUncheckedException();
                _answer.TrySetResult(GoogleTakeoutCreate.ParseAnswer(await e.Response.TextAsync().ConfigureAwait(false), time.GetUtcNow()));
            }
            catch (Exception ex)
            {
                // Google's own error too: its codes are not known, so none proves that nothing started.
                log.LogWarning("Google Takeout: the answer to a started export could not be read ({Error}).", ex.GetType().Name);
                _answer.TrySetException(new GoogleTakeoutStartUncheckedException());
            }
        }

        void OnRequestFailed(object? sender, RequestEventArgs e)
        {
            if (ReferenceEquals(e.Request, _sent)) _answer.TrySetException(new GoogleTakeoutStartUncheckedException());
        }
    }

    /// <summary>Opens the form, checks the account and the ticked products, and sets the file size.</summary>
    private async Task PrepareAsync(string accountId, TakeoutExportRequest request, CancellationToken ct)
    {
        try
        {
            await page.GoToAsync(Address(request).AbsoluteUri, new NavigationOptions
            {
                WaitUntil = [WaitUntilNavigation.DOMContentLoaded],
                Timeout = (int)StepTimeout.TotalMilliseconds,
            }).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NavigationException or TimeoutException)
        {
            // A slow page: look at what it shows, until the next deadline.
        }
        if (!GoogleTakeoutSignInDefinition.IsTakeoutPage(page.Url)) throw Stopped();

        var account = await WaitAsync(() => signIn.TryGetSignedInAccountAsync(page, ct), "Google's form did not say which account is signed in.", ct).ConfigureAwait(false);
        if (!string.Equals(account.AccountId, accountId, StringComparison.OrdinalIgnoreCase))
            throw new GoogleTakeoutNotStartedException("Google's form is signed in to another account.");

        // With an id it does not know, the form ticks every product, so the ticks are compared and not trusted.
        await WaitAsync(async () => await TickedAsync().ConfigureAwait(false) is { } ticked && ticked.SequenceEqual(request.ProductIds) ? ticked : null,
            "Google's form did not tick exactly the products that were confirmed.", ct).ConfigureAwait(false);
        await PressAsync(NextStep, "Google's form did not show its Next step button.", ct).ConfigureAwait(false);
        await PressAsync(SizeBox, "Google's form did not show its second step.", ct).ConfigureAwait(false);
        var size = $"[role=option][data-value=\"{request.FileBytes}\"]";
        await PressAsync(size, "Google's form did not offer the file size.", ct).ConfigureAwait(false);
        await WaitAsync(() => page.QuerySelectorAsync(size + "[aria-selected=true]"), "Google's form did not take the file size.", ct).ConfigureAwait(false);
    }

    private async Task<TakeoutExport> AnswerAsync(CancellationToken ct)
    {
        try
        {
            return await _answer.Task.WaitAsync(AnswerTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (Interlocked.CompareExchange(ref _state, Closed, Waiting) == Left) throw new GoogleTakeoutStartUncheckedException();
            if (_answer.Task.IsCompleted) return await _answer.Task.ConfigureAwait(false);
            throw GoogleTakeoutSignInDefinition.IsTakeoutPage(page.Url)
                ? new GoogleTakeoutNotStartedException("Google's form did not send the request.")
                : Stopped();
        }
    }

    /// <summary>The ticked products, sorted, or null while they cannot be read.</summary>
    private async Task<List<string>?> TickedAsync() =>
        JsonSerializer.Deserialize<List<string>>(await page.EvaluateFunctionAsync<string>(TickedScript).ConfigureAwait(false))?.Order(StringComparer.Ordinal).ToList();

    private async Task PressAsync(string selector, string otherwise, CancellationToken ct)
    {
        var element = await WaitAsync(async () =>
            await page.QuerySelectorAsync(selector + ":not([disabled])").ConfigureAwait(false) is { } found
            && await found.IsVisibleAsync().ConfigureAwait(false) ? found : null, otherwise, ct).ConfigureAwait(false);
        await element.ClickAsync().WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>What <paramref name="look"/> finds within one step's time. It stops as soon as Google moves the page elsewhere.</summary>
    private async Task<T> WaitAsync<T>(Func<Task<T?>> look, string otherwise, CancellationToken ct) where T : class
    {
        var deadline = DateTime.UtcNow + StepTimeout;
        while (true)
        {
            try
            {
                if (await look().WaitAsync(StepTimeout, ct).ConfigureAwait(false) is { } found) return found;
            }
            catch (Exception ex) when (ex is PuppeteerException or TimeoutException)
            {
                // The page is between documents; look again.
            }
            if (!GoogleTakeoutSignInDefinition.IsTakeoutPage(page.Url)) throw Stopped();
            if (DateTime.UtcNow >= deadline) throw new GoogleTakeoutNotStartedException(otherwise);
            await Task.Delay(Poll, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Google asks for the person: a sign-in, a confirmation or a bot check. Nothing here answers one.</summary>
    private static GoogleTakeoutNotStartedException Stopped() =>
        new($"Google asked for a sign-in or a check that only the person can do. They can start the export themselves on {GoogleTakeoutClient.WebOrigin}, or reconnect the Google Takeout connector.");
}
