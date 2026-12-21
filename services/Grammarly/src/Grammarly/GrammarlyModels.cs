using System.Text.Json;

namespace Multiplex.Web.Services.Grammarly;

/// <summary>Another replacement Grammarly offers for the same span; its own id applies it instead.</summary>
public sealed record GrammarlyAlternative(string Id, string Replacement);

/// <summary>
/// One suggestion. <see cref="Begin"/> and <see cref="End"/> are character positions in the checked text (UTF-16, as
/// .NET and JavaScript count). <see cref="Id"/> applies <see cref="Replacement"/> with <c>grammarly_apply</c>; it is
/// null when Grammarly offers no replacement (a hint to rephrase, say).
/// </summary>
public sealed record GrammarlyCorrection(
    string? Id,
    int Begin,
    int End,
    string Original,
    string? Replacement,
    IReadOnlyList<GrammarlyAlternative> Alternatives,
    bool FullSentenceRewrite,
    string Title,
    string Explanation,
    string Category,
    string Group,
    string? Outcome,
    bool Premium);

/// <summary>What one check found.</summary>
/// <param name="Mode"><c>guest</c>: checked without a Grammarly account, with the free suggestions.</param>
/// <param name="OverallScore">Grammarly's overall score out of 100; null when the text is too short to score.</param>
/// <param name="OutcomeScores">Scores by outcome (Correctness, Clarity and so on) from 0 to 1, when Grammarly gives them.</param>
/// <param name="HiddenPremiumCount">Suggestions Grammarly found but shows only to paid accounts.</param>
public sealed record GrammarlyCheckAnswer(
    string Mode,
    IReadOnlyList<GrammarlyCorrection> Corrections,
    int? OverallScore,
    IReadOnlyDictionary<string, double>? OutcomeScores,
    int HiddenPremiumCount,
    string? Note);

public sealed record GrammarlyApplied(string Id, int Begin, int End, string Original, string Replacement);

/// <summary>A correction not applied, and why. <see cref="Id"/> is null for a suggestion with no replacement.</summary>
public sealed record GrammarlySkipped(string? Id, int? Begin, int? End, string Reason);

/// <summary>The text with the corrections applied, and what was and was not applied.</summary>
public sealed record GrammarlyApplyAnswer(string Text, IReadOnlyList<GrammarlyApplied> Applied, IReadOnlyList<GrammarlySkipped> Skipped);

public static class GrammarlyJson
{
    /// <summary>How answers are written: camelCase names, nulls kept so a missing value is visible.</summary>
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
