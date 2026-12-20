using Microsoft.Extensions.Configuration;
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
