using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Multiplex.Web.Services.LinkedIn;

/// <summary>
/// Describes a LinkedIn page this server could not read, for the server's log: which elements,
/// attributes and code names it has, and how often. It is built from an allow list, because the page
/// holds other people's names and messages and the tokens that act on them: text becomes its length,
/// and a value is kept only when it is one of LinkedIn's own code names.
/// </summary>
internal static partial class LinkedInPageOutline
{
    private const int MarkupLength = 7_000;
    private const int DataBefore = 700;
    private const int DataAfter = 1_500;

    /// <summary>LinkedIn's code names that the reader, or a changed page, ties an invitation to.</summary>
    private static readonly string[] s_markers =
    [
        "invitation_manager_row_", "urn:li:invitation:", "urn:li:fsd_invitation:", "pending-invitation", "wants to connect",
        "addaInvitationAction", "AcceptConfirmationDialog", "inviteeActionType", "InviteeActionType_IGNORE",
        "InviteeActionType_ACCEPT", "invitationUrn", "invitationId", "validationToken",
    ];

    private static readonly string[] s_markupAnchors = ["invitation_manager_row_", "pending-invitation", "wants to connect"];

    private static readonly string[] s_dataAnchors = ["addaInvitationAction", "AcceptConfirmationDialog", "inviteeActionType", "invitationId"];

    /// <param name="html">The page as LinkedIn sent it.</param>
    /// <param name="at">Where in <paramref name="html"/> the row that did not read starts, when there is one.</param>
    /// <param name="id">That row's invitation id: looked up in the page's data, and never written.</param>
    public static string Describe(string html, int? at = null, string? id = null)
    {
        var outline = new StringBuilder();
        outline.Append(CultureInfo.InvariantCulture, $"length {html.Length}");
        foreach (var marker in s_markers) outline.Append(CultureInfo.InvariantCulture, $"; {marker} x{Count(html, marker)}");

        outline.Append("\nnames:");
        foreach (var name in QuotedCodeNamePattern().Matches(html).GroupBy(m => m.Value, StringComparer.Ordinal)
                     .Where(g => g.Key.Contains("nvit", StringComparison.Ordinal)).OrderBy(g => g.Key, StringComparer.Ordinal).Take(40))
        {
            outline.Append(CultureInfo.InvariantCulture, $" {name.Key} x{name.Count()}");
        }

        var start = at ?? First(html, s_markupAnchors);
        if (start >= 0) outline.Append("\nmarkup: ").Append(Markup(html, start));
        // The data as the reader sees it, its pieces joined.
        var data = LinkedInSdui.ScriptText(html);
        foreach (var anchor in s_dataAnchors)
        {
            var found = data.IndexOf(anchor, StringComparison.Ordinal);
            if (found >= 0) outline.Append("\ndata at ").Append(anchor).Append(": ").Append(Data(data, found));
        }
        // The page's own code in front of each piece's string; no text of a person is in it.
        var pieces = LinkedInSdui.Pieces(html);
        outline.Append(CultureInfo.InvariantCulture, $"\n{pieces.Count} pieces, starting");
        foreach (var (code, _) in pieces.Take(3))
            outline.Append(' ').Append(CodeBeforeStringPattern().Match(code).Value);

        if (LinkedInSdui.CodeBeforeData(html) is { } before)
            outline.Append("; first data after ").Append(CodeBeforeStringPattern().Match(before).Value);

        outline.Append("\naction types:");
        foreach (var type in ActionTypePattern().Matches(data).GroupBy(m => m.Groups[1].Value, StringComparer.Ordinal))
            outline.Append(CultureInfo.InvariantCulture, $" {(EnumNamePattern().IsMatch(type.Key) ? type.Key : ReferencePattern().IsMatch(type.Key) ? "(reference)" : "~")} x{type.Count()}");

        var firstData = html.IndexOf("$type", StringComparison.Ordinal);
        if (firstData >= 0)
        {
            var script = html.LastIndexOf("<script", firstData, StringComparison.Ordinal);
            if (script >= 0) outline.Append("\ndata starts: ").Append(Data(html, script, 0, 600));
        }
        if (id is not null) outline.Append(RowData(data, id));
        return outline.ToString();
    }

    /// <summary>
    /// The data at each place that names the row's invitation, and what the references in it point at: the page
    /// writes a value it repeats as <c>"$1a:props:value"</c>, the path to its first copy.
    /// </summary>
    private static string RowData(string html, string id)
    {
        var outline = new StringBuilder();
        var references = new SortedSet<string>(StringComparer.Ordinal);
        var places = 0;
        for (var i = html.IndexOf("invitationId", StringComparison.Ordinal); i >= 0 && places < 8;
             i = html.IndexOf("invitationId", i + 1, StringComparison.Ordinal))
        {
            if (html.IndexOf(id, i, Math.Min(id.Length + 20, html.Length - i), StringComparison.Ordinal) < 0) continue;
            var data = Data(html, i, 500, 900);
            outline.Append(CultureInfo.InvariantCulture, $"\nthis row's data {++places}: ").Append(data);
            foreach (Match reference in ReferencePattern().Matches(data)) references.Add(reference.Groups["chunk"].Value);
        }

        // An action can name its invitation by such a path too, and then the row's id is not near it.
        var actions = 0;
        for (var i = html.IndexOf("addaInvitationAction", StringComparison.Ordinal); i >= 0 && actions < 4;
             i = html.IndexOf("addaInvitationAction", i + 1, StringComparison.Ordinal))
        {
            var data = Data(html, i, 100, 1_000);
            if (!ReferredArgumentPattern().IsMatch(data)) continue;
            outline.Append(CultureInfo.InvariantCulture, $"\naction with a reference {++actions}: ").Append(data);
            foreach (Match reference in ReferencePattern().Matches(data)) references.Add(reference.Groups["chunk"].Value);
        }
        outline.Append(CultureInfo.InvariantCulture, $"\nthis row's id x{Count(html, id)}, {places} shown");
        foreach (var chunk in references.Take(8))
        {
            var start = ChunkStart(html, chunk);
            outline.Append(CultureInfo.InvariantCulture, $"\nchunk {chunk}: ").Append(start < 0 ? "not found" : Data(html, start, 20, 1_500));
        }
        return outline.ToString();
    }

    /// <summary>Where the page defines the chunk, <c>1a:</c> and its value, or -1.</summary>
    private static int ChunkStart(string html, string chunk)
    {
        var definition = chunk + ":";
        for (var i = html.IndexOf(definition, StringComparison.Ordinal); i >= 0; i = html.IndexOf(definition, i + 1, StringComparison.Ordinal))
        {
            var after = i + definition.Length;
            var opens = i == 0 || html[i - 1] is '\n' or '"' or '>' || (i > 1 && html[i - 1] == 'n' && html[i - 2] == '\\');
            if (opens && after < html.Length && html[after] is '[' or '{' or '"' or '\\' or (>= 'A' and <= 'Z')) return i;
        }
        return -1;
    }

    /// <summary>The elements from <paramref name="start"/> on, with text as its length and only code-like attribute values.</summary>
    private static string Markup(string html, int start)
    {
        // Back to the element the anchor is in, so that the cut never starts inside a value.
        var open = html.LastIndexOf('<', Math.Min(start, html.Length - 1));
        var end = Math.Min(html.Length, Math.Max(open, 0) + (MarkupLength * 3));
        var outline = new StringBuilder();
        var from = Math.Max(open, 0);
        while (from < end && outline.Length < MarkupLength)
        {
            var tag = TagPattern().Match(html, from, end - from);
            if (!tag.Success) break;
            if (tag.Index > from) outline.Append(CultureInfo.InvariantCulture, $"[{tag.Index - from}]");
            outline.Append('<').Append(tag.Groups["name"].Value);
            foreach (Match attribute in AttributePattern().Matches(tag.Groups["attributes"].Value))
            {
                var name = attribute.Groups["name"].Value;
                outline.Append(' ').Append(AttributeNamePattern().IsMatch(name) ? name : "~");
                if (AttributeValue(name, attribute.Groups["value"].Value) is { } value) outline.Append('=').Append(value);
            }
            outline.Append('>');
            from = tag.Index + tag.Length;
        }
        return outline.ToString();
    }

    private static string? AttributeValue(string name, string value) => name switch
    {
        "role" or "data-testid" or "data-view-name" or "type" => CodeWordPattern().IsMatch(value) ? value : "~",
        // An id or a name follows the code part, so the value is cut after its last separator.
        "componentkey" => value.Contains("invitation", StringComparison.Ordinal) ? KeyPrefixPattern().Match(value).Value + "~" : "~",
        // "View <name>'s profile", "Ignore an invitation to connect from <name>": the verb only.
        "aria-label" => LabelVerbPattern().Match(value) is { Success: true } verb ? verb.Value + "~" : "~",
        _ => null,
    };

    /// <summary>
    /// The page's embedded data around <paramref name="found"/>: punctuation, property names and code names.
    /// Every other word becomes <c>~</c>, wherever the cut falls, so no value is taken for a name.
    /// </summary>
    private static string Data(string html, int found, int before = DataBefore, int after = DataAfter)
    {
        var from = Math.Max(0, found - before);
        var to = Math.Min(html.Length, found + after);
        // A word cut in half at either end could pass for something else: move both ends to punctuation.
        while (from < found && !IsPunctuation(html[from])) from++;
        while (to > found && to < html.Length && !IsPunctuation(html[to - 1])) to--;

        var outline = new StringBuilder();
        var i = from;
        while (i < to)
        {
            if (html[i] == '"' && ReferenceHerePattern().Match(html, i + 1) is { Success: true } reference
                && reference.Index + reference.Length <= to)
            {
                outline.Append('"').Append(reference.Value);
                i = reference.Index + reference.Length;
                continue;
            }
            if (IsPunctuation(html[i]))
            {
                outline.Append(html[i++]);
                continue;
            }
            var end = i;
            while (end < to && !IsPunctuation(html[end])) end++;
            var word = html[i..end];
            outline.Append(IsCodeName(word) || IsPropertyName(html, i, end) ? word : "~");
            i = end;
        }
        return outline.ToString();
    }

    private static bool IsPunctuation(char c) => c is '{' or '}' or '[' or ']' or '"' or '\\' or ':' or ',';

    private static bool IsCodeName(string word) => CodeNamePattern().Match(word) is { Success: true } m && m.Length == word.Length
                                                   || EnumNamePattern().IsMatch(word) || word is "true" or "false" or "null" or "$";

    /// <summary>
    /// A quoted identifier that opens an object or follows a comma, with a colon after it, its two quotes at the same
    /// level of escaping. A quoted word in what somebody wrote follows a space or another word instead.
    /// </summary>
    private static bool IsPropertyName(string html, int start, int end)
    {
        if (start == 0 || html[start - 1] != '"' || !PropertyNamePattern().IsMatch(html[start..end])) return false;
        var close = end;
        while (close < html.Length && html[close] == '\\') close++;
        if (close + 1 >= html.Length || html[close] != '"' || html[close + 1] != ':') return false;
        var before = start - 2;
        while (before >= 0 && html[before] == '\\') before--;
        return before >= 0 && html[before] is '{' or ',' && start - 2 - before == close - end;
    }

    private static int First(string html, string[] anchors)
    {
        foreach (var anchor in anchors)
        {
            var found = html.IndexOf(anchor, StringComparison.Ordinal);
            if (found >= 0) return found;
        }
        return -1;
    }

    private static int Count(string html, string marker)
    {
        var count = 0;
        for (var i = html.IndexOf(marker, StringComparison.Ordinal); i >= 0; i = html.IndexOf(marker, i + marker.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    [GeneratedRegex("""(?:com\.linkedin|proto)\.[A-Za-z][A-Za-z.]*""")]
    private static partial Regex CodeNamePattern();

    /// <summary>A code name that is a whole quoted value, so not one in the middle of what somebody wrote.</summary>
    [GeneratedRegex("""(?<=")(?:com\.linkedin|proto)\.[A-Za-z][A-Za-z.]*(?=\\*")""")]
    private static partial Regex QuotedCodeNamePattern();

    [GeneratedRegex("""^(?:class|id|href|src|style|type|role|tabindex|title|alt|name|value|componentkey|(?:data|aria)-[a-z-]+)$""")]
    private static partial Regex AttributeNamePattern();

    [GeneratedRegex("""^(?:InviteeActionType|GenericInvitationType|InvitationOrigin|InvitationType)_[A-Z_]+$""")]
    private static partial Regex EnumNamePattern();

    [GeneratedRegex("""[A-Za-z_$.()\[\]=|;,+0-9]{0,80}$""")]
    private static partial Regex CodeBeforeStringPattern();

    [GeneratedRegex("""inviteeActionType\\*":\\*"([^"\\]*)""")]
    private static partial Regex ActionTypePattern();

    /// <summary>A whole value that points at an earlier copy: a chunk's id, then property names and positions.</summary>
    [GeneratedRegex("""(?:(?<=")|^)\$[A-Z]?(?<chunk>[0-9a-f]{1,6})(?::(?:[a-z][A-Za-z]{0,40}|[0-9]{1,4}))*(?=\\*"|$)""")]
    private static partial Regex ReferencePattern();

    /// <summary>A part of an action the reader needs, given as a reference.</summary>
    [GeneratedRegex("""(?:requestedArguments|payload|inviteeActionType|invitationUrn|profileUrn)\\*":\\*"\$[A-Z]?[0-9a-f]""")]
    private static partial Regex ReferredArgumentPattern();

    /// <summary><see cref="ReferencePattern"/>, only where the match starts.</summary>
    [GeneratedRegex("""\G\$[A-Z]?[0-9a-f]{1,6}(?::(?:[a-z][A-Za-z]{0,40}|[0-9]{1,4}))*(?=\\*")""")]
    private static partial Regex ReferenceHerePattern();

    [GeneratedRegex("""^\$?[a-zA-Z][A-Za-z]{0,60}$""")]
    private static partial Regex PropertyNamePattern();

    [GeneratedRegex("""^[a-z][a-z-]{0,60}$""")]
    private static partial Regex CodeWordPattern();

    [GeneratedRegex("""^(?:[a-z]*[_:])*""")]
    private static partial Regex KeyPrefixPattern();

    [GeneratedRegex("""^(?:View|Ignore|Accept|Withdraw|Follow|Message)\b""")]
    private static partial Regex LabelVerbPattern();

    [GeneratedRegex("""<(?<name>/?[a-zA-Z][a-zA-Z0-9-]*)(?<attributes>(?:[^<>"]|"[^"]*")*)>""")]
    private static partial Regex TagPattern();

    [GeneratedRegex("""(?<name>[a-zA-Z][a-zA-Z-]*)="(?<value>[^"]*)""")]
    private static partial Regex AttributePattern();
}
