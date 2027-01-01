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
/// <param name="HiddenPremiumCount">Paid suggestions Grammarly found and withheld: none of them is in <paramref name="Corrections"/>.</param>
/// <param name="UnplacedCount">Suggestions Grammarly sent whose position does not fit the text, so they are left out.</param>
/// <param name="Account">The account that checked; null for a guest, or when Grammarly did not say.</param>
public sealed record GrammarlyCheckAnswer(
    string Mode,
    IReadOnlyList<GrammarlyCorrection> Corrections,
    int? OverallScore,
    IReadOnlyDictionary<string, double>? OutcomeScores,
    int HiddenPremiumCount,
    int UnplacedCount = 0,
    GrammarlyAccount? Account = null)
{
    /// <summary>What was left out of <see cref="Corrections"/> and why; null when nothing was.</summary>
    public string? Note
    {
        get
        {
            var parts = new List<string>(2);
            if (HiddenPremiumCount > 0)
            {
                var more = $"Grammarly found {Suggestions(HiddenPremiumCount, "more ")} that it ";
                parts.Add((Mode, Account?.Plan) switch
                {
                    ("guest", _) => more + "shows only to paid Grammarly accounts; this service checks as a guest.",
                    (_, GrammarlyAccount.FreePlan) => more + "withheld, because this Grammarly account has the free plan.",
                    (_, GrammarlyAccount.PaidPlan) => more + "withheld, although this Grammarly account has a paid plan. Grammarly did not say why.",
                    _ => more + "withheld from this Grammarly account. Its plan may not include them.",
                });
            }
            if (UnplacedCount > 0)
                parts.Add($"Grammarly sent {Suggestions(UnplacedCount)} that did not match the text, so this answer leaves out {(UnplacedCount == 1 ? "that one" : "those")}.");
            return parts.Count == 0 ? null : string.Join(" ", parts);
        }
    }

    private static string Suggestions(int count, string more = "") => $"{count} {more}suggestion{(count == 1 ? "" : "s")}";
}

/// <summary>The signed-in account a check ran as, from Grammarly's own account and subscription answers.</summary>
/// <param name="Email">Null when Grammarly did not say.</param>
/// <param name="Plan"><see cref="PaidPlan"/>, <see cref="FreePlan"/>, or null when Grammarly did not say.</param>
public sealed record GrammarlyAccount(string? Email, string? Plan)
{
    public const string PaidPlan = "paid";
    public const string FreePlan = "free";
}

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
