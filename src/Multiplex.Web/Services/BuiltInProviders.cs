using Multiplex.Web.Services;
using Multiplex.Web.Services.Amazon;
using Multiplex.Web.Services.Delta;
using Multiplex.Web.Services.GoogleFlights;
using Multiplex.Web.Services.GoogleMaps;
using Multiplex.Web.Services.GoogleRecorder;
using Multiplex.Web.Services.GoogleTakeout;
using Multiplex.Web.Services.Grammarly;
using Multiplex.Web.Services.LinkedIn;
using Multiplex.Web.Services.Pushover;
using Multiplex.Web.Services.Trakt;
using Multiplex.Web.Services.TripIt;

// The providers built into Multiplex (#186), in the order their services are registered: the first one's slug is
// the one the root protected resource metadata describes. They go through the same checks and the same
// registration as a provider installed from another repository; a deploy serves them unless one was removed.
[assembly: MultiplexProvider(typeof(TripItProvider))]
[assembly: MultiplexProvider(typeof(LinkedInProvider))]
[assembly: MultiplexProvider(typeof(AmazonProvider))]
[assembly: MultiplexProvider(typeof(GoogleFlightsProvider))]
[assembly: MultiplexProvider(typeof(DeltaProvider))]
[assembly: MultiplexProvider(typeof(GoogleMapsProvider))]
[assembly: MultiplexProvider(typeof(GrammarlyProvider))]
[assembly: MultiplexProvider(typeof(PushoverProvider))]
[assembly: MultiplexProvider(typeof(TraktProvider))]
[assembly: MultiplexProvider(typeof(GoogleRecorderProvider))]
[assembly: MultiplexProvider(typeof(GoogleTakeoutProvider))]

namespace Multiplex.Web.Services;

/// <summary>Google Flights acts for no one: connecting it is a consent page.</summary>
public sealed class GoogleFlightsProvider : IMultiplexProvider
{
    public IReadOnlyList<MultiplexService> Services { get; } =
        [new("google-flights", "Google Flights", "https://www.google.com/travel/flights") { NeedsSiteAccount = false }];

    public void Register(IServiceCollection services, IConfiguration configuration) => services.AddGoogleFlightsService(configuration);
}

/// <summary>
/// Delta, as two connectors: <c>delta</c> acts for no one (its reimbursement form needs no Delta sign-in, so connecting
/// it is a consent page); <c>delta-skymiles</c> reads Delta as the person's own SkyMiles account, signed in on Delta's
/// own page in the mirrored browser (#343).
/// </summary>
public sealed class DeltaProvider : IMultiplexProvider
{
    public IReadOnlyList<MultiplexService> Services { get; } =
        [
            new(DeltaServiceRegistration.Slug, "Delta", "https://www.delta.com/")
            {
                NeedsSiteAccount = false,
                Stage = ServiceStage.Beta,
                Warning = "Filing a reimbursement request has not yet been tried against delta.com: the first real request is its first test. Flight searches run in Delta's own page in the server's browser and take about a minute.",
            },
            new(DeltaServiceRegistration.SkyMilesSlug, DeltaServiceRegistration.SkyMilesDisplayName, "https://www.delta.com/")
            {
                SignIn = typeof(DeltaSkyMilesSignInDefinition),
                Stage = ServiceStage.Beta,
                Warning = "Searches run in Delta's own page in the server's browser and take about a minute. Delta ends a sign-in after about 30 minutes; after that, searches price as a guest.",
            },
        ];

    public void Register(IServiceCollection services, IConfiguration configuration) => services.AddDeltaService();
}