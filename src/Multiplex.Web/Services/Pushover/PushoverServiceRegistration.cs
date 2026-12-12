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

public static class PushoverServiceRegistration
{
    public const string Slug = "pushover";

    /// <summary>One shared <see cref="PushoverClient"/> over its own connection: no cookie jar, no redirects.</summary>
    public static IServiceCollection AddPushoverService(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.TryAddSingleton(_ => new PushoverClient());
        return services;
    }
}
