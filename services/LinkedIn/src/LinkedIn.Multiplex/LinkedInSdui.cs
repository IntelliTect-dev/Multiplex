using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Multiplex.Web.Services.LinkedIn;

/// <summary>
/// Reads LinkedIn's server-driven pages (its "flagship-web" app): the page's HTML carries the
/// screen's data as React flight text, inside strings in the page's scripts. The strings had double
/// quotes on 2026-11-19, so every JSON quote in them was escaped (<c>\"</c>), and other quotes on
/// 2027-01-02, so none was. The actions the page's buttons send (<c>proto.sdui.actions.core.ServerRequest</c>,
/// <c>…Navigate</c>) are JSON objects in that text.
/// </summary>
internal static partial class LinkedInSdui
{
    /// <summary>
    /// The page's data, as one text. LinkedIn sends it in pieces, each in a string in a script of its own and cut
    /// anywhere, also in the middle of a name (seen 2027-01-02). What people wrote in the page's markup is left out.
    /// </summary>
    public static string ScriptText(string html) => string.Concat(Pieces(html).Select(p => p.Text));

    /// <summary>
    /// The scripts that hold the page's data: the code in front of each one's string, and the string's value. They are the
    /// scripts that hand their string to the same variable or function (<c>window.x.push('…')</c>), the one that gets the
    /// most text. Another script between two pieces, or JSON that holds what somebody wrote, is none of them.
    /// </summary>
    public static IReadOnlyList<(string Code, string Text)> Pieces(string html) =>
        ScriptPattern().Matches(html)
            .Select(m => LongestString(m.Groups["text"].Value))
            .Where(p => p.Text.Length > 0 && Receiver(p.Code) is not null)
            .GroupBy(p => Receiver(p.Code), StringComparer.Ordinal)
            .MaxBy(g => g.Sum(p => (long)p.Text.Length))?.ToList() ?? [];

    /// <summary>The code in front of the string of the first script that holds data, also when that code is not one this reader knows.</summary>
    public static string? CodeBeforeData(string html) => ScriptPattern().Matches(html)
        .Where(m => m.Groups["text"].ValueSpan.Contains("proto.sdui.", StringComparison.Ordinal))
        .Select(m => LongestString(m.Groups["text"].Value).Code).FirstOrDefault();

    /// <summary>What the code in front of a string hands it to, or null when that is no assignment or call, as in JSON.</summary>
    private static string? Receiver(string code)
    {
        var statement = code[(code.LastIndexOf(';') + 1)..];
        var receiver = ReceiverPattern().Match(statement);
        if (!receiver.Success) receiver = NearestReceiverPattern().Match(statement);
        return receiver.Success ? receiver.Groups["name"].Value : null;
    }

    /// <summary>The name next to the string, for a statement that starts with something else, such as <c>x&amp;&amp;x.push(</c> or a comment.</summary>
    [GeneratedRegex("""(?<![\w$.])(?<name>[A-Za-z_$][\w$.]*?)(?:\??\.push)?\s*(?:\+?=|\()[^"'`{}:()=]*$""")]
    private static partial Regex NearestReceiverPattern();

    /// <summary>The last statement before a string, up to the string: an assignment or a call, never JSON.</summary>
    [GeneratedRegex("""^\s*(?:(?:var|let|const)\s+|\()?(?<name>[A-Za-z_$][\w$.]*?)(?:\.push)?\s*(?:\+?=|\()[^"'`{}:]*$""")]
    private static partial Regex ReceiverPattern();

    /// <summary>The longest string literal in a script, decoded, with the code in front of it.</summary>
    private static (string Code, string Text) LongestString(string script)
    {
        var (longest, end) = (0, -1);
        // A quote that nothing closes, such as an apostrophe in a comment: later ones of its kind are not tried again.
        var unclosed = "";
        for (var i = 0; i < script.Length; i++)
        {
            if (script[i] is not ('"' or '\'' or '`') || unclosed.Contains(script[i])) continue;
            var close = i + 1;
            while (close < script.Length && script[close] != script[i]) close += script[close] == '\\' ? 2 : 1;
            if (close >= script.Length)
            {
                unclosed += script[i];
                continue;
            }
            if (close - i > end - longest) (longest, end) = (i, close);
            i = close;
        }
        return end < 0 ? (script, "") : (script[..longest], Unescape(script.AsSpan(longest + 1, end - longest - 1)));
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

    [GeneratedRegex("""<script\b[^>]*>(?<text>.*?)</script>""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ScriptPattern();

    /// <summary>The value of a JavaScript string literal, so the embedded JSON reads as JSON (its own escapes intact).</summary>
    private static string Unescape(ReadOnlySpan<char> literal)
    {
        var sb = new StringBuilder(literal.Length);
        for (var i = 0; i < literal.Length; i++)
        {
            if (literal[i] != '\\' || i + 1 >= literal.Length)
            {
                sb.Append(literal[i]);
                continue;
            }
            var c = literal[++i];
            if (c == '\n') continue;
            if (c == 'u' && literal[(i + 1)..].StartsWith("{") && literal[i..].IndexOf('}') is > 2 and < 9 and var close
                && int.TryParse(literal.Slice(i + 2, close - 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var point)
                && Rune.IsValid(point))
            {
                sb.Append(new Rune(point));
                i += close;
                continue;
            }
            var digits = c switch { 'u' => 4, 'x' => 2, _ => 0 };
            if (digits > 0 && i + digits < literal.Length
                && ushort.TryParse(literal.Slice(i + 1, digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code))
            {
                sb.Append((char)code);
                i += digits;
                continue;
            }
            sb.Append(c switch { 'n' => '\n', 'r' => '\r', 't' => '\t', 'b' => '\b', 'f' => '\f', 'v' => '\v', '0' => '\0', _ => c });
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
