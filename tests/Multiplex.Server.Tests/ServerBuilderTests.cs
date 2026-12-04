using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Multiplex.Hosting;
using Multiplex.Server.SampleHost;

namespace Multiplex.Server.Tests;

/// <summary>
/// What <see cref="MultiplexServerBuilder.AddService"/> refuses, so a host's mistake stops it at startup rather than
/// serving a service with no tools, no sign-in, or open to anyone.
/// </summary>
public sealed class ServerBuilderTests
{
    private static readonly MultiplexService Sample =
        new("sample", "Sample", "https://www.example.com/") { SignIn = typeof(SampleSignIn) };

    private static MultiplexServerBuilder Server() =>
        new ServiceCollection().AddLogging().AddMultiplexServer(new ConfigurationBuilder().Build());

    [Fact]
    public void A_tool_class_that_serves_another_service_is_refused()
    {
        var error = Assert.Throws<ArgumentException>(() => Server().AddService(Sample, typeof(OtherTools)));

        Assert.Contains($"tool class {typeof(OtherTools).FullName} serves 'other', not 'sample'", error.Message);
    }

    [Fact]
    public void A_tool_class_that_names_no_endpoint_is_refused()
    {
        var error = Assert.Throws<ArgumentException>(() => Server().AddService(Sample, typeof(UnmarkedTools)));

        Assert.Contains($"tool class {typeof(UnmarkedTools).FullName} names no [McpEndpoint]", error.Message);
    }

    [Fact]
    public void A_service_that_acts_on_a_site_account_without_a_sign_in_is_refused()
    {
        var error = Assert.Throws<ArgumentException>(() => Server().AddService(Sample with { SignIn = null }, typeof(SampleTools)));

        Assert.Contains("service 'sample' acts on a site account but names no sign-in definition (SignIn)", error.Message);
    }

    [Fact]
    public void A_service_added_twice_is_refused()
    {
        var server = Server().AddService(Sample, typeof(SampleTools));

        var error = Assert.Throws<InvalidOperationException>(() => server.AddService(Sample));

        Assert.Contains("'sample' is served twice", error.Message);
    }

    [Fact]
    public void The_server_is_added_once()
    {
        var services = new ServiceCollection();
        services.AddMultiplexServer(new ConfigurationBuilder().Build());

        Assert.Throws<InvalidOperationException>(() => services.AddMultiplexServer(new ConfigurationBuilder().Build()));
    }

    [Fact]
    public void An_added_service_requires_sign_in_at_its_endpoint_and_is_served_there()
    {
        var server = Server().AddService(Sample, typeof(SampleTools));
        using var provider = server.Services.BuildServiceProvider();

        Assert.Equal(["/sample/mcp"], provider.GetRequiredService<ServedServices>().EndpointPaths);
        var registrations = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Auth.AuthenticatedEndpointOptions>>();
        Mcp.McpEndpointRouting.EnsureEveryEndpointRequiresSignIn(provider.GetRequiredService<ServedServices>().All, registrations);
    }

    [ModelContextProtocol.Server.McpServerToolType]
    [McpEndpoint("other")]
    private static class OtherTools
    {
        [ModelContextProtocol.Server.McpServerTool(Name = "other_ping")]
        public static string Ping() => "pong";
    }

    [ModelContextProtocol.Server.McpServerToolType]
    private static class UnmarkedTools
    {
        [ModelContextProtocol.Server.McpServerTool(Name = "unmarked_ping")]
        public static string Ping() => "pong";
    }
}
