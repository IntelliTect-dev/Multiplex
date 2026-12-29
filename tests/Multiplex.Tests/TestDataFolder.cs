using System.Runtime.CompilerServices;
using Multiplex.Tests.Shared;

namespace Multiplex.Tests;

/// <summary>
/// Points every test host at a throwaway data folder before any host starts, so no test ever
/// writes encryption keys, sessions or registrations into the owner's real
/// <c>%LOCALAPPDATA%\Multiplex\data</c>. Hosts that set <c>Multiplex:DataPath</c> themselves
/// still win (an in-memory setting overrides an environment variable).
/// </summary>
internal static class TestDataFolder
{
    public static string Path { get; private set; } = "";

    [ModuleInitializer]
    internal static void Initialize()
    {
        // First, so that this folder is in the test process's own temp folder (#524).
        TestRunTempFolder.EnsureCreated();
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "multiplex-tests", "default-" + Environment.ProcessId);
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("Multiplex__DataPath")))
            Environment.SetEnvironmentVariable("Multiplex__DataPath", Path);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        };
    }
}
