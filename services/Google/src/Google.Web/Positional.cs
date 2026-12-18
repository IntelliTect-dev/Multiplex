using System.Text.Json;

namespace Multiplex.Sites.Google.Web;

/// <summary>Safe reads from Google's positional arrays: a missing index, a null or the wrong kind reads as null.</summary>
public static class Positional
{
    /// <summary>The element at <paramref name="path"/>, or null when any step is missing, out of range or null.</summary>
    public static JsonElement? At(this JsonElement element, params ReadOnlySpan<int> path)
    {
        var current = element;
        foreach (var index in path)
        {
            if (current.ValueKind != JsonValueKind.Array || index < 0 || index >= current.GetArrayLength()) return null;
            current = current[index];
        }
        return current.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : current;
    }

    /// <inheritdoc cref="At(JsonElement, ReadOnlySpan{int})"/>
    public static JsonElement? At(this JsonElement? element, params ReadOnlySpan<int> path) => element is { } e ? e.At(path) : null;

    /// <summary>
    /// A string for display, with the narrow, thin and no-break spaces Google writes in times ("5:02&#x202F;PM") made plain
    /// spaces. For content to keep or send back, use <see cref="Raw(JsonElement, ReadOnlySpan{int})"/>.
    /// </summary>
    public static string? Str(this JsonElement element, params ReadOnlySpan<int> path) =>
        element.At(path) is { ValueKind: JsonValueKind.String } s
            ? s.GetString()!.Replace('\u202F', ' ').Replace('\u2009', ' ').Replace('\u00A0', ' ')
            : null;

    /// <summary>
    /// A string exactly as Google sent it. Use it for user content (captions, file names, messages) and for values sent
    /// back to Google (tokens, ids); <see cref="Str(JsonElement, ReadOnlySpan{int})"/> rewrites special spaces.
    /// </summary>
    public static string? Raw(this JsonElement element, params ReadOnlySpan<int> path) =>
        element.At(path) is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;

    /// <inheritdoc cref="Raw(JsonElement, ReadOnlySpan{int})"/>
    public static string? Raw(this JsonElement? element, params ReadOnlySpan<int> path) => element is { } e ? e.Raw(path) : null;

    /// <inheritdoc cref="Str(JsonElement, ReadOnlySpan{int})"/>
    public static string? Str(this JsonElement? element, params ReadOnlySpan<int> path) => element is { } e ? e.Str(path) : null;

    /// <summary>A 32-bit integer, or null when the value is missing, not a number or out of range.</summary>
    public static int? Int(this JsonElement element, params ReadOnlySpan<int> path) =>
        element.At(path) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var v) ? v : null;

    /// <inheritdoc cref="Int(JsonElement, ReadOnlySpan{int})"/>
    public static int? Int(this JsonElement? element, params ReadOnlySpan<int> path) => element is { } e ? e.Int(path) : null;

    /// <summary>A 64-bit integer (Google's millisecond times and byte sizes), or null.</summary>
    public static long? Long(this JsonElement element, params ReadOnlySpan<int> path) =>
        element.At(path) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var v) ? v : null;

    /// <inheritdoc cref="Long(JsonElement, ReadOnlySpan{int})"/>
    public static long? Long(this JsonElement? element, params ReadOnlySpan<int> path) => element is { } e ? e.Long(path) : null;

    /// <summary>A number, or null.</summary>
    public static double? Double(this JsonElement element, params ReadOnlySpan<int> path) =>
        element.At(path) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : null;

    /// <inheritdoc cref="Double(JsonElement, ReadOnlySpan{int})"/>
    public static double? Double(this JsonElement? element, params ReadOnlySpan<int> path) => element is { } e ? e.Double(path) : null;

    /// <summary>The items of the array at <paramref name="path"/>, or none.</summary>
    public static IEnumerable<JsonElement> Items(this JsonElement element, params ReadOnlySpan<int> path) =>
        element.At(path) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    /// <inheritdoc cref="Items(JsonElement, ReadOnlySpan{int})"/>
    public static IEnumerable<JsonElement> Items(this JsonElement? element, params ReadOnlySpan<int> path) =>
        element is { } e ? e.Items(path) : [];
}
