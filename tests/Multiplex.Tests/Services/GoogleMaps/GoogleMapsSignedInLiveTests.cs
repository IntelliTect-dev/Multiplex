using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Multiplex.Server.SignIn;
using Multiplex.Web.Services.GoogleMaps;
using Xunit.Abstractions;

namespace Multiplex.Tests.Services.GoogleMaps;

/// <summary>
/// A test that reaches the real Google Maps signed in, with a Google Maps (Signed In) session the owner stored by
/// connecting the connector once. Opt in with MULTIPLEX_LIVE_TESTS=1; it skips when no such session is stored under the
/// server's data folder (<c>Multiplex__DataPath</c>, default <c>%LOCALAPPDATA%\Multiplex\data</c>).
/// </summary>
public sealed class GoogleMapsSignedInLiveFactAttribute : FactAttribute
{
    public GoogleMapsSignedInLiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("MULTIPLEX_LIVE_TESTS") != "1")
            Skip = "Live test against Google Maps signed in. Set MULTIPLEX_LIVE_TESTS=1 to run it (needs a stored Google Maps (Signed In) session).";
        else if (GoogleMapsSignedInLiveTests.StoredOwners().Count == 0)
            Skip = "No Google Maps (Signed In) session is stored under the data folder: connect the connector once, then run this again.";
    }
}

/// <summary>
/// The signed-in calls against the real Google Maps: the person's lists, one list's first page, a second page of
/// reviews, and a throwaway list made, given a place, emptied and deleted again. Assertions are on structure only.
/// </summary>
public sealed class GoogleMapsSignedInLiveTests(ITestOutputHelper output)
{
    private const string RockwoodBakery = "Rockwood Bakery Spokane WA";

    /// <summary>The people whose folder holds a Google Maps (Signed In) session.</summary>
    public static IReadOnlyList<string> StoredOwners()
    {
        var configured = Environment.GetEnvironmentVariable("Multiplex__DataPath");
        var users = Path.Combine(
            string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Multiplex", "data")
                : configured,
            "users");
        if (!Directory.Exists(users)) return [];
        return [.. Directory.GetDirectories(users)
            .Where(dir => Directory.Exists(Path.Combine(dir, "sites", GoogleMapsServiceRegistration.SignedInSlug, "sessions"))
                          && Directory.EnumerateFiles(Path.Combine(dir, "sites", GoogleMapsServiceRegistration.SignedInSlug, "sessions")).Any())
            .Select(Path.GetFileName)
            .OfType<string>()];
    }

    [GoogleMapsSignedInLiveFact]
    public async Task TheSignedInCalls_WorkAgainstTheRealGoogleMaps()
    {
        await using var factory = new WebApplicationFactory<Program>();
        var services = factory.Services;
        var accounts = services.GetRequiredService<SiteAccountIndex>();
        var store = services.GetRequiredService<ISiteSessionStore>();
        var client = services.GetRequiredService<GoogleMapsClient>();
        var ct = CancellationToken.None;

        GoogleMapsSession? session = null;
        foreach (var owner in StoredOwners())
        {
            foreach (var account in await accounts.ListAsync(owner, GoogleMapsServiceRegistration.SignedInSlug, ct))
            {
                var json = await store.GetAsync(owner, GoogleMapsServiceRegistration.SignedInSlug, account.AccountId, ct);
                if (json is not null && GoogleMapsSession.FromSnapshotJson(json) is { } found) { session = found; break; }
            }
            if (session is not null) break;
        }
        Assert.True(session is not null, "A session file is stored, but none could be read with this server's keys.");

        var lists = await client.ListListsAsync(session, ct);
        output.WriteLine($"lists: {lists.Lists.Count}");
        Assert.NotEmpty(lists.Lists);
        Assert.All(lists.Lists, l => GoogleMapsListHandle.Parse(l.ListId));

        var first = lists.Lists.First(l => l.Owned == true);
        var page = await client.GetListAsync(session, GoogleMapsListHandle.Parse(first.ListId), null, ct);
        output.WriteLine($"first own list: {page.Places.Count} places on page one, more: {page.NextPageToken is not null}");
        Assert.All(page.Places, p => Assert.Matches("^0x[0-9a-f]+:0x[0-9a-f]+$", p.PlaceId));

        var place = (await client.SearchAsync(RockwoodBakery, 1, null, ct, session)).Results[0];
        var reviews = await client.GetReviewsAsync(place.PlaceId, GoogleMapsReviewSort.Newest, ct, session);
        output.WriteLine($"reviews: {reviews.Reviews.Count}, next page: {reviews.NextPageToken is not null}");
        if (reviews.NextPageToken is { } next)
        {
            var more = await client.GetReviewsAsync(place.PlaceId, GoogleMapsReviewSort.Newest, ct, session, next);
            output.WriteLine($"reviews page two: {more.Reviews.Count}");
            Assert.NotEmpty(more.Reviews);
        }

        var created = await client.CreateListAsync(session, $"Multiplex live test {DateTime.UtcNow:yyyyMMddHHmmss}", ct);
        var handle = GoogleMapsListHandle.Parse(created.ListId);
        try
        {
            await client.ChangeListItemAsync(session, handle, place.PlaceId, add: true, ct);
            var withPlace = await client.GetListAsync(session, handle, null, ct);
            Assert.Contains(withPlace.Places, p => p.PlaceId == place.PlaceId);

            await client.ChangeListItemAsync(session, handle, place.PlaceId, add: false, ct);
            Assert.Empty((await client.GetListAsync(session, handle, null, ct)).Places);
        }
        finally
        {
            await client.DeleteListAsync(session, handle, ct);
        }
        Assert.DoesNotContain((await client.ListListsAsync(session, ct)).Lists, l => l.ListId == created.ListId);
    }
}
