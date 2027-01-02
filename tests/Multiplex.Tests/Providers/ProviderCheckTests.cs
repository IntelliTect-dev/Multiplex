using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Multiplex.Web.Providers;
using PuppeteerSharp;

namespace Multiplex.Tests.Providers;

/// <summary>
/// Each rule a provider must satisfy (#186), checked on a provider made here, so every rule has a test of its own
/// whether or not a built provider breaks it.
/// </summary>
public sealed class ProviderCheckTests : IDisposable
{
    private readonly string _folder = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "multiplex-provider-check", Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static readonly byte[] Png = File.ReadAllBytes(Path.Combine(ProviderTestApp.Good, "fake", "icons", "fake.png"));

    private sealed class TestProvider(params MultiplexService[] services) : IMultiplexProvider
    {
        public IReadOnlyList<MultiplexService> Services { get; } = services;
        public void Register(IServiceCollection services, IConfiguration configuration) { }
    }

    private LoadedProvider Installed(params MultiplexService[] services) =>
        new(new TestProvider(services), typeof(ProviderCheckTests).Assembly, _folder);

    private MultiplexService Service(string slug = "example", string? icon = "icon.png") =>
        new(slug, "Example", "https://www.example.com/") { NeedsSiteAccount = false, IconFile = icon };

    private string ProblemsOf(LoadedProvider provider) => string.Join(" | ", ProviderCatalog.ProblemsOf(provider));

    [Fact]
    public void An_icon_outside_the_providers_folder_is_refused()
    {
        File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(_folder)!, "outside.png"), Png);

        Assert.Contains("its icon '../outside.png' is not in its folder", ProblemsOf(Installed(Service(icon: "../outside.png"))));
    }

    [Fact]
    public void An_icon_that_is_not_a_PNG_is_refused()
    {
        File.WriteAllText(Path.Combine(_folder, "icon.png"), "<svg/>");

        Assert.Contains("its icon 'icon.png' is not a PNG", ProblemsOf(Installed(Service())));
    }

    [Fact]
    public void An_icon_ChatGPT_would_not_take_is_refused()
    {
        File.WriteAllBytes(Path.Combine(_folder, "icon.png"), [.. Png, .. new byte[11 * 1024]]);

        Assert.Contains("its icon 'icon.png' is over 10 KB", ProblemsOf(Installed(Service())));
    }

    [Fact]
    public void An_installed_service_without_an_icon_is_refused() =>
        Assert.Contains("service 'example' names no icon", ProblemsOf(Installed(Service(icon: null))));

    [Fact]
    public void A_service_that_acts_on_a_site_account_names_its_sign_in()
    {
        File.WriteAllBytes(Path.Combine(_folder, "icon.png"), Png);

        var problems = ProblemsOf(Installed(Service() with { NeedsSiteAccount = true }));

        Assert.Contains("acts on a site account but names no sign-in definition", problems);
    }

    [Fact]
    public void A_service_that_needs_no_site_account_may_offer_a_sign_in()
    {
        File.WriteAllBytes(Path.Combine(_folder, "icon.png"), Png);

        var problems = ProblemsOf(Installed(Service() with { SignIn = typeof(ExampleSignIn) }));

        Assert.DoesNotContain("sign-in", problems);
    }

    [Fact]
    public void An_optional_sign_in_is_on_the_sites_page_and_not_for_a_service_that_uses_other_sites()
    {
        File.WriteAllBytes(Path.Combine(_folder, "icon.png"), Png);

        var form = ProblemsOf(Installed(Service() with { SignIn = typeof(SignIn.StubFormSignIn) }));
        var composite = ProblemsOf(Installed(Service() with { SignIn = typeof(ExampleSignIn), UsesSites = ["polarsteps"] }));

        Assert.Contains("which a plain form sign-in cannot be yet", form);
        Assert.Contains("so it has none of its own", composite);
    }

    [Fact]
    public void A_slug_served_by_two_providers_is_refused()
    {
        var problems = ProviderCatalog.DuplicatesOf([Installed(Service("same")), Installed(Service("same"))]);

        Assert.Contains(problems, p => p.StartsWith("'same' is served by more than one provider", StringComparison.Ordinal));
    }

    [Fact]
    public void A_used_site_that_no_provider_serves_is_refused()
    {
        var composite = Installed(Service("both") with { UsesSites = ["polarsteps"] });

        Assert.Equal(["service 'both' uses the site 'polarsteps', which no service serves"], ProviderCatalog.UsedSiteProblemsOf([composite]));
        Assert.Empty(ProviderCatalog.UsedSiteProblemsOf(
            [composite, Installed(Service("polarsteps") with { NeedsSiteAccount = true, SignIn = typeof(ExampleSignIn) })]));
    }

    [Fact]
    public void A_tool_name_another_provider_already_uses_is_refused()
    {
        // Google Flights' built-in tools have no slug prefix, so an installed "search" may legally name one "search_flights".
        var builtIn = ProviderCatalog.Load(new ConfigurationBuilder().Build(), typeof(Program).Assembly).Providers;
        var flights = builtIn.Single(p => p.Name == "google-flights");
        var search = Installed(Service("search"));

        var problems = ProviderCatalog.DuplicatesOf([flights, search]);

        Assert.Contains(problems, p => p.Contains("tool 'search_flights' is served by more than one provider", StringComparison.Ordinal));
    }

    /// <summary>A definition is resolved from DI, so only the built server can say whether it starts and which site it signs in to.</summary>
    [Fact]
    public void A_sign_in_definition_for_another_slug_is_refused_once_the_server_is_built()
    {
        File.WriteAllBytes(Path.Combine(_folder, "icon.png"), Png);
        var catalog = ProviderCatalog.For([Installed(Service("example") with { NeedsSiteAccount = true, SignIn = typeof(ExampleSignIn) })]);
        var services = new ServiceCollection().AddSingleton<ISiteSignInDefinition, ExampleSignIn>().BuildServiceProvider();

        var problems = string.Join(" | ", catalog.ServiceProblems(services));

        Assert.Contains("its sign-in definition signs in to 'elsewhere', not 'example'", problems);
    }

    [Fact]
    public void A_sign_in_definition_that_cannot_be_created_is_refused_once_the_server_is_built()
    {
        var catalog = ProviderCatalog.For([Installed(Service("example") with { NeedsSiteAccount = true, SignIn = typeof(BrokenSignIn) })]);
        var services = new ServiceCollection().AddSingleton<ISiteSignInDefinition, BrokenSignIn>().BuildServiceProvider();

        var problems = string.Join(" | ", catalog.ServiceProblems(services));

        Assert.Contains("the server cannot start", problems);
        Assert.Contains("no site configured", problems);
    }

    /// <summary>An installed "search" service's tool, named like one of Google Flights'.</summary>
    [ModelContextProtocol.Server.McpServerToolType, McpEndpoint("search")]
    public static class SearchTools
    {
        [ModelContextProtocol.Server.McpServerTool(Name = "search_flights")]
        public static string Flights() => "";
    }

    private class ExampleSignIn : ISiteSignInDefinition
    {
        public virtual string Slug => "elsewhere";
        public string DisplayName => "Example";
        public Uri SignInStartUrl => new("https://www.example.com/login");
        public IReadOnlyCollection<string> AllowedNavigationHosts => ["www.example.com"];
        public Uri RefreshUrl => new("https://www.example.com/");
        public Task<SiteAccount?> TryGetSignedInAccountAsync(IPage page, CancellationToken ct) => Task.FromResult<SiteAccount?>(null);
        public Task<string> CaptureSnapshotAsync(IPage page, CancellationToken ct) => Task.FromResult("{}");
        public Task<bool> IsSignedOutAsync(IPage page) => Task.FromResult(false);
    }

    private sealed class BrokenSignIn : ExampleSignIn
    {
        public BrokenSignIn() => throw new InvalidOperationException("no site configured");
    }
}
