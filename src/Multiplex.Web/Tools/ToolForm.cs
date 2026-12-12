using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Primitives;

namespace Multiplex.Web.Tools;

/// <summary>How the tools page asks for one argument (#410).</summary>
public enum ToolFieldKind
{
    /// <summary>A string: a text box.</summary>
    Text,

    /// <summary>A whole number: a number box.</summary>
    Integer,

    /// <summary>Any number: a number box that takes decimals.</summary>
    Number,

    /// <summary>A required true or false: a check box.</summary>
    Check,

    /// <summary>An optional true or false: a list of "not set", "true" and "false".</summary>
    YesNo,

    /// <summary>One of a fixed set of values: a list.</summary>
    Choice,

    /// <summary>Any of a fixed set of values: a check box each.</summary>
    Choices,

    /// <summary>A list of strings: a text area, one per line.</summary>
    Lines,

    /// <summary>Any other shape: a text area that takes JSON.</summary>
    Json,
}

/// <summary>
/// One argument of a tool, as the tools page asks for it: read from the tool's MCP input schema.
/// </summary>
/// <param name="Name">The argument's name in the schema, and in the call.</param>
/// <param name="Description">The schema's description; empty when none.</param>
/// <param name="Kind">How it is asked for.</param>
/// <param name="Required">Whether the schema requires it.</param>
/// <param name="Options">The values offered for <see cref="ToolFieldKind.Choice"/> and <see cref="ToolFieldKind.Choices"/>.</param>
/// <param name="Default">What the field shows before anything is typed: the schema's default, as text; null for none.</param>
/// <param name="ItemsAreText">For a choice, whether its values are strings (else JSON values, such as numbers).</param>
public sealed record ToolField(
    string Name, string Description, ToolFieldKind Kind, bool Required, IReadOnlyList<string> Options, string? Default,
    bool ItemsAreText = true)
{
    /// <summary>The name of the field in the posted form.</summary>
    public string FormName => ToolForm.FieldPrefix + Name;
}

/// <summary>
/// Builds the tools page's form from a tool's MCP input schema, and reads a posted form back into the tool's
/// arguments (#410). Nothing here knows any one service: every tool's form comes from its own schema.
/// </summary>
public static class ToolForm
{
    /// <summary>The argument a tool with a confirm step takes its confirm token in.</summary>
    public const string ConfirmTokenArgument = "confirm_token";

    /// <summary>What every argument's field name starts with in the posted form.</summary>
    public const string FieldPrefix = "arg.";

    /// <summary>
    /// The fields for <paramref name="inputSchema"/>, in the schema's order. A tool's confirm token is not asked for:
    /// the page's Confirm button sends it.
    /// </summary>
    public static IReadOnlyList<ToolField> FieldsOf(JsonElement inputSchema)
    {
        if (inputSchema.ValueKind != JsonValueKind.Object
            || !inputSchema.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var required = inputSchema.TryGetProperty("required", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.String).Select(r => r.GetString()!).ToHashSet(StringComparer.Ordinal)
            : [];

        return
        [
            .. properties.EnumerateObject()
                .Where(p => p.Name != ConfirmTokenArgument)
                .Select(p => FieldOf(p.Name, p.Value, required.Contains(p.Name))),
        ];
    }

    /// <summary>Whether a tool with <paramref name="inputSchema"/> takes a confirm token, so a result may ask for Confirm.</summary>
    public static bool TakesConfirmToken(JsonElement inputSchema) =>
        inputSchema.ValueKind == JsonValueKind.Object
        && inputSchema.TryGetProperty("properties", out var properties)
        && properties.ValueKind == JsonValueKind.Object
        && properties.TryGetProperty(ConfirmTokenArgument, out _);

    private static ToolField FieldOf(string name, JsonElement schema, bool required)
    {
        var description = schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String
            ? d.GetString()!
            : "";
        var type = TypeOf(schema);
        var defaultValue = schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("default", out var def) && def.ValueKind != JsonValueKind.Null
            ? def
            : (JsonElement?)null;

        if (EnumOf(schema) is { } choices)
        {
            return new ToolField(name, description, ToolFieldKind.Choice, required, choices.Options,
                defaultValue is { } v ? Text(v) : null, choices.AreText);
        }

        switch (type)
        {
            case "string":
                return new ToolField(name, description, ToolFieldKind.Text, required, [], defaultValue is { } s ? Text(s) : null);
            case "integer":
                return new ToolField(name, description, ToolFieldKind.Integer, required, [], defaultValue?.GetRawText());
            case "number":
                return new ToolField(name, description, ToolFieldKind.Number, required, [], defaultValue?.GetRawText());
            case "boolean":
                return new ToolField(name, description, required ? ToolFieldKind.Check : ToolFieldKind.YesNo, required, [],
                    defaultValue?.GetRawText());
            case "array" when schema.TryGetProperty("items", out var items):
                if (EnumOf(items) is { } itemChoices)
                {
                    return new ToolField(name, description, ToolFieldKind.Choices, required, itemChoices.Options,
                        defaultValue?.GetRawText(), itemChoices.AreText);
                }
                if (TypeOf(items) == "string")
                {
                    var lines = defaultValue is { ValueKind: JsonValueKind.Array } a
                        ? string.Join('\n', a.EnumerateArray().Select(Text))
                        : null;
                    return new ToolField(name, description, ToolFieldKind.Lines, required, [], lines);
                }
                break;
        }
        return new ToolField(name, description, ToolFieldKind.Json, required, [], defaultValue?.GetRawText());
    }

    /// <summary>The schema's type, leaving out "null" (a nullable type is written <c>["string", "null"]</c>).</summary>
    private static string? TypeOf(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("type", out var type)) return null;
        return type.ValueKind switch
        {
            JsonValueKind.String => type.GetString(),
            JsonValueKind.Array => type.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString())
                .Where(t => t != "null").ToList() is [var single] ? single : null,
            _ => null,
        };
    }

    /// <summary>The values of the schema's <c>enum</c>, leaving out null; null when it has none.</summary>
    private static (IReadOnlyList<string> Options, bool AreText)? EnumOf(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("enum", out var values) || values.ValueKind != JsonValueKind.Array)
            return null;
        var options = values.EnumerateArray().Where(v => v.ValueKind != JsonValueKind.Null).ToList();
        if (options.Count == 0) return null;
        var areText = options.All(v => v.ValueKind == JsonValueKind.String);
        return ([.. options.Select(v => areText ? v.GetString()! : v.GetRawText())], areText);
    }

    private static JsonElement ParseJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static string Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();

    /// <summary>
    /// The arguments a posted form gives for <paramref name="fields"/>, or what is wrong with it. A field left empty is
    /// not sent, so the tool uses its own default; a required one left empty is an error.
    /// </summary>
    public static (Dictionary<string, JsonElement> Arguments, IReadOnlyList<string> Errors) Read(
        IReadOnlyList<ToolField> fields, Func<string, StringValues> form)
    {
        var arguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var errors = new List<string>();
        foreach (var field in fields)
        {
            var posted = form(field.FormName);
            var text = posted.ToString().Trim();
            switch (field.Kind)
            {
                case ToolFieldKind.Check:
                    arguments[field.Name] = JsonSerializer.SerializeToElement(posted.Any(v => v == "true"));
                    continue;
                case ToolFieldKind.Choices:
                    var picked = posted.Where(v => v is not null && field.Options.Contains(v)).ToList();
                    if (picked.Count == 0)
                    {
                        if (field.Required) errors.Add($"Choose at least one {field.Name}.");
                        continue;
                    }
                    arguments[field.Name] = field.ItemsAreText
                        ? JsonSerializer.SerializeToElement(picked)
                        : ParseJson($"[{string.Join(',', picked)}]");
                    continue;
            }

            if (text.Length == 0)
            {
                if (field.Required) errors.Add($"Fill in {field.Name}.");
                continue;
            }

            switch (field.Kind)
            {
                case ToolFieldKind.Text:
                    arguments[field.Name] = JsonSerializer.SerializeToElement(posted.ToString());
                    break;
                case ToolFieldKind.Integer:
                    if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole))
                        arguments[field.Name] = JsonSerializer.SerializeToElement(whole);
                    else
                        errors.Add($"{field.Name} must be a whole number.");
                    break;
                case ToolFieldKind.Number:
                    if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                        arguments[field.Name] = JsonSerializer.SerializeToElement(number);
                    else
                        errors.Add($"{field.Name} must be a number.");
                    break;
                case ToolFieldKind.YesNo:
                    if (text is "true" or "false")
                        arguments[field.Name] = JsonSerializer.SerializeToElement(text == "true");
                    else
                        errors.Add($"{field.Name} must be true or false.");
                    break;
                case ToolFieldKind.Choice:
                    if (!field.Options.Contains(text))
                        errors.Add($"{field.Name} must be one of: {string.Join(", ", field.Options)}.");
                    else
                        arguments[field.Name] = field.ItemsAreText
                            ? JsonSerializer.SerializeToElement(text)
                            : ParseJson(text);
                    break;
                case ToolFieldKind.Lines:
                    arguments[field.Name] = JsonSerializer.SerializeToElement(
                        text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList());
                    break;
                default:
                    try
                    {
                        using var json = JsonDocument.Parse(text);
                        arguments[field.Name] = json.RootElement.Clone();
                    }
                    catch (JsonException)
                    {
                        errors.Add($"{field.Name} must be JSON.");
                    }
                    break;
            }
        }
        return (arguments, errors);
    }
}
