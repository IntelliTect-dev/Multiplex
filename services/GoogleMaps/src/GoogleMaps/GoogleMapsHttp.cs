using System.Net;

namespace Multiplex.Web.Services.GoogleMaps;

/// <summary>How every host of <see cref="GoogleMapsClient"/> sets up its HTTP and its gate: the server and the PowerShell module.</summary>
public static class GoogleMapsHttp
{
    /// <summary>
    /// A redirect is how Google says "unusual traffic" or "sign in again": the client must see it, never follow it. No
    /// cookie jar: a signed-out request carries none, and a signed-in one carries its own Cookie header.
    /// </summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        UseCookies = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
    };

    public static void Configure(HttpClient client)
    {
        client.Timeout = TimeSpan.FromSeconds(30);
        client.MaxResponseContentBufferSize = 16 * 1024 * 1024;
    }

    /// <summary>
    /// The gate for one process: Google sees one address, however many callers share it. A few seconds between requests
    /// and an hourly cap keep well under the rate that has got a network blocked by Google.
    /// </summary>
    public static GoogleMapsGate CreateGate(TimeProvider time) =>
        new(new SiteGate(new SiteGateOptions { Site = "Google Maps", HourlyCap = 60, DailyCap = 300 }, time));
}
