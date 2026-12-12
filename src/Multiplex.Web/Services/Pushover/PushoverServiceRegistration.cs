using Microsoft.Extensions.DependencyInjection.Extensions;
using Multiplex.Sites.Pushover;

namespace Multiplex.Web.Services.Pushover;

/// <summary>
/// Pushover (#406), as the person's own account: connecting it shows a sign-in form on the connect page (no browser),
/// and its tools set the account up: list its devices and applications, register a desktop device, create an
/// application. It sends no notifications; an application's token does that.
/// </summary>
public sealed class PushoverProvider : IMultiplexProvider
{
    public IReadOnlyList<MultiplexService> Services { get; } =
        [
            new(PushoverServiceRegistration.Slug, "Pushover", "https://pushover.net/")
            {
                SignIn = typeof(PushoverSignInDefinition),
                Stage = ServiceStage.Beta,
                Warning = "It uses pushover.net's own account pages, which can change without notice.",
            },
        ];

    public void Register(IServiceCollection services, IConfiguration configuration) => services.AddPushoverService();
}

/// <summary>The host's one gate for pushover.net.</summary>
public sealed record PushoverGate(SiteGate Gate);

public static class PushoverServiceRegistration
{
    public const string Slug = "pushover";

    /// <summary>One shared <see cref="PushoverClient"/> over its own connection: no cookie jar, no redirects.</summary>
    public static IServiceCollection AddPushoverService(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.TryAddSingleton(TimeProvider.System);
        // One gate for the whole host: pushover.net sees one address, however many people use Multiplex. A tool call or a
        // sign-in is two or three requests.
        services.TryAddSingleton(sp => new PushoverGate(new SiteGate(
            new SiteGateOptions
            {
                Site = "Pushover",
                PageSpacing = TimeSpan.FromSeconds(1),
                PageJitter = TimeSpan.FromSeconds(1),
                QueueLimit = TimeSpan.FromSeconds(60),
                HourlyCap = 60,
                DailyCap = 300,
            },
            sp.GetRequiredService<TimeProvider>())));
        services.TryAddSingleton(sp =>
        {
            var gate = sp.GetRequiredService<PushoverGate>().Gate;
            return new PushoverClient().WithGate((send, ct) =>
                gate.RunAsync<bool>(SiteRequestKind.Page, null, null, null, async token => { await send(token).ConfigureAwait(false); return true; }, ct));
        });
        return services;
    }
}
