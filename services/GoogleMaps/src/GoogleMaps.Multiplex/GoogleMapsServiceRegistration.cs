using System.Net;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Multiplex.Web.Services.GoogleMaps;

public static class GoogleMapsServiceRegistration
{
    public const string Slug = "googlemaps";

    /// <summary>
    /// Registers what the Google Maps service needs; its provider calls it. Its tools are served at
    /// <c>/googlemaps/mcp</c> by <c>[McpEndpoint("googlemaps")]</c>. It calls www.google.com over plain HTTPS, signed
    /// out and without cookies, and uses no browser.
    /// </summary>
    public static IServiceCollection AddGoogleMapsService(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        // One gate for the whole host: Google sees one address, however many people use Multiplex. A few seconds
        // between requests and an hourly cap keep well under the rate that has got a network blocked by Google.
        services.TryAddSingleton(sp => new GoogleMapsGate(new SiteGate(
            new SiteGateOptions { Site = "Google Maps", HourlyCap = 60, DailyCap = 300 },
            sp.GetRequiredService<TimeProvider>())));
        services.AddHttpClient(GoogleMapsClient.HttpClientName, c =>
            {
                c.Timeout = TimeSpan.FromSeconds(30);
                c.MaxResponseContentBufferSize = 16 * 1024 * 1024;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // A redirect is how Google says "unusual traffic": the client must see it, never follow it. No cookies:
                // every request stands alone, as signed out.
                UseCookies = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All,
            });
        services.TryAddSingleton<GoogleMapsClient>();
        return services;
    }
}
