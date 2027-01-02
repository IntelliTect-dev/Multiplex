using System.Net;
using System.Net.Sockets;
using Multiplex.Hosting;
using PuppeteerSharp;

namespace Multiplex.Sites.WhatsApp.PowerShell;

/// <summary>This computer's own WhatsApp sign-in; tests replace it.</summary>
internal interface ILocalWhatsApp
{
    /// <summary>Opens a window with the QR code, and waits until it is scanned.</summary>
    Task<WhatsAppState> ConnectAsync(CancellationToken ct);

    Task DisconnectAsync(CancellationToken ct);

    Task<T> UseAsync<T>(Func<WhatsAppClient, Task<T>> call, CancellationToken ct);

    /// <summary>Closes the browser, if one is open.</summary>
    Task CloseAsync();
}

/// <summary>WhatsApp Web in this computer's Chrome, on a profile of its own, without a window except to sign in.</summary>
internal sealed class LocalWhatsApp : ILocalWhatsApp
{
    /// <summary>How long a person may take to scan the code.</summary>
    private static readonly TimeSpan s_scanTimeout = TimeSpan.FromMinutes(5);

    private readonly string _profile;
    private readonly WhatsAppPageKeeper _keeper;

    public LocalWhatsApp(string profile)
    {
        _profile = profile;
        _keeper = new WhatsAppPageKeeper(OpenAsync, static _ => true, TimeProvider.System);
    }

    public static string DefaultProfile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".multiplex", "whatsapp-profile");

    public Task<T> UseAsync<T>(Func<WhatsAppClient, Task<T>> call, CancellationToken ct) => _keeper.UseAsync(call, ct);

    public Task CloseAsync() => _keeper.CloseAsync(CancellationToken.None);

    private async Task<OpenWhatsAppPage> OpenAsync(CancellationToken ct)
    {
        if (!Directory.Exists(_profile)) throw new WhatsAppSignedOutException();
        var browser = await LaunchAsync(window: false).ConfigureAwait(false);
        try
        {
            var (client, _) = await WhatsAppBrowser.OpenAsync(browser, TimeProvider.System, ct).ConfigureAwait(false);
            return new OpenWhatsAppPage(client, () => CloseAsync(browser));
        }
        catch
        {
            await CloseAsync(browser).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<WhatsAppState> ConnectAsync(CancellationToken ct)
    {
        if (!CanShowWindow())
            throw new WhatsAppInputException("Connect-WhatsApp shows a QR code in a browser window, and this session has no screen. Run it on the computer's own desktop.");
        await _keeper.CloseAsync(ct).ConfigureAwait(false);
        var isNew = !Directory.Exists(_profile);
        CreatePrivateFolder(_profile);
        var browser = await LaunchAsync(window: true).ConfigureAwait(false);
        var connected = false;
        try
        {
            var deadline = DateTime.UtcNow + s_scanTimeout;
            while (true)
            {
                try
                {
                    var (_, state) = await WhatsAppBrowser.OpenAsync(browser, TimeProvider.System, ct, newLink: true).ConfigureAwait(false);
                    connected = true;
                    return state;
                }
                catch (WhatsAppSignedOutException) when (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(1000, ct).ConfigureAwait(false);
                }
                catch (SiteUnavailableException) when (browser.IsClosed)
                {
                    throw new WhatsAppSignedOutException("The window was closed before WhatsApp was signed in.");
                }
            }
        }
        finally
        {
            await CloseAsync(browser).ConfigureAwait(false);
            // A profile that never signed in is of no use; one that was there before is the person's.
            if (isNew && !connected) await DeleteProfileAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async Task DisconnectAsync(CancellationToken ct)
    {
        await _keeper.CloseAsync(ct).ConfigureAwait(false);
        if (!Directory.Exists(_profile)) return;
        if (IsInUse()) throw InUse();
        await DeleteProfileAsync(ct).ConfigureAwait(false);
    }

    private async Task DeleteProfileAsync(CancellationToken ct)
    {
        // Chrome's helper processes can hold the files for a few seconds more.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (Directory.Exists(_profile)) Directory.Delete(_profile, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 20)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<IBrowser> LaunchAsync(bool window)
    {
        if (IsInUse()) throw InUse();
        // Started as the server starts it: nothing that hides what the browser is, and no switch that breaks a sign-in.
        string[] args =
        [
            $"--user-data-dir=\"{_profile}\"",
            $"--remote-debugging-port={FreePort()}",
            "--no-first-run",
            "--no-default-browser-check",
            "--disable-background-timer-throttling",
            "--disable-renderer-backgrounding",
            "--disable-backgrounding-occluded-windows",
            window ? "--window-size=1200,900" : "--headless=new",
            "about:blank",
        ];
        try
        {
            return await Puppeteer.LaunchAsync(new LaunchOptions
            {
                HeadlessMode = window ? HeadlessMode.False : HeadlessMode.True,
                ExecutablePath = FindChrome(),
                IgnoreDefaultArgs = true,
                Args = args,
                DefaultViewport = window ? null : WhatsAppPage.Viewport,
                Timeout = 60_000,
            }).ConfigureAwait(false);
        }
        catch (PuppeteerException)
        {
            throw new SiteUnavailableException("Chrome did not start. If another PowerShell session uses WhatsApp, wait a minute after its last command, then try again.");
        }
    }

    private static async Task CloseAsync(IBrowser browser)
    {
        try
        {
            if (!browser.IsClosed) await browser.CloseAsync().WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is PuppeteerException or TimeoutException)
        {
            // Ended below.
        }
        try
        {
            if (browser.Process is { HasExited: false } process)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            // It exited in the meantime.
        }
    }

    private static SiteBusyException InUse() =>
        new("Another PowerShell session or window is using this computer's WhatsApp sign-in. Wait a minute after its last command, or close it, then try again.");

    /// <summary>On Windows, Chrome holds this file open. Elsewhere the file can outlive Chrome, so a failed start reports it.</summary>
    private bool IsInUse()
    {
        var lockFile = Path.Combine(_profile, "lockfile");
        if (!OperatingSystem.IsWindows() || !File.Exists(lockFile)) return false;
        try
        {
            using var _ = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    /// <summary>The sign-in lives in this folder, so only this person may read it. On Windows the home folder already sees to that.</summary>
    private static void CreatePrivateFolder(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static bool CanShowWindow() =>
        Environment.GetEnvironmentVariable("CI") is null or "" or "0" or "false"
        && (OperatingSystem.IsLinux()
            ? !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
            : Environment.UserInteractive);

    private static string FindChrome()
    {
        string Folder(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        const string chrome = @"Google\Chrome\Application\chrome.exe";
        string[] places = OperatingSystem.IsWindows()
            ? [Path.Combine(Folder(Environment.SpecialFolder.ProgramFiles), chrome), Path.Combine(Folder(Environment.SpecialFolder.ProgramFilesX86), chrome),
                Path.Combine(Folder(Environment.SpecialFolder.LocalApplicationData), chrome)]
            : OperatingSystem.IsMacOS()
                ? ["/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"]
                : ["/usr/bin/google-chrome", "/usr/bin/google-chrome-stable", "/usr/bin/chromium", "/usr/bin/chromium-browser"];
        return places.FirstOrDefault(File.Exists)
               ?? throw new WhatsAppInputException("Google Chrome was not found on this computer. Install it from https://www.google.com/chrome/, then try again.");
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
