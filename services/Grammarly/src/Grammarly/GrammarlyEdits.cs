using System.Buffers.Text;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Multiplex.Web.Services.Grammarly;

/// <summary>
/// A correction's id carries its own edit (where, what to put there, and a fingerprint of what was there), so applying
/// it needs no second check and no memory on the server: the server keeps no state between calls. Applying refuses an
/// id whose span no longer holds the text Grammarly checked.
/// </summary>
public static class GrammarlyEdits
{
    private const string Prefix = "g1.";

    /// <summary>The guest connector's check tool, named in a skip reason that asks for a fresh check.</summary>
    public const string GuestCheckTool = "grammarly_check";

    /// <summary>The Grammarly Pro connector's check tool (#326): that connector has no <see cref="GuestCheckTool"/>.</summary>
    public const string ProCheckTool = "grammarly_pro_check";

    /// <summary>The PowerShell module's check command (#473), named in skip reasons a module user reads.</summary>
    public const string ModuleCheckCommand = "Get-GrammarlySuggestion";

    /// <summary>One edit: replace <see cref="Begin"/>..<see cref="End"/> with <see cref="Replacement"/>.</summary>
    public sealed record Edit(string Id, int Begin, int End, string Replacement, string Fingerprint);

    public static string MakeId(int begin, int end, string original, string replacement)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new object[] { begin, end, replacement, Fingerprint(original) });
        return Prefix + Base64Url.EncodeToString(json);
    }

    public static bool TryRead(string id, out Edit edit)
    {
        edit = null!;
        if (string.IsNullOrEmpty(id) || !id.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        try
        {
            var bytes = Base64Url.DecodeFromChars(id.AsSpan(Prefix.Length));
            using var doc = JsonDocument.Parse(bytes);
            var a = doc.RootElement;
            if (a.ValueKind != JsonValueKind.Array || a.GetArrayLength() != 4) return false;
            var (begin, end) = (a[0].GetInt32(), a[1].GetInt32());
            var replacement = a[2].GetString();
            var fingerprint = a[3].GetString();
            if (begin < 0 || end < begin || replacement is null || fingerprint is null) return false;
            edit = new Edit(id, begin, end, replacement, fingerprint);
            return true;
        }
        catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Applies the edits in <paramref name="ids"/> to <paramref name="text"/>. When two overlap, the one listed first
    /// wins and the other is skipped with the reason. Edits are applied from the end of the text backwards, so each
    /// one's positions still hold when its turn comes. A skip reason that asks for a fresh check names
    /// <paramref name="checkTool"/>, the check tool of the connector that called.
    /// </summary>
    [Description(GrammarlyDocs.ApplyByIds)]
    public static GrammarlyApplyAnswer Apply(string text, IEnumerable<string> ids, string checkTool = GuestCheckTool)
    {
        var skipped = new List<GrammarlySkipped>();
        var chosen = new List<(Edit Edit, string Original)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            if (!seen.Add(id)) continue;
            if (!TryRead(id, out var edit))
            {
                skipped.Add(new GrammarlySkipped(id, null, null, $"This is not a correction id from {checkTool}."));
                continue;
            }
            if (edit.End > text.Length || Fingerprint(text[edit.Begin..edit.End]) != edit.Fingerprint)
            {
                skipped.Add(new GrammarlySkipped(id, edit.Begin, edit.End,
                    $"The text at characters {edit.Begin}-{edit.End} is not what Grammarly checked; check the text again with {checkTool}."));
                continue;
            }
            var clash = chosen.FirstOrDefault(c => Overlap(c.Edit, edit));
            if (clash.Edit is not null)
            {
                skipped.Add(new GrammarlySkipped(id, edit.Begin, edit.End,
                    $"It overlaps the correction at characters {clash.Edit.Begin}-{clash.Edit.End}, which was applied instead; check again to see what is left."));
                continue;
            }
            chosen.Add((edit, text[edit.Begin..edit.End]));
        }

        var result = new StringBuilder(text);
        foreach (var (edit, _) in chosen.OrderByDescending(c => c.Edit.Begin).ThenByDescending(c => c.Edit.End))
            result.Remove(edit.Begin, edit.End - edit.Begin).Insert(edit.Begin, edit.Replacement);

        var applied = chosen.OrderBy(c => c.Edit.Begin)
            .Select(c => new GrammarlyApplied(c.Edit.Id, c.Edit.Begin, c.Edit.End, c.Original, c.Edit.Replacement)).ToList();
        return new GrammarlyApplyAnswer(result.ToString(), applied, skipped);
    }

    /// <summary>
    /// Two edits clash when their spans share a character, or when both insert at the same place (their order would be
    /// a guess). An insertion at the edge of another edit's span does not clash.
    /// </summary>
    private static bool Overlap(Edit a, Edit b) =>
        (a.Begin < b.End && b.Begin < a.End) || (a.Begin == a.End && b.Begin == b.End && a.Begin == b.Begin);

    private static string Fingerprint(string original) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(original)))[..16];
}
