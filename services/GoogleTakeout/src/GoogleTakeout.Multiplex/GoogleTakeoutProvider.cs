using Microsoft.Extensions.DependencyInjection.Extensions;
using Multiplex.Sites.GoogleTakeout;

namespace Multiplex.Web.Services.GoogleTakeout;

/// <summary>
/// Google Takeout (#558), as the person's own Google account: its tools list what the person can export, follow their
/// exports and cancel one.
/// </summary>
public sealed class GoogleTakeoutProvider : IMultiplexProvider
{
    public IReadOnlyList<MultiplexService> Services { get; } =
        [
            new(GoogleTakeoutServiceRegistration.Slug, GoogleTakeoutServiceRegistration.DisplayName, "https://takeout.google.com/")
            {
                SignIn = typeof(GoogleTakeoutSignInDefinition),
                Stage = ServiceStage.Beta,
                Warning = "Unproven until the owner signs in once. It uses Google Takeout's own web calls, which can change without notice. "
                          + "Google may refuse a browser sign-in it thinks is automated, and the saved sign-in covers your whole Google account.",
            },
        ];

    public void Register(IServiceCollection services, IConfiguration configuration) => services.AddGoogleTakeoutService();
}

public static class GoogleTakeoutServiceRegistration
{
    public const string Slug = "googletakeout";

    public const string DisplayName = "Google Takeout";

    /// <summary>One client, and so one gate, for the whole host: Google sees one address, however many people use Multiplex.</summary>
    public static IServiceCollection AddGoogleTakeoutService(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddDataProtection();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ConfirmTokens>();
        services.TryAddSingleton(sp =>
        {
            var time = sp.GetRequiredService<TimeProvider>();
            return new GoogleTakeoutClient(new HttpClient(GoogleTakeoutClient.CreateHandler()), GoogleTakeoutClient.CreateGate(time), time,
                sp.GetRequiredService<ILogger<GoogleTakeoutClient>>());
        });
        services.TryAddSingleton<GoogleTakeoutRenewals>();
        services.TryAddScoped<GoogleTakeoutAccount>();
        return services;
    }
}
