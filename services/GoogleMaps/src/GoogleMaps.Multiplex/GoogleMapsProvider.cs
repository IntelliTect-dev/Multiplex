namespace Multiplex.Web.Services.GoogleMaps;

/// <summary>Google Maps acts for no one in this first part (#283): connecting it is a consent page.</summary>
public sealed class GoogleMapsProvider : IMultiplexProvider
{
    public IReadOnlyList<MultiplexService> Services { get; } =
        [
            new(GoogleMapsServiceRegistration.Slug, "Google Maps", "https://www.google.com/maps")
            {
                NeedsSiteAccount = false,
                Stage = ServiceStage.Beta,
                Warning = "It uses Google Maps' own web calls, which can change without notice, and Google may pause a network it thinks is automated.",
            },
        ];

    public void Register(IServiceCollection services, IConfiguration configuration) => services.AddGoogleMapsService();
}
