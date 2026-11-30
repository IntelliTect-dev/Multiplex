using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Multiplex.Web.Auth;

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
