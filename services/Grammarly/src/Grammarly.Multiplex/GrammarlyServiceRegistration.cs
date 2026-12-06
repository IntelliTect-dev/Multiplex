using System.Net;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Multiplex.Web.Services.Grammarly;

public static class GrammarlyServiceRegistration
{
    public const string Slug = "grammarly";

    /// <summary>The signed-in connector: the same tools as the person's own Grammarly account.</summary>
    public const string ProSlug = "grammarly-pro";

    /// <summary>
    /// Registers what the Grammarly service needs; its provider calls it. Its tools are served at <c>/grammarly/mcp</c>
    /// by <c>[McpEndpoint("grammarly")]</c>. It asks Grammarly for a guest token over plain HTTPS and checks text over
    /// Grammarly's own WebSocket; it uses no browser.
    /// </summary>
    public static IServiceCollection AddGrammarlyService(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        // One gate for the whole host: Grammarly sees one address, however many people use Multiplex. Each check is one
        // token request at most and one socket, so the caps count checks.
        services.TryAddSingleton(sp => new GrammarlyGate(new SiteGate(
            new SiteGateOptions
            {
                Site = "Grammarly",
                PageSpacing = TimeSpan.FromSeconds(1),
                PageJitter = TimeSpan.FromSeconds(1),
                QueueLimit = TimeSpan.FromSeconds(60),
                HourlyCap = 120,
                DailyCap = 600,
            },
            sp.GetRequiredService<TimeProvider>())));
        services.AddHttpClient(GrammarlyClient.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // A guest needs no cookies, and a redirect is never an answer the client expects.
                UseCookies = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All,
            });
        services.TryAddSingleton<IGrammarlySocketFactory, ClientWebSocketFactory>();
        services.TryAddSingleton<GrammarlyClient>();
        services.AddHttpContextAccessor();
        services.TryAddSingleton<GrammarlyProSessions>();
        return services;
    }
}
