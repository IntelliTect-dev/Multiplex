using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace Multiplex.Web.Tools;

/// <summary>A tool's result as the tools page shows it (#410).</summary>
/// <param name="IsError">Whether the tool reported an error.</param>
/// <param name="Texts">Each text the result holds; JSON is indented so it reads well.</param>
/// <param name="Structured">The result's structured content, indented; null when it has none.</param>
/// <param name="OtherContent">How many content blocks are neither text nor shown (such as images).</param>
/// <param name="ConfirmToken">The confirm token the result asks to be sent back with the same arguments; null for none.</param>
public sealed record ToolResultView(bool IsError, IReadOnlyList<string> Texts, string? Structured, int OtherContent, string? ConfirmToken)
{
    // Razor encodes the text for HTML, so the JSON need not escape anything beyond what JSON itself needs.
    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// The view of <paramref name="result"/>. A confirm token is looked for only when the tool takes one
    /// (<paramref name="takesConfirmToken"/>): as <c>confirm_token</c> in the structured content, or in a text that is a
    /// JSON object, the way Multiplex's tools return a preview.
    /// </summary>
    public static ToolResultView Of(CallToolResult result, bool takesConfirmToken)
    {
        var texts = result.Content.OfType<TextContentBlock>().Select(t => t.Text).ToList();
        var structured = result.StructuredContent is { } s ? JsonSerializer.Serialize(s, Indented) : null;
        string? token = null;
        if (takesConfirmToken && result.IsError != true)
        {
            token = result.StructuredContent is { } sc ? TokenIn(sc) : null;
            token ??= texts.Select(TokenIn).FirstOrDefault(t => t is not null);
        }
        return new ToolResultView(result.IsError == true, [.. texts.Select(Pretty)], structured,
            result.Content.Count - texts.Count, token);
    }

    private static string? TokenIn(JsonElement json) =>
        json.ValueKind == JsonValueKind.Object
        && json.TryGetProperty(ToolForm.ConfirmTokenArgument, out var token)
        && token.ValueKind == JsonValueKind.String
        && token.GetString() is { Length: > 0 } value
            ? value
            : null;

    private static string? TokenIn(string text)
    {
        if (!text.TrimStart().StartsWith('{')) return null;
        try
        {
            using var json = JsonDocument.Parse(text);
            return TokenIn(json.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Pretty(string text)
    {
        var trimmed = text.TrimStart();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('[')) return text;
        try
        {
            using var json = JsonDocument.Parse(text);
            return JsonSerializer.Serialize(json.RootElement, Indented);
        }
        catch (JsonException)
        {
            return text;
        }
    }
}
