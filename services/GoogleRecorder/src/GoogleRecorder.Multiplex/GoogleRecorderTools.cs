using System.ComponentModel;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Multiplex.Sites.GoogleRecorder;
using Docs = Multiplex.Sites.GoogleRecorder.GoogleRecorderDocs;

namespace Multiplex.Web.Services.GoogleRecorder;

/// <summary>Google Recorder, <c>/googlerecorder/mcp</c>: the signed-in person's recordings and their transcripts, read-only.</summary>
[McpServerToolType]
[McpEndpoint(GoogleRecorderServiceRegistration.Slug)]
public static class GoogleRecorderTools
{
    private const string Prefix = GoogleRecorderServiceRegistration.Slug + "_";

    /// <summary>About ten thousand words, which an assistant can read in one answer.</summary>
    internal const int MaxTranscriptLength = 40_000;

    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // The text goes to an assistant, not into a page: keep it readable.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [McpServerTool(Name = Prefix + "list_recordings", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.ListRecordings)]
    public static async Task<CallToolResult> ListRecordings(
        GoogleRecorderClient recorder,
        GoogleRecorderAccount account,
        [Description(Docs.TitleContains)] string? titleContains = null,
        [Description(Docs.Limit)] int limit = 20,
        [Description(Docs.PageToken)] string? pageToken = null,
        CancellationToken ct = default)
    {
        if (limit is < 1 or > 50) throw new McpException("limit must be 1 to 50.");
        var page = await account.RunAsync(s => recorder.FindAsync(s, titleContains, limit, string.IsNullOrWhiteSpace(pageToken) ? null : pageToken.Trim(), ct), ct)
            .ConfigureAwait(false);
        return Answer(new { recordings = page.Recordings.Select(View), page.NextPageToken });
    }

    [McpServerTool(Name = Prefix + "get_recording", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.GetRecording)]
    public static async Task<CallToolResult> GetRecording(
        GoogleRecorderClient recorder,
        GoogleRecorderAccount account,
        [Description(Docs.RecordingId)] string recordingId,
        CancellationToken ct = default) =>
        Answer(View(await account.RunAsync(s => recorder.GetRecordingAsync(s, recordingId, ct), ct).ConfigureAwait(false)));

    [McpServerTool(Name = Prefix + "get_transcript", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.GetTranscript)]
    public static async Task<CallToolResult> GetTranscript(
        GoogleRecorderClient recorder,
        GoogleRecorderAccount account,
        [Description(Docs.RecordingId)] string recordingId,
        [Description(Docs.StartTurn)] int startTurn = 0,
        CancellationToken ct = default)
    {
        if (startTurn < 0) throw new McpException("startTurn must be 0 or more.");
        var transcript = await account.RunAsync(s => recorder.GetTranscriptAsync(s, recordingId, ct), ct).ConfigureAwait(false);
        var turns = transcript.Turns;
        if (startTurn > 0 && startTurn >= turns.Count) throw new McpException($"startTurn is past the end: this transcript has {turns.Count} turns.");

        var text = new StringBuilder();
        var next = startTurn;
        // At least one turn, however long, so asking again always moves on.
        while (next < turns.Count && turns[next].ToString() is var line && (next == startTurn || text.Length + line.Length < MaxTranscriptLength))
        {
            text.Append(line).Append('\n');
            next++;
        }
        return Answer(new
        {
            transcript.Recording.RecordingId,
            transcript.Recording.Title,
            transcript.Recording.Url,
            totalTurns = turns.Count,
            nextTurn = next < turns.Count ? next : (int?)null,
            transcript = text.ToString(),
        });
    }

    private static object View(GoogleRecording r) => new
    {
        r.RecordingId,
        r.Title,
        created = r.Created.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
        duration = GoogleRecordingTurn.Clock(r.Duration),
        place = r.Location,
        speakers = r.Speakers.Select(s => s.Name),
        r.Languages,
        r.Url,
    };

    private static CallToolResult Answer(object answer) => new() { Content = [new TextContentBlock { Text = JsonSerializer.Serialize(answer, s_json) }] };
}
