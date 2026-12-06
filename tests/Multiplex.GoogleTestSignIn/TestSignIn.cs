using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using PuppeteerSharp;

namespace Multiplex.GoogleTestSignIn;

/// <summary>How a test sign-in ended: the captured snapshot, or why there is none.</summary>
public sealed record TestSignInResult(string? Snapshot, string? Failure)
{
    public static TestSignInResult Captured(string snapshot) => new(snapshot, null);
    public static TestSignInResult Failed(string why) => new(null, why);
}

/// <summary>
/// A sign-in on this machine, with a person at the screen. It starts Chrome on a fresh profile folder of its own (never
/// the person's own profile) at <see cref="ISiteSignInDefinition.SignInStartUrl"/>, waits while the person signs in
/// themselves (it never types, reads or stores a password), and when <see cref="ISiteSignInDefinition.TryGetSignedInAccountAsync"/>
/// says an account is signed in, checks it is <c>expectedAccount</c> and captures the snapshot with
/// <see cref="ISiteSignInDefinition.CaptureSnapshotAsync"/>: the same rules, and the same snapshot, as the server's sign-in.
/// The browser is always closed with CDP <c>Browser.close</c>, never by killing its process, and its profile is then deleted.
/// Nothing it writes to <c>log</c> holds a cookie value or the account's email.
/// </summary>
public sealed class TestSignIn(ISiteSignInDefinition definition, string browserPath, string profileRoot, TextWriter log)
{
    /// <summary>How long it waits for the person to finish signing in.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How often it looks at the browser's pages.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Tests only: run Chrome headless.</summary>
    internal bool Headless { get; init; }

    /// <summary>Tests only: plays the person at the screen once the sign-in page is open.</summary>
    internal Func<IPage, Task>? Person { get; init; }

    /// <summary>Tests only: the Chrome process, so a test can see that it exited on its own.</summary>
    internal Process? BrowserProcess { get; private set; }

    /// <summary>The fresh profile folder this run used.</summary>
    public string? ProfileDirectory { get; private set; }

    public async Task<TestSignInResult> RunAsync(string expectedAccount, CancellationToken ct)
    {
        ProfileDirectory = Path.Combine(profileRoot, $"{definition.Slug}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(ProfileDirectory);
        var port = FreeLoopbackPort();
        // Started the way a person starts Chrome on a profile of its own, as the server's sign-in browser is: the
        // profile, a debugging port to drive it, no first-run screens, and no automation switches.
        var start = new ProcessStartInfo(browserPath) { UseShellExecute = false };
        string[] arguments =
        [
            $"--user-data-dir={ProfileDirectory}",
            $"--remote-debugging-port={port}",
            "--no-first-run",
            "--no-default-browser-check",
            .. Headless ? ["--headless=new"] : Array.Empty<string>(),
            "about:blank",
        ];
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        BrowserProcess = Process.Start(start) ?? throw new InvalidOperationException("The browser did not start.");

        IBrowser? browser = null;
        try
        {
            browser = await ConnectAsync(port, ct);
            var page = (await browser.PagesAsync()).FirstOrDefault() ?? await browser.NewPageAsync();
            await page.GoToAsync(definition.SignInStartUrl.AbsoluteUri);
            log.WriteLine($"Sign in to the test account ({TestSessionFile.AccountVariable}) in the browser window that opened. Waiting up to {Timeout.TotalMinutes:0} minutes.");
            var person = Person?.Invoke(page);
            return await WaitForSignInAsync(browser, expectedAccount, person, ct);
        }
        catch (PuppeteerException)
        {
            return TestSignInResult.Failed(BrowserClosed);
        }
        finally
        {
            await CloseAsync(browser);
            DeleteProfile();
        }
    }

    /// <summary>What it says when the browser went away (closed by the person, or crashed) before anyone signed in.</summary>
    public const string BrowserClosed = "The browser was closed before sign-in finished. Nothing was saved.";

    private async Task<TestSignInResult> WaitForSignInAsync(IBrowser browser, string expectedAccount, Task? person, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + Timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (person is { IsFaulted: true }) await person; // a test's person step failed: surface its error
            if (!browser.IsConnected || BrowserProcess is { HasExited: true })
                return TestSignInResult.Failed(BrowserClosed);
            foreach (var page in await browser.PagesAsync())
            {
                SiteAccount? account;
                try
                {
                    account = await definition.TryGetSignedInAccountAsync(page, ct);
                }
                catch (PuppeteerException)
                {
                    continue; // the page is navigating; look again next time
                }
                if (account is null) continue;
                if (!IsAccount(account, expectedAccount))
                    return TestSignInResult.Failed(
                        $"The browser is signed in to an account other than {TestSessionFile.AccountVariable}. Nothing was saved.");
                return TestSignInResult.Captured(await definition.CaptureSnapshotAsync(page, ct));
            }
            await Task.Delay(PollInterval, ct);
        }
        return TestSignInResult.Failed($"No sign-in finished within {Timeout.TotalMinutes:0} minutes. Nothing was saved.");
    }

    internal static bool IsAccount(SiteAccount account, string expected)
    {
        expected = expected.Trim();
        return string.Equals(account.AccountId, expected, StringComparison.OrdinalIgnoreCase)
               || account.Emails.Any(e => string.Equals(e.Trim(), expected, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<IBrowser> ConnectAsync(int port, CancellationToken ct)
    {
        var until = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            try
            {
                return await Puppeteer.ConnectAsync(new ConnectOptions { BrowserURL = $"http://127.0.0.1:{port}", DefaultViewport = null });
            }
            catch (Exception) when (DateTimeOffset.UtcNow < until)
            {
                await Task.Delay(250, ct);
            }
        }
    }

    /// <summary>Asks Chrome to close itself with CDP <c>Browser.close</c>, then waits for it to exit. Never kills it.</summary>
    private async Task CloseAsync(IBrowser? browser)
    {
        if (browser is not null)
        {
            try
            {
                var session = await browser.Target.CreateCDPSessionAsync();
                await session.SendAsync("Browser.close").WaitAsync(TimeSpan.FromSeconds(20));
            }
            catch (Exception ex) when (ex is PuppeteerException or TimeoutException or ObjectDisposedException)
            {
                // Chrome drops the connection as it closes; that is the expected end of Browser.close.
            }
            try { browser.Disconnect(); } catch (Exception) { }
        }
        else
        {
            log.WriteLine("Could not reach the browser over its debugging port; close its window yourself.");
        }
        if (BrowserProcess is { } process)
        {
            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (TimeoutException)
            {
                log.WriteLine("The browser has not exited yet; close its window yourself.");
            }
        }
    }

    private void DeleteProfile()
    {
        if (ProfileDirectory is null || !Directory.Exists(ProfileDirectory)) return;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                Directory.Delete(ProfileDirectory, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(500); // Chrome's helper processes let go of the profile shortly after it exits
            }
        }
        log.WriteLine($"Could not delete the sign-in browser profile {ProfileDirectory}; delete it yourself.");
    }

    private static int FreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
