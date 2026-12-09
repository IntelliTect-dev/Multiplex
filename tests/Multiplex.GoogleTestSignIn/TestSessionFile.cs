using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Multiplex.GoogleTestSignIn;

/// <summary>
/// Where the Google test account's session snapshot is kept, and how it is written: outside any git working tree, and
/// readable by the current user only (on Windows an ACL with one rule, for the current user, and no inherited rules; on
/// Linux and macOS mode 0600).
/// </summary>
public static class TestSessionFile
{
    /// <summary>The live tests' setting naming the snapshot file; this command writes there too when it is set.</summary>
    public const string SessionFileVariable = "GOOGLEMAPS_TEST_SESSION_FILE";

    /// <summary>The email of the Google test account; the sign-in refuses to save any other account's session.</summary>
    public const string AccountVariable = "GOOGLEMAPS_TEST_ACCOUNT";

    /// <summary><c>%LOCALAPPDATA%\Multiplex\test-sessions\googlemaps.json</c> (on Linux under <c>~/.local/share</c>).</summary>
    public static string DefaultPath => Path.Combine(SessionsDirectory, "googlemaps.json");

    /// <summary>
    /// Where the session was saved before the signed-in connector took the <c>googlemaps</c> slug (#371). Still used,
    /// read and written, while no file exists at <see cref="DefaultPath"/>, so a saved session keeps working.
    /// </summary>
    public static string FormerDefaultPath => Path.Combine(SessionsDirectory, "googlemaps-signedin.json");

    private static string SessionsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Multiplex", "test-sessions");

    /// <summary>The fresh browser profiles of test sign-ins go under here, one new folder per run, never the person's own profile.</summary>
    public static string DefaultProfileRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Multiplex", "test-signin-profiles");

    /// <summary>
    /// <see cref="SessionFileVariable"/> when it is set, else <see cref="DefaultPath"/>, or <see cref="FormerDefaultPath"/>
    /// when only that file exists; always a full path.
    /// </summary>
    public static string Resolve(Func<string, string?> setting, Func<string, bool>? exists = null)
    {
        if (setting(SessionFileVariable) is { Length: > 0 } named) return Path.GetFullPath(named.Trim());
        exists ??= File.Exists;
        return Path.GetFullPath(!exists(DefaultPath) && exists(FormerDefaultPath) ? FormerDefaultPath : DefaultPath);
    }

    /// <summary>The git working tree <paramref name="path"/> is inside (a folder holding <c>.git</c>), or null when none.</summary>
    public static string? RepositoryContaining(string path)
    {
        for (var dir = Path.GetDirectoryName(Path.GetFullPath(path)); dir is not null; dir = Path.GetDirectoryName(dir))
        {
            var git = Path.Combine(dir, ".git");
            if (Directory.Exists(git) || File.Exists(git)) return dir;
        }
        return null;
    }

    /// <summary>
    /// Writes <paramref name="content"/> to <paramref name="path"/>, replacing it, so that only the current user can read
    /// it. The file is created with those permissions (never widened afterwards) beside the target and moved over it.
    /// Refuses a path inside a git working tree, so a session can never be committed.
    /// </summary>
    public static void WriteOwnerOnly(string path, string content)
    {
        path = Path.GetFullPath(path);
        if (RepositoryContaining(path) is { } repo)
            throw new InvalidOperationException($"Refusing to save the session inside a git working tree ({repo}). Choose a path outside any repository.");
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        var temp = Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = CreateOwnerOnly(temp))
            using (var writer = new StreamWriter(stream))
                writer.Write(content);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static FileStream CreateOwnerOnly(string path)
    {
        if (OperatingSystem.IsWindows()) return CreateOwnerOnlyWindows(path);
        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
    }

    [SupportedOSPlatform("windows")]
    private static FileStream CreateOwnerOnlyWindows(string path)
    {
        var me = WindowsIdentity.GetCurrent().User!;
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.ReadPermissions,
            FileShare.None, 4096, FileOptions.None, security);
    }
}
