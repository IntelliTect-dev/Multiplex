using System.Net;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Multiplex.Web.Services.GoogleMaps;

public static class GoogleMapsServiceRegistration
{
    /// <summary>
    /// The signed-in connector, Google Maps itself: every Google Maps tool plus the person's saved lists (#283). The
    /// default address since #371.
    /// </summary>
    public const string SignedInSlug = "googlemaps";

    public const string SignedInDisplayName = "Google Maps";

    /// <summary>The signed-out connector: search, places, the first reviews, directions, hotels, restaurants and things to do with no Google sign-in.</summary>
    public const string SignedOutSlug = "googlemaps-noauth";

    public const string SignedOutDisplayName = "Google Maps - No Sign-In";

    /// <summary>
    /// The signed-in connector's slug before #371. Its address is no longer served; people's stored sign-ins under it are
    /// moved to <see cref="SignedInSlug"/> when the server starts.
    /// </summary>
    public const string FormerSignedInSlug = "googlemaps-signedin";

    /// <summary>
    /// Registers what both Google Maps connectors need; their provider calls it. The signed-out tools are served at
    /// <c>/googlemaps-noauth/mcp</c> and the signed-in ones at <c>/googlemaps/mcp</c>. Both use one
    /// <see cref="GoogleMapsClient"/> over plain HTTPS and one <see cref="GoogleMapsGate"/>: they send from the same address.
    /// Only the signed-in connector's sign-in and session renewal use a browser (approved by the owner 2026-12-06).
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
                // A redirect is how Google says "unusual traffic" or "sign in again": the client must see it, never follow
                // it. No cookie jar: a signed-out request carries none, and a signed-in one carries its own Cookie header.
                UseCookies = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All,
            });
        services.TryAddSingleton<GoogleMapsClient>();

        // The signed-in connector: sessions from the host's store, renewed by its refresher, resolved per request.
        services.AddHttpContextAccessor();
        services.AddMultiplexDataProtection();
        services.TryAddSingleton<ConfirmTokens>();
        services.TryAddSingleton<IGoogleMapsSessions, GoogleMapsSessions>();
        services.TryAddScoped<GoogleMapsSignedInContext>();
        return services;
    }
}
