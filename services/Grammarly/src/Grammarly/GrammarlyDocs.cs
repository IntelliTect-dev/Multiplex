namespace Multiplex.Web.Services.Grammarly;

/// <summary>
/// Every description an AI reads for the Grammarly services (the guest one and Grammarly Pro): the MCP tools and
/// their parameters, and the <see cref="GrammarlyClient"/> methods behind them (#305, #312). Grammarly.Multiplex and
/// the Grammarly PowerShell module both read it from this client library. Edit the text here, never at the tool or the cmdlet.
/// </summary>
public static class GrammarlyDocs
{
    private const string CorrectionFields =
        "each with an id (null when Grammarly offers no replacement, so it cannot be applied), begin and end " +
        "(character positions in the text), original, replacement and any alternatives (each with its own id), title, " +
        "a plain-text explanation, category, group, outcome (Correctness, Clarity and so on; may be null), whether " +
        "it is a whole-sentence rewrite and whether it is a paid suggestion";

    private const string Scores =
        ". Also mode ('guest' or 'account'), overallScore (out of 100, null for a very short text), outcomeScores " +
        "(0 to 1 for each outcome), note (what was left out and why, null when nothing was), unplacedCount " +
        "(suggestions left out because their position did not match the text), account (email and plan, 'paid' or " +
        "'free'; null for a guest or when Grammarly did not say) and hiddenPremiumCount: ";

    private const string Limits =
        "At most 20,000 characters per call; empty or blank text is refused. An empty corrections list means " +
        "Grammarly has no suggestion to show this account; hiddenPremiumCount and unplacedCount say how many more it " +
        "found that are not listed. ";

    private const string ReadOnly =
        "Grammarly checks it as American English. The text is sent to Grammarly to be checked; this tool does not " +
        "change it: use the apply tool for that. ";

    private const string Paused =
        "If Grammarly refuses this service, checks pause for a while and the tool says until when. ";

    private const string ApplyRules =
        "When two corrections overlap, the first one listed is applied and the other skipped. A correction whose " +
        "text has changed since the check is skipped: check the new text again. ";

    private const string ApplyIds =
        "Applying by ids needs no second check and sends nothing to Grammarly: each id carries its own edit. ";

    private const string IdRules =
        ", in order of preference: an earlier id wins an overlap. At most 2,000. Leave out with all=true.";

    // ── Guest service (/grammarly/mcp) ──────────────────────────────────────

    public const string Check =
        "Checks text with Grammarly as a guest (no Grammarly account, Grammarly's free suggestions only) and returns " +
        "its corrections: " + CorrectionFields + Scores + "suggestions Grammarly shows only to paid accounts. " +
        Limits + ReadOnly +
        "Pass ids to grammarly_apply to apply chosen corrections, or call grammarly_apply with all=true to apply " +
        "every one. " + Paused +
        "With a paid Grammarly account, the Grammarly Pro connector checks as that account, with its full-sentence " +
        "and other Pro suggestions.";

    public const string Apply =
        "Applies Grammarly corrections to text and returns the corrected text, what was applied and what was " +
        "skipped, each skip with its reason. Either pass ids from grammarly_check for the same text (an " +
        "alternative's id applies that alternative instead), or all=true to check the text as a guest and apply " +
        "every correction that has a replacement. " + ApplyIds + ApplyRules +
        "It returns the corrected text for the person to use; it edits no file or document.";

    // ── Grammarly Pro (/grammarly-pro/mcp) ──────────────────────────────────

    public const string ProCheck =
        "Checks text with Grammarly as the person's own signed-in Grammarly account, with every suggestion their " +
        "plan includes, and returns its corrections: " + CorrectionFields + Scores +
        "paid suggestions Grammarly withheld from this account; those it returned are not counted. " + Limits + ReadOnly +
        "Pass ids to grammarly_pro_apply to apply chosen corrections, or call it with all=true to apply every one. " +
        Paused + "If Grammarly refuses the session, it is renewed once; if that fails, the tool says to sign in " +
        "again or to try again later. It never checks as a guest.";

    public const string ProApply =
        "Applies Grammarly corrections to text and returns the corrected text, what was applied and what was " +
        "skipped, each skip with its reason. Either pass ids from grammarly_pro_check for the same text (an " +
        "alternative's id applies that alternative instead), or all=true to check the text as the signed-in " +
        "account and apply every correction that has a replacement. " + ApplyIds + ApplyRules +
        "It returns the corrected text for the person to use; it edits no file or document.";

    // ── Parameters ──────────────────────────────────────────────────────────

    public const string Text = "The text to check, as plain text. 1 to 20,000 characters, not blank.";

    public const string AppliedText =
        "The same text that was checked, character for character (1 to 20,000 characters): the ids' positions " +
        "refer to it.";

    public const string Ids = "Correction or alternative ids from grammarly_check" + IdRules;

    public const string ProIds = "Correction or alternative ids from grammarly_pro_check" + IdRules;

    public const string All =
        "true to check the text now and apply every correction that has a replacement; then leave ids out. " +
        "Default false.";

    // ── Client methods with no tool of their own ────────────────────────────

    public const string CheckSignedIn =
        "Checks text as a signed-in Grammarly account, renewing a session Grammarly refuses once before failing.";

    public const string ApplyAll =
        "Checks text as a guest and applies every correction that has a replacement.";

    public const string ApplyByIds =
        "Applies the corrections named by ids from an earlier check to the same text, without asking Grammarly again. " +
        ApplyRules;

    public const string ApplyAllChecked =
        "Applies every correction with a replacement from a check already running for the same text.";

    // ── PowerShell commands (#473) ──────────────────────────────────────────

    public const string GetSuggestionCommand =
        "Checks text with Grammarly as a guest (no Grammarly account, Grammarly's free suggestions only) and writes " +
        "one answer per text: its corrections, " + CorrectionFields + Scores + "suggestions Grammarly shows only to " +
        "paid accounts. " + Limits + "Grammarly checks it as American " +
        "English. The text is sent to Grammarly to be checked; this command does not change it: use " +
        "Repair-GrammarlyText for that. " +
        "If Grammarly refuses this module, checks pause for a while and the error says until when.";

    public const string RepairTextCommand =
        "Applies Grammarly corrections to text and writes the corrected text, what was applied and what was skipped, " +
        "each skip with its reason. With -Id, applies those corrections from Get-GrammarlySuggestion for the same " +
        "text and sends nothing to Grammarly: each id carries its own edit. Without -Id, checks the text as a guest " +
        "and applies every correction that has a replacement. " + ApplyRules + "It edits no file or document.";

    public const string TextCommand =
        "The text to check, as plain text. 1 to 20,000 characters, not blank. Text can be piped in.";

    public const string IdsCommand =
        "Correction or alternative ids from Get-GrammarlySuggestion, in order of preference: an earlier id wins an " +
        "overlap. At most 2,000. Leave out to check the text and apply every correction.";
}
