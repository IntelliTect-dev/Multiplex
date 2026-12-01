using Multiplex.Web.Services.LinkedIn.SignIn;

namespace Multiplex.Web.Services.LinkedIn;

/// <summary>LinkedIn: connecting it signs in to LinkedIn, whose session its tools use.</summary>
public sealed class LinkedInProvider : IMultiplexProvider
{
    public IReadOnlyList<MultiplexService> Services { get; } =
        [new("linkedin", "LinkedIn", "https://www.linkedin.com/") { SignIn = typeof(LinkedInSignInDefinition) }];

    public void Register(IServiceCollection services, IConfiguration configuration) => services.AddLinkedInService(configuration);
}
