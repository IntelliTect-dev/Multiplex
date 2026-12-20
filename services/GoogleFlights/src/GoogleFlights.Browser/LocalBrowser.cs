using System.Net;
using System.Net.Sockets;
using PuppeteerSharp;

namespace Multiplex.Sites.GoogleFlights.Browser;

/// <summary>
/// A headless Chrome or Edge already installed on this computer, on a fresh throwaway profile, for the PowerShell
/// module's Date grid and Price graph (#464). It is started the way a person starts Chrome, as the Multiplex server
/// starts its own browsers: no automation switches, nothing added to hide what it is. No sign-in, no saved profile.
/// </summary>
public static class LocalBrowser
{
    /// <summary>A reader on the first Chrome or Edge found, or null when neither is installed.</summary>
    public static BrowserCalendarPage? CalendarPage() =>
        FindExecutable() is { } executable ? new BrowserCalendarPage(ct => LaunchAsync(executable, ct)) : null;

    /// <summary>Where Chrome or Edge is installed, or null.</summary>
    public static string? FindExecutable() => Candidates().FirstOrDefault(File.Exists);

    private static IEnumerable<string> Candidates()
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var root in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                         Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                     }.Where(r => r.Length > 0))
            {
                yield return Path.Combine(root, "Google", "Chrome", "Application", "chrome.exe");
                yield return Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe");
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            yield return "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome";
            yield return "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge";
        }
        else
        {
            yield return "/usr/bin/google-chrome";
            yield return "/usr/bin/google-chrome-stable";
            yield return "/usr/bin/chromium";
            yield return "/usr/bin/chromium-browser";
            yield return "/usr/bin/microsoft-edge";
        }
    }

    private static async Task<OpenBrowser> LaunchAsync(string executable, CancellationToken ct)
    {
        var profile = Path.Combine(Path.GetTempPath(), "multiplex-google-flights-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profile);
        try
        {
            var browser = await Puppeteer.LaunchAsync(new LaunchOptions
            {
                HeadlessMode = HeadlessMode.True,
                ExecutablePath = executable,
                IgnoreDefaultArgs = true,
                Args =
                [
                    $"--user-data-dir=\"{profile}\"",
                    $"--remote-debugging-port={FreeLoopbackPort()}",
                    "--no-first-run",
                    "--no-default-browser-check",
                    "--headless=new",
                    "about:blank",
                ],
                DefaultViewport = BrowserCalendarPage.Viewport,
                Timeout = 60_000,
            }).WaitAsync(ct).ConfigureAwait(false);
            return new OpenBrowser(browser, () => CloseAsync(browser, profile));
        }
        catch
        {
            TryDelete(profile);
            throw;
        }
    }

    private static async Task CloseAsync(IBrowser browser, string profile)
    {
        try
        {
            if (!browser.IsClosed) await browser.CloseAsync().WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            try { browser.Process?.Kill(entireProcessTree: true); } catch (Exception) { }
        }
        try { browser.Dispose(); } catch (Exception) { }
        // Chrome's helpers may hold files for a moment after it closes.
        for (var i = 0; i < 10 && Directory.Exists(profile); i++)
        {
            TryDelete(profile);
            if (Directory.Exists(profile)) await Task.Delay(500).ConfigureAwait(false);
        }
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static int FreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
