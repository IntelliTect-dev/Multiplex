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
        // Delta's search runs in its own page in the server's browser (#496); a host without site browsers cannot search.
        // Paced (#509): Delta stops answering rapid searches, so every search on the server goes through one pacer.
        services.TryAddSingleton(sp => new DeltaShieldPause(sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.TryAddSingleton<IDeltaSearchPage>(sp => new PacedDeltaSearchPage(
            sp.GetService<Multiplex.Server.SignIn.SiteBrowserManager>() is { } browsers
                ? new DeltaSearchPage(browsers, sp.GetRequiredService<ILogger<DeltaSearchPage>>())
                : new NoDeltaSearchPage(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetRequiredService<DeltaShieldPause>()));
        // My Trips (#512) and booking hand-offs (#516) run in Delta's page too: one page at a time, inside the same shield pause as searches.
        services.TryAddSingleton(sp => new DeltaPageTurn(sp.GetRequiredService<DeltaShieldPause>(), sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.TryAddSingleton<IDeltaTripPage>(sp => new ShieldGuardedTripPage(
            sp.GetService<Multiplex.Server.SignIn.SiteBrowserManager>() is { } browsers
                ? new DeltaTripPage(browsers, sp.GetRequiredService<ILogger<DeltaTripPage>>())
                : new NoDeltaTripPage(),
            sp.GetRequiredService<DeltaPageTurn>()));
        services.TryAddSingleton<IDeltaBookingPage>(sp => new ShieldGuardedBookingPage(
            sp.GetService<Multiplex.Server.SignIn.SiteBrowserManager>() is { } browsers
                ? new DeltaBookingPage(browsers, sp.GetRequiredService<ILogger<DeltaBookingPage>>())
                : new NoDeltaBookingPage(),
            sp.GetRequiredService<DeltaPageTurn>()));
        services.TryAddSingleton<IDeltaCancelPage>(sp => new ShieldGuardedCancelPage(
            sp.GetService<Multiplex.Server.SignIn.SiteBrowserManager>() is { } browsers
                ? new DeltaCancelPage(browsers, sp.GetRequiredService<ILogger<DeltaCancelPage>>())
                : new NoDeltaCancelPage(),
            sp.GetRequiredService<DeltaPageTurn>()));
        return services;
    }
}
