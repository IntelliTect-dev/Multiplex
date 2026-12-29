using System.Text.RegularExpressions;

namespace Multiplex.Sites.Google.Web;

/// <summary>The tokens a Google web app's page carries in <c>WIZ_global_data</c>, which its batchexecute calls need.</summary>
/// <param name="At"><c>SNlM0e</c>: the <c>at</c> form field (the anti-forgery token). Null on a signed-out page.</param>
/// <param name="FSid"><c>FdrFJe</c>: the <c>f.sid</c> query value.</param>
/// <param name="Bl"><c>cfb2h</c>: the <c>bl</c> query value (the front end's build label).</param>
public sealed partial record PageTokens(string? At, string? FSid, string? Bl)
{
    /// <summary>Reads the tokens from a page's HTML. A token that is not there reads as null.</summary>
    public static PageTokens Read(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        return new PageTokens(Value(AtPattern(), html), Value(FSidPattern(), html), Value(BlPattern(), html));
    }

    private static string? Value(Regex pattern, string html) => pattern.Match(html) is { Success: true } m ? m.Groups[1].Value : null;

    [GeneratedRegex(@"""SNlM0e""\s*:\s*""([^""\\]{8,200})""")]
    private static partial Regex AtPattern();

    [GeneratedRegex(@"""FdrFJe""\s*:\s*""(-?\d{1,30})""")]
    private static partial Regex FSidPattern();

    [GeneratedRegex(@"""cfb2h""\s*:\s*""([A-Za-z0-9_.\-]{4,120})""")]
    private static partial Regex BlPattern();
}
