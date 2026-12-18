using System.Net;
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
/// Every Google Photos read behavior against the real Google Photos, each once, paced, in one test: the page tokens, the
/// date index, a month search, an item's detail and info panel, a text search, a video search, and an unknown media key
/// (a second info call). A refused request is retried once by the client, and an empty month may take one more month
/// search. Not covered: person search (it needs a person key; the People list is not built), <c>SearchRangeAsync</c>,
/// second pages of a search or of the date index, the <c>authUser</c> path, and the token refresh after an expired token
/// (it cannot be forced live). Assertions are on structure, and nothing printed, passing or failing, holds a key, a file
/// name, a URL or a time: every check is a boolean with a fixed message.
/// </summary>
public sealed class GooglePhotosLiveTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Pace = TimeSpan.FromSeconds(2);

    /// <summary>
    /// An HttpClient holding the test session's cookies for every Google host, keeping the cookies Google sets on its
    /// sign-in hand-off (a Google app on its own host may need one of its own), with few redirects followed.
    /// </summary>
    private static HttpClient SignedIn(string cookieHeader, ITestOutputHelper output)
    {
        // The default jar keeps only 20 cookies a domain and drops the oldest without a word: a Google session has more.
        var jar = new CookieContainer { PerDomainCapacity = 200, Capacity = 400 };
        var names = new HashSet<string>(StringComparer.Ordinal);
        var leftOut = 0;
        foreach (var pair in cookieHeader.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0)
            {
                leftOut++;
                continue;
            }
            try
            {
                jar.Add(new Cookie(pair[..eq], pair[(eq + 1)..], "/", ".google.com") { Secure = true });
                names.Add(pair[..eq]); // a name given twice is one cookie: the jar keeps the later value
            }
            catch (CookieException)
            {
                // Never printed: the exception's message holds the cookie's value.
                leftOut++;
            }
        }
        output.WriteLine($"cookies: {names.Count} kept, {leftOut} left out");
        Assert.True(jar.GetCookies(new Uri("https://photos.google.com/")).Count == names.Count,
            "Not every session cookie kept would be sent to photos.google.com.");
        var http = new HttpClient(new HttpClientHandler { CookieContainer = jar, UseCookies = true, MaxAutomaticRedirections = 5 })
        {
            Timeout = TimeSpan.FromSeconds(60),
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        http.DefaultRequestHeaders.AcceptLanguage.Add(new StringWithQualityHeaderValue("en-US"));
        return http;
    }

    [GooglePhotosLiveFact]
    public async Task EveryReadBehavior_WorksOnce_AgainstTheRealGooglePhotos()
    {
        var session = GoogleMapsTestSession.Load(
            Environment.GetEnvironmentVariable(GoogleMapsSignedInLiveFactAttribute.SessionFileVariable)!,
            Environment.GetEnvironmentVariable(GoogleMapsSignedInLiveFactAttribute.AccountVariable)!);
        using var http = SignedIn(session.Cookie, output);
        var photos = new GooglePhotosClient(http);
        var ct = CancellationToken.None;

        // 1. The page tokens (one GET) and the date index.
        var index = await photos.GetDateIndexAsync(ct: ct);
        var withItems = index.Ranges.Where(r => r.Count > 0).ToList();
        output.WriteLine($"date index: {index.Ranges.Count} ranges, {index.Ranges.Sum(r => r.Count)} items, more: {index.NextToken is not null}");
        Assert.True(withItems.Count > 0,
            "The test account's library is empty. Add a few photos that are not personal (stock or generated images) and a video, then run again.");

        // 2. A month search. A month is the photo's own local month, so try the newest range's months, newest first,
        // until one holds items: usually one call, at most three.
        var newest = withItems.MaxBy(r => r.Start > r.End ? r.Start : r.End)!;
        var last = newest.Start > newest.End ? newest.Start : newest.End;
        var first = newest.Start > newest.End ? newest.End : newest.Start;
        DateTime[] months = [new(last.Year, last.Month, 1), new DateTime(last.Year, last.Month, 1).AddMonths(-1), new(first.Year, first.Month, 1)];
        GooglePhotosPage page = new([], null);
        foreach (var month in months.Distinct())
        {
            await Task.Delay(Pace, ct);
            page = await photos.SearchMonthAsync(month.Year, month.Month, ct: ct);
            if (page.Items.Count > 0) break;
        }
        output.WriteLine($"month search: {page.Items.Count} items, more: {page.NextPageToken is not null}");
        Assert.True(page.Items.Count > 0, "No month search near the newest date range found an item.");
        Assert.True(page.Items.All(i => !string.IsNullOrEmpty(i.MediaKey)), "An item has no media key.");
        Assert.True(page.Items.All(i => i.BaseUrl?.StartsWith("https://", StringComparison.Ordinal) == true), "An item has no https image URL.");
        Assert.True(page.Items.All(i => i.Width > 0 && i.Height > 0), "An item has no size.");
        Assert.True(page.Items.All(i => i.TakenAt is not null), "An item has no taken time.");
        var item = page.Items[0];

        // 3. The item's detail, as the photo viewer opens it.
        await Task.Delay(Pace, ct);
        var detail = await photos.GetDetailAsync(item.MediaKey, ct);
        output.WriteLine($"detail: original URL {detail.OriginalUrl is not null}, camera {detail.Camera is not null}");
        Assert.True(detail.Item.MediaKey == item.MediaKey, "The detail is for another item.");
        Assert.True(detail.OriginalUrl?.StartsWith("https://", StringComparison.Ordinal) == true, "The detail has no https original URL.");

        // 4. The item's info panel.
        await Task.Delay(Pace, ct);
        var info = await photos.GetInfoAsync(item.MediaKey, ct);
        output.WriteLine($"info: file name {info.FileName is not null}, size {info.SizeBytes is not null}, location {info.Location is not null}, camera {info.Camera is not null}, description {info.Description is not null}");
        Assert.True(info.MediaKey == item.MediaKey, "The info panel is for another item.");
        Assert.True(!string.IsNullOrEmpty(info.FileName), "The info panel gave no file name.");
        Assert.True(info.TakenAt == item.TakenAt, "The info panel's taken time is not the search's.");

        // 5. A text search: structure only, since what matches depends on the photos.
        await Task.Delay(Pace, ct);
        var text = await photos.SearchTextAsync("photo", ct: ct);
        output.WriteLine($"text search: {text.Items.Count} items, more: {text.NextPageToken is not null}");
        Assert.True(text.Items.All(i => !string.IsNullOrEmpty(i.MediaKey)), "A text search item has no media key.");

        // 6. A media-type search for videos.
        await Task.Delay(Pace, ct);
        var videos = await photos.SearchMediaTypeAsync(GooglePhotosMediaType.Videos, ct: ct);
        output.WriteLine($"video search: {videos.Items.Count} items, more: {videos.NextPageToken is not null}");
        Assert.True(videos.Items.All(i => !string.IsNullOrEmpty(i.MediaKey)), "A video search item has no media key.");

        // 7. An unknown media key: an error the client names, never a layout change, a block, an outage or a sign-out.
        await Task.Delay(Pace, ct);
        SiteException? unknown = null;
        try
        {
            await photos.GetInfoAsync("AF1QipNotARealMediaKey000000000000000000000", ct);
        }
        catch (SiteException e)
        {
            unknown = e;
        }
        output.WriteLine($"unknown media key: {unknown?.GetType().Name ?? "no error"}");
        Assert.True(unknown is not null, "An unknown media key gave an answer, not an error.");
        Assert.True(unknown is not (SiteLayoutChangedException or SiteBlockedException or SiteUnavailableException or GooglePhotosSignedOutException),
            $"An unknown media key read as {unknown!.GetType().Name}, not as an unknown item.");
    }
}
