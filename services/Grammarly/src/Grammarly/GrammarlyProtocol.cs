using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Multiplex.Web.Services.Grammarly;

/// <summary>
/// The messages of Grammarly's checker socket, as its web pages send and receive them (the service README's Protocol section): what this
/// client sends, and how an <c>alert</c> and a <c>finished</c> become a correction and a score. Every message is a JSON
/// object whose <c>action</c> names it.
/// </summary>
public static partial class GrammarlyProtocol
{
    /// <summary>
    /// The <c>start</c> a guest page sends, cut to what the checker needs: the free checker's client name, American
    /// English, and the abilities that make Grammarly send whole-sentence rewrites and updated alerts.
    /// </summary>
    public static string Start(string docId) => new JsonObject
    {
        ["id"] = 0,
        ["action"] = "start",
        ["docid"] = docId,
        ["client"] = "funnel",
        ["clientSubtype"] = "general",
        ["clientVersion"] = "0.1.0.",
        ["dialect"] = "american",
        ["isDemoDoc"] = false,
        ["clientSupports"] = new JsonArray("alerts_changes", "alerts_update", "full_sentence_rewrite_card", "text_info"),
    }.ToJsonString();

    /// <summary>Grammarly's editor as it names itself to the checker and to <c>/auth/v3/user</c>.</summary>
    public const string EditorClient = "denali_editor";
    public const string EditorClientVersion = "1.5.43-6978+master";

    /// <summary>
    /// The <c>start</c> Grammarly's own editor (<c>app.grammarly.com</c>) sends a signed-in account's checker, with the
    /// abilities it names: the account's plan then decides which suggestions come back.
    /// </summary>
    public static string StartSignedIn(string docId) => new JsonObject
    {
        ["id"] = 0,
        ["action"] = "start",
        ["client"] = EditorClient,
        ["clientSubtype"] = "general",
        ["clientVersion"] = EditorClientVersion,
        ["dialect"] = "american",
        ["docid"] = docId,
        ["documentContext"] = new JsonObject(),
        ["isDemoDoc"] = false,
        ["clientSupports"] = new JsonArray(
            "text_info", "free_inline_advanced_alerts", "readability_check", "sentence_variety_check", "filler_words_check",
            "alerts_update", "alerts_changes", "free_clarity_alerts", "super_alerts", "consistency_check", "vox_check",
            "tone_cards", "alternative_deletes_card", "full_sentence_rewrite_card", "turn_to_list_card", "mute_quoted_alerts",
            "user_mutes", "transform_with_button_card", "gap_transform_card", "enclosing_highlight", "drilldown_card",
            "free_occasional_premium_alerts", "formatting"),
    }.ToJsonString();

    /// <summary>
    /// The whole text as the document's first revision: a Quill delta inserting it, with the line break every Quill
    /// document ends with. Grammarly's positions then count from the text's first character.
    /// </summary>
    public static string Submit(string text) => new JsonObject
    {
        ["id"] = 1,
        ["action"] = "submit_ot",
        ["rev"] = 0,
        ["doc_len"] = 0,
        ["deltas"] = new JsonArray(new JsonObject { ["ops"] = new JsonArray(new JsonObject { ["insert"] = text + "\n" }) }),
    }.ToJsonString();

    /// <summary>The message's <c>action</c>, or null when it is not a JSON object with one.</summary>
    public static string? Action(JsonElement message) =>
        message.ValueKind == JsonValueKind.Object && message.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String
            ? a.GetString()
            : null;

    public static long? Id(JsonElement message) =>
        message.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var value) ? value : null;

    /// <summary>
    /// An <c>alert</c> as a correction of <paramref name="text"/>, or null when its span is not inside the text (an
    /// alert this client cannot place).
    /// </summary>
    public static GrammarlyCorrection? Correction(JsonElement alert, string text)
    {
        // begin..end is what the suggestion changes; highlightBegin..End is only what the card underlines (for a missing
        // comma, the word after it).
        var begin = Int(alert, "begin") ?? Int(alert, "highlightBegin");
        var end = Int(alert, "end") ?? Int(alert, "highlightEnd");
        if (begin is not { } b || end is not { } e || b < 0 || e < b || e > text.Length) return null;
        // Grammarly repeats the underlined text; when it is not at those positions here, Grammarly counted the text
        // differently, and every position in the alert would edit the wrong characters.
        if (Str(alert, "highlightText") is { } underlined && Int(alert, "highlightBegin") is { } hb && Int(alert, "highlightEnd") is { } he
            && (hb < 0 || he < hb || he > text.Length || text[hb..he] != underlined))
            return null;
        var replacements = alert.TryGetProperty("replacements", out var r) && r.ValueKind == JsonValueKind.Array
            ? r.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : [];
        // Each replacement as an exact edit: from Grammarly's own operations when it sends them (a replacement can be a
        // short label such as "," that is not the text to put in place of begin..end), else begin..end and the replacement.
        var edits = replacements.Select((replacement, i) => FromOperations(alert, i, text) ?? (b, e, replacement)).ToList();
        var extra = alert.TryGetProperty("extra_properties", out var x) && x.ValueKind == JsonValueKind.Object ? x : default;
        var (first, firstEnd, firstReplacement) = edits.Count > 0 ? edits[0] : (b, e, null!);
        return new GrammarlyCorrection(
            edits.Count > 0 ? Id(edits[0], text) : null,
            first,
            firstEnd,
            text[first..firstEnd],
            edits.Count > 0 ? firstReplacement : null,
            [.. edits.Skip(1).Select(edit => new GrammarlyAlternative(Id(edit, text), edit.Replacement))],
            extra.ValueKind == JsonValueKind.Object && Str(extra, "full_sentence_rewrite") == "true",
            Plain(Str(alert, "minicardTitle") ?? Str(alert, "title") ?? ""),
            Plain(Str(alert, "explanation") ?? ""),
            Str(alert, "category") ?? "",
            Str(alert, "group") ?? "",
            alert.TryGetProperty("cardLayout", out var layout) && layout.ValueKind == JsonValueKind.Object ? Str(layout, "outcome") : null,
            IsPaid(alert));
    }

    /// <summary>
    /// A paid suggestion this account may not see: Grammarly sends where it is, marked <c>hidden: true</c>, with no
    /// replacement and no <c>free</c>.
    /// </summary>
    public static bool IsWithheld(JsonElement alert) =>
        alert.TryGetProperty("hidden", out var hidden) && hidden.ValueKind == JsonValueKind.True;

    /// <summary>A suggestion of a paid plan, shown (<c>free: false</c>) or withheld.</summary>
    public static bool IsPaid(JsonElement alert) =>
        IsWithheld(alert) || (alert.TryGetProperty("free", out var free) && free.ValueKind == JsonValueKind.False);

    /// <summary>
    /// How many paid suggestions Grammarly withheld. <c>premiumAlertsCount</c> counts every paid suggestion, the shown
    /// ones too (#562), so only what it counts beyond the paid <paramref name="alerts"/> received is missing.
    /// </summary>
    public static int Withheld(IReadOnlyCollection<JsonElement> alerts, int premiumAlertsCount) =>
        alerts.Count(IsWithheld) + Math.Max(0, premiumAlertsCount - alerts.Count(IsPaid));

    private static string Id((int Begin, int End, string Replacement) edit, string text) =>
        GrammarlyEdits.MakeId(edit.Begin, edit.End, text[edit.Begin..edit.End], edit.Replacement);

    /// <summary>
    /// The <paramref name="index"/>th alternative of <c>transformJson</c> as one edit: its operations (<c>retain</c>,
    /// <c>delete</c>, <c>insert</c>, as in a Quill delta) run from <c>context.s</c> in the text, and the edit spans the
    /// first change to the last. Null when the alert has no such operations or they do not fit the text.
    /// </summary>
    internal static (int Begin, int End, string Replacement)? FromOperations(JsonElement alert, int index, string text)
    {
        if (!alert.TryGetProperty("transformJson", out var transform) || transform.ValueKind != JsonValueKind.Object
            || !transform.TryGetProperty("context", out var context) || context.ValueKind != JsonValueKind.Object
            || Int(context, "s") is not { } start || start < 0 || start > text.Length
            || !transform.TryGetProperty("alternatives", out var alternatives) || alternatives.ValueKind != JsonValueKind.Array
            || alternatives.GetArrayLength() <= index
            || !alternatives[index].TryGetProperty("ops", out var ops) || ops.ValueKind != JsonValueKind.Array)
            return null;

        var position = start;
        int? changeBegin = null;
        var changeEnd = start;
        var result = new System.Text.StringBuilder();
        foreach (var op in ops.EnumerateArray())
        {
            if (op.ValueKind != JsonValueKind.Object) return null;
            if (Int(op, "retain") is { } retain)
            {
                if (retain < 0 || position + retain > text.Length) return null;
                result.Append(text, position, retain);
                position += retain;
            }
            else if (Int(op, "delete") is { } delete)
            {
                if (delete < 0 || position + delete > text.Length) return null;
                changeBegin ??= position;
                position += delete;
                changeEnd = position;
            }
            else if (Str(op, "insert") is { } insert)
            {
                changeBegin ??= position;
                result.Append(insert);
                changeEnd = position;
            }
            else
            {
                return null;
            }
        }
        if (changeBegin is not { } begin) return null;
        // What was retained before the first change and after the last is the text itself; between is the replacement.
        var before = begin - start;
        var after = position - changeEnd;
        return (begin, changeEnd, result.ToString(before, result.Length - before - after));
    }

    /// <summary>
    /// A <c>finished</c>: the overall score (null when the text is too short to score), the scores by outcome, and how
    /// many paid suggestions the text has, shown or withheld (<see cref="Withheld"/>).
    /// </summary>
    public static (int? Overall, IReadOnlyDictionary<string, double>? ByOutcome, int PremiumAlerts) Finished(JsonElement finished)
    {
        var general = Int(finished, "generalScore");
        IReadOnlyDictionary<string, double>? byOutcome = null;
        if (finished.TryGetProperty("outcomeScores", out var scores) && scores.ValueKind == JsonValueKind.Object)
            byOutcome = scores.EnumerateObject()
                .Where(p => p.Value.ValueKind == JsonValueKind.Number && p.Name != "GeneralScore")
                .ToDictionary(p => p.Name, p => p.Value.GetDouble());
        return (general is >= 0 and <= 100 ? general : null, byOutcome, Int(finished, "premiumAlertsCount") ?? 0);
    }

    /// <summary>Grammarly's card text is a little HTML (<c>&lt;p&gt;</c>, <c>&lt;b&gt;</c>, <c>&lt;i&gt;</c>); this is its plain text.</summary>
    public static string Plain(string html) =>
        Spaces().Replace(WebUtility.HtmlDecode(Tags().Replace(html, " ")), " ").Trim();

    private static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    internal static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
