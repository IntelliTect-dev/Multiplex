using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Multiplex.Sites.GoogleFlights;

namespace Multiplex.Web.Services.GoogleFlights;

/// <summary>Settings from the <c>GoogleFlights</c> configuration section.</summary>
public sealed class GoogleFlightsServiceOptions
{
    public const string Section = "GoogleFlights";

    /// <summary>Default currency for prices (ISO 4217).</summary>
    public string Currency { get; set; } = "USD";

    /// <summary>Default region Google prices for (two-letter country code).</summary>
    public string Region { get; set; } = "US";

    /// <summary>How long answers are reused, in minutes.</summary>
    public double CacheMinutes { get; set; } = 12;
}

public static class GoogleFlightsServiceRegistration
{
    /// <summary>
    /// Registers the one <see cref="GoogleFlightsClient"/> every request shares, so its cache, pacing and refusal
    /// cool-down cover the whole server, and the <see cref="GoogleFlightsOperations"/> over it that the tools call. Its
    /// provider (<c>Services/BuiltInProviders.cs</c>) calls it; its tools are served
    /// at <c>/google-flights/mcp</c>, which the provider puts behind Multiplex's sign-in with
    /// <c>NeedsSiteAccount = false</c>: it acts for no one's site account, so it needs a
    /// token from anywhere but the machine Multiplex runs on, and connecting it is a consent page.
    /// </summary>
    public static IServiceCollection AddGoogleFlightsService(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<GoogleFlightsServiceOptions>().Bind(configuration.GetSection(GoogleFlightsServiceOptions.Section));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(sp =>
        {
            var o = sp.GetRequiredService<IOptions<GoogleFlightsServiceOptions>>().Value;
            return new GoogleFlightsClient(new GoogleFlightsClientOptions
            {
                Currency = o.Currency,
                Region = o.Region,
                CacheDuration = TimeSpan.FromMinutes(o.CacheMinutes),
            }, sp.GetRequiredService<TimeProvider>());
        });
        services.TryAddSingleton(sp => new GoogleFlightsOperations(sp.GetRequiredService<GoogleFlightsClient>()));
        return services;
    }
}
