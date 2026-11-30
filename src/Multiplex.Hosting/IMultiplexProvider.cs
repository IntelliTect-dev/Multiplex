using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Multiplex.Hosting;

/// <summary>
/// One provider: the services it adds to Multiplex and what they need. Every service comes from a provider, whether
/// it is built into Multiplex or installed from another repository; both go through the same checks.
/// </summary>
/// <remarks>
/// A provider's MCP tools are the <c>[McpServerToolType]</c> classes in its assembly, each with
/// <see cref="McpEndpointAttribute"/> naming one of its <see cref="Services"/>. An installed provider's tool names
/// must start with its service's slug and an underscore, e.g. <c>polarsteps_list_trips</c>.
/// </remarks>
public interface IMultiplexProvider
{
    /// <summary>The services it adds, each served at <c>/{slug}/mcp</c>. At least one.</summary>
    IReadOnlyList<MultiplexService> Services { get; }

    /// <summary>
    /// Registers what its tools need (clients, options, pacing). The host has already registered each service's
    /// sign-in and its sign-in definition; <see cref="ISiteSessionStore"/>, <see cref="ISiteSessionRefresher"/>,
    /// <see cref="ConfirmTokens"/> and <see cref="TimeProvider"/> come from the host.
    /// </summary>
    void Register(IServiceCollection services, IConfiguration configuration);
}
