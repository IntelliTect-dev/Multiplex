using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Multiplex.Web.Services.WhatsApp;

/// <summary>WhatsApp (#594), as the person's own account: its tools list, read and search chats, get media and send a message.</summary>
public sealed class WhatsAppProvider : IMultiplexProvider
{
    public IReadOnlyList<MultiplexService> Services { get; } =
        [
            new(WhatsAppServiceRegistration.Slug, WhatsAppServiceRegistration.DisplayName, "https://web.whatsapp.com/")
            {
                SignIn = typeof(WhatsAppSignInDefinition),
                Stage = ServiceStage.Beta,
                Warning = "It uses WhatsApp Web's own page, which can change without notice. WhatsApp's terms do not allow automated messaging, "
                          + "and it may restrict or ban an account it thinks is automated. The saved sign-in covers your whole WhatsApp account.",
            },
        ];

    public void Register(IServiceCollection services, IConfiguration configuration) => services.AddWhatsAppService();
}

public static class WhatsAppServiceRegistration
{
    public const string Slug = "whatsapp";

    public const string DisplayName = "WhatsApp";

    public static IServiceCollection AddWhatsAppService(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddDataProtection();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ConfirmTokens>();
        // The host replaces this one when it runs site browsers.
        services.TryAddSingleton<IWhatsAppPages, NoWhatsAppPages>();
        services.TryAddScoped<WhatsAppAccount>();
        return services;
    }
}
