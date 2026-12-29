using System.Net;

namespace Multiplex.Web.Services.Grammarly;

/// <summary>How every host of <see cref="GrammarlyClient"/> sets up its HTTP and its gate: the server and the PowerShell module.</summary>
public static class GrammarlyHttp
{
    /// <summary>A guest needs no cookies, and a redirect is never an answer the client expects.</summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        UseCookies = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
    };

    public static void Configure(HttpClient client) => client.Timeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The gate for one process: Grammarly sees one address, however many callers share it. Each check is one token
    /// request at most and one socket, so the caps count checks.
    /// </summary>
    public static GrammarlyGate CreateGate(TimeProvider time) => new(new SiteGate(
        new SiteGateOptions
        {
            Site = "Grammarly",
            PageSpacing = TimeSpan.FromSeconds(1),
            PageJitter = TimeSpan.FromSeconds(1),
            QueueLimit = TimeSpan.FromSeconds(60),
            HourlyCap = 120,
            DailyCap = 600,
        },
        time));
}
