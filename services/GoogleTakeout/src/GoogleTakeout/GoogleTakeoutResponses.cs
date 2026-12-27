using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Multiplex.Sites.Google.Web;

namespace Multiplex.Sites.GoogleTakeout;

/// <summary>What Takeout's page holds: who is signed in, the token its calls need, and the products.</summary>
/// <param name="ListId">Names this page's product list in a call for the products' choices.</param>
internal sealed record GoogleTakeoutPage(string? Email, PageTokens Tokens, string? ListId, IReadOnlyList<TakeoutProduct> Products);

/// <summary>
/// Reads Google Takeout's answers. They are JSON arrays with no field names, so every position a result depends on is
/// checked: an answer in another shape is a <see cref="SiteLayoutChangedException"/>, never a wrong export.
/// </summary>
internal static partial class GoogleTakeoutResponses
{
    public const string Site = "Google Takeout";

    /// <summary>The destination code of a download link by email, the only one seen in an export.</summary>
    private const int LinkByEmail = 5;

    public static GoogleTakeoutPage ParsePage(string html)
    {
        var (listId, products) = Products(html);
        return new GoogleTakeoutPage(AccountEmail(html), PageTokens.Read(html), listId, products);
    }

    /// <summary>The signed-in account's email in a page's <c>WIZ_global_data</c>, or null when it names none.</summary>
    public static string? AccountEmail(string html) =>
        EmailPattern().Match(html) is { Success: true } m ? GoogleSignIn.AccountId(m.Groups[1].Value) : null;

    /// <summary>
    /// The product list among the page's <c>AF_initDataCallback</c> blocks. It is found by its shape, because Google
    /// numbers the blocks by their order in the page. The list id is null when no block holds it.
    /// </summary>
    private static (string? ListId, IReadOnlyList<TakeoutProduct> Products) Products(string html)
    {
        const string call = "AF_initDataCallback(";
        for (var at = html.IndexOf(call, StringComparison.Ordinal); at >= 0; at = html.IndexOf(call, at + call.Length, StringComparison.Ordinal))
        {
            var end = html.IndexOf("</script>", at, StringComparison.Ordinal);
            var block = end < 0 ? html.AsSpan(at) : html.AsSpan(at, end - at);
            var data = block.IndexOf("data:", StringComparison.Ordinal);
            if (data < 0) continue;
            using var document = FirstValue(block[(data + "data:".Length)..]);
            if (document?.RootElement.At(0) is not { ValueKind: JsonValueKind.Array } list || list.Raw(2, 0, 0) is not { } listId) continue;
            var products = list.Items(0).Where(p => p.Raw(0) is { Length: > 0 } && p.Str(1) is { Length: > 0 })
                // Position 10 marks the few products the page leaves unticked.
                .Select(p => new TakeoutProduct(p.Raw(0)!, p.Str(1)!, !Flag(p, 10))).ToList();
            if (products.Count > 0) return (listId, products);
        }
        return (null, []);
    }

    /// <summary>The JSON value at the start of <paramref name="text"/>, which script follows; null when there is none.</summary>
    private static JsonDocument? FirstValue(ReadOnlySpan<char> text)
    {
        var bytes = new byte[Encoding.UTF8.GetByteCount(text)];
        Encoding.UTF8.GetBytes(text, bytes);
        var reader = new Utf8JsonReader(bytes);
        try
        {
            return JsonDocument.TryParseValue(ref reader, out var document) ? document : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// <c>["ac.t.lcr", [[listId, productId, [[choiceId, name], ...]], ...], done]</c>: one part of the choices. Google
    /// prepares them while the page asks again.
    /// </summary>
    public static (IReadOnlyList<(string ProductId, IReadOnlyList<TakeoutChoice> Choices)> Found, bool Done) ParseChoices(JsonElement root)
    {
        if (root.Raw(0) != "ac.t.lcr" || root.At(2) is not { ValueKind: JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number }) throw Changed("a product's choices");
        return ([.. root.Items(1).Where(p => p.Raw(1) is not null).Select(p => (p.Raw(1)!, (IReadOnlyList<TakeoutChoice>)
                [.. p.Items(2).Where(c => c.Raw(0) is { Length: > 0 }).Select(c => new TakeoutChoice(c.Raw(0)!, c.Raw(1) ?? c.Raw(0)!))]))],
            Flag(root, 2));
    }

    /// <summary><c>[[[null, export], ...], null, [schedule, ...] or null, accountId, ...]</c>.</summary>
    public static TakeoutHistory ParseHistory(JsonElement root, DateTimeOffset now)
    {
        // An account that never exported anything has no list; the account id is always there.
        if (root.ValueKind != JsonValueKind.Array || root.At(3) is null) throw Changed("the list of exports");
        return new TakeoutHistory(
            [.. root.Items(0).Select(e => e.At(1) is { } export ? Export(export, now) : throw Changed("an export in the list")).OrderByDescending(e => e.Created)],
            [.. root.Items(2).Select(s => new TakeoutSchedule(s.Raw(0) ?? throw Changed("a scheduled export"), s.Str(4)))]);
    }

    /// <summary><c>[export]</c>, or null when the account has no such export.</summary>
    public static TakeoutExport? ParseExport(JsonElement root, DateTimeOffset now) =>
        root.ValueKind != JsonValueKind.Array ? throw Changed("the export") : root.At(0) is { } export ? Export(export, now) : null;

    /// <summary><c>["ac.t.ctr", 2]</c> is the only answer seen, for an export that was then canceled.</summary>
    public static void RequireCancelAnswer(JsonElement root)
    {
        if (root.Raw(0) != "ac.t.ctr") throw Changed("the answer to a cancellation");
    }

    internal static TakeoutExport Export(JsonElement e, DateTimeOffset now)
    {
        if (e.Raw(0) != "ac.t.ta" || e.Raw(1) is not { Length: > 0 } id) throw Changed("an export");
        var (finished, expires) = (Time(e, 23), Time(e, 24));
        var progress = e.Int(9);
        // The history lists the report apart from the data files; the export's own answer lists them together.
        List<TakeoutFile> files = [.. e.Items(8).Select(File)];
        if (e.At(27) is { ValueKind: JsonValueKind.Array } report && report.Raw(0) is not null && files.All(f => !f.IsReport)) files.Add(File(report));

        // A canceled export also says 100 percent, so that comes first.
        var status = Flag(e, 21) ? TakeoutExportStatus.Canceled
            : Flag(e, 29) || finished is null ? TakeoutExportStatus.InProgress
            : expires <= now ? TakeoutExportStatus.Expired
            : files.Any(f => !f.IsReport) ? TakeoutExportStatus.Ready
            : TakeoutExportStatus.Unknown;
        return new TakeoutExport(id, status, status == TakeoutExportStatus.InProgress ? progress : null, Time(e, 22), finished, expires, e.Long(6) ?? 0,
            e.Long(32), e.Int(18) == LinkByEmail,
            [.. e.Items(7).Where(p => p.Raw(0) is not null).Select(p => new TakeoutExportedProduct(p.Raw(0)!, p.Str(1) ?? p.Raw(0)!, p.Long(4) ?? 0))],
            files);
    }

    private static TakeoutFile File(JsonElement f) =>
        new(f.Raw(0) ?? throw Changed("an export's file"), f.Long(1) ?? 0, f.Int(2) ?? 0, f.Int(5), Flag(f, 8));

    private static DateTimeOffset? Time(JsonElement e, int index) =>
        e.Long(index) is { } ms and > 0 and < 253402300800000 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;

    /// <summary>A yes or no, which the calls write as true or false and the page as 1 or 0.</summary>
    private static bool Flag(JsonElement e, int index) => e.At(index) is { } v && (v.ValueKind == JsonValueKind.True || e.Int(index) is > 0);

    public static SiteLayoutChangedException Changed(string what) => new(Site, what);

    [GeneratedRegex(@"""oPEP7c""\s*:\s*""([^""\\\s]{1,200}@[^""\\\s]{1,200})""")]
    private static partial Regex EmailPattern();
}
