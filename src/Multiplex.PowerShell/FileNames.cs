using System.Text;

namespace Multiplex.PowerShell;

/// <summary>File names made from titles that other people chose.</summary>
public static class FileNames
{
    /// <summary>In UTF-8 bytes: with an id, an extension and a partial file's suffix it stays below Linux's limit of 255.</summary>
    private const int MaxNameBytes = 180;

    /// <summary>Marks that turn the writing direction, which can make a name look as if it had another extension.</summary>
    private static bool IsDirectionMark(char c) => c is '\u061C' or '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');

    /// <summary>A title as a file name that works on Windows, macOS and Linux alike.</summary>
    public static string Safe(string title)
    {
        var name = string.Concat(title.Where(c => !IsDirectionMark(c)).Select(c => char.IsControl(c) || "\\/:*?\"<>|".Contains(c) ? '-' : c)).Trim().TrimEnd('.', ' ');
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
