using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Multiplex.Web.Services.LinkedIn;

/// <summary>
/// Reads LinkedIn's server-driven pages (its "flagship-web" app): the page's HTML carries the
/// screen's data as React flight text, inside script strings where every JSON quote is escaped
/// (<c>\"</c>, recorded 2026-11-19) or as plain JSON (seen 2027-01-02). The actions the page's buttons send (<c>proto.sdui.actions.core.ServerRequest</c>,
/// <c>…NavigateToScreen</c>) are JSON objects in that text.
/// </summary>
internal static partial class LinkedInSdui
{
    /// <summary>
    /// The page's data, as one text. LinkedIn sends it in pieces, each in a script of its own and cut anywhere, also in
    /// the middle of a name (seen 2027-01-02). Scripts with the same tag as the first piece are the pieces, because the
    /// page can run another script between two of them; when no other script has that tag, every script is taken.
    /// What people wrote in the page's markup is left out.
    /// </summary>
    public static string ScriptText(string html)
    {
        var scripts = ScriptPattern().Matches(html);
        var tag = scripts.FirstOrDefault(m => m.Groups["text"].ValueSpan.Contains("proto.sdui.", StringComparison.Ordinal))?.Groups["tag"].Value;
        var pieces = scripts.Where(m => m.Groups["tag"].Value == tag).ToList();
        // A line break at either end of a piece is the page's layout: inside the data a line break is escaped.
        return string.Concat((pieces.Count > 1 ? pieces : scripts.AsEnumerable()).Select(m => m.Groups["text"].Value.Trim('\r', '\n')));
    }

    /// <summary>Whether a value is, or holds, a path to another place in the page's data (<c>"$1a:props:value"</c>) in place of the value there.</summary>
    public static bool HasReference(JsonNode? node) => node switch
    {
        JsonObject o => o.Any(p => HasReference(p.Value)),
        JsonArray a => a.Any(HasReference),
        JsonValue v => v.TryGetValue<string>(out var text) && ReferencePattern().IsMatch(text),
        _ => false,
    };

    [GeneratedRegex("""^\$[A-Z]?[0-9a-f]+(?::|$)""")]
    private static partial Regex ReferencePattern();

    [GeneratedRegex("""(?<tag><script\b[^>]*>)(?<text>.*?)</script>""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ScriptPattern();

    /// <summary>Removes one level of string escaping, so the embedded JSON reads as JSON (its own escapes intact).</summary>
    public static string Unescape(string html)
    {
        var sb = new StringBuilder(html.Length);
        for (var i = 0; i < html.Length; i++)
        {
            var c = html[i];
            if (c == '\\' && i + 1 < html.Length && html[i + 1] is '"' or '\\')
            {
                sb.Append(html[i + 1]);
                i++;
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Every complete JSON object in <paramref name="text"/> that starts with
    /// <paramref name="startMarker"/> (which must begin with <c>{</c>), braces inside strings ignored.
    /// </summary>
    public static IEnumerable<string> Objects(string text, string startMarker, int maxLength = 200_000)
    {
        var from = 0;
        while ((from = text.IndexOf(startMarker, from, StringComparison.Ordinal)) >= 0)
        {
            var end = MatchBrace(text, from, maxLength);
            if (end > 0)
            {
                yield return text[from..(end + 1)];
                from = end + 1;
            }
            else
            {
                from += startMarker.Length;
            }
        }
    }

    /// <summary>The index of the <c>}</c> closing the object that opens at <paramref name="start"/>, or -1.</summary>
    public static int MatchBrace(string text, int start, int maxLength = 200_000)
    {
        var depth = 0;
        var inString = false;
        var limit = Math.Min(text.Length, start + maxLength);
        for (var i = start; i < limit; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (c == '\\') i++;
                else if (c == '"') inString = false;
                continue;
            }
            switch (c)
            {
                case '"':
                    inString = true;
                    break;
                case '{':
                    depth++;
                    break;
                case '}':
                    depth--;
                    if (depth == 0) return i;
                    break;
            }
        }
        return -1;
    }
}
