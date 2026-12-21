using Microsoft.Extensions.DependencyInjection.Extensions;
using Multiplex.Sites.Delta;

namespace Multiplex.Web.Services.Delta;

/// <summary>
/// Registers the Delta services: <c>/delta/mcp</c> (one shared <see cref="DeltaClient"/>, no Delta sign-in) and
/// <c>/delta-skymiles/mcp</c> (the person's own signed-in SkyMiles account, #343).
/// </summary>
public static class DeltaServiceRegistration
{
    public const string Slug = "delta";

    /// <summary>The signed-in connector: Delta as the person's own SkyMiles account.</summary>
    public const string SkyMilesSlug = "delta-skymiles";

    public const string SkyMilesDisplayName = "Delta SkyMiles";

    public static IServiceCollection AddDeltaService(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(sp => new DeltaClient(new DeltaClientOptions { Clock = sp.GetRequiredService<TimeProvider>() }));
        services.TryAddSingleton<Multiplex.Sites.Delta.SkyMiles.DeltaSkyMilesClient>(_ => new());
        services.TryAddSingleton<DeltaSkyMilesSessions>();
        return services;
    }
}
