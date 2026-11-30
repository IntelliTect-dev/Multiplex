using Microsoft.Extensions.DependencyInjection.Extensions;
using Multiplex.Sites.Delta;

namespace Multiplex.Web.Services.Delta;

/// <summary>Registers the Delta service (<c>/delta/mcp</c>): one shared <see cref="DeltaClient"/>, no Delta sign-in.</summary>
public static class DeltaServiceRegistration
{
    public const string Slug = "delta";

    public static IServiceCollection AddDeltaService(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(sp => new DeltaClient(new DeltaClientOptions { Clock = sp.GetRequiredService<TimeProvider>() }));
        return services;
    }
}
