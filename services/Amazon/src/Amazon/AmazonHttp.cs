using System.Net;

namespace Multiplex.Web.Services.Amazon;

/// <summary>How every host of <see cref="AmazonClient"/> sets up its HTTP: the server's client factory and the PowerShell module.</summary>
public static class AmazonHttp
{
    /// <summary>The handler under the client: it reads redirects itself and sends only the cookies it chose.</summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        // The client reads redirects itself (one to sign-in or a robot check is a block), and
        // sends no cookies the handler chose for it.
        UseCookies = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
    };

    /// <summary>The time limit and the largest page the client reads.</summary>
    public static void Configure(HttpClient client)
    {
        client.Timeout = TimeSpan.FromSeconds(30);
        client.MaxResponseContentBufferSize = 16 * 1024 * 1024;
    }

    /// <summary>The request gate for one process: Amazon sees one address, however many callers share it.</summary>
    public static AmazonGate CreateGate(TimeProvider time) =>
        new(new SiteGate(new SiteGateOptions { Site = "Amazon" }, time));
}
