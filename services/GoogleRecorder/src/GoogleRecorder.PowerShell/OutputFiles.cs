using System.Management.Automation;
using System.Text;

namespace Multiplex.Sites.GoogleRecorder.PowerShell;

/// <summary>
/// The files one command run writes: their names, from the recordings' titles and ids, and a write that shows the file
/// only when it is complete. A recording has the same name in every run, and no two recordings share one, so running a
/// backup again finds what it already saved and misses nothing.
/// </summary>
internal sealed class OutputFiles(string extension)
{
    /// <summary>In UTF-8 bytes: with the id, the extension and the partial file's suffix it stays below Linux's limit of 255.</summary>
    private const int MaxNameBytes = 180;
    private readonly HashSet<string> _written = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The file for a recording: <paramref name="outputPath"/> itself, or a file named after the title and id in that folder.
    /// A path without an extension means a folder, also when it does not exist, which <see cref="Problem"/> then reports.
    /// </summary>
    public string PathFor(string outputPath, GoogleRecording recording) =>
        !Directory.Exists(outputPath) && Path.HasExtension(outputPath)
            ? outputPath
            : Path.Combine(outputPath, $"{SafeName(recording.Title)} ({recording.RecordingId[..8]}){extension}");

    /// <summary>Why <paramref name="path"/> cannot be written, or null when it can.</summary>
    public ErrorRecord? Problem(string path, bool force)
    {
        if (Path.GetDirectoryName(path) is not { Length: > 0 } folder || !Directory.Exists(folder))
            return Error(new DirectoryNotFoundException($"The folder of '{path}' does not exist. Create it first."), "FolderNotFound", ErrorCategory.ObjectNotFound);
        if (_written.Contains(path))
            return Error(new IOException($"'{path}' already holds another recording from this command. Give a folder as -OutputPath to save several."),
                "FileWritten", ErrorCategory.ResourceExists);
        if (File.Exists(path) && !force)
            return Error(new IOException($"'{path}' exists already. Use -Force to replace it."), "FileExists", ErrorCategory.ResourceExists);
        return null;

        ErrorRecord Error(Exception e, string id, ErrorCategory category) => new(e, "GoogleRecorder." + id, category, path);
    }

    /// <summary>Writes through a temporary file beside <paramref name="path"/>, so a broken download leaves no file and replaces none.</summary>
    public async Task<FileInfo> WriteAsync(string path, bool force, Func<Stream, Task> write)
    {
        var partial = $"{path}.{Guid.NewGuid():N}.partial";
        try
        {
            await using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await write(stream).ConfigureAwait(false);
            File.Move(partial, path, force);
        }
        finally
        {
            File.Delete(partial);
        }
        _written.Add(path);
        return new FileInfo(path);
    }

    /// <summary>A title as a file name that works on Windows, macOS and Linux alike.</summary>
    internal static string SafeName(string title)
    {
        var name = string.Concat(title.Select(c => char.IsControl(c) || "\\/:*?\"<>|".Contains(c) ? '-' : c)).Trim().TrimEnd('.', ' ');
        if (Encoding.UTF8.GetByteCount(name) > MaxNameBytes)
        {
            var bytes = 0;
            name = string.Concat(name.EnumerateRunes().TakeWhile(r => (bytes += r.Utf8SequenceLength) <= MaxNameBytes)).TrimEnd('.', ' ');
        }
        if (name.Length == 0) return "Untitled";
        // Windows keeps these names for devices, whatever follows the first dot.
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && stem[..3] is "COM" or "LPT" && char.IsAsciiDigit(stem[3])) ? "_" + name : name;
    }
}
