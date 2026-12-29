using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Multiplex.Sites.Google.Web;

namespace Multiplex.Agents.Gemini;

/// <summary>
/// Reads Google's account-link notice (<c>myaccount.google.com/.../accountlinking/usage/notice</c>). Each text on it is
/// followed by a hidden <c>__msgId__</c> field that names it; on agreement Google's page sends back the names of the texts
/// that were on view, so the reader keeps each text with its name.
/// </summary>
internal static partial class GeminiNoticePage
{
    private const string TextName = "input[name=__msgId__]";
    private const string Folded = "[data-initially-hidden=true]";

    /// <summary>The label of the button the person presses on Google's page; a page without it is not the notice.</summary>
    public const string Agree = "Agree and continue";

    public static GeminiNotice Read(string html, string sessionKey)
    {
        var tokens = PageTokens.Read(html);
        var consent = ConsentToken().Match(html);
        var link = LinkToken().Match(html);
        var page = new HtmlParser().ParseDocument(html);
        var blocks = new List<GeminiNoticeBlock>();
        var agrees = false;
        // A text with links in it has several names, all in the one element.
        foreach (var holder in page.QuerySelectorAll(TextName).Select(n => n.ParentElement!).Distinct())
        {
            var runs = RunsOf(holder);
            if (runs.Count == 0 || holder.Closest(Folded) is not null) continue;
            if (holder.QuerySelector("button") is not null)
            {
                // The buttons under the notice, not a text of it.
                agrees |= holder.QuerySelectorAll("button").Any(b => Clean(b.TextContent) == Agree);
                continue;
            }
            if (holder.Closest("h1") is not null) blocks.Add(new(GeminiNoticeBlockKind.Title, runs, []));
            else if (holder.Closest("h2") is not null) blocks.Add(new(GeminiNoticeBlockKind.Heading, runs, []));
            else if (holder.Closest("h3") is not null)
                blocks.Add(new(GeminiNoticeBlockKind.Permission, runs,
                    [.. (holder.Closest("section")?.QuerySelectorAll($"{Folded} {TextName}") ?? Enumerable.Empty<IElement>())
                        .Select(t => Clean(t.ParentElement!.TextContent)).Where(t => t.Length > 0)]));
            else blocks.Add(new(GeminiNoticeBlockKind.Paragraph, runs, []));
        }
        var permissions = blocks.Where(b => b.Kind == GeminiNoticeBlockKind.Permission).Select(b => string.Concat(b.Text.Select(r => r.Text)).Trim()).ToList();
        var app = AppName().Match(html);
        if (!agrees || permissions.Count == 0 || !consent.Success || !link.Success || !app.Success || tokens.At is null)
            throw new GeminiException(GeminiFailure.Changed, "Google's notice about the link was not the page Multiplex knows.");
        var shown = page.QuerySelectorAll(TextName).Where(n => n.Closest(Folded) is null)
            .Select(n => n.GetAttribute("value") ?? "").Where(v => v.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        return new GeminiNotice(blocks, sessionKey, link.Groups[1].Value, Unescaped(app), Unescaped(consent), shown, permissions,
            tokens.At, tokens.FSid, tokens.Bl);
    }

    /// <summary>The text of <paramref name="holder"/> in order, with its links; only https links stay links.</summary>
    private static List<GeminiNoticeRun> RunsOf(IElement holder)
    {
        var runs = new List<GeminiNoticeRun>();
        foreach (var node in holder.ChildNodes)
        {
            var text = Spaces().Replace(node.TextContent, " ");
            if (text.Length == 0) continue;
            var link = node is IElement e ? (e.LocalName == "a" ? e : e.QuerySelector("a")) : null;
            runs.Add(new(text, link?.GetAttribute("href") is { } href && Uri.TryCreate(href, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps
                ? url.AbsoluteUri : null));
        }
        return runs.All(r => string.IsNullOrWhiteSpace(r.Text)) ? [] : runs;
    }

    private static string Clean(string text) => Spaces().Replace(text, " ").Trim();

    /// <summary>A script's string literal, with its escapes (such as \u003d) read.</summary>
    private static string Unescaped(Match literal)
    {
        try
        {
            return JsonSerializer.Deserialize<string>(literal.Groups[1].Value)!;
        }
        catch (JsonException)
        {
            throw new GeminiException(GeminiFailure.Changed, "Google's notice about the link was not the page Multiplex knows.");
        }
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"""thykhd""\s*:\s*(""(?:[^""\\]|\\.){8,1000}"")")]
    private static partial Regex ConsentToken();

    // The last value of the page's own data: the token FinishOAuth takes.
    [GeneratedRegex(@",""([A-Za-z0-9_-]{100,4000})""\]\],\s*sideChannel:")]
    private static partial Regex LinkToken();

    [GeneratedRegex(@"\],\[(""\[Custom\] (?:[^""\\]|\\.){1,200}""),")]
    private static partial Regex AppName();
}
