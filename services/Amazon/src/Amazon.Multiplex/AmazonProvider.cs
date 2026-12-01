namespace Multiplex.Web.Services.Amazon;

/// <summary>Amazon acts for no one: connecting it is a consent page.</summary>
public sealed class AmazonProvider : IMultiplexProvider
{
    public IReadOnlyList<MultiplexService> Services { get; } =
        [new("amazon", "Amazon", "https://www.amazon.com/") { NeedsSiteAccount = false }];

    public void Register(IServiceCollection services, IConfiguration configuration) => services.AddAmazonService();
}
