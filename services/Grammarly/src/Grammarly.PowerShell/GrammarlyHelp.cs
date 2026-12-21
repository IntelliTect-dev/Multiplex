using Multiplex.PowerShell;

namespace Multiplex.Sites.Grammarly.PowerShell;

/// <summary>The module's MAML help: the commands' own descriptions (from GrammarlyDocs) and these examples.</summary>
public static class GrammarlyHelp
{
    public static string FileName => MamlHelp.FileName(typeof(GrammarlyHelp).Assembly);

    public static readonly IReadOnlyDictionary<string, (string Code, string Remarks)[]> Examples = new Dictionary<string, (string, string)[]>
    {
        ["Get-GrammarlySuggestion"] = [("(Get-GrammarlySuggestion 'Their going to the libary tomorow.').Corrections", "Each correction Grammarly offers a guest, with its id."),
            ("Get-Content ./draft.txt -Raw | Get-GrammarlySuggestion | Select-Object OverallScore, HiddenPremiumCount", "A file's overall score, and how many paid suggestions Grammarly withheld.")],
        ["Repair-GrammarlyText"] = [("(Repair-GrammarlyText 'Their going to the libary tomorow.').Text", "The text with every correction that has a replacement applied."),
            ("$text = Get-Content ./draft.txt -Raw; $ids = (Get-GrammarlySuggestion $text).Corrections | Where-Object Group -eq 'Correctness' | ForEach-Object Id; if ($ids) { (Repair-GrammarlyText $text -Id $ids).Text }",
                "Only the correctness fixes, applied without asking Grammarly again.")],
    };

    public static string Generate() => MamlHelp.Generate(typeof(GrammarlyHelp).Assembly, Examples);
}
