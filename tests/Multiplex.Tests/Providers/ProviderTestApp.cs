using Microsoft.AspNetCore.Mvc.Testing;
using Multiplex.Tests.Auth;
using Multiplex.Tests.Services.TripIt;

namespace Multiplex.Tests.Providers;

/// <summary>
/// Multiplex with the providers installed in one folder under <c>test-providers/</c> (copied there by the test
/// project's build), plus any built-in providers turned off.
/// </summary>
public class ProviderTestApp(string providersPath, params string[] disabled) : AuthTestApp
{
    /// <summary>The folder holding the fake provider, <c>fake</c>, which the build copies from Multiplex.FakeProvider.</summary>
    public static string Good => Path.Combine(AppContext.BaseDirectory, "test-providers", "good");

    /// <summary>The folder holding <c>bad</c>, which breaks the rules (Multiplex.BadProvider).</summary>
    public static string Bad => Path.Combine(AppContext.BaseDirectory, "test-providers", "bad");

    protected override IDictionary<string, string?> Settings
    {
        get
        {
            var settings = base.Settings;
            settings["Multiplex:Providers:Path"] = providersPath;
            for (var i = 0; i < disabled.Length; i++) settings[$"Multiplex:Providers:Disabled:{i}"] = disabled[i];
            return settings;
        }
    }

    /// <summary>An MCP client for a service that acts for no one, called from this host, so it needs no token.</summary>
    public McpTestClient Mcp(string slug) =>
        new(CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }), token: null, $"/{slug}/mcp");
}

/// <summary>Multiplex with the fake provider installed.</summary>
public sealed class GoodProviderApp() : ProviderTestApp(Good);
