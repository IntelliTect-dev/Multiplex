using Multiplex.Web.Services.GoogleMaps.SignIn;

namespace Multiplex.Web.Services.GoogleMaps;

/// <summary>
/// Google Maps, as two connectors a person chooses between (owner, 2026-12-06): Google Maps, signed out, where
/// connecting is a consent page; and Google Maps - Signed In, which signs in to the person's Google account and adds
/// their saved lists and fuller reviews. Both share one client. Each one's warning says how to choose, and both work
/// side by side if someone adds both.
/// </summary>
public sealed class GoogleMapsProvider : IMultiplexProvider
{
    public const string SignedOutWarning =
        "Add this or the Google Maps - Signed In connector, not both: this one needs no Google sign-in and offers search, place details, " +
        "the first reviews and directions; the Google Maps - Signed In connector adds your saved lists and fuller reviews. If both are " +
        "added, use the Google Maps - Signed In connector for anything needing your Google account and either one for everything else. " +
        "It uses Google Maps' own web calls, which can change without notice, and Google may pause a network it thinks is automated.";

    public const string SignedInWarning =
        "Add this or Google Maps, not both: this one signs in to your Google account and offers everything Google Maps " +
        "does plus your saved lists and fuller reviews; Google Maps needs no sign-in. If both are added, use this one for " +
        "anything needing your Google account (saved lists, full reviews) and either one for everything else. Unproven " +
        "until the owner signs in once and its live test passes. Google may refuse a browser sign-in it thinks is " +
        "automated, the saved sign-in covers your whole Google account, and Google may pause a network it thinks is automated.";

    public IReadOnlyList<MultiplexService> Services { get; } =
        [
            new(GoogleMapsServiceRegistration.Slug, "Google Maps", "https://www.google.com/maps")
            {
                NeedsSiteAccount = false,
                Stage = ServiceStage.Beta,
                Warning = SignedOutWarning,
            },
            new(GoogleMapsServiceRegistration.SignedInSlug, GoogleMapsServiceRegistration.SignedInDisplayName, "https://www.google.com/maps")
            {
                SignIn = typeof(GoogleMapsSignInDefinition),
                Stage = ServiceStage.Beta,
                Warning = SignedInWarning,
            },
        ];

    public void Register(IServiceCollection services, IConfiguration configuration) => services.AddGoogleMapsService();
}
