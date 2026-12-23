using System.Diagnostics;

namespace Multiplex.Tests.Providers;

/// <summary>
/// <c>--check-providers</c> (#186): the server loads every provider, applies every rule, says what it found and exits
/// without serving. Add-MultiplexProvider.ps1 and every deploy run it against the new build before they change the
/// running server, so its exit code is the verdict.
/// </summary>
public sealed class CheckProvidersTests
{
    private static async Task<(int ExitCode, string Output, string Error)> CheckAsync(string providersPath, params string[] disabled)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Multiplex.Web.dll"));
        start.ArgumentList.Add("--check-providers");
        start.Environment["Multiplex__Providers__Path"] = providersPath;
        start.Environment["Multiplex__DataPath"] = Path.Combine(Path.GetTempPath(), "multiplex-check-tests", Guid.NewGuid().ToString("N"));
        for (var i = 0; i < disabled.Length; i++) start.Environment[$"Multiplex__Providers__Disabled__{i}"] = disabled[i];

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await output, await error);
    }

    [Fact]
    public async Task Providers_that_fit_pass_and_each_is_listed_with_its_services()
    {
        var (exitCode, output, error) = await CheckAsync(ProviderTestApp.Good, "linkedin");

        Assert.True(exitCode == 0, $"exit {exitCode}: {error}");
        Assert.Contains("built in: tripit", output);
        Assert.Contains("installed 'fake': fake (Beta)", output);
        Assert.Contains("removed: linkedin", output);
        Assert.DoesNotContain("built in: linkedin", output);
    }

    /// <summary>A provider built for the .NET this server runs on fits (#508); the fake one in <c>good</c> is built for the .NET before it.</summary>
    [Fact]
    public async Task A_provider_built_for_net11_fits()
    {
        var (exitCode, output, error) = await CheckAsync(Path.Combine(AppContext.BaseDirectory, "test-providers", "net11"));

        Assert.True(exitCode == 0, $"exit {exitCode}: {error}");
        Assert.Contains("installed 'fake': fake (Beta)", output);
    }

    [Fact]
    public async Task A_provider_that_does_not_fit_fails_the_check_and_says_why()
    {
        var (exitCode, _, error) = await CheckAsync(ProviderTestApp.Bad);

        Assert.Equal(1, exitCode);
        Assert.Contains("'echo' does not start with 'bad_'", error);
        Assert.DoesNotContain("   at ", error);
    }
}
