using System.Reflection;
using ModelContextProtocol.Server;

namespace Multiplex.Web.Providers;

/// <summary>
/// What a provider must satisfy to be loaded (#186). Each method returns the problem in words a person can act on,
/// or null when there is none.
/// </summary>
public static class ProviderRules
{
    /// <summary>
    /// The libraries a provider shares with Multiplex. The host's copy is the one an installed provider runs with
    /// (the default load context loads it first), so the provider must have been built against a compatible one.
    /// </summary>
    private static readonly HashSet<string> Shared = new(StringComparer.OrdinalIgnoreCase)
    {
        "Multiplex.Hosting", "Multiplex.Core", "ModelContextProtocol", "ModelContextProtocol.Core", "ModelContextProtocol.AspNetCore", "PuppeteerSharp",
    };

    public static bool IsShared(string assemblyName) => Shared.Contains(assemblyName);

    /// <summary>The same major version, and the host's at least as new as the one the provider was built against.</summary>
    public static string? VersionProblem(string name, Version host, Version provider) =>
        provider.Major != host.Major ? $"it was built for {name} {provider.Major}.x, and this Multiplex has {host}"
        : provider > host ? $"it needs {name} {provider}, newer than this Multiplex's {host}"
        : null;

    /// <summary>An installed provider's tool names start with their service's slug, so two services never clash.</summary>
    public static string? ToolNameProblem(string slug, string? toolName) =>
        toolName is null ? $"a tool of '{slug}' has no Name; give it one starting with '{slug}_'"
        : toolName.StartsWith(slug + "_", StringComparison.Ordinal) ? null
        : $"tool '{toolName}' does not start with '{slug}_'";

    /// <summary>The tool classes in an assembly, each with the slug it serves (null when it names none).</summary>
    public static IEnumerable<(Type Type, string? Slug)> ToolTypes(IEnumerable<Type> types) =>
        types.Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null || t.GetCustomAttribute<McpEndpointAttribute>() is not null)
            .Select(t => (t, t.GetCustomAttribute<McpEndpointAttribute>()?.Slug));

    /// <summary>The names of a tool class's tools, as set on <c>[McpServerTool(Name = ...)]</c> (null when not set).</summary>
    public static IEnumerable<string?> ToolNames(Type toolType) =>
        toolType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>())
            .OfType<McpServerToolAttribute>()
            .Select(a => a.Name);
}

/// <summary>A provider that does not fit; startup stops with this message.</summary>
public sealed class ProviderException(string message) : Exception(message);
