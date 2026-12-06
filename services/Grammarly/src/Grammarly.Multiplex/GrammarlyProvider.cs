namespace Multiplex.Web.Services.Grammarly;

/// <summary>
/// Grammarly checks as a guest in this first part (#270): no Grammarly account is used, so connecting it is a consent
/// page. Checking as a person's own account comes next and waits for the owner's decision on how that sign-in arrives.
/// </summary>
public sealed class GrammarlyProvider : IMultiplexProvider
{
    public IReadOnlyList<MultiplexService> Services { get; } =
        [
            new(GrammarlyServiceRegistration.Slug, "Grammarly", "https://www.grammarly.com/")
            {
                NeedsSiteAccount = false,
                Stage = ServiceStage.Beta,
                Warning = "It uses Grammarly's own checker connection, which can change without notice, and Grammarly may refuse a network it thinks is automated.",
            },
        ];

    public void Register(IServiceCollection services, IConfiguration configuration) => services.AddGrammarlyService();
}
