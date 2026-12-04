using Microsoft.Extensions.DependencyInjection;
using Multiplex.Server.Auth;

namespace Multiplex.Tests.Auth;

/// <summary>Makes a service the app already registers a Beta one (#172), as if <c>Program.cs</c> had registered it so.</summary>
internal static class TestStages
{
    public static IServiceCollection MarkBeta(this IServiceCollection services, string slug, string? warning = null) =>
        services.PostConfigure<AuthenticatedEndpointOptions>(options =>
        {
            var index = options.Endpoints.FindIndex(e => e.Slug == slug);
            if (index < 0) throw new InvalidOperationException($"'{slug}' is not a registered service.");
            options.Endpoints[index] = options.Endpoints[index] with { Stage = ServiceStage.Beta, Warning = warning };
        });
}
