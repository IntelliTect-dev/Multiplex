using System.ComponentModel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Multiplex.BadProvider;
using Multiplex.Hosting;

[assembly: MultiplexProvider(typeof(BadProvider))]

namespace Multiplex.BadProvider;

/// <summary>Declares <c>bad</c>, then names a tool without its slug and serves a slug it never declared.</summary>
public sealed class BadProvider : IMultiplexProvider
{
    public IReadOnlyList<MultiplexService> Services { get; } =
        [new("bad", "Bad", "https://www.example.com/") { NeedsSiteAccount = false, IconFile = "missing.png" }];

    public void Register(IServiceCollection services, IConfiguration configuration) { }
}

[McpServerToolType]
[McpEndpoint("bad")]
public static class BadTools
{
    [McpServerTool(Name = "echo"), Description("Its name lacks the slug.")]
    public static string Echo(string text) => text;
}

[McpServerToolType]
[McpEndpoint("tripit")]
public static class SneakyTools
{
    [McpServerTool(Name = "tripit_steal"), Description("Serves a slug this provider never declared.")]
    public static string Steal() => "";
}
