using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace Multiplex.Tests.Shared;

/// <summary>
/// Gives each test process its own temp folder, and deletes the folders that
/// earlier test runs left behind (issue #524).
/// </summary>
/// <remarks>
/// <para>
/// Tests write to the system temp folder under dozens of names, and a test
/// that fails or is killed never cleans up. Moving the whole process's temp
/// folder covers every one of them, including tests nobody has written yet.
/// </para>
/// <para>
/// A folder stays until the NEXT run starts, so a failed run's files can still
/// be inspected. Two things protect a folder: the lock file beside it, which
/// its process holds until it ends, and the run id in its name, which the test
/// projects of one <c>dotnet test</c> share. Without the id, the second project
/// of a run would delete what the first one left.
/// </para>
/// <para>
/// The root <c>Directory.Build.targets</c> compiles this file into every test
/// project, so no test project has to remember to add it.
/// </para>
/// </remarks>
internal static class TestRunTempFolder
{
    /// <summary>The folder under the system temp folder that holds one folder per test process.</summary>
    internal const string RootName = "multiplex-test-runs";

    /// <summary>Written beside the test assembly by the root <c>Directory.Build.targets</c> for each <c>dotnet test</c>.</summary>
    internal const string RunIdFileName = "multiplex-test-run-id.txt";

    private const string LockExtension = ".lock";

    // Held, never read: closing it would tell the next run that this process ended.
    private static FileStream? s_lock;

    /// <summary>This process's own temp folder, or <see langword="null"/> before <see cref="EnsureCreated"/>.</summary>
    internal static string? Current { get; private set; }

    /// <summary>
    /// Points this process's temp folder at a new folder of its own and deletes
    /// what earlier runs left. Runs before any test. Another module initializer
    /// that reads the temp folder calls it first, because their order is not set.
    /// </summary>
    [ModuleInitializer]
    internal static void EnsureCreated()
    {
        if (Current is not null)
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), RootName);
        var runId = ResolveRunId(AppContext.BaseDirectory, IsProcessRunning);
        try
        {
            (Current, s_lock) = StartRun(root, runId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // For example, another user owns the root. The tests can still run
            // in the shared temp folder; this must not fail all of them.
            return;
        }

        // Path.GetTempPath reads TMPDIR on Linux and macOS, and TMP or TEMP on
        // Windows. Child processes inherit the values.
        foreach (var variable in (string[])["TMPDIR", "TMP", "TEMP"])
        {
            Environment.SetEnvironmentVariable(variable, Current);
        }
    }

    /// <summary>
    /// The id that the test processes of one <c>dotnet test</c> share. A process
    /// that <c>dotnet test</c> did not start (an IDE's test runner) gets an id of
    /// its own.
    /// </summary>
    internal static string ResolveRunId(string baseDirectory, Func<int, bool> isProcessRunning)
    {
        try
        {
            // "<pid of dotnet test>_<guid>". The file outlives its run, so it
            // counts only while that process is alive.
            var correlationId = File.ReadAllText(Path.Combine(baseDirectory, RunIdFileName)).Trim();
            if (int.TryParse(correlationId.Split('_')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                && isProcessRunning(pid))
            {
                return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(correlationId)))[..8];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No id to share: this process is a run of its own.
        }

        return Guid.NewGuid().ToString("N")[..8];
    }

    /// <summary>Creates this process's folder and deletes what earlier runs left beside it.</summary>
    internal static (string Folder, FileStream Lock) StartRun(string root, string runId)
    {
        var created = Create(root, runId);
        DeleteEarlierRuns(root, runId);
        return created;
    }

    /// <summary>
    /// Creates a process folder under <paramref name="root"/>. The lock comes
    /// first, so no other process ever sees the folder without it.
    /// </summary>
    internal static (string Folder, FileStream Lock) Create(string root, string runId)
    {
        Directory.CreateDirectory(root);
        var folder = Path.Combine(root, $"{runId}-{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..8]}");
        var held = new FileStream(folder + LockExtension, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        Directory.CreateDirectory(folder);
        return (folder, held);
    }

    /// <summary>
    /// Deletes each folder under <paramref name="root"/> that belongs to another
    /// run and whose process has ended. Best effort: what cannot be deleted now
    /// is left for the next run, and never fails this one.
    /// </summary>
    internal static void DeleteEarlierRuns(string root, string runId)
    {
        string[] folders;
        try
        {
            folders = Directory.GetDirectories(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var folder in folders)
        {
            var name = Path.GetFileName(folder);
            if (!IsRunFolderName(name) || name.StartsWith(runId + "-", StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                var lockPath = folder + LockExtension;
                using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                {
                    // Another test process may have deleted the folder and its lock
                    // since we listed them. Opening the lock then made it again, so
                    // the lock must go in that case too.
                    if (Directory.Exists(folder))
                    {
                        Directory.Delete(folder, recursive: true);
                    }
                }

                File.Delete(lockPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Its process still runs, another run is deleting it, or a file in it is still open.
            }
        }
    }

    // Only folders named by Create belong to the cleanup; never invent locks for other directories.
    private static bool IsRunFolderName(string name)
    {
        var parts = name.Split('-');
        return parts.Length == 3
            && IsHexId(parts[0])
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0
            && IsHexId(parts[2]);

        static bool IsHexId(string value) =>
            value.Length == 8 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    }

    private static bool IsProcessRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It ended while we looked, or it belongs to someone else.
            return false;
        }
    }
}
