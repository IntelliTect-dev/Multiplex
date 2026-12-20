using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using IPuppeteerBrowser = PuppeteerSharp.IBrowser;
using Multiplex.Server.SignIn;
using Multiplex.Sites.GoogleFlights;
using Multiplex.Sites.GoogleFlights.Browser;

namespace Multiplex.Web.Services.GoogleFlights;

/// <summary>Settings from the <c>GoogleFlights</c> configuration section.</summary>
public sealed class GoogleFlightsServiceOptions
{
    public const string Section = "GoogleFlights";

    /// <summary>Default currency for prices (ISO 4217).</summary>
    public string Currency { get; set; } = "USD";

    /// <summary>Default region Google prices for (two-letter country code).</summary>
    public string Region { get; set; } = "US";

    /// <summary>How long answers are reused, in minutes.</summary>
    public double CacheMinutes { get; set; } = 12;
}

public static class GoogleFlightsServiceRegistration
{
    /// <summary>
    /// Registers the one <see cref="GoogleFlightsClient"/> every request shares, so its cache, pacing and refusal
    /// cool-down cover the whole server, and the <see cref="GoogleFlightsOperations"/> over it that the tools call. Its
    /// provider (<c>Services/BuiltInProviders.cs</c>) calls it; its tools are served
    /// at <c>/google-flights/mcp</c>, which the provider puts behind Multiplex's sign-in with
    /// <c>NeedsSiteAccount = false</c>: it acts for no one's site account, so it needs a
    /// token from anywhere but the machine Multiplex runs on, and connecting it is a consent page.
    /// </summary>
    public static IServiceCollection AddGoogleFlightsService(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<GoogleFlightsServiceOptions>().Bind(configuration.GetSection(GoogleFlightsServiceOptions.Section));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(sp =>
        {
            var o = sp.GetRequiredService<IOptions<GoogleFlightsServiceOptions>>().Value;
            return new GoogleFlightsClient(new GoogleFlightsClientOptions
            {
                Currency = o.Currency,
                Region = o.Region,
                CacheDuration = TimeSpan.FromMinutes(o.CacheMinutes),
                CalendarPage = sp.GetService<SiteBrowserManager>() is { } browsers ? CalendarPage(browsers) : null,
            }, sp.GetRequiredService<TimeProvider>());
        });
        services.TryAddSingleton(sp => new GoogleFlightsOperations(sp.GetRequiredService<GoogleFlightsClient>()));
        return services;
    }

    /// <summary>The site slug the server's browser settings are read under (<c>Multiplex:Sites:google-flights:Headless</c>).</summary>
    internal const string Site = "google-flights";

    /// <summary>
    /// Reads Google's own Date grid and Price graph in the server's browser (#464; owner's decision 2026-12-20: browser
    /// use for Google Flights, Date grid and Price graph only). No sign-in and no saved profile: each read gets a fresh
    /// throwaway profile inside the data folder, deleted when the browser closes (a leftover is only browser cache).
    /// </summary>
    internal static BrowserCalendarPage CalendarPage(SiteBrowserManager browsers) => new(async ct =>
    {
        var profile = Path.Combine(browsers.Paths.DataPath, "google-flights-browser", "temp-" + Guid.NewGuid().ToString("N"));
        IPuppeteerBrowser browser;
        try
        {
            browser = await browsers.LaunchAsync(Site, profile, ct).ConfigureAwait(false);
        }
        catch
        {
            await browsers.DiscardProfileAsync(profile).ConfigureAwait(false);
            throw;
        }
        return new OpenBrowser(browser, async () =>
        {
            await browsers.CloseAsync(browser).ConfigureAwait(false);
            await browsers.DiscardProfileAsync(profile).ConfigureAwait(false);
        });
    });
}
