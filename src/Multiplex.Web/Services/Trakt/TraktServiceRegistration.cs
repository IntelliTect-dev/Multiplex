using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Multiplex.Sites.Trakt;

namespace Multiplex.Web.Services.Trakt;

/// <summary>
/// Trakt (#426), as the person's own account: connecting it starts Trakt's device sign-in on the connect page (enter a
/// code at trakt.tv/activate; no password passes through this server). Its tools read what the person watched, rated,
/// favorited and listed, browse and search Trakt's catalogue, and change the person's own history, ratings and
/// watchlist when asked (#520).
/// </summary>
public sealed class TraktProvider : IMultiplexProvider
{
    public IReadOnlyList<MultiplexService> Services { get; } =
        [
            new(TraktServiceRegistration.Slug, "Trakt", "https://trakt.tv/")
            {
                SignIn = typeof(TraktSignInDefinition),
                Stage = ServiceStage.Beta,
                Warning = "It uses this server's own Trakt API app, and it can change your Trakt history, ratings and watchlist when you ask.",
            },
        ];

    public void Register(IServiceCollection services, IConfiguration configuration) => services.AddTraktService(configuration);
}

/// <summary>The host's one gate for api.trakt.tv.</summary>
public sealed record TraktGate(SiteGate Gate);

public static class TraktServiceRegistration
{
    public const string Slug = "trakt";

    /// <summary>One shared <see cref="TraktClient"/>, configured from the <c>Trakt</c> section (client ID and secret).</summary>
    public static IServiceCollection AddTraktService(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddHttpContextAccessor();
        services.TryAddSingleton(TimeProvider.System);
        services.AddOptions<TraktClientOptions>().Bind(configuration.GetSection(TraktClientOptions.Section));
        // Trakt allows an app 1000 calls in 5 minutes; one tool call is one to four.
        services.TryAddSingleton(sp => new TraktGate(new SiteGate(
            new SiteGateOptions
            {
                Site = "Trakt",
                PageSpacing = TimeSpan.FromMilliseconds(200),
                PageJitter = TimeSpan.FromMilliseconds(200),
                QueueLimit = TimeSpan.FromSeconds(60),
                HourlyCap = 2000,
                DailyCap = 10000,
            },
            sp.GetRequiredService<TimeProvider>())));
        services.TryAddSingleton(sp =>
        {
            var gate = sp.GetRequiredService<TraktGate>().Gate;
            return new TraktClient(sp.GetRequiredService<IOptions<TraktClientOptions>>().Value, sp.GetRequiredService<TimeProvider>())
                .WithGate((send, ct) =>
                    gate.RunAsync<bool>(SiteRequestKind.Page, null, null, null, async token => { await send(token).ConfigureAwait(false); return true; }, ct));
        });
        services.TryAddSingleton<TraktDeviceSignIns>();
        return services;
    }
}
