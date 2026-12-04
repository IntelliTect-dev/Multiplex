using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Multiplex.Server.Auth;

namespace Multiplex.Tests.Providers;

/// <summary>
/// A provider that does not fit stops Multiplex from starting, with a message that names it and says why (#186),
/// rather than a server that starts with part of a provider. A built-in provider can be turned off, and an absent
/// providers folder means none are installed.
/// </summary>
public sealed class ProviderStartupTests : IDisposable
{
    private readonly string _scratch = Path.Combine(Path.GetTempPath(), "multiplex-provider-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_scratch)) Directory.Delete(_scratch, recursive: true);
    }

    private static Exception StartupFailure(string providersPath)
    {
        using var app = new ProviderTestApp(providersPath);
        return Assert.ThrowsAny<Exception>(() => app.Services);
    }

    /// <summary>The message a person reads, wherever the host wrapped it.</summary>
    private static string Messages(Exception e) => string.Join(" | ", Enumerate(e).Select(x => x.Message));

    private static IEnumerable<Exception> Enumerate(Exception e)
    {
        for (var x = e; x is not null; x = x.InnerException) yield return x;
    }

    [Fact]
    public void A_provider_that_breaks_the_rules_stops_startup_and_every_broken_rule_is_named()
    {
        var message = Messages(StartupFailure(ProviderTestApp.Bad));

        Assert.Contains("'bad'", message);
        Assert.Contains("'echo' does not start with 'bad_'", message);
        Assert.Contains("'tripit', which it does not declare", message);
        Assert.Contains("icon 'missing.png'", message);
    }

    [Fact]
    public void A_folder_without_a_built_provider_stops_startup()
    {
        Directory.CreateDirectory(Path.Combine(_scratch, "empty"));

        var message = Messages(StartupFailure(_scratch));

        Assert.Contains("'empty'", message);
        Assert.Contains("no *.deps.json", message);
    }

    [Fact]
    public void A_folder_with_two_built_providers_stops_startup()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_scratch, "two")).FullName;
        File.WriteAllText(Path.Combine(folder, "One.deps.json"), "{}");
        File.WriteAllText(Path.Combine(folder, "Two.deps.json"), "{}");

        var message = Messages(StartupFailure(_scratch));

        Assert.Contains("'two'", message);
        Assert.Contains("2 *.deps.json", message);
    }

    [Fact]
    public async Task No_providers_folder_means_only_the_built_in_services()
    {
        using var app = new ProviderTestApp(Path.Combine(_scratch, "absent"));

        var response = await app.Mcp("amazon").SendAsync("tools/list");

        Assert.Equal(HttpStatusCode.OK, response.Status);
        Assert.Null(app.Services.GetRequiredService<AuthenticatedEndpoints>().FindBySlug("fake"));
    }

    [Fact]
    public async Task A_built_in_provider_that_was_removed_is_not_served()
    {
        using var app = new ProviderTestApp(Path.Combine(_scratch, "absent"), "amazon");

        var (status, _) = await app.Mcp("amazon").SendAsync("tools/list");

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Null(app.Services.GetRequiredService<AuthenticatedEndpoints>().FindBySlug("amazon"));
        Assert.NotNull(app.Services.GetRequiredService<AuthenticatedEndpoints>().FindBySlug("tripit"));
    }

    /// <summary>
    /// Once the server is built, each sign-in definition is created before it serves, so one that cannot be stops the
    /// start with a named problem, not later when a person first connects.
    /// </summary>
    [Fact]
    public void A_sign_in_definition_that_cannot_be_created_stops_startup()
    {
        using var app = new BrokenSignInApp(Path.Combine(_scratch, "absent"));

        var message = Messages(Assert.ThrowsAny<Exception>(() => app.Services));

        Assert.Contains("a sign-in definition cannot be created, so the server cannot start", message);
        Assert.Contains("no TripIt site configured", message);
    }

    private sealed class BrokenSignInApp(string providersPath) : ProviderTestApp(providersPath)
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services => services.AddSingleton<ISiteSignInDefinition>(
                _ => throw new InvalidOperationException("no TripIt site configured")));
        }
    }

    /// <summary>Confirm tokens are the host's, not TripIt's or LinkedIn's: a provider's write tools keep them with both removed.</summary>
    [Fact]
    public void Confirm_tokens_come_from_the_host_whichever_built_in_providers_are_removed()
    {
        using var app = new ProviderTestApp(Path.Combine(_scratch, "absent"), "tripit", "linkedin");

        Assert.NotNull(app.Services.GetRequiredService<ConfirmTokens>());
    }

    /// <summary>
    /// The version rule end to end: ModelContextProtocol 1.2.0, a real assembly built against ModelContextProtocol.Core 1.x,
    /// is refused before it is loaded (the test build puts it in test-providers/old/old-mcp).
    /// </summary>
    [Fact]
    public void A_provider_built_against_another_major_version_of_a_shared_library_stops_startup()
    {
        var message = Messages(StartupFailure(Path.Combine(AppContext.BaseDirectory, "test-providers", "old")));

        Assert.Contains("'old-mcp'", message);
        Assert.Contains("it was built for ModelContextProtocol.Core 1.x, and this Multiplex has 2.4.0.0", message);
        Assert.Contains("it does not reference Multiplex.Hosting", message);
    }

    [Theory]
    [InlineData("""[ "amazon" ]""")]
    [InlineData("""{ "Disabled": [ 1 ] }""")]
    [InlineData("""{ "Disabled": """)]
    public void A_providers_json_that_cannot_be_read_stops_startup_and_says_so(string json)
    {
        Directory.CreateDirectory(_scratch);
        File.WriteAllText(Path.Combine(_scratch, "providers.json"), json);

        var message = Messages(StartupFailure(_scratch));

        Assert.Contains("providers.json", message);
        Assert.Contains("Multiplex cannot start", message);
    }

    /// <summary>Remove-MultiplexProvider.ps1 records a removed built-in in the providers folder, so a deploy keeps it off.</summary>
    [Fact]
    public async Task A_built_in_provider_removed_in_the_providers_folder_stays_off()
    {
        Directory.CreateDirectory(_scratch);
        File.WriteAllText(Path.Combine(_scratch, "providers.json"), """{ "Disabled": [ "google-flights" ] }""");
        using var app = new ProviderTestApp(_scratch);

        var (status, _) = await app.Mcp("google-flights").SendAsync("tools/list");

        Assert.Equal(HttpStatusCode.NotFound, status);
    }
}
