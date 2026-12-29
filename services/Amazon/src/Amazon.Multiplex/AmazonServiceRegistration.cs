using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Multiplex.Web.Services.Amazon;

public static class AmazonServiceRegistration
{
    /// <summary>
    /// Registers what the Amazon service needs; its provider (<c>Services/BuiltInProviders.cs</c>) calls it. Its tools
    /// are served at <c>/amazon/mcp</c> by <c>[McpEndpoint("amazon")]</c>.
    /// It reads Amazon over plain HTTPS and uses no browser.
    /// </summary>
    public static IServiceCollection AddAmazonService(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        // One gate for the whole host: Amazon sees one address, however many people use Multiplex.
        services.TryAddSingleton(sp => AmazonHttp.CreateGate(sp.GetRequiredService<TimeProvider>()));
        services.AddHttpClient(AmazonClient.HttpClientName, AmazonHttp.Configure)
            .ConfigurePrimaryHttpMessageHandler(AmazonHttp.CreateHandler);
        // The link a person opens to answer a robot check is on this server's public address.
        services.TryAddSingleton(sp => new AmazonLinks(() => sp.GetRequiredService<IMultiplexAddress>().BaseUrl));
        services.TryAddSingleton<AmazonClient>();
        services.AddSingleton<ISiteHandOver>(sp => sp.GetRequiredService<AmazonClient>());
        return services;
    }
}
