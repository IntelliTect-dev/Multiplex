using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Multiplex.Server.SignIn;
using Multiplex.Web.Services.GoogleFlights;

namespace Multiplex.Tests.Services.GoogleFlights;

/// <summary>The server deletes throwaway calendar profiles an earlier read left behind, and nothing else (#464).</summary>
public sealed class CalendarProfileSweepTests : IDisposable
{
    private readonly string _dataPath = Path.Combine(Path.GetTempPath(), "multiplex-sweep-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dataPath)) Directory.Delete(_dataPath, recursive: true);
    }

    private SiteBrowserManager Manager()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Multiplex:DataPath"] = _dataPath }).Build();
        return new SiteBrowserManager(config, Options.Create(new SignInOptions()), new SignInPaths(config), NullLogger<SiteBrowserManager>.Instance);
    }

    private string Seed(string root, string name, TimeSpan age)
    {
        var dir = Path.Combine(root, name);
        Directory.CreateDirectory(Path.Combine(dir, "Default"));
        File.WriteAllText(Path.Combine(dir, "Default", "Cookies"), "x");
        Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow - age);
        return dir;
    }

    [Fact]
    public void Only_throwaway_profiles_older_than_an_hour_are_deleted()
    {
        using var manager = Manager();
        var root = Path.Combine(_dataPath, "google-flights-browser");
        var old = Seed(root, "temp-old", TimeSpan.FromHours(2));
        var fresh = Seed(root, "temp-fresh", TimeSpan.FromMinutes(5));
        var other = Seed(root, "kept", TimeSpan.FromHours(2));

        GoogleFlightsServiceRegistration.SweepLeftovers(manager, root);

        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(fresh));
        Assert.True(Directory.Exists(other));
    }

    [Fact]
    public void A_missing_folder_is_not_an_error()
    {
        using var manager = Manager();

        GoogleFlightsServiceRegistration.SweepLeftovers(manager, Path.Combine(_dataPath, "google-flights-browser"));
    }
}

/// <summary>#466: the server sets no calendar reader, so the views answer "not available" without opening a browser.</summary>
public sealed class CalendarReaderOffTests : IDisposable
{
    private readonly string _dataPath = Path.Combine(Path.GetTempPath(), "multiplex-reader-off-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dataPath)) Directory.Delete(_dataPath, recursive: true);
    }

    [Fact]
    public async Task The_servers_client_answers_not_available_without_opening_a_browser()
    {
        // A browser is registered but cannot start (its program does not exist): had the server set a reader, the read
        // would try to start it and fail with "the browser could not read". Nothing here can reach Google.
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Multiplex:DataPath"] = _dataPath,
            ["Browser:ExecutablePath"] = Path.Combine(_dataPath, "no-such-browser.exe"),
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton(new SignInPaths(config));
        services.AddSingleton(Options.Create(new SignInOptions()));
        services.AddSingleton<Microsoft.Extensions.Logging.ILogger<SiteBrowserManager>>(NullLogger<SiteBrowserManager>.Instance);
        services.AddSingleton<SiteBrowserManager>();
        services.AddGoogleFlightsService(config);
        await using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<Multiplex.Sites.GoogleFlights.GoogleFlightsClient>();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var search = Multiplex.Sites.GoogleFlights.FlightSearchRequest.RoundTrip("SEA", "DEN", today.AddDays(30), today.AddDays(37));

        var e = await Assert.ThrowsAsync<Multiplex.Sites.GoogleFlights.GoogleFlightsUnavailableException>(() =>
            client.GetDateGridAsync(new Multiplex.Sites.GoogleFlights.CalendarRequest(search, today.AddDays(30), today.AddDays(32))
            {
                ReturnFrom = today.AddDays(37),
                ReturnTo = today.AddDays(39),
            }));

        Assert.Contains("does not open that page in a browser", e.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_dataPath, "google-flights-browser")));
    }
}
