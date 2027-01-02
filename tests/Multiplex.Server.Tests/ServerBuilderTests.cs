using Microsoft.AspNetCore.Builder;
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

    [Fact]
    public void A_sign_in_definition_for_another_site_stops_the_app_at_startup()
    {
        var builder = WebApplication.CreateBuilder();
        builder.AddMultiplexServer().AddService(Sample with { SignIn = typeof(OtherSiteSignIn) }, typeof(SampleTools));
        var app = builder.Build();

        var error = Assert.Throws<InvalidOperationException>(() => app.MapMultiplexServer());

        Assert.Contains("service 'sample': its sign-in definition signs in to 'other', not 'sample'", error.Message);
    }

    [Fact]
    public void A_used_site_that_no_service_serves_stops_the_app_at_startup()
    {
        var builder = WebApplication.CreateBuilder();
        builder.AddMultiplexServer().AddService(Sample, typeof(SampleTools)).AddService(Composite("sample", "nowhere"));
        var app = builder.Build();

        var error = Assert.Throws<InvalidOperationException>(() => app.MapMultiplexServer());

        Assert.Contains("service 'both' uses the site 'nowhere', which no service serves", error.Message);
        Assert.DoesNotContain("'sample', which", error.Message);
    }

    [Fact]
    public void A_used_site_without_a_sign_in_is_refused()
    {
        var open = new MultiplexService("open", "Open", "https://www.example.com/") { NeedsSiteAccount = false };

        Assert.Equal(["service 'both' uses the site 'open', which has no sign-in"], ServiceRules.UsedSiteProblemsOf([open, Composite("open")]));
    }

    [Fact]
    public void A_service_that_uses_sites_has_no_site_account_of_its_own()
    {
        var error = Assert.Throws<ArgumentException>(() => Server().AddService(Sample with { UsesSites = ["other", "sample", "other"] }));

        Assert.Contains("so it has none of its own (NeedsSiteAccount = false)", error.Message);
        Assert.Contains("names itself as a site it uses", error.Message);
        Assert.Contains("names 'other' twice", error.Message);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void A_sign_in_is_optional_when_the_service_does_not_need_an_account(bool needsAccount, bool optional)
    {
        var server = Server().AddService(Sample with { NeedsSiteAccount = needsAccount });
        server.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());

        var registered = Assert.Single(server.Services.BuildServiceProvider()
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<Auth.AuthenticatedEndpointOptions>>().Value.Endpoints);

        Assert.Equal((needsAccount, optional), (registered.NeedsSiteAccount, registered.SiteAccountOptional));
    }

    [Fact]
    public void A_service_that_uses_sites_acts_for_a_person()
    {
        var server = Server().AddService(Sample).AddService(Composite("sample"));
        server.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        var registered = server.Services.BuildServiceProvider()
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<Auth.AuthenticatedEndpointOptions>>().Value.Endpoints;

        Assert.True(registered.Single(e => e.Slug == "both").UsesOtherSites);
        Assert.False(registered.Single(e => e.Slug == "sample").UsesOtherSites);
    }

    private static MultiplexService Composite(params string[] sites) =>
        new("both", "Both", "https://www.example.com/") { NeedsSiteAccount = false, UsesSites = sites };

    [Fact]
    public void An_icon_file_that_is_missing_or_not_a_png_is_refused()
    {
        var server = Server().AddService(Sample, typeof(SampleTools));
        var notPng = Path.GetTempFileName();
        try
        {
            File.WriteAllText(notPng, "not a picture");

            Assert.Contains("is not a PNG", Assert.Throws<ArgumentException>(() => server.UseIconFile("sample", notPng)).Message);
            Assert.Contains("does not exist", Assert.Throws<ArgumentException>(() => server.UseIconFile("sample", notPng + ".missing")).Message);
        }
        finally
        {
            File.Delete(notPng);
        }
    }

    /// <summary>The sample site's sign-in, but for a site called "other".</summary>
    private sealed class OtherSiteSignIn : ISiteSignInDefinition
    {
        private readonly SampleSignIn _sample = new();
        public string Slug => "other";
        public string DisplayName => "Other";
        public Uri SignInStartUrl => _sample.SignInStartUrl;
        public IReadOnlyCollection<string> AllowedNavigationHosts => _sample.AllowedNavigationHosts;
        public Uri RefreshUrl => _sample.RefreshUrl;
        public Task<SiteAccount?> TryGetSignedInAccountAsync(PuppeteerSharp.IPage page, CancellationToken ct) => _sample.TryGetSignedInAccountAsync(page, ct);
        public Task<string> CaptureSnapshotAsync(PuppeteerSharp.IPage page, CancellationToken ct) => _sample.CaptureSnapshotAsync(page, ct);
        public Task<bool> IsSignedOutAsync(PuppeteerSharp.IPage page) => _sample.IsSignedOutAsync(page);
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
