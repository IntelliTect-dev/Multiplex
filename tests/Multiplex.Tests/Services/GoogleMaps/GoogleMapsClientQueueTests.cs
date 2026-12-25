using System.Net;
using Microsoft.Extensions.Logging;
using Multiplex.Web.Services.GoogleMaps;

namespace Multiplex.Tests.Services.GoogleMaps;

/// <summary>What a request that waits behind another one does when Google refuses the one ahead.</summary>
public sealed class GoogleMapsClientQueueTests
{
    [Fact]
    public async Task ARequestQueuedBehindARefusal_NeverReachesGoogle_HoweverSlowlyTheRefusalIsRecorded()
    {
        var release = new TaskCompletionSource();
        using var google = new FakeGoogleMaps();
        google.When = _ =>
        {
            release.Task.Wait();
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("") };
        };
        // Hold the first request between Google's answer and the recording of the pause (#522).
        var log = new HoldingLogger(() => SpinWait.SpinUntil(() => google.Requests.Count > 1, TimeSpan.FromSeconds(1)));
        var gate = new GoogleMapsGate(new SiteGate(new SiteGateOptions { PageSpacing = TimeSpan.Zero, PageJitter = TimeSpan.Zero, ImageSpacing = TimeSpan.Zero }, TimeProvider.System));
        var client = new GoogleMapsClient(new Clients(google), gate, TimeProvider.System, log);

        var first = Task.Run(() => client.SearchAsync("coffee", 5, null, CancellationToken.None));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (google.Requests.Count == 0) await Task.Delay(10, limit.Token);
        var second = client.SearchAsync("tea", 5, null, CancellationToken.None);
        release.SetResult();

        await Assert.ThrowsAsync<SiteBlockedException>(() => first);
        await Assert.ThrowsAsync<SiteBlockedException>(() => second);
        Assert.Single(google.Requests);
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class HoldingLogger(Action onAnswer) : ILogger<GoogleMapsClient>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Information) onAnswer();
        }
    }
}
