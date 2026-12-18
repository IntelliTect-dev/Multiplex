using System.Net.Http.Headers;
using Multiplex.Hosting;
using Multiplex.Sites.GooglePhotos;
using Multiplex.Tests.Services.GoogleMaps;
using Xunit.Abstractions;

namespace Multiplex.Tests.Services.GooglePhotos;

/// <summary>
/// A live Google Photos test, against the real Google Photos with the standing Google test account's session: the same
/// snapshot the signed-in Google Maps live tests use (<c>tests/Multiplex.GoogleTestSignIn</c>, #335), so no new secret.
/// It runs only when every one of these test-only settings is set:
/// <list type="bullet">
/// <item><c>MULTIPLEX_LIVE_TESTS=1</c>;</item>
/// <item><c>GOOGLEMAPS_TEST_SESSION_FILE</c>, the test account's session snapshot;</item>
/// <item><c>GOOGLEMAPS_TEST_ACCOUNT</c>, the test account's email. It must be a separate throwaway Google account, never
/// the person's main one: Google may lock an account it thinks is automated. The snapshot must be signed in as it.</item>
/// </list>
/// </summary>
public sealed class GooglePhotosLiveFactAttribute : FactAttribute
{
    public GooglePhotosLiveFactAttribute() => Skip = SkipReason(Environment.GetEnvironmentVariable, File.Exists);

    /// <summary>Why the live test cannot run with these settings, or null when it can.</summary>
    public static string? SkipReason(Func<string, string?> setting, Func<string, bool> fileExists)
    {
        const string Throwaway = "Use the Google test account only, never your main one: Google may lock an account it thinks is automated.";
        if (setting(GoogleMapsSignedInLiveFactAttribute.LiveVariable) != "1")
            return $"Live test against Google Photos. Set {GoogleMapsSignedInLiveFactAttribute.LiveVariable}=1, " +
                $"{GoogleMapsSignedInLiveFactAttribute.SessionFileVariable} and {GoogleMapsSignedInLiveFactAttribute.AccountVariable} to run it. {Throwaway}";
        if (setting(GoogleMapsSignedInLiveFactAttribute.AccountVariable) is not { Length: > 0 } account || !account.Contains('@'))
            return $"Set {GoogleMapsSignedInLiveFactAttribute.AccountVariable} to the Google test account's email. {Throwaway}";
        if (setting(GoogleMapsSignedInLiveFactAttribute.SessionFileVariable) is not { Length: > 0 } file)
            return $"No Google test session given. Sign in to the test account once with `dotnet run --project tests/Multiplex.GoogleTestSignIn` " +
                $"and set {GoogleMapsSignedInLiveFactAttribute.SessionFileVariable} to the file it saves.";
        if (!fileExists(file))
            return $"{GoogleMapsSignedInLiveFactAttribute.SessionFileVariable} names a file that does not exist. Sign in to the test account again.";
        return null;
    }
}

/// <summary>
/// Every Google Photos read call against the real Google Photos, each sent once, paced, in one test: the page tokens,
/// the date index, a month search, an item's detail and info panel, a text search, a media-type search, and an unknown
/// media key. Person search is not covered: it needs a person key, and the People list is not built yet. Assertions
/// are on structure, and the output holds counts only, never a key, a file name or a URL.
/// </summary>
public sealed class GooglePhotosLiveTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Pace = TimeSpan.FromSeconds(2);

    private sealed class CookieHandler(string cookie) : DelegatingHandler(new HttpClientHandler { UseCookies = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
            return base.SendAsync(request, ct);
        }
    }

    [GooglePhotosLiveFact]
    public async Task EveryReadCall_WorksOnce_AgainstTheRealGooglePhotos()
    {
        var session = GoogleMapsTestSession.Load(
            Environment.GetEnvironmentVariable(GoogleMapsSignedInLiveFactAttribute.SessionFileVariable)!,
            Environment.GetEnvironmentVariable(GoogleMapsSignedInLiveFactAttribute.AccountVariable)!);
        using var http = new HttpClient(new CookieHandler(session.Cookie)) { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        http.DefaultRequestHeaders.AcceptLanguage.Add(new StringWithQualityHeaderValue("en-US"));
        var photos = new GooglePhotosClient(http);
        var ct = CancellationToken.None;

        // 1. The page tokens (one GET) and the date index.
        var index = await photos.GetDateIndexAsync(ct: ct);
        output.WriteLine($"date index: {index.Ranges.Count} ranges, {index.Ranges.Sum(r => r.Count)} items, more: {index.NextToken is not null}");
        Assert.True(index.Ranges.Count > 0,
            "The test account's library is empty. Add a few photos that are not personal (stock or generated images) and a video, then run again.");
        Assert.All(index.Ranges, r => Assert.True(r.Start <= r.End && r.Count >= 0, "A date range reads backwards or with a negative count."));

        // 2. A month search, in the newest month that holds items.
        await Task.Delay(Pace, ct);
        // A month is the photo's own local month, so the range's end month may be empty: then its start month, once.
        var newest = index.Ranges.MaxBy(r => r.End)!;
        var page = await photos.SearchMonthAsync(newest.End.Year, newest.End.Month, ct: ct);
        if (page.Items.Count == 0 && (newest.Start.Year, newest.Start.Month) != (newest.End.Year, newest.End.Month))
        {
            await Task.Delay(Pace, ct);
            page = await photos.SearchMonthAsync(newest.Start.Year, newest.Start.Month, ct: ct);
        }
        output.WriteLine($"month search: {page.Items.Count} items, more: {page.NextPageToken is not null}");
        Assert.NotEmpty(page.Items);
        Assert.All(page.Items, i =>
        {
            Assert.False(string.IsNullOrEmpty(i.MediaKey));
            Assert.StartsWith("https://", i.BaseUrl);
            Assert.True(i.Width > 0 && i.Height > 0, "An item has no size.");
            Assert.NotNull(i.TakenAt);
        });
        var item = page.Items[0];

        // 3. The item's detail, as the photo viewer opens it.
        await Task.Delay(Pace, ct);
        var detail = await photos.GetDetailAsync(item.MediaKey, ct);
        output.WriteLine($"detail: original URL {detail.OriginalUrl is not null}, camera {detail.Camera is not null}");
        Assert.Equal(item.MediaKey, detail.Item.MediaKey);
        Assert.StartsWith("https://", detail.OriginalUrl);

        // 4. The item's info panel.
        await Task.Delay(Pace, ct);
        var info = await photos.GetInfoAsync(item.MediaKey, ct);
        output.WriteLine($"info: file name {info.FileName is not null}, size {info.SizeBytes is not null}, location {info.Location is not null}, camera {info.Camera is not null}, description {info.Description is not null}");
        Assert.Equal(item.MediaKey, info.MediaKey);
        Assert.False(string.IsNullOrEmpty(info.FileName), "The info panel gave no file name.");
        Assert.True(info.SizeBytes > 0, "The info panel gave no file size.");
        Assert.Equal(item.TakenAt, info.TakenAt);

        // 5. A text search: structure only, since what matches depends on the photos.
        await Task.Delay(Pace, ct);
        var text = await photos.SearchTextAsync("photo", ct: ct);
        output.WriteLine($"text search: {text.Items.Count} items, more: {text.NextPageToken is not null}");
        Assert.All(text.Items, i => Assert.False(string.IsNullOrEmpty(i.MediaKey)));

        // 6. A media-type search for videos.
        await Task.Delay(Pace, ct);
        var videos = await photos.SearchMediaTypeAsync(GooglePhotosMediaType.Videos, ct: ct);
        output.WriteLine($"video search: {videos.Items.Count} items, more: {videos.NextPageToken is not null}");
        Assert.All(videos.Items, i => Assert.False(string.IsNullOrEmpty(i.MediaKey)));

        // 7. An unknown media key: an error the client names, never a layout change, a block or a sign-out.
        await Task.Delay(Pace, ct);
        var unknown = await Assert.ThrowsAnyAsync<SiteException>(() => photos.GetInfoAsync("AF1QipNotARealMediaKey000000000000000000000", ct));
        output.WriteLine($"unknown media key: {unknown.GetType().Name}");
        Assert.IsNotType<SiteLayoutChangedException>(unknown);
        Assert.IsNotType<SiteBlockedException>(unknown);
        Assert.IsNotType<GooglePhotosSignedOutException>(unknown);
    }
}
