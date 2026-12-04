using Multiplex.Hosting;
using PuppeteerSharp;

namespace Multiplex.Server.SampleHost;

/// <summary>
/// The sample site's sign-in: where it starts and how to tell a person is signed in. The sample site does not exist,
/// so a live sign-in never finds anyone; the tests only need the service to be one that uses a site account.
/// </summary>
public sealed class SampleSignIn : ISiteSignInDefinition
{
    public string Slug => "sample";

    public string DisplayName => "Sample";

    public Uri SignInStartUrl { get; } = new("https://www.example.com/login");

    public IReadOnlyCollection<string> AllowedNavigationHosts { get; } = ["www.example.com"];

    public Uri RefreshUrl { get; } = new("https://www.example.com/");

    public Task<SiteAccount?> TryGetSignedInAccountAsync(IPage page, CancellationToken ct) => Task.FromResult<SiteAccount?>(null);

    public Task<string> CaptureSnapshotAsync(IPage page, CancellationToken ct) => Task.FromResult("{}");

    public Task<bool> IsSignedOutAsync(IPage page) => Task.FromResult(false);
}
