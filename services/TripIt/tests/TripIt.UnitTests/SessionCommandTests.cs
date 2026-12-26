using TripIt;
using TripIt.Auth;
using Xunit;

namespace TripIt.UnitTests;

/// <summary>
/// The commands that renew or start a TripIt session: how each ends, and what the caller sees (#535). Every command here
/// is a small node script of the test's own: nothing signs in and nothing is sent.
/// </summary>
public sealed class SessionCommandTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("tripit-session-command").FullName;
    private readonly CancellationToken _ct = CancellationToken.None;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Script(string code)
    {
        var path = Path.Combine(_dir, "script.js");
        File.WriteAllText(path, code);
        return path;
    }

    private CommandSessionRefresher Refresher(string code, TimeSpan? timeout = null) => new($"node \"{Script(code)}\"", _dir, timeout);

    [Fact]
    public async Task A_refresh_runs_its_command_in_the_folder_given()
    {
        await Refresher("require('fs').writeFileSync('ran.txt', 'yes')").RefreshAsync(_ct);
        Assert.True(File.Exists(Path.Combine(_dir, "ran.txt")));
    }

    [Fact]
    public async Task A_failed_refresh_says_the_exit_code_and_only_the_start_of_the_error()
    {
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Refresher("process.stderr.write('not signed in ' + 'x'.repeat(5000), () => process.exit(3))").RefreshAsync(_ct));
        Assert.Contains("exited 3: not signed in", e.Message);
        Assert.True(e.Message.Length < 500);
    }

    [Fact]
    public async Task A_refresh_that_takes_too_long_is_a_timeout_not_a_cancelled_call()
    {
        await Assert.ThrowsAsync<TimeoutException>(() =>
            Refresher("setTimeout(() => {}, 60000)", TimeSpan.FromMilliseconds(300)).RefreshAsync(_ct));
    }

    [Fact]
    public async Task A_refresh_the_caller_stops_is_a_cancelled_call()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Refresher("setTimeout(() => {}, 60000)").RefreshAsync(stop.Token));
    }

    [Fact]
    public async Task A_refresh_that_takes_too_long_leaves_the_session_as_it_was()
    {
        var provider = Provider(Refresher("setTimeout(() => {}, 60000)", TimeSpan.FromMilliseconds(300)), new MemoryStore("old"));
        Assert.Null(await provider.RenewAsync(provider.Current, _ct));
        Assert.Equal("old", provider.Current.Cookie);
    }

    [Fact]
    public async Task A_sign_in_script_with_a_lot_of_output_still_ends()
    {
        // More than a pipe holds: without a reader the script waits for ever.
        var script = Script("const s = 'x'.repeat(1024); for (let i = 0; i < 400; i++) { require('fs').writeSync(1, s); require('fs').writeSync(2, s); } process.exit(7)");
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new TripItAuthenticator().BrowserLoginAsync(script, _ct).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Contains("code 7", e.Message);
    }

    [Fact]
    public async Task Stopping_a_sign_in_stops_its_script()
    {
        var pid = Path.Combine(_dir, "pid");
        var script = Script($"require('fs').writeFileSync({System.Text.Json.JsonSerializer.Serialize(pid)}, String(process.pid)); setTimeout(() => {{}}, 60000)");
        using var stop = new CancellationTokenSource();
        var signIn = new TripItAuthenticator().BrowserLoginAsync(script, stop.Token);
        for (var i = 0; i < 300 && !(File.Exists(pid) && new FileInfo(pid).Length > 0); i++) await Task.Delay(100);
        using var process = System.Diagnostics.Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(pid)));

        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => signIn);
        Assert.True(process.WaitForExit(10_000), "the sign-in script still runs");
    }

    [Fact]
    public async Task The_automatic_refresh_never_starts_a_browser()
    {
        // #556: nobody asked for a window. With no capture browser open, the refresh fails instead of starting one.
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var closedPort = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var profile = Path.Combine(_dir, "profile");
        var settings = new Dictionary<string, string>
        {
            ["TRIPIT_CDP_PORT"] = closedPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["TRIPIT_CAPTURE_PROFILE"] = profile,
            ["TRIPIT_CHROME_EXE"] = Path.Combine(_dir, "no-such-browser"),
        };
        const string Override = "TRIPIT_SESSION_REFRESH_COMMAND";
        var originalOverride = Environment.GetEnvironmentVariable(Override);
        Environment.SetEnvironmentVariable(Override, null);
        foreach (var (name, value) in settings) Environment.SetEnvironmentVariable(name, value);
        try
        {
            var refresher = CommandSessionRefresher.FromEnvironment();
            Assert.NotNull(refresher);
            Assert.Contains("renew-session.js", refresher.Command, StringComparison.Ordinal);

            var e = await Assert.ThrowsAsync<InvalidOperationException>(() => refresher.RefreshAsync(_ct));

            Assert.Contains("No capture browser is open", e.Message, StringComparison.Ordinal);
            // The script makes the profile folder just before it starts a browser.
            Assert.False(Directory.Exists(profile), "the refresh went on to start a browser");
        }
        finally
        {
            foreach (var name in settings.Keys) Environment.SetEnvironmentVariable(name, null);
            Environment.SetEnvironmentVariable(Override, originalOverride);
        }
    }

    [Theory]
    [InlineData(false, "createTarget background=true;closeTarget T1", "")]
    [InlineData(true, "createTarget background=true;closeTarget T1", "cookies failed")]
    public async Task The_automatic_refresh_uses_only_a_background_tab_and_always_closes_it(bool cookiesFail, string expected, string error)
    {
        var (calls, message) = await RenewWithFakeBrowserAsync(windows: 1, cookiesFail);

        // No reload, bringToFront or newPage: those would touch what the person sees.
        Assert.Equal(expected, calls);
        Assert.Contains(error, message, StringComparison.Ordinal);
        Assert.Equal(!cookiesFail, File.Exists(Path.Combine(_dir, "session.json")));
    }

    [Fact]
    public async Task The_automatic_refresh_opens_nothing_in_a_browser_without_a_window()
    {
        var (calls, message) = await RenewWithFakeBrowserAsync(windows: 0, cookiesFail: false);
        Assert.Equal("", calls);
        Assert.Contains("no window open", message, StringComparison.Ordinal);
    }

    /// <summary>Runs the real renewal script with a stand-in for Playwright, and returns what it asked of the browser.</summary>
    private async Task<(string Calls, string Error)> RenewWithFakeBrowserAsync(int windows, bool cookiesFail)
    {
        var tools = new DirectoryInfo(AppContext.BaseDirectory);
        while (tools is not null && !File.Exists(Path.Combine(tools.FullName, "tools", "renew-session.js"))) tools = tools.Parent;
        Assert.NotNull(tools);
        static string Js(string value) => System.Text.Json.JsonSerializer.Serialize(value);
        var refresher = Refresher($$"""
            const fs = require('fs'), http = require('http'), path = require('path'), Module = require('module');
            const calls = [], dir = {{Js(_dir)}};
            process.on('exit', () => fs.writeFileSync(path.join(dir, 'calls.txt'), calls.join(';')));
            const touch = name => async () => { calls.push(name); return page; };
            const page = { url: () => 'https://www.tripit.com/app/trips', bringToFront: touch('bringToFront'), reload: touch('reload'), goto: touch('goto') };
            let onRequest;
            const ctx = {
              pages: () => Array({{windows}}).fill(page), newPage: touch('newPage'), off() {}, on(_, handler) { onRequest = handler; },
              async cookies() {
                if ({{(cookiesFail ? "true" : "false")}}) throw new Error('cookies failed');
                return ['session_id', 'it_session_id', 'it_wa_csrf'].map(name => ({ name, value: 'fake' }));
              },
            };
            const cdp = { async send(method, args) {
              if (method === 'Target.createTarget') {
                calls.push('createTarget background=' + args.background);
                onRequest({ url: () => 'https://www.tripit.com/api/v2/get/profile', headers: () => ({}) });
                return { targetId: 'T1' };
              }
              calls.push('closeTarget ' + args.targetId);
            } };
            const browser = { contexts: () => [ctx], newBrowserCDPSession: async () => cdp, close: async () => {} };
            const load = Module._load;
            Module._load = function (name, ...rest) {
              return name === 'playwright' ? { chromium: { connectOverCDP: async () => browser } } : load.call(this, name, ...rest);
            };
            const server = http.createServer((_, answer) => answer.end('{}')).listen(0, '127.0.0.1', () => {
              server.unref();
              process.env.TRIPIT_CDP_PORT = String(server.address().port);
              process.env.TRIPIT_SESSION_FILE = path.join(dir, 'session.json');
              require({{Js(Path.Combine(tools.FullName, "tools", "renew-session.js"))}});
            });
            """, TimeSpan.FromSeconds(30));
        var failure = await Record.ExceptionAsync(() => refresher.RefreshAsync(_ct));
        return (await File.ReadAllTextAsync(Path.Combine(_dir, "calls.txt")), failure?.Message ?? "");
    }

    // ---------------------------------------------------------------- renewal

    private static LocalSessionProvider Provider(ISessionRefresher? refresher, MemoryStore store, TimeProvider? time = null) =>
        new(store, refresher, useEnvironmentAndFile: false, time: time);

    [Fact]
    public async Task A_rejected_session_is_refreshed_once_and_then_only_after_the_cool_down()
    {
        var store = new MemoryStore("old");
        var time = new ManualClock();
        var refresher = new ScriptedRefresher(() => { });
        var provider = Provider(refresher, store, time);

        Assert.Null(await provider.RenewAsync(provider.Current, _ct));
        Assert.Null(await provider.RenewAsync(provider.Current, _ct));
        Assert.Equal(1, refresher.Calls);

        time.Advance(LocalSessionProvider.DefaultRefreshCooldown);
        refresher.OnRefresh = () => store.Save(new SessionCredentials("new", "csrf"));
        Assert.Equal("new", (await provider.RenewAsync(provider.Current, _ct))?.Cookie);
        Assert.Equal(2, refresher.Calls);
    }

    [Fact]
    public async Task A_session_that_another_program_already_renewed_needs_no_refresh()
    {
        var store = new MemoryStore("old");
        var refresher = new ScriptedRefresher(() => { });
        var provider = Provider(refresher, store);
        var rejected = provider.Current;
        store.Save(new SessionCredentials("newer", "csrf"));

        Assert.Equal("newer", (await provider.RenewAsync(rejected, _ct))?.Cookie);
        Assert.Equal(0, refresher.Calls);
    }

    [Fact]
    public async Task A_refresh_that_fails_gives_no_session_and_with_no_session_nothing_is_refreshed()
    {
        var failing = new ScriptedRefresher(() => throw new InvalidOperationException("no browser"));
        var provider = Provider(failing, new MemoryStore("old"));
        Assert.Null(await provider.RenewAsync(provider.Current, _ct));
        Assert.Equal(1, failing.Calls);

        var untouched = new ScriptedRefresher(() => { });
        var empty = Provider(untouched, new MemoryStore(null));
        Assert.Null(await empty.RenewAsync(empty.Current, _ct));
        Assert.Equal(0, untouched.Calls);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class MemoryStore(string? cookie) : ISessionStore
    {
        private SessionCredentials? _saved = cookie is null ? null : new SessionCredentials(cookie, "csrf");

        public string Description => "memory";

        public bool TryLoad(out SessionCredentials credentials)
        {
            credentials = _saved ?? new SessionCredentials("", "");
            return _saved is not null;
        }

        public void Save(SessionCredentials credentials) => _saved = credentials;

        public void Clear() => _saved = null;
    }

    private sealed class ScriptedRefresher(Action onRefresh) : ISessionRefresher
    {
        public Action OnRefresh { get; set; } = onRefresh;
        public int Calls { get; private set; }

        public Task RefreshAsync(CancellationToken ct)
        {
            Calls++;
            OnRefresh();
            return Task.CompletedTask;
        }
    }
}
