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
        // One gate for the whole host: Google sees one address, however many people use Multiplex.
        services.TryAddSingleton(sp => GoogleMapsHttp.CreateGate(sp.GetRequiredService<TimeProvider>()));
        services.AddHttpClient(GoogleMapsClient.HttpClientName, GoogleMapsHttp.Configure)
            .ConfigurePrimaryHttpMessageHandler(GoogleMapsHttp.CreateHandler);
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
