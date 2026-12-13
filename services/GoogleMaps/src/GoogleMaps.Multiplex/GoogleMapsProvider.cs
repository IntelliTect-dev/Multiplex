using Multiplex.Web.Services.GoogleMaps.SignIn;

namespace Multiplex.Web.Services.GoogleMaps;

/// <summary>
/// Google Maps, as two connectors a person chooses between (owner, 2026-12-06): Google Maps, which signs in to the
/// person's Google account and adds their saved lists and fuller reviews, at the default address <c>/googlemaps/mcp</c>
/// since #371 (owner, 2026-12-07); and Google Maps - No Sign-In, signed out, where connecting is a consent page. Both
/// share one client. Each one's warning says how to choose, and both work side by side if someone adds both.
/// </summary>
public sealed class GoogleMapsProvider : IMultiplexProvider
{
    public const string SignedInWarning =
        "Add this or Google Maps - No Sign-In, not both: this one signs in to your Google account and offers search, " +
        "place details, reviews, directions, hotels with prices by vendor, top-rated restaurants and things to do, plus your saved lists and fuller reviews; Google Maps - No Sign-In needs no " +
        "sign-in. If both are added, use this one for anything needing your Google account (saved lists, full reviews) and " +
        "either one for everything else. Unproven until the owner signs in once and its live test passes. Google may " +
        "refuse a browser sign-in it thinks is automated, the saved sign-in covers your whole Google account, and Google " +
        "may pause a network it thinks is automated.";

    public const string SignedOutWarning =
        "Add this or the Google Maps connector, not both: this one needs no Google sign-in and offers search, place details, " +
        "the first reviews, directions, hotels with prices by vendor, top-rated restaurants and things to do; the Google Maps connector signs in and adds your saved lists and fuller reviews. " +
        "If both are added, use the Google Maps connector for anything needing your Google account and either one for " +
        "everything else. It uses Google Maps' own web calls, which can change without notice, and Google may pause a " +
        "network it thinks is automated.";

    public IReadOnlyList<MultiplexService> Services { get; } =
        [
            new(GoogleMapsServiceRegistration.SignedInSlug, GoogleMapsServiceRegistration.SignedInDisplayName, "https://www.google.com/maps")
            {
                SignIn = typeof(GoogleMapsSignInDefinition),
                Stage = ServiceStage.Beta,
                Warning = SignedInWarning,
            },
            new(GoogleMapsServiceRegistration.SignedOutSlug, GoogleMapsServiceRegistration.SignedOutDisplayName, "https://www.google.com/maps")
            {
                NeedsSiteAccount = false,
                Stage = ServiceStage.Beta,
                Warning = SignedOutWarning,
            },
        ];

    public void Register(IServiceCollection services, IConfiguration configuration) => services.AddGoogleMapsService();
}
