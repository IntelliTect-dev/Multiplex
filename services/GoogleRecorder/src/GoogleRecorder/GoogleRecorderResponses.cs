using System.Globalization;
using System.Text;
using System.Text.Json;
using Multiplex.Sites.Google.Web;

namespace Multiplex.Sites.GoogleRecorder;

/// <summary>What <c>/clientconfig</c> says: the API key and address, and who is signed in (null when no one is).</summary>
internal sealed record GoogleRecorderConfig(string ApiKey, Uri ApiUrl, string? Email);

/// <summary>
/// Reads Google Recorder's answers. They are JSON arrays with no field names, so every position read here is checked: an
/// answer in another shape is a <see cref="SiteLayoutChangedException"/>, never a wrong recording.
/// </summary>
internal static class GoogleRecorderResponses
{
    public const string Site = "Google Recorder";

    public static GoogleRecorderConfig ParseConfig(string body)
    {
        using var document = Parse(body.StartsWith(BatchExecute.Guard, StringComparison.Ordinal) ? body[BatchExecute.Guard.Length..] : body, "the client configuration");
        var root = document.RootElement;
        string? Text(string name) =>
            root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        var key = Text("apiKey") is { Length: > 0 } k ? k : throw Changed("the API key");
        // The person's cookies go to this address, so it must be Google's own.
        if (!Uri.TryCreate(Text("firstPartyApiUrl"), UriKind.Absolute, out var url) || !GoogleRecorderClient.IsGoogle(url))
            throw Changed("the API address");
        return new GoogleRecorderConfig(key, url, Text("email") is { Length: > 0 } email ? GoogleSignIn.AccountId(email) : null);
    }

    /// <summary><c>[[recording, ...], 1]</c>; the second value is 1 while older recordings follow. An account with none answers <c>[]</c>.</summary>
    public static GoogleRecordingPage ParseList(string body)
    {
        using var document = Parse(body, "the list of recordings");
        var root = RequireArray(document.RootElement, "the list of recordings");
        if (At(root, 0) is not { ValueKind: JsonValueKind.Array } items) return new GoogleRecordingPage([], null);
        var recordings = items.EnumerateArray().Select(Recording).ToList();
        var more = Number(At(root, 1)) == 1 && recordings.Count > 0;
        return new GoogleRecordingPage(recordings, more ? PageToken(recordings[^1].Created) : null);
    }

    /// <summary><c>[recording, ...]</c>, or null when Google Recorder has no such recording.</summary>
    public static GoogleRecording? ParseInfo(string body)
    {
        using var document = Parse(body, "the recording");
        return At(RequireArray(document.RootElement, "the recording"), 0) is { ValueKind: JsonValueKind.Array } recording ? Recording(recording) : null;
    }

    /// <summary>A year: far longer than any recording, and safe to compute with.</summary>
    private const long MaxMilliseconds = 366L * 24 * 60 * 60 * 1000;

    /// <summary>
    /// <c>[[segment, ...]]</c>, each segment <c>[words, ...]</c>, each word
    /// <c>[heard, written, "startMs", "endMs", null, null, [flag, speakerId]]</c>. Consecutive words of one speaker in one
    /// segment make a turn. A recording without a transcript answers <c>[]</c>.
    /// </summary>
    public static IReadOnlyList<GoogleRecordingTurn> ParseTranscript(string body, IReadOnlyList<GoogleRecordingSpeaker> speakers)
    {
        using var document = Parse(body, "the transcript");
        if (At(RequireArray(document.RootElement, "the transcript"), 0) is not { ValueKind: JsonValueKind.Array } segments) return [];

        var turns = new List<GoogleRecordingTurn>();
        foreach (var segment in segments.EnumerateArray())
        {
            if (At(segment, 0) is not { ValueKind: JsonValueKind.Array } words) continue;
            var text = new StringBuilder();
            var (start, end, speaker) = (TimeSpan.Zero, TimeSpan.Zero, 0L);
            foreach (var word in words.EnumerateArray())
            {
                // The written form ("Hello,") when there is one, else the word as heard.
                var value = String(At(word, 1)) ?? String(At(word, 0));
                if (value is null) continue;
                if (Number(At(word, 2)) is not ({ } from and >= 0 and <= MaxMilliseconds) || Number(At(word, 3)) is not ({ } to and >= 0 and <= MaxMilliseconds)) throw Changed("a transcript word's time");
                var by = Number(At(At(word, 6), 1)) ?? 0;
                if (text.Length > 0 && by != speaker) Close();
                if (text.Length == 0) (start, speaker) = (TimeSpan.FromMilliseconds(from), by);
                else text.Append(' ');
                text.Append(value);
                end = TimeSpan.FromMilliseconds(to);
            }
            Close();

            void Close()
            {
                if (text.Length > 0) turns.Add(new GoogleRecordingTurn(start, end, NameOf(speaker), text.ToString()));
                text.Clear();
            }
        }
        return turns;

        string? NameOf(long id) => id is <= 0 or > int.MaxValue
            ? null
            : speakers.FirstOrDefault(s => s.Id == id)?.Name ?? GoogleRecordingSpeaker.DefaultName((int)id);
    }

    /// <summary>
    /// A page token is the time the next page starts before, <c>seconds.nanoseconds</c>: the created time of the last
    /// recording given, which is how the site pages too.
    /// </summary>
    public static string PageToken(DateTimeOffset created) => string.Create(CultureInfo.InvariantCulture,
        $"{created.ToUnixTimeSeconds()}.{created.Ticks % TimeSpan.TicksPerSecond * TimeSpan.NanosecondsPerTick:000000000}");

    private static GoogleRecording Recording(JsonElement r)
    {
        var id = String(At(r, 13));
        if (id is null || !GoogleRecorderClient.IsRecordingId(id)) throw Changed("a recording's id");
        var created = Time(At(r, 2)) ?? throw Changed("a recording's date");
        return new GoogleRecording(
            id,
            String(At(r, 1)) is { Length: > 0 } title ? title : "Untitled",
            DateTimeOffset.UnixEpoch + created,
            Time(At(r, 3)) ?? TimeSpan.Zero,
            String(At(r, 6)) is { Length: > 0 } location ? location : null,
            Coordinate(At(r, 4)),
            Coordinate(At(r, 5)),
            Speakers(At(r, 20)),
            Languages(At(r, 22)));
    }

    /// <summary><c>[[[1],[2,"Sam"]]]</c>: speaker 1 has no name, speaker 2 is Sam.</summary>
    private static List<GoogleRecordingSpeaker> Speakers(JsonElement? e) =>
        [.. Items(At(e, 0)).Where(s => Number(At(s, 0)) is > 0 and <= int.MaxValue).Select(s =>
        {
            var id = (int)Number(At(s, 0))!.Value;
            return new GoogleRecordingSpeaker(id, String(At(s, 1)) is { Length: > 0 } name ? name : GoogleRecordingSpeaker.DefaultName(id));
        })];

    /// <summary><c>[[["en-US","52000"]], [["de-DE","900"]]]</c>: the main language, then others, each with its length.</summary>
    private static List<string> Languages(JsonElement? e) =>
        [.. Items(e).SelectMany(group => Items(group)).Select(l => String(At(l, 0))).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary><c>["seconds", nanoseconds]</c>; the nanoseconds may be left out.</summary>
    private static TimeSpan? Time(JsonElement? e) =>
        Number(At(e, 0)) is { } seconds and >= 0 and < 253402300800
            ? TimeSpan.FromSeconds(seconds) + TimeSpan.FromTicks((Number(At(e, 1)) ?? 0) / TimeSpan.NanosecondsPerTick)
            : null;

    private static double? Coordinate(JsonElement? e) =>
        e is { ValueKind: JsonValueKind.Number } n && n.GetDouble() is var value && value != 0 ? value : null;

    private static JsonElement? At(JsonElement? e, int index) =>
        e is { ValueKind: JsonValueKind.Array } a && a.GetArrayLength() > index ? a[index] : null;

    private static IEnumerable<JsonElement> Items(JsonElement? e) => e is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : [];

    private static string? String(JsonElement? e) => e is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;

    /// <summary>A whole number, which Google writes as a number or, when it may be large, as text.</summary>
    private static long? Number(JsonElement? e) => e switch
    {
        { ValueKind: JsonValueKind.Number } n when n.TryGetInt64(out var value) => value,
        { ValueKind: JsonValueKind.String } s when long.TryParse(s.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) => value,
        _ => null,
    };

    private static JsonDocument Parse(string body, string what)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw Changed(what);
        }
    }

    private static JsonElement RequireArray(JsonElement root, string what) =>
        root.ValueKind == JsonValueKind.Array ? root : throw Changed(what);

    private static SiteLayoutChangedException Changed(string missing) => new(Site, missing);
}
