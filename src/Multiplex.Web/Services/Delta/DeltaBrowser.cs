using Multiplex.Server.SignIn;
using PuppeteerSharp;

namespace Multiplex.Web.Services.Delta;

/// <summary>
/// One Delta page in the server's windowed Chrome (#496, #512): on the person's saved Delta SkyMiles profile when one
/// is given and exists (one Chrome at a time on it), else on a fresh profile that is thrown away afterwards. Never
/// headless, never a changed user agent, never copied cookies.
/// </summary>
internal sealed class DeltaBrowser(SiteBrowserManager browsers)
{
    /// <summary>Runs <paramref name="work"/> on a new page, then closes the browser. <paramref name="what"/> names the work in refusals.</summary>
    public async Task<T> RunAsync<T>(DeltaPageProfile? profile, string what, Func<IPage, CancellationToken, Task<T>> work, CancellationToken ct)
    {
        IDisposable? accountLock = null;
        var saved = profile is null ? null : browsers.Paths.AccountProfile(profile.Owner, DeltaServiceRegistration.SkyMilesSlug, profile.AccountId);
        string dir;
        if (saved is not null && Directory.Exists(saved))
        {
            // The account's saved profile, as the session refresher uses it: one Chrome at a time on it.
            accountLock = await browsers.LockAccountAsync(profile!.Owner, DeltaServiceRegistration.SkyMilesSlug, profile.AccountId, ct).ConfigureAwait(false);
            dir = saved;
        }
        else
        {
            var root = Path.Combine(browsers.Paths.DataPath, "delta-browser");
            GoogleFlights.GoogleFlightsServiceRegistration.SweepLeftovers(browsers, root);
            dir = Path.Combine(root, "temp-" + Guid.NewGuid().ToString("N"));
        }
        var temporary = accountLock is null;
        try
        {
            var site = temporary ? DeltaServiceRegistration.Slug : DeltaServiceRegistration.SkyMilesSlug;
            // Delta refuses a headless Chrome, and running one would hide what the browser is: never, whatever the settings say.
            if (browsers.IsHeadless(site))
                throw new DeltaPageException($"This server runs Delta's browser without a window, so it cannot {what} on Delta. Nothing was sent to Delta.");
            var browser = await browsers.LaunchAsync(site, dir, ct).ConfigureAwait(false);
            try
            {
                var page = await browser.NewPageAsync().WaitAsync(ct).ConfigureAwait(false);
                await page.SetViewportAsync(DeltaSearchPage.Viewport).WaitAsync(ct).ConfigureAwait(false);
                return await work(page, ct).ConfigureAwait(false);
            }
            finally
            {
                await browsers.CloseAsync(browser).ConfigureAwait(false);
            }
        }
        finally
        {
            if (temporary) await browsers.DiscardProfileAsync(dir).ConfigureAwait(false);
            accountLock?.Dispose();
        }
    }
}
