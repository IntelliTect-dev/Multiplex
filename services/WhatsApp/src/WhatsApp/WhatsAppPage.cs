using System.Text.Json;
using PuppeteerSharp;

namespace Multiplex.Sites.WhatsApp;

/// <summary>Asks WhatsApp Web's signed-in page one question and gives its answer as JSON; tests answer it themselves.</summary>
public interface IWhatsAppPage
{
    /// <exception cref="PuppeteerException">The browser or its page is gone.</exception>
    Task<JsonElement> AskAsync(string operation, object arguments, CancellationToken ct);
}

/// <summary>
/// WhatsApp Web in a real browser page. What it knows of the site is in <c>WhatsAppPage.js</c>, which reads the message
/// store and the search index the page already keeps: it opens no chat, so it marks nothing read.
/// </summary>
public sealed class WhatsAppPage(IPage page) : IWhatsAppPage
{
    public const string Origin = "https://web.whatsapp.com";

    /// <summary>A desktop window, the size the page is made for.</summary>
    public static ViewPortOptions Viewport => new() { Width = 1366, Height = 900 };

    /// <summary>The longest any one question may take; a send waits half a minute for WhatsApp's confirmation.</summary>
    private static readonly TimeSpan s_longest = TimeSpan.FromMinutes(2);

    private static readonly Lazy<string> s_script = new(() =>
    {
        using var stream = typeof(WhatsAppPage).Assembly.GetManifestResourceStream("WhatsAppPage.js")!;
        using var reader = new StreamReader(stream);
        var text = reader.ReadToEnd();
        // The comments at the top would hide from PuppeteerSharp that this is a function.
        return text[text.IndexOf("async (operation", StringComparison.Ordinal)..].Trim();
    });

    public static bool IsWhatsApp(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.GetLeftPart(UriPartial.Authority) == Origin;

    public async Task<JsonElement> AskAsync(string operation, object arguments, CancellationToken ct)
    {
        if (!IsWhatsApp(page.Url)) throw new SiteUnavailableException("The browser is not on WhatsApp Web.");
        return await page.EvaluateFunctionAsync<JsonElement>(s_script.Value, operation, arguments).WaitAsync(s_longest, ct).ConfigureAwait(false);
    }
}
