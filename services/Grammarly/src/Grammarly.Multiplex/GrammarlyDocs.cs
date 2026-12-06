namespace Multiplex.Web.Services.Grammarly;

/// <summary>
/// Every description an AI reads for the Grammarly services (the guest one and Grammarly Pro): the MCP tools and
/// their parameters, and the <see cref="GrammarlyClient"/> methods behind them (#305, #312). Grammarly has no
/// separate client library, so this class lives in its Multiplex project. Edit the text here, never at the tool.
/// </summary>
public static class GrammarlyDocs
{
    private const string CorrectionFields =
        "each with an id, begin and end (character positions in the text), original, replacement and any " +
        "alternatives (each with its own id), title, a plain-text explanation, category, group, outcome (Correctness, " +
        "Clarity and so on) and whether it is a whole-sentence rewrite";

    private const string Limits =
        "At most 20,000 characters per call; empty text is refused. An empty corrections list means Grammarly found " +
        "nothing to change. ";

    private const string ReadOnly =
        "Grammarly checks it as American English. The text is sent to Grammarly to be checked; this tool does not " +
        "change it: use the apply tool for that. ";

    private const string ApplyRules =
        "When two corrections overlap, the first one listed is applied and the other skipped. A correction whose " +
        "text has changed since the check is skipped: check the new text again. ";

    private const string ApplyIds =
        "Applying by ids needs no second check and sends nothing to Grammarly: each id carries its own edit. ";

    // ── Guest service (/grammarly/mcp) ──────────────────────────────────────

    public const string Check =
        "Checks text with Grammarly as a guest (no Grammarly account, Grammarly's free suggestions only) and returns " +
        "its corrections: " + CorrectionFields + ". Also overallScore (out of 100, null for a very short text) and " +
        "hiddenPremiumCount: suggestions Grammarly shows only to paid accounts. " + Limits + ReadOnly +
        "Pass ids to grammarly_apply to apply chosen corrections, or call grammarly_apply with all=true to apply " +
        "every one. If Grammarly refuses this service, checks pause for a while and the tool says until when. " +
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
        "plan includes, and returns its corrections: " + CorrectionFields + ", and whether it is a paid suggestion. " +
        "Also overallScore (out of 100, null for a very short text) and hiddenPremiumCount: suggestions the " +
        "account's plan does not include. " + Limits + ReadOnly +
        "Pass ids to grammarly_pro_apply to apply chosen corrections, or call it with all=true to apply every one. " +
        "If Grammarly no longer accepts the sign-in, the tool says to sign in again; it never checks as a guest.";

    public const string ProApply =
        "Applies Grammarly corrections to text and returns the corrected text, what was applied and what was " +
        "skipped, each skip with its reason. Either pass ids from grammarly_pro_check for the same text (an " +
        "alternative's id applies that alternative instead), or all=true to check the text as the signed-in " +
        "account and apply every correction that has a replacement. " + ApplyIds + ApplyRules +
        "It returns the corrected text for the person to use; it edits no file or document.";

    // ── Parameters (both services) ──────────────────────────────────────────

    public const string Text = "The text to check, as plain text. 1 to 20,000 characters.";

    public const string AppliedText =
        "The same text that was checked, character for character: the ids' positions refer to it.";

    public const string Ids =
        "Correction or alternative ids from grammarly_check (or grammarly_pro_check), in order of preference: an " +
        "earlier id wins an overlap. At most 2,000. Leave out with all=true.";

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
}
