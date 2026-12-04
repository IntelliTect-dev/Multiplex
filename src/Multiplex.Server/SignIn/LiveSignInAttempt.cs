using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Multiplex.Server.Sites;
using PuppeteerSharp;
using PuppeteerSharp.Input;

namespace Multiplex.Server.SignIn;

public enum AttemptState
{
    Starting,
    Live,
    Checking,

    /// <summary>Signed in, session stored; waiting for the person's browser to collect the redirect.</summary>
    Ready,
    Completed,
    Cancelled,
    TimedOut,
    Failed,
}

/// <summary>
/// One live sign-in: a fresh browser profile showing the site's sign-in page, mirrored to the
/// person's (phone) browser over a WebSocket, with their taps and typing replayed into it.
/// Navigation is locked to the site's allowed hosts. The attempt watches for the person to be
/// signed in, stores that account's session and keeps the profile; the connection being added is
/// bound to that account. Anything else (timeout, cancel, failure) closes the browser and deletes
/// the profile.
/// </summary>
public sealed class LiveSignInAttempt : IAsyncDisposable
{
    /// <summary>
    /// The pause between the key presses that replay text typed on the phone: a typing pace.
    /// The person typed every character; the phone sends them together when Send is tapped.
    /// </summary>
    internal static readonly TimeSpan KeystrokePause = TimeSpan.FromMilliseconds(50);

    /// <summary>How often the page's text boxes are read while a phone is connected (#224).</summary>
    private static readonly TimeSpan s_fieldPollInterval = TimeSpan.FromMilliseconds(700);

    /// <summary>How soon after an input they are read again: a tap can open a form, a scroll moves one.</summary>
    private static readonly TimeSpan s_fieldSoonDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>The longest one read of the boxes may take before the phone keeps the list it has.</summary>
    private static readonly TimeSpan s_fieldReadTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Lists of boxes a focus may still name: a tap on a list that changed a moment ago still means
    /// that box, found again in the latest list. A generation is the boxes (how many, where, what for), not their values: typing
    /// changes a value with every key, and must not age out the box being typed in.
    /// </summary>
    private const int FieldGenerations = 16;

    private readonly LiveSignInServices _services;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _stateLock = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _completeLock = new(1, 1);
    private readonly Lock _pagesLock = new();
    private readonly List<IPage> _pages = [];
    private readonly Channel<byte[]> _frames = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    // The page's text boxes, as the phone was last told them (#224).
    private readonly SemaphoreSlim _readFieldsSoon = new(0, 1);

    /// <summary>One input replayed at a time, even across a connection and the one that replaced it: two would type over each other.</summary>
    private readonly SemaphoreSlim _inputGate = new(1, 1);
    private readonly Lock _fieldsLock = new();
    private readonly Dictionary<int, IReadOnlyList<PhoneField>> _generations = [];
    private string? _fieldsKey;
    private string? _layoutKey;
    private int _fieldGeneration;
    private string? _lastFields;
    private Task<FieldRead>? _pendingFieldRead;

    /// <summary>
    /// The box being typed into from the phone, or last typed into if the phone left it and has tapped
    /// no other since, and what it holds as far as this has typed it (once left, only whether it holds
    /// anything); null when there is none.
    /// </summary>
    private TypedBox? _typedBox;

    /// <summary>
    /// A focus named a box no list holds any more: the phone thinks it is typing into a box, and the
    /// page has none. The Enter after it is not pressed (it would submit the form from the box
    /// before, without this one) until a focus lands or the picture is tapped.
    /// </summary>
    private bool _focusLost;

    private IDisposable? _slot;
    private IBrowser? _browser;
    private ICDPSession? _lockSession;
    private DateTimeOffset _lastBlockedAt = DateTimeOffset.MinValue;
    private IPage? _mainPage;
    private volatile IPage? _activePage;
    private WebSocket? _client;

    /// <summary>Ends when the current connection's receive loop does: what a newer connection waits on before its first input.</summary>
    private Task _clientServed = Task.CompletedTask;

    // Inputs being replayed or waiting their turn, and when the last one ended: whether a replaced
    // connection still has some to replay. And how many have started: whether one overlapped a read
    // of the page's boxes, which may then show part of what it typed (#226).
    private int _replaying;
    private long _lastReplayEnded;
    private long _replaysStarted;
    private byte[]? _lastFrame;
    private string? _currentHost;
    private bool _currentSecure;
    private int _viewportWidth;
    private int _viewportHeight;
    private double _frameCssWidth;
    private double _frameCssHeight;
    private Uri? _completedUrl;
    private Task _run = Task.CompletedTask;
    private bool _profileKept;

    internal LiveSignInAttempt(ISiteSignInDefinition definition, string pendingId, string owner, LiveSignInServices services)
    {
        Definition = definition;
        PendingId = pendingId;
        Owner = SignInPaths.CheckOwner(owner);
        _services = services;
        Id = Base64Url(RandomNumberGenerator.GetBytes(32));
        TempProfile = services.Manager.Paths.NewTempProfile(owner, definition.Slug);
        _viewportWidth = services.Options.ViewportWidth;
        _viewportHeight = services.Options.ViewportHeight;
        _frameCssWidth = _viewportWidth;
        _frameCssHeight = _viewportHeight;
        StatusMessage = $"Opening the {definition.DisplayName} sign-in page…";
    }

    /// <summary>Unguessable id carried in the live page URL (<c>?a=</c>).</summary>
    public string Id { get; }

    public string PendingId { get; }

    /// <summary>The person signing in; the session and profile are kept under them, and only they may drive or finish it.</summary>
    public string Owner { get; }

    public ISiteSignInDefinition Definition { get; }

    public string Slug => Definition.Slug;

    public string TempProfile { get; }

    public AttemptState State { get; private set; } = AttemptState.Starting;

    public string StatusMessage { get; private set; }

    /// <summary>Where to send the person after a cancellation (from <see cref="IAuthorizationCompleter.FailAsync"/>).</summary>
    public Uri? ReturnUrl { get; private set; }

    /// <summary>The signed-in account once the attempt is <see cref="AttemptState.Ready"/>.</summary>
    public SiteAccount? Account { get; private set; }

    public DateTimeOffset? EndedAt { get; private set; }

    /// <summary>True once the browser can no longer be driven (anything past <see cref="AttemptState.Checking"/>).</summary>
    public bool HasEnded => State is not (AttemptState.Starting or AttemptState.Live or AttemptState.Checking);

    /// <summary>True when a new attempt for the same pending authorization may replace this one.</summary>
    public bool CanBeReplaced => State is AttemptState.TimedOut or AttemptState.Failed;

    /// <summary>The page being mirrored; for tests and diagnostics.</summary>
    internal IPage? ActivePage => _activePage;

    /// <summary>Completes when the attempt's browser work has finished and its resources are released.</summary>
    internal Task Completion => _run;

    public string DonePath => $"/connect/{Slug}/done?a={Id}";

    internal void Start(IDisposable slot)
    {
        _slot = slot;
        _lifetime.CancelAfter(_services.Options.AttemptTimeout);
        _run = Task.Run(RunAsync);
    }

    // ---------------------------------------------------------------- lifecycle

    private async Task RunAsync()
    {
        var ct = _lifetime.Token;
        var pump = Task.Run(() => PumpFramesAsync(ct));
        var fields = Task.Run(() => WatchFieldsAsync(ct));
        try
        {
            _browser = await _services.Manager.LaunchAsync(Slug, TempProfile, ct);
            _browser.Disconnected += (_, _) =>
            {
                if (!HasEnded && State != AttemptState.Checking)
                    _ = EndAsync(AttemptState.Failed, "The sign-in browser closed unexpectedly. Please start again.");
            };
            await LockNavigationAsync(_browser);

            var page = (await _browser.PagesAsync()).FirstOrDefault() ?? await _browser.NewPageAsync();
            _mainPage = page;
            await AttachPageAsync(page);
            await SetActiveAsync(page);
            if (!TrySetState(AttemptState.Starting, AttemptState.Live, $"Waiting for you to sign in to {Definition.DisplayName}…"))
                return;

            try
            {
                await page.GoToAsync(Definition.SignInStartUrl.AbsoluteUri,
                    new NavigationOptions { Timeout = 60_000, WaitUntil = [WaitUntilNavigation.DOMContentLoaded] });
            }
            catch (Exception ex) when (ex is NavigationException or TimeoutException)
            {
                // The page may still have rendered; the person sees whatever it shows and can reload.
                _services.Logger.LogWarning("Opening the {Site} sign-in page did not finish: {Error}", Slug, ex.GetType().Name);
            }

            while (State == AttemptState.Live)
            {
                await Task.Delay(_services.Options.PollInterval, ct);
                if (State != AttemptState.Live) break;

                SiteAccount? account = null;
                try
                {
                    account = await Definition.TryGetSignedInAccountAsync(page, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Usually a navigation tearing down the page's context mid-check; try again next tick.
                    _services.Logger.LogDebug("Sign-in check for {Site} failed: {Error}", Slug, ex.GetType().Name);
                }

                if (account is not null && TrySetState(AttemptState.Live, AttemptState.Checking, $"Signed in. Checking your {Definition.DisplayName} account…"))
                {
                    await OnSignedInAsync(page, account, ct);
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            await EndAsync(AttemptState.TimedOut, "The sign-in took too long and was stopped. You can start again.");
        }
        catch (Exception ex)
        {
            // The type only: a message can carry paths, URLs or text from the site's page.
            _services.Logger.LogError("Live sign-in for {Site} failed: {Error}", Slug, ex.GetType().Name);
            await EndAsync(AttemptState.Failed, "Something went wrong while signing in. Please start again.");
        }
        finally
        {
            await CleanUpAsync();
            _frames.Writer.TryComplete();
            await pump.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await fields.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task OnSignedInAsync(IPage page, SiteAccount account, CancellationToken ct)
    {
        _services.Logger.LogInformation("Live sign-in to {Site} reached account {AccountId}.", Slug, account.AccountId);

        var snapshot = await Definition.CaptureSnapshotAsync(page, ct);
        await CloseBrowserAsync();

        using (await _services.Manager.LockAccountAsync(Owner, Slug, account.AccountId, ct))
        {
            await _services.Manager.PromoteProfileAsync(Owner, Slug, TempProfile, account.AccountId, ct);
            _profileKept = true;
            await _services.Store.SetAsync(Owner, Slug, account.AccountId, snapshot, ct);
            await _services.Index.UpsertAsync(Owner, account, ct);
        }

        Account = account;
        _services.Logger.LogInformation("Stored the {Site} session for account {AccountId}.", Slug, account.AccountId);
        await EndAsync(AttemptState.Ready, $"Signed in to {Definition.DisplayName}. Returning you to the app…", DonePath);
    }

    /// <summary>
    /// Issues the authorization code (once) and returns where to send the person. Called when
    /// their browser arrives at the done URL, so the short-lived code is used straight away.
    /// </summary>
    public async Task<Uri?> CompleteAsync(IAuthorizationCompleter completer, CancellationToken ct)
    {
        await _completeLock.WaitAsync(ct);
        try
        {
            if (State == AttemptState.Completed) return _completedUrl;
            if (State != AttemptState.Ready || Account is null) return null;
            _completedUrl = await completer.CompleteAsync(PendingId, Owner, Account, ct);
            SetState(AttemptState.Completed, StatusMessage);
            return _completedUrl;
        }
        finally
        {
            _completeLock.Release();
        }
    }

    /// <summary>The person gave up: stop the browser, delete the profile and end the authorization.</summary>
    public async Task<Uri?> CancelAsync(IAuthorizationCompleter? completer)
    {
        if (!TryEnd(AttemptState.Cancelled, "Sign-in cancelled."))
            return State is AttemptState.Cancelled ? ReturnUrl : null;

        try { await _lifetime.CancelAsync(); } catch (ObjectDisposedException) { }
        if (completer is not null)
            ReturnUrl = await completer.FailAsync(PendingId, "access_denied", "Sign-in cancelled", CancellationToken.None);
        await AfterEndAsync(AttemptState.Cancelled, null);
        return ReturnUrl;
    }

    private async Task EndAsync(AttemptState state, string message, string? next = null)
    {
        if (TryEnd(state, message)) await AfterEndAsync(state, next);
    }

    /// <summary>Moves to an end state exactly once; false when the attempt had already ended.</summary>
    private bool TryEnd(AttemptState state, string message)
    {
        lock (_stateLock)
        {
            if (HasEnded) return false;
            State = state;
            StatusMessage = message;
            EndedAt = _services.Time.GetUtcNow();
            return true;
        }
    }

    private async Task AfterEndAsync(AttemptState state, string? next)
    {
        await BroadcastStatusAsync(next);
        if (state != AttemptState.Ready && !_lifetime.IsCancellationRequested)
        {
            try { await _lifetime.CancelAsync(); } catch (ObjectDisposedException) { }
        }
    }

    private void SetState(AttemptState state, string message)
    {
        lock (_stateLock)
        {
            State = state;
            StatusMessage = message;
        }
        _ = BroadcastStatusAsync(null);
    }

    private bool TrySetState(AttemptState from, AttemptState to, string message)
    {
        lock (_stateLock)
        {
            if (State != from) return false;
            State = to;
            StatusMessage = message;
        }
        _ = BroadcastStatusAsync(null);
        return true;
    }

    private async Task CleanUpAsync()
    {
        await CloseBrowserAsync();
        // Free the live-browser slot before any wait on the profile's files, so a new sign-in is
        // not refused while Chrome lets go of this one.
        Interlocked.Exchange(ref _slot, null)?.Dispose();
        if (!_profileKept)
        {
            try
            {
                await _services.Manager.DiscardProfileAsync(TempProfile);
            }
            catch (Exception ex)
            {
                _services.Logger.LogError("Could not delete temporary sign-in profile {Profile}: {Error}", Path.GetFileName(TempProfile), ex.GetType().Name);
            }
        }
    }

    private async Task CloseBrowserAsync()
    {
        var browser = Interlocked.Exchange(ref _browser, null);
        _activePage = null;
        await _services.Manager.CloseAsync(browser);
    }

    public async ValueTask DisposeAsync()
    {
        if (!HasEnded) await EndAsync(AttemptState.Cancelled, "The server stopped this sign-in.");
        try { await _lifetime.CancelAsync(); } catch (ObjectDisposedException) { }
        await _run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (_client is { State: WebSocketState.Open } client)
        {
            try { await client.CloseAsync(WebSocketCloseStatus.EndpointUnavailable, "server stopping", CancellationToken.None); } catch (Exception) { }
        }
        _lifetime.Dispose();
    }

    // ---------------------------------------------------------------- pages, navigation lock, screencast

    private async Task AttachPageAsync(IPage page)
    {
        lock (_pagesLock) _pages.Add(page);
        page.Popup += (_, e) => _ = OnPopupAsync(e.PopupPage);
        page.FrameNavigated += (_, e) =>
        {
            if (e.Frame != page.MainFrame) return;
            _ = OnNavigatedAsync(page, e.Frame.Url);
        };
        page.Close += (_, _) => _ = OnPageClosedAsync(page);
        page.Client.MessageReceived += (_, e) => OnCdpMessage(page, e);
        await page.SetViewportAsync(Viewport());
    }

    /// <summary>
    /// The navigation lock, browser-wide: every Document request (in any tab, including a new
    /// tab's very first request) is paused, and a top-level one to a host outside
    /// <see cref="ISiteSignInDefinition.AllowedNavigationHosts"/> is failed before it leaves the
    /// browser. Frames and sub-resources may load from anywhere.
    /// </summary>
    private async Task LockNavigationAsync(IBrowser browser)
    {
        var session = await browser.Target.CreateCDPSessionAsync();
        _lockSession = session;
        session.MessageReceived += (_, e) =>
        {
            if (e.MessageID == "Fetch.requestPaused") _ = DecideAsync(session, e.MessageData);
        };
        await session.SendAsync("Fetch.enable", new Dictionary<string, object>
        {
            ["patterns"] = new[]
            {
                new Dictionary<string, object> { ["urlPattern"] = "*", ["resourceType"] = "Document", ["requestStage"] = "Request" },
            },
        });
    }

    private async Task DecideAsync(ICDPSession session, System.Text.Json.JsonElement paused)
    {
        try
        {
            var decision = await NavigationLock.DecideAsync(paused, Definition.AllowedNavigationHosts,
                frameId => IsTopLevelFrameAsync(session, frameId),
                (method, args) => session.SendAsync(method, args));
            if (decision.Outcome == PausedRequestOutcome.Blocked)
                await NotifyBlockedAsync(decision.Url);
            else if (decision.Outcome == PausedRequestOutcome.FailedClosed)
                _services.Logger.LogDebug("Navigation lock on {Site} refused a request it could not judge: {Error}", Slug, decision.Error?.GetType().Name);
        }
        catch (Exception ex)
        {
            // The request or browser went away mid-decision.
            _services.Logger.LogDebug("Navigation lock on {Site} skipped a request: {Error}", Slug, ex.GetType().Name);
        }
    }

    /// <summary>A page's main frame has the same id as its target; iframes (even out-of-process ones) are not "page" targets.</summary>
    private static async Task<bool> IsTopLevelFrameAsync(ICDPSession session, string? frameId)
    {
        if (string.IsNullOrEmpty(frameId)) return true; // unknown: treat as top level, i.e. block
        var targets = await session.SendAsync<System.Text.Json.JsonElement>("Target.getTargets");
        foreach (var info in targets.GetProperty("targetInfos").EnumerateArray())
        {
            if (info.GetProperty("targetId").GetString() == frameId)
                return info.GetProperty("type").GetString() == "page";
        }
        return false;
    }

    private ViewPortOptions Viewport() => new()
    {
        Width = _viewportWidth,
        Height = _viewportHeight,
        DeviceScaleFactor = _services.Options.DeviceScaleFactor,
    };

    private bool IsAllowed(string url) => NavigationLock.IsAllowed(url, Definition.AllowedNavigationHosts);

    /// <summary>
    /// Second line of the navigation lock: a tab whose navigation was refused (it shows Chrome's
    /// error page) is closed; a top-level page that somehow committed a page outside the allowed
    /// hosts is sent back to the sign-in page.
    /// </summary>
    private async Task OnNavigatedAsync(IPage page, string url)
    {
        try
        {
            var action = NavigationLock.AfterNavigation(url, Definition.AllowedNavigationHosts);
            if (action == CommittedPageAction.Ignore) return;
            if (action == CommittedPageAction.ErrorPage)
            {
                if (page != _mainPage)
                {
                    await page.CloseAsync();
                }
                else if (_services.Time.GetUtcNow() - _lastBlockedAt < TimeSpan.FromSeconds(5))
                {
                    // The error page is our own refusal: put the person back where they were.
                    // (A genuine network error stays on screen; they can Reload.)
                    try { await page.GoBackAsync(new NavigationOptions { Timeout = 30_000 }); }
                    catch (Exception) { }
                    if (!IsAllowed(page.Url))
                        await page.GoToAsync(Definition.SignInStartUrl.AbsoluteUri, new NavigationOptions { Timeout = 30_000 });
                }
                return;
            }
            if (action == CommittedPageAction.Blocked)
            {
                await NotifyBlockedAsync(url);
                if (page == _mainPage)
                    await page.GoToAsync(Definition.SignInStartUrl.AbsoluteUri, new NavigationOptions { Timeout = 30_000 });
                else
                    await page.CloseAsync();
                return;
            }
            if (page == _activePage)
            {
                ReadFieldsSoon();
                await SendUrlAsync(url);
            }
        }
        catch (Exception ex)
        {
            _services.Logger.LogDebug("Post-navigation check on {Site} skipped: {Error}", Slug, ex.GetType().Name);
        }
    }

    private async Task OnPopupAsync(IPage popup)
    {
        try
        {
            if (HasEnded) { await popup.CloseAsync(); return; }
            var url = popup.Url;
            // Its request was already refused by the lock (which told the phone); just close the tab.
            if (url is not ("" or "about:blank") && !IsAllowed(url))
            {
                await popup.CloseAsync();
                return;
            }
            await AttachPageAsync(popup);
            await SetActiveAsync(popup);
        }
        catch (Exception ex)
        {
            _services.Logger.LogDebug("Popup on {Site} could not be mirrored: {Error}", Slug, ex.GetType().Name);
        }
    }

    private async Task OnPageClosedAsync(IPage page)
    {
        IPage? fallback;
        lock (_pagesLock)
        {
            _pages.Remove(page);
            fallback = _pages.LastOrDefault(p => !p.IsClosed);
        }
        if (page == _activePage && fallback is not null && !HasEnded)
        {
            try { await SetActiveAsync(fallback); } catch (Exception) { }
        }
    }

    private async Task SetActiveAsync(IPage page)
    {
        var previous = _activePage;
        _activePage = page;
        if (previous is not null && previous != page && !previous.IsClosed)
        {
            try { await previous.Client.SendAsync("Page.stopScreencast"); } catch (Exception) { }
        }
        await StartScreencastAsync(page);
        ReadFieldsSoon();
        if (Uri.TryCreate(page.Url, UriKind.Absolute, out _)) await SendUrlAsync(page.Url);
    }

    private Task StartScreencastAsync(IPage page) =>
        page.Client.SendAsync("Page.startScreencast", new Dictionary<string, object>
        {
            ["format"] = "jpeg",
            ["quality"] = Math.Clamp(_services.Options.FrameQuality, 1, 100),
            ["maxWidth"] = (int)Math.Round(_viewportWidth * _services.Options.DeviceScaleFactor),
            ["maxHeight"] = (int)Math.Round(_viewportHeight * _services.Options.DeviceScaleFactor),
            ["everyNthFrame"] = 1,
        });

    private void OnCdpMessage(IPage page, MessageEventArgs e)
    {
        if (e.MessageID != "Page.screencastFrame") return;
        try
        {
            var data = e.MessageData;
            var sessionId = data.GetProperty("sessionId").GetInt32();
            // Ack straight away so Chrome keeps sending; only the newest frame is forwarded.
            _ = AckAsync(page, sessionId);
            if (page != _activePage) return;

            if (data.TryGetProperty("metadata", out var meta))
            {
                if (meta.TryGetProperty("deviceWidth", out var w) && w.TryGetDouble(out var width) && width > 0) _frameCssWidth = width;
                if (meta.TryGetProperty("deviceHeight", out var h) && h.TryGetDouble(out var height) && height > 0) _frameCssHeight = height;
            }
            var bytes = Convert.FromBase64String(data.GetProperty("data").GetString() ?? "");
            _lastFrame = bytes;
            _frames.Writer.TryWrite(bytes);
        }
        catch (Exception ex) when (ex is FormatException or KeyNotFoundException or InvalidOperationException)
        {
        }
    }

    private static async Task AckAsync(IPage page, int sessionId)
    {
        try
        {
            await page.Client.SendAsync("Page.screencastFrameAck", new Dictionary<string, object> { ["sessionId"] = sessionId });
        }
        catch (Exception)
        {
        }
    }

    private async Task PumpFramesAsync(CancellationToken ct)
    {
        await foreach (var frame in _frames.Reader.ReadAllAsync(CancellationToken.None))
        {
            if (_client is { State: WebSocketState.Open } client)
                await SendAsync(client, frame, WebSocketMessageType.Binary);
        }
    }

    // ---------------------------------------------------------------- the phone's WebSocket

    /// <summary>
    /// Serves one connected phone page until it disconnects. A newer connection replaces an
    /// older one; a dropped connection does not end the attempt (people switch apps to read a
    /// code), and a returning page is sent the current state and the last frame.
    /// </summary>
    public async Task ServeClientAsync(WebSocket socket, CancellationToken requestAborted)
    {
        var served = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectedAt = TimeProvider.System.GetTimestamp();
        var previous = Interlocked.Exchange(ref _client, socket);
        var previousServed = Interlocked.Exchange(ref _clientServed, served.Task);
        if (previous is not null && previous != socket) _ = CloseReplacedAsync(previous);
        var first = true;

        try
        {
            await SendTextAsync(socket, MirrorProtocol.Status(StateName(), StatusMessage, NextFor(State)));
            await SendTextAsync(socket, MirrorProtocol.Viewport(_viewportWidth, _viewportHeight));
            if (_currentHost is not null) await SendTextAsync(socket, MirrorProtocol.Url(_currentHost, _currentSecure));
            if (_lastFrame is { } frame && !HasEnded) await SendAsync(socket, frame, WebSocketMessageType.Binary);
            if (LastFields() is { } fields && State == AttemptState.Live) await SendTextAsync(socket, fields);
            ReadFieldsSoon();

            var buffer = new byte[MirrorProtocol.MaxMessageBytes];
            // Read on after a replacement has sent this one its close (CloseSent), until the phone answers it.
            while ((socket.State is WebSocketState.Open or WebSocketState.CloseSent) && !requestAborted.IsCancellationRequested)
            {
                var length = 0;
                ValueWebSocketReceiveResult result;
                do
                {
                    if (length == buffer.Length)
                    {
                        await socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "too big", CancellationToken.None);
                        return;
                    }
                    result = await socket.ReceiveAsync(buffer.AsMemory(length), requestAborted);
                    length += result.Count;
                } while (!result.EndOfMessage && result.MessageType != WebSocketMessageType.Close);

                if (result.MessageType == WebSocketMessageType.Close) break;
                // Still replayed after a newer connection replaced this one: the phone sent it before it
                // moved on (a phone replaces a connection that is slow to answer), and dropping it would
                // lose what was typed (#60). A replaced tab is told so, and sends nothing more.
                if (result.MessageType != WebSocketMessageType.Text) continue;
                if (MirrorProtocol.Parse(buffer.AsSpan(0, length)) is not { } input) continue;
                if (first)
                {
                    first = false;
                    await AfterReplacedAsync(previousServed, connectedAt);
                }
                // Answered on the socket it came in on, after every input before it has been replayed.
                if (input is PingInput) await SendTextAsync(socket, MirrorProtocol.Pong());
                else await HandleInputAsync(input);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
        }
        finally
        {
            Interlocked.CompareExchange(ref _client, null, socket);
            served.TrySetResult();
        }
    }

    /// <summary>How long a replaced connection may be quiet before a newer one stops waiting for it.</summary>
    private static readonly TimeSpan s_replacedQuiet = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Waits, before a newer connection's first input, until the one it replaced has replayed what it
    /// had already received, so the two never type out of turn. That one is done when its loop ends
    /// (the phone answered the close), or when it has been quiet for a moment since the newer one
    /// connected: a dead connection (half-open, #60) sends nothing more and must not hold the newer
    /// one up for long.
    /// </summary>
    private async Task AfterReplacedAsync(Task previousServed, long connectedAt)
    {
        while (!previousServed.IsCompleted)
        {
            var lastActive = Math.Max(connectedAt, Volatile.Read(ref _lastReplayEnded));
            if (Volatile.Read(ref _replaying) == 0 && TimeProvider.System.GetElapsedTime(lastActive) >= s_replacedQuiet)
                return;
            await Task.WhenAny(previousServed, Task.Delay(100));
        }
    }

    /// <summary>
    /// Closes a connection a newer one replaced, with a code that tells the older tab not to reconnect
    /// (else two tabs would take turns forever). Not awaited by the newer one: the older may be
    /// half-open (a phone back from another app) and never answer the close, and the newer must
    /// not wait on it (#60).
    /// <para>
    /// Only the close is sent: its loop goes on reading, so what the phone sent before it is still
    /// replayed. (A full close would read and throw away anything that came in while it waited for the
    /// answer.) One that has not closed in a while is dropped.
    /// </para>
    /// </summary>
    private static async Task CloseReplacedAsync(WebSocket previous)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await previous.CloseOutputAsync(MirrorProtocol.ReplacedCloseStatus, "replaced", timeout.Token);
            await Task.Delay(s_replacedGrace);
            if (previous.State != WebSocketState.Closed) previous.Abort();
        }
        catch (Exception)
        {
            previous.Abort();
        }
    }

    /// <summary>How long a replaced connection has to answer its close before it is dropped.</summary>
    private static readonly TimeSpan s_replacedGrace = TimeSpan.FromSeconds(30);

    /// <summary>Replays one input from the phone into the mirrored page, after any before it. Ignored unless the attempt is live.</summary>
    internal async Task HandleInputAsync(MirrorInput input)
    {
        Interlocked.Increment(ref _replaying);
        Interlocked.Increment(ref _replaysStarted);
        try
        {
            await _inputGate.WaitAsync();
            try
            {
                await ReplayAsync(input);
            }
            finally
            {
                _inputGate.Release();
            }
        }
        finally
        {
            Volatile.Write(ref _lastReplayEnded, TimeProvider.System.GetTimestamp());
            Interlocked.Decrement(ref _replaying);
        }
    }

    private async Task ReplayAsync(MirrorInput input)
    {
        // The phone reports its size as soon as it connects, usually while the browser is still starting.
        if (input is ViewportInput viewport)
        {
            if (!HasEnded)
            {
                try { await ResizeAsync(viewport.Width, viewport.Height); }
                catch (Exception ex) { _services.Logger.LogDebug("Resizing the {Site} mirror failed: {Error}", Slug, ex.GetType().Name); }
            }
            return;
        }
        if (State != AttemptState.Live || _activePage is not { IsClosed: false } page) return;
        try
        {
            switch (input)
            {
                case TapInput tap:
                    _focusLost = false;
                    await page.Mouse.ClickAsync((decimal)(tap.X * _frameCssWidth), (decimal)(tap.Y * _frameCssHeight));
                    break;
                case ScrollInput scroll:
                    await page.Mouse.MoveAsync((decimal)(scroll.X * _frameCssWidth), (decimal)(scroll.Y * _frameCssHeight));
                    await page.Mouse.WheelAsync((decimal)(scroll.DeltaX * _frameCssWidth), (decimal)(scroll.DeltaY * _frameCssHeight));
                    break;
                case TextInput text:
                    // That typing happened, so a failed sign-in can be followed (#60); never what was typed.
                    _services.Logger.LogInformation("Typed text from the type-here box into the {Site} sign-in page.", Slug);
                    // One key press per character, at a typing pace, as the person typed it on the
                    // phone; a character no key types is inserted as text. A site's bot protection
                    // scores the keystrokes on its sign-in form, and text that appears with no key
                    // presses is not how a person types (#61).
                    await TypeAsync(page, text.Text);
                    break;
                case KeyInput key:
                    if (_focusLost && key.Key == "Enter") break;
                    await page.Keyboard.PressAsync(key.Key);
                    break;
                case FocusInput focus:
                    await FocusBoxAsync(page, focus);
                    break;
                case ValueInput value:
                    await TypeValueAsync(page, value.Value);
                    break;
                case BlurInput:
                    // Not typed into any more, but still watched: a page's own Sign in button, tapped
                    // on the picture, can fail and empty it (#226).
                    _typedBox?.Leave();
                    break;
                case BackInput:
                    if (page != _mainPage) await page.CloseAsync();
                    else _ = page.GoBackAsync(new NavigationOptions { Timeout = 30_000 }).ContinueWith(_ => { }, TaskScheduler.Default);
                    break;
                case ReloadInput:
                    _ = page.ReloadAsync(new ReloadOptions { Timeout = 30_000 }).ContinueWith(_ => { }, TaskScheduler.Default);
                    break;
            }
        }
        catch (Exception ex)
        {
            // Never log the input itself: it may be a password.
            _services.Logger.LogDebug("Replaying a {Input} into the {Site} page failed: {Error}", input.GetType().Name, Slug, ex.GetType().Name);
        }
        finally
        {
            ReadFieldsSoon();
        }
    }

    // ---------------------------------------------------------------- the page's own text boxes (#224)

    private static Task TypeAsync(IPage page, string text) =>
        page.Keyboard.TypeAsync(text, new TypeOptions { Delay = (int)KeystrokePause.TotalMilliseconds });

    /// <summary>
    /// The phone focused its box over one of the page's: tap the page's box and clear it, whatever it
    /// held. The phone sends its box's whole text next, so the page's box ends up exactly what the
    /// phone shows, not what a list read before the last keystroke said it held.
    /// </summary>
    private async Task FocusBoxAsync(IPage page, FocusInput focus)
    {
        _typedBox = null;
        PhoneField? box;
        int generation;
        lock (_fieldsLock)
        {
            box = _generations.TryGetValue(focus.Generation, out var seen) && focus.Index < seen.Count ? SameBoxNow(seen[focus.Index], focus.Generation) : null;
            generation = _fieldGeneration;
        }
        if (box is null)
        {
            await LoseFocusAsync();
            return;
        }
        _focusLost = false;
        var x = (box.X + (box.W / 2)) * _frameCssWidth;
        var y = (box.Y + (box.H / 2)) * _frameCssHeight;
        // A frame from another origin that has only just loaded can miss a click: the browser hands it
        // to the page around the frame, which focuses the frame and not the box in it. Click again
        // until a box that takes text and covers the point has the focus, a few times at most.
        var landed = false;
        for (var clicks = 1; clicks <= 3 && !landed; clicks++)
        {
            if (clicks > 1) await Task.Delay(250);
            await page.Mouse.ClickAsync((decimal)x, (decimal)y);
            landed = await MirrorFields.TextBoxFocusedAtAsync(page, x, y);
        }
        if (!landed)
        {
            // Nothing there takes the typing. Another box may still have the focus: it must not be
            // cleared, nor typed into.
            await LoseFocusAsync();
            return;
        }
        await ClearBoxAsync(page);
        _typedBox = new TypedBox(box, generation);
    }

    /// <summary>
    /// The box the phone tapped, where it is now. A focus names the list the phone saw, which the page
    /// may have changed since: an error that pushes the form down moves the box, and a step that swaps
    /// it for another puts a different box in its place. From the latest list it is that box; from an
    /// older one, the only box in the latest list of the same kind, type and label. None when there is
    /// none, or more than one to choose from: with several boxes alike, the one at the same place in
    /// the list may be its neighbour (#226). Call holding <c>_fieldsLock</c>.
    /// </summary>
    private PhoneField? SameBoxNow(PhoneField seen, int generation) =>
        generation == _fieldGeneration ? seen : OnlyOneLike(_generations[_fieldGeneration], seen);

    /// <summary>Whether two listed boxes are the same box, as far as a list can tell: what it is for, its type and its label.</summary>
    private static bool Alike(PhoneField a, PhoneField b) => a.K == b.K && a.T == b.T && a.L == b.L;

    /// <summary>The one box in <paramref name="list"/> like <paramref name="box"/>; null when there is none, or more than one.</summary>
    private static PhoneField? OnlyOneLike(IReadOnlyList<PhoneField> list, PhoneField box)
    {
        var like = list.Where(b => Alike(b, box)).Take(2).ToList();
        return like.Count == 1 ? like[0] : null;
    }

    /// <summary>The phone's box no longer names one on the page: say so, and hold back the next Enter until a tap.</summary>
    private async Task LoseFocusAsync()
    {
        _focusLost = true;
        if (_client is { State: WebSocketState.Open } client) await SendTextAsync(client, MirrorProtocol.Lost());
    }

    /// <summary>Empties the focused box: select all by its editing command, which works whatever the platform's shortcut is, then Backspace.</summary>
    private static async Task ClearBoxAsync(IPage page)
    {
        await page.Keyboard.DownAsync("Control");
        try
        {
            await page.Keyboard.PressAsync("a", new PressOptions { Commands = ["selectAll"] });
        }
        finally
        {
            await page.Keyboard.UpAsync("Control");
        }
        await page.Keyboard.PressAsync("Backspace");
    }

    /// <summary>Types only the difference between what the page's box holds and the phone's whole text, key by key.</summary>
    private async Task TypeValueAsync(IPage page, string value)
    {
        if (_typedBox is not { Left: false } box) return;
        var (clear, left, back, insert) = EditKeys(box.Value, value);
        box.Value = value;
        if (clear) await ClearBoxAsync(page);
        if (!box.Logged && (back > 0 || insert.Length > 0))
        {
            box.Logged = true;
            // That typing happened, so a failed sign-in can be followed (#60); never what was typed.
            _services.Logger.LogInformation("Typed into a {Kind} box on the {Site} sign-in page.", box.Kind, Slug);
        }
        for (var i = 0; i < left; i++) await page.Keyboard.PressAsync("ArrowLeft");
        for (var i = 0; i < back; i++)
        {
            if (i > 0) await Task.Delay(KeystrokePause);
            await page.Keyboard.PressAsync("Backspace");
        }
        if (insert.Length > 0)
        {
            if (back > 0) await Task.Delay(KeystrokePause);
            await TypeAsync(page, insert);
        }
        if (left > 0) await page.Keyboard.PressAsync("End");
    }

    /// <summary>
    /// How to turn <paramref name="previous"/> into <paramref name="next"/> with the caret at the
    /// end: <c>Left</c> presses of ArrowLeft past what the two share at the end, <c>Back</c>
    /// Backspaces, then type <c>Insert</c> (and End again, when the caret moved).
    /// <para>
    /// The caret steps over, and Backspace deletes, what the browser draws as one character: an emoji
    /// of several code points, a letter and its accent mark. Counting those the browser's way is not
    /// possible here, so when any of what the keys would pass is not one character on its own, the box
    /// is cleared and the whole text typed again instead.
    /// </para>
    /// </summary>
    internal static KeyEdit EditKeys(string previous, string next)
    {
        var a = previous.EnumerateRunes().ToArray();
        var b = next.EnumerateRunes().ToArray();
        var p = 0;
        while (p < a.Length && p < b.Length && a[p] == b[p]) p++;
        var q = 0;
        while (q < a.Length - p && q < b.Length - p && a[a.Length - 1 - q] == b[b.Length - 1 - q]) q++;
        // Every UTF-16 unit from the edit to the end starts a character of its own: one ArrowLeft or Backspace each.
        var from = a[..p].Sum(r => r.Utf16SequenceLength);
        if (StringInfo.ParseCombiningCharacters(previous).Count(start => start >= from) != previous.Length - from)
            return new KeyEdit(true, 0, 0, next);
        return new KeyEdit(false, q, a.Length - p - q, string.Concat(b[p..(b.Length - q)].Select(r => r.ToString())));
    }

    /// <summary>
    /// The keys that turn the page box's text into the phone's: with <see cref="Clear"/>, select all,
    /// Backspace, and type <see cref="Insert"/> (the whole text); else <see cref="Left"/> presses of
    /// ArrowLeft, <see cref="Back"/> Backspaces, then type <see cref="Insert"/> (and End, after a Left).
    /// </summary>
    internal readonly record struct KeyEdit(bool Clear, int Left, int Back, string Insert);

    private void ReadFieldsSoon()
    {
        try { _readFieldsSoon.Release(); } catch (SemaphoreFullException) { }
    }

    private string? LastFields()
    {
        lock (_fieldsLock) return _lastFields;
    }

    /// <summary>Reads the page's text boxes while a phone is connected, and tells it when they change.</summary>
    private async Task WatchFieldsAsync(CancellationToken ct)
    {
        try
        {
            while (!HasEnded)
            {
                if (await _readFieldsSoon.WaitAsync(s_fieldPollInterval, ct)) await Task.Delay(s_fieldSoonDelay, ct);
                if (State == AttemptState.Live && _client is { State: WebSocketState.Open } && _activePage is { IsClosed: false } page)
                    await ReadFieldsAsync(page);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ReadFieldsAsync(IPage page)
    {
        // A read the page has not answered, even one past its deadline, is not joined by another: they would pile up.
        if (_pendingFieldRead is { IsCompleted: false }) return;
        // Whether a replay overlaps this read: one may be part way through typing what it was sent.
        // The count first: a replay that starts after it is a different count later, and one that
        // started before it is still running here, or has ended.
        var replays = Interlocked.Read(ref _replaysStarted);
        var quiet = Volatile.Read(ref _replaying) == 0;
        FieldRead read;
        try
        {
            var call = MirrorFields.ReadAsync(page);
            _pendingFieldRead = call;
            read = await call.WaitAsync(s_fieldReadTimeout);
        }
        catch (Exception ex)
        {
            // Usually a page mid-navigation; the next read looks again.
            _services.Logger.LogDebug("Reading the {Site} page's text boxes failed: {Error}", Slug, ex.GetType().Name);
            return;
        }

        var fields = MirrorFields.ForPhone(read);
        var focusedKind = MirrorFields.FocusedKind(read);
        string? message = null;
        int generation;
        lock (_fieldsLock)
        {
            var key = JsonSerializer.Serialize(fields) + "|" + focusedKind;
            if (key != _fieldsKey)
            {
                _fieldsKey = key;
                // A new generation only when the boxes moved or changed kind; a value that changed is the same
                // generation, sent again. Positions to a thousandth of the picture: sub-pixel layout jitter is
                // not a new set of boxes.
                var layout = string.Join(";", fields.Select(f => FormattableString.Invariant(
                    $"{Math.Round(f.X * 1000)},{Math.Round(f.Y * 1000)},{Math.Round(f.W * 1000)},{Math.Round(f.H * 1000)},{f.K},{f.T}")));
                if (layout != _layoutKey)
                {
                    _layoutKey = layout;
                    _fieldGeneration++;
                }
                _generations[_fieldGeneration] = fields;
                while (_generations.Count > FieldGenerations) _generations.Remove(_generations.Keys.Min());
                message = MirrorProtocol.Fields(_fieldGeneration, fields, focusedKind);
                _lastFields = message;
            }
            generation = _fieldGeneration;
        }
        if (message is not null && _client is { State: WebSocketState.Open } client) await SendTextAsync(client, message);
        // Looked at on every read, changed or not: one a replay overlapped is not looked at, and the
        // next read may find the list as it was.
        if (quiet && LetGoOfEmptiedBox(fields, generation, replays) is { } emptied && _client is { State: WebSocketState.Open } told)
            await SendTextAsync(told, emptied);
    }

    /// <summary>
    /// The page emptied the box typed into from the phone, as a failed sign-in does to its password
    /// box (#226), whether the phone is still in it (Go on its keyboard) or has left it (the page's
    /// own button, tapped on the picture). The phone's box still holds what was typed, and what is
    /// typed next would be added to it, into a box that may no longer have the focus. The box is let
    /// go, and the phone told which it was, so it empties its own and a tap starts it again. A box
    /// swapped for another in its place, once typed into, is one the page emptied too. Null, with
    /// nothing let go, unless the typed box is in <paramref name="fields"/> and empty there, and no
    /// replay has started since the read began: one may have typed what the read missed, or be about to.
    /// </summary>
    private string? LetGoOfEmptiedBox(IReadOnlyList<PhoneField> fields, int generation, long replays)
    {
        if (_typedBox is null || !_inputGate.Wait(0)) return null;
        try
        {
            if (Interlocked.Read(ref _replaysStarted) != replays || _typedBox is not { HoldsText: true } typed) return null;
            if (typed.FindIn(fields, generation) is not { N: 0 } box) return null;
            _typedBox = null;
            return MirrorProtocol.Emptied(generation, box.I);
        }
        finally
        {
            _inputGate.Release();
        }
    }

    /// <summary>The page's box typed into from the phone: the box as the latest list it was found in shows it, and that list's generation.</summary>
    private sealed class TypedBox(PhoneField box, int generation)
    {
        private PhoneField _box = box;
        private int _generation = generation;

        public string Kind => _box.K;

        /// <summary>What the page's box holds, as far as this has typed it.</summary>
        public string Value { get; set; } = "";

        /// <summary>Whether typing into it has been logged (once per focus).</summary>
        public bool Logged { get; set; }

        /// <summary>The phone left it: nothing more is typed into it, but the page emptying it is still noticed.</summary>
        public bool Left { get; private set; }

        /// <summary>Whether this typed text into it that the page has not been seen to empty.</summary>
        public bool HoldsText => Value.Length > 0 || _leftHolding;

        private bool _leftHolding;

        /// <summary>
        /// The phone left it. What was typed (a password, often) is not kept any longer than before
        /// it was watched once left: only whether there was any.
        /// </summary>
        public void Leave()
        {
            if (Left) return;
            _leftHolding = Value.Length > 0;
            Value = "";
            Left = true;
        }

        /// <summary>
        /// This box in <paramref name="fields"/>, the list of <paramref name="generation"/>. In a list of
        /// its own generation, the box at its place: the generation's boxes are in the same places, of
        /// the same kinds and types, and a label is no sign of another box, as pages change them (a
        /// placeholder cleared on focus). In a later list, the only box like it. Null when it is gone,
        /// or cannot be told from another.
        /// </summary>
        public PhoneField? FindIn(IReadOnlyList<PhoneField> fields, int generation)
        {
            var found = generation != _generation ? OnlyOneLike(fields, _box)
                : _box.I < fields.Count ? fields[_box.I]
                : null;
            if (found is not null) (_box, _generation) = (found, generation);
            return found;
        }
    }

    /// <summary>Matches the mirrored page's viewport to the phone's mirror area, within sane bounds.</summary>
    private async Task ResizeAsync(int width, int height)
    {
        width = Math.Clamp(width, 320, 1024);
        height = Math.Clamp(height, 360, 1100);
        if (Math.Abs(width - _viewportWidth) < 4 && Math.Abs(height - _viewportHeight) < 4)
        {
            await SendViewportAsync();
            return;
        }
        _viewportWidth = width;
        _viewportHeight = height;
        _frameCssWidth = width;
        _frameCssHeight = height;
        IPage[] pages;
        lock (_pagesLock) pages = [.. _pages.Where(p => !p.IsClosed)];
        foreach (var p in pages) await p.SetViewportAsync(Viewport());
        if (_activePage is { IsClosed: false } active)
        {
            try { await active.Client.SendAsync("Page.stopScreencast"); } catch (Exception) { }
            await StartScreencastAsync(active);
        }
        await SendViewportAsync();
    }

    /// <summary>Tells the phone the CSS size of the mirrored viewport, so it draws frames at that size.</summary>
    private async Task SendViewportAsync()
    {
        if (_client is { State: WebSocketState.Open } client)
            await SendTextAsync(client, MirrorProtocol.Viewport(_viewportWidth, _viewportHeight));
    }

    private async Task SendUrlAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Host.Length == 0) return;
        _currentHost = uri.Host;
        _currentSecure = uri.Scheme == Uri.UriSchemeHttps;
        if (_client is { State: WebSocketState.Open } client) await SendTextAsync(client, MirrorProtocol.Url(uri.Host, _currentSecure));
    }

    private async Task NotifyBlockedAsync(string url)
    {
        _lastBlockedAt = _services.Time.GetUtcNow();
        // file:, data: and the like have no host to name.
        var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host : "another site";
        _services.Logger.LogInformation("Blocked a navigation from the {Site} sign-in to {Host}.", Slug, host);
        if (_client is { State: WebSocketState.Open } client) await SendTextAsync(client, MirrorProtocol.Blocked(host));
    }

    private async Task BroadcastStatusAsync(string? next)
    {
        if (_client is { State: WebSocketState.Open } client)
            await SendTextAsync(client, MirrorProtocol.Status(StateName(), StatusMessage, next ?? NextFor(State)));
    }

    private string? NextFor(AttemptState state) => state switch
    {
        AttemptState.Ready or AttemptState.Completed => DonePath,
        AttemptState.Cancelled => ReturnUrl?.AbsoluteUri,
        _ => null,
    };

    private string StateName() => State switch
    {
        AttemptState.Starting => "starting",
        AttemptState.Live => "live",
        AttemptState.Checking => "checking",
        AttemptState.Ready or AttemptState.Completed => "ready",
        AttemptState.Cancelled => "cancelled",
        AttemptState.TimedOut => "timeout",
        _ => "failed",
    };

    private Task SendTextAsync(WebSocket socket, string json) =>
        SendAsync(socket, Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text);

    private async Task SendAsync(WebSocket socket, byte[] payload, WebSocketMessageType type)
    {
        await _sendLock.WaitAsync();
        try
        {
            if (socket.State == WebSocketState.Open)
                await socket.SendAsync(new ReadOnlyMemory<byte>(payload), type, endOfMessage: true, CancellationToken.None)
                    .AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (Exception ex) when (ex is WebSocketException or TimeoutException or ObjectDisposedException or OperationCanceledException)
        {
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>What a <see cref="LiveSignInAttempt"/> needs from the host.</summary>
internal sealed record LiveSignInServices(
    SiteBrowserManager Manager,
    SiteSessionStore Store,
    SiteAccountIndex Index,
    SignInOptions Options,
    Func<IAuthorizationCompleter?> Completer,
    TimeProvider Time,
    ILogger Logger);
