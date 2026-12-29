using System.Text.Json;
using System.Text.Json.Serialization;
using Multiplex.Server.SignIn;
using Multiplex.Server.Sites;
using PuppeteerSharp;

namespace Multiplex.Tests.SignIn;

/// <summary>
/// The stub site's sign-in definition, shaped like TripIt's: cookie check, then an in-page API call.
/// <paramref name="slug"/> lets it stand in for a real service's sign-in, e.g. TripIt's; <paramref name="group"/> puts it
/// in a sign-in group (#439).
/// </summary>
public sealed class StubSignInDefinition(Uri baseUrl, string slug = StubSignInDefinition.SiteSlug, string? group = null) : ISiteSignInDefinition
{
    public const string SiteSlug = "stub";

    public string Slug => slug;
    public string? SignInGroup => group;
    public string DisplayName => "Stub Site";
    public Uri SignInStartUrl => new(baseUrl, "/login");
    public Uri RefreshUrl => new(baseUrl, "/app");
    public IReadOnlyCollection<string> AllowedNavigationHosts => ["127.0.0.1"];
    public string? SignInHint => "Stub hint.";

    public async Task<SiteAccount?> TryGetSignedInAccountAsync(IPage page, CancellationToken ct)
    {
        if (!Uri.TryCreate(page.Url, UriKind.Absolute, out var url) || url.Host != "127.0.0.1") return null;
        var cookies = await page.GetCookiesAsync(baseUrl.AbsoluteUri);
        if (!cookies.Any(c => c.Name == StubLoginSite.CookieName)) return null;
        var result = await page.EvaluateFunctionAsync<Fetch>(
            "async () => { const r = await fetch('/api/profile'); return { status: r.status, body: r.status === 200 ? await r.text() : '' }; }");
        if (result.Status != 200) return null;
        using var doc = JsonDocument.Parse(result.Body!);
        var root = doc.RootElement;
        return new SiteAccount(Slug, root.GetProperty("id").GetString()!,
            [.. root.GetProperty("emails").EnumerateArray().Select(e => e.GetString()!)], root.GetProperty("name").GetString()!);
    }

    public async Task<string> CaptureSnapshotAsync(IPage page, CancellationToken ct)
    {
        var cookies = await page.GetCookiesAsync(baseUrl.AbsoluteUri);
        return JsonSerializer.Serialize(new
        {
            cookie = string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}")),
            captured_at = DateTimeOffset.UtcNow.ToString("O"),
        });
    }

    public Task<bool> IsSignedOutAsync(IPage page) =>
        Task.FromResult(Uri.TryCreate(page.Url, UriKind.Absolute, out var url) && url.AbsolutePath.StartsWith("/login", StringComparison.Ordinal));

    /// <summary>The kind of every capture the host asked for.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<SiteCaptureKind> Captures { get; } = new();

    /// <summary>When set, the site's merge of the stored snapshot (first) into the capture (second).</summary>
    public Func<string, string, string>? Merge { get; set; }

    public Task<string> CaptureSnapshotAsync(IPage page, SiteCaptureKind kind, CancellationToken ct)
    {
        Captures.Enqueue(kind);
        return CaptureSnapshotAsync(page, ct);
    }

    public string MergeSnapshot(string? previous, string captured) =>
        Merge is { } merge && previous is not null ? merge(previous, captured) : captured;

    private sealed class Fetch
    {
        [JsonPropertyName("status")] public int Status { get; set; }
        [JsonPropertyName("body")] public string? Body { get; set; }
    }
}

/// <summary>A definition that is nothing but a slug (any string, even an invalid one); no browser ever reaches it.</summary>
public sealed class SlugOnlyDefinition(string slug) : ISiteSignInDefinition
{
    public string Slug => slug;
    public string DisplayName => "Slug " + slug;
    public Uri SignInStartUrl => new("http://127.0.0.1:9/login");
    public Uri RefreshUrl => new("http://127.0.0.1:9/app");
    public IReadOnlyCollection<string> AllowedNavigationHosts => ["127.0.0.1"];

    public Task<SiteAccount?> TryGetSignedInAccountAsync(IPage page, CancellationToken ct) => Task.FromResult<SiteAccount?>(null);
    public Task<string> CaptureSnapshotAsync(IPage page, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> IsSignedOutAsync(IPage page) => Task.FromResult(false);
}
