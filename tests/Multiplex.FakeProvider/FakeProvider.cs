using System.ComponentModel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Multiplex.FakeProvider;
using Multiplex.Hosting;

[assembly: MultiplexProvider(typeof(FakeProvider))]

namespace Multiplex.FakeProvider;

/// <summary>An installed provider with one Beta service, <c>fake</c>, that acts for no one.</summary>
public sealed class FakeProvider : IMultiplexProvider
{
    public IReadOnlyList<MultiplexService> Services { get; } =
    [
        new("fake", "Fake", "https://www.example.com/")
        {
            NeedsSiteAccount = false,
            Stage = ServiceStage.Beta,
            Warning = "It only echoes.",
            IconFile = "icons/fake.png",
        },
    ];

    public void Register(IServiceCollection services, IConfiguration configuration) =>
        services.AddSingleton(new FakeEchoer(configuration["Fake:Prefix"] ?? "echo: "));
}

/// <summary>Registered by <see cref="FakeProvider.Register"/>, so a tool that answers proves registration ran.</summary>
public sealed record FakeEchoer(string Prefix);

[McpServerToolType]
[McpEndpoint("fake")]
public static class FakeTools
{
    [McpServerTool(Name = "fake_echo"), Description("Says the text back.")]
    public static string Echo(FakeEchoer echoer, [Description("What to say back.")] string text) => echoer.Prefix + text;
}
