using Microsoft.Extensions.DependencyInjection.Extensions;
using Multiplex.Hosting;
using Multiplex.Sites.Delta;

namespace Multiplex.Web.Services.Delta;

/// <summary>
/// Registers Delta at <c>/delta/mcp</c>, one service whose Delta sign-in is optional (#579): one shared
/// <see cref="DeltaClient"/> and the searches work without it, and the account's own tools ask for it (#343).
/// </summary>
public static class DeltaServiceRegistration
{
    public const string Slug = "delta";

    public const string DisplayName = "Delta";

    /// <summary>The address of the separate signed-in connector until #579; its people's sign-ins moved to <see cref="Slug"/>.</summary>
    public const string FormerSkyMilesSlug = "delta-skymiles";

    /// <summary>The signed-in person's saved Delta account; null on a call that has none.</summary>
    internal static DeltaPageProfile? ProfileOf(System.Security.Claims.ClaimsPrincipal? user) =>
        SiteClaims.AccountOf(user) is { } account && account.Site == Slug ? new DeltaPageProfile(account.Owner, account.AccountId) : null;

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
