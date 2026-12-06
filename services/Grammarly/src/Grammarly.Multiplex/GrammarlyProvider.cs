namespace Multiplex.Web.Services.Grammarly;

/// <summary>
/// Grammarly, as two connectors (#270; a person adds one of them):
/// <list type="bullet">
/// <item><c>/grammarly/mcp</c> checks as a guest: no Grammarly account, so connecting it is a consent page.</item>
/// <item><c>/grammarly-pro/mcp</c> checks as the person's own Grammarly account: connecting it signs in to Grammarly
/// live, and it offers every tool the guest connector does, with the account's plan's suggestions.</item>
/// </list>
/// </summary>
public sealed class GrammarlyProvider : IMultiplexProvider
{
    private const string Warning =
        "It uses Grammarly's own checker connection, which can change without notice, and Grammarly may refuse a network it thinks is automated.";

    public IReadOnlyList<MultiplexService> Services { get; } =
        [
            new(GrammarlyServiceRegistration.Slug, "Grammarly", "https://www.grammarly.com/")
            {
                NeedsSiteAccount = false,
                Stage = ServiceStage.Beta,
                Warning = Warning,
            },
            new(GrammarlyServiceRegistration.ProSlug, "Grammarly Pro", "https://app.grammarly.com/")
            {
                SignIn = typeof(GrammarlyProSignInDefinition),
                Stage = ServiceStage.Beta,
                Warning = Warning,
            },
        ];

    public void Register(IServiceCollection services, IConfiguration configuration) => services.AddGrammarlyService();
}
