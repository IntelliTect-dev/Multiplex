using System.Text.Json;
using Multiplex.Sites.Google.Web;

namespace Multiplex.Sites.GoogleTakeout;

/// <summary>A one-time export to start: whole products, as .zip files, with a download link by email. Nothing else can be asked for.</summary>
public sealed record TakeoutExportRequest
{
    /// <summary>The largest-file sizes Takeout's page offers, in GB, and the bytes its page sends for each.</summary>
    private static readonly Dictionary<int, long> s_sizes = new()
    {
        [1] = 1073741824,
        [2] = 2147483648,
        [4] = 4294967295,
        [10] = 10737418240,
        [50] = 53687091200,
    };

    private TakeoutExportRequest(IReadOnlyList<string> productIds, int fileSizeGb) => (ProductIds, FileSizeGb) = (productIds, fileSizeGb);

    /// <summary>The products, in lower case, sorted, each once.</summary>
    public IReadOnlyList<string> ProductIds { get; }

    public int FileSizeGb { get; }

    public long FileBytes => s_sizes[FileSizeGb];

    /// <exception cref="GoogleTakeoutInputException">No product is named, or an id or the size is not one Takeout has.</exception>
    public static TakeoutExportRequest Of(IEnumerable<string>? productIds, int fileSizeGb)
    {
        var ids = (productIds ?? []).Select(p => p?.Trim().ToLowerInvariant() ?? "").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) throw new GoogleTakeoutInputException("Name each product to export, such as photos. There is no way to ask for everything at once.");
        // The ids go into the address of Takeout's page.
        if (ids.Find(id => id.Length is 0 or > 60 || !id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '-')) is { } bad)
            throw new GoogleTakeoutInputException($"\"{bad}\" is not a product id. List the products to see their ids.");
        return s_sizes.ContainsKey(fileSizeGb)
            ? new TakeoutExportRequest(ids, fileSizeGb)
            : throw new GoogleTakeoutInputException($"Takeout offers files of at most {string.Join(", ", s_sizes.Keys)} GB. Give one of these.");
    }
}

/// <summary>
/// Reads the request with which Takeout's own page starts an export, and Google's answer to it. The page makes and sends
/// that request itself, bot check included; nothing here builds one.
/// </summary>
public static class GoogleTakeoutCreate
{
    /// <summary>The call that starts a one-time export.</summary>
    public const string StartOnce = "U5lrKc";

    /// <summary>The call that starts a repeating export, which this service never lets out.</summary>
    public const string StartSchedule = "hrIifb";

    private const int LinkByEmail = 5;

    /// <summary>What a request to start an export says it is.</summary>
    private const string StartKind = "ac.t.st";

    /// <summary>
    /// The calls Takeout's form was seen to make that start nothing: products and their parts, history, status and its text,
    /// polling settings, and the bot check's challenge.
    /// </summary>
    private static readonly HashSet<string> s_reads = ["oQ9NBc", "OIek4b", "fhjYTc", "jODH4c", "lFYxZd", "RN3tcc", "zKAP2e"];

    /// <summary>Whether <paramref name="url"/> is one of the page's own calls, which can start an export.</summary>
    public static bool IsCall(string url) => url.Contains("/batchexecute", StringComparison.Ordinal);

    /// <summary>Whether a call can start an export, once or repeating, by its address or by what it holds.</summary>
    public static bool MayStart(string url, string? form) =>
        new[] { StartOnce, StartSchedule, StartKind }.Any(sign =>
            url.Contains(sign, StringComparison.Ordinal) || form?.Contains(sign, StringComparison.Ordinal) == true);

    /// <summary>Whether a call names only reads that the form is known to make, in its address and in what it holds.</summary>
    public static bool IsKnownRead(string url, string? form)
    {
        if (Field(url[(url.IndexOf('?', StringComparison.Ordinal) + 1)..], "rpcids") is not { } ids || !ids.Split(',').All(s_reads.Contains)) return false;
        try
        {
            using var envelope = JsonDocument.Parse(Field(form, "f.req") ?? "null");
            var calls = envelope.RootElement.Items(0).ToList();
            return calls.Count > 0 && calls.All(c => s_reads.Contains(c.Raw(0) ?? ""));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the page is about to send exactly what the person confirmed: these whole products, .zip, this size, a link
    /// by email. The positions whose meaning is unknown must hold what the page was recorded to send. Anything else, or
    /// anything unreadable, is false, and the request must not leave.
    /// </summary>
    public static bool IsWhatWasAsked(string? form, TakeoutExportRequest asked)
    {
        try
        {
            if (Field(form, "f.req") is not { } envelope) return false;
            using var outer = JsonDocument.Parse(envelope);
            var calls = outer.RootElement.Items(0).ToList();
            if (calls is not [var call] || call.Raw(0) != StartOnce || call.Str(1) is not { } json) return false;
            using var inner = JsonDocument.Parse(json);
            var root = inner.RootElement;
            if (root.Raw(0) != StartKind || root.At(1) is not { ValueKind: JsonValueKind.Array } options || root.At(2) is not null || root.GetArrayLength() != 4) return false;
            var products = options.Items(0).ToList();
            // A product's entry also holds chosen formats and parts when there are any; without them it is only the id.
            return products.All(p => p.ValueKind == JsonValueKind.Array && p.GetArrayLength() == 1)
                && products.Select(p => p.Raw(0) ?? "").Order(StringComparer.Ordinal).SequenceEqual(asked.ProductIds, StringComparer.Ordinal)
                && options.Str(1) == "ZIP" && options.Int(3) == LinkByEmail && options.Long(5) == asked.FileBytes
                && options.GetArrayLength() == 11 && options.At(2) is null && options.At(4) is null
                && JsonSerializer.Serialize(options.EnumerateArray().Skip(6)) == """[1,null,1,null,"0"]""";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary><c>["ac.t.star", export]</c>: the export Google started.</summary>
    /// <exception cref="SiteException">Google refused, or answered in another shape.</exception>
    public static TakeoutExport ParseAnswer(string body, DateTimeOffset now)
    {
        using var answer = BatchExecute.Payload(body, StartOnce, GoogleTakeoutResponses.Site);
        return answer.RootElement.Raw(0) == "ac.t.star" && answer.RootElement.At(1) is { } export
            ? GoogleTakeoutResponses.Export(export, now)
            : throw GoogleTakeoutResponses.Changed("the export it started");
    }

    private static string? Field(string? form, string name)
    {
        foreach (var pair in (form ?? "").Split('&'))
        {
            var at = pair.IndexOf('=');
            if (at > 0 && Uri.UnescapeDataString(pair[..at]) == name) return Uri.UnescapeDataString(pair[(at + 1)..].Replace('+', ' '));
        }
        return null;
    }
}
