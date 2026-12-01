using Multiplex.Web.Services.TripIt.SignIn;

namespace Multiplex.Web.Services.TripIt;

/// <summary>TripIt: connecting it signs in to TripIt (#80), whose session its tools use.</summary>
public sealed class TripItProvider : IMultiplexProvider
{
    public IReadOnlyList<MultiplexService> Services { get; } =
        [new("tripit", "TripIt", "https://www.tripit.com/") { SignIn = typeof(TripItSignInDefinition) }];

    public void Register(IServiceCollection services, IConfiguration configuration) => services.AddTripItService(configuration);
}
