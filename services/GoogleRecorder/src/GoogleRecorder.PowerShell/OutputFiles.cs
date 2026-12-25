using System.Management.Automation;

namespace Multiplex.Sites.GoogleRecorder.PowerShell;

/// <summary>
/// The files one command run writes: their names, from the recordings' titles, and a write that shows the file only when
/// it is complete. A run never writes one file twice, so two recordings with one title do not overwrite each other.
/// </summary>
internal sealed class OutputFiles(string extension)
{
    private const int MaxNameLength = 120;
    private readonly HashSet<string> _written = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The file for a recording: <paramref name="outputPath"/> itself, or a file named after the title in that folder.</summary>
    public string PathFor(string outputPath, GoogleRecording recording)
    {
        if (!Directory.Exists(outputPath)) return outputPath;
        var name = SafeName(recording.Title);
        var path = Path.Combine(outputPath, name + extension);
        return _written.Contains(path) ? Path.Combine(outputPath, $"{name} ({recording.RecordingId[..8]}){extension}") : path;
    }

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
        if (name.Length > MaxNameLength)
            name = name[..(char.IsHighSurrogate(name[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength)].TrimEnd('.', ' ');
        if (name.Length == 0) return "Untitled";
        // Windows keeps these names for devices, whatever follows the first dot.
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && stem[..3] is "COM" or "LPT" && char.IsAsciiDigit(stem[3])) ? "_" + name : name;
    }
}
