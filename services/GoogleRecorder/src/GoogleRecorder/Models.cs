using System.Globalization;
using System.Text;

namespace Multiplex.Sites.GoogleRecorder;

/// <summary>One recording, as Google Recorder lists it.</summary>
/// <param name="RecordingId">The recording's id (a UUID), which every other call takes.</param>
/// <param name="Created">When the recording started, in UTC.</param>
/// <param name="Location">The place Google Recorder names, or null.</param>
/// <param name="Speakers">The speakers Google Recorder heard, named or not.</param>
/// <param name="Languages">The transcript's languages, such as <c>en-US</c>, the most used first.</param>
public sealed record GoogleRecording(
    string RecordingId,
    string Title,
    DateTimeOffset Created,
    TimeSpan Duration,
    string? Location,
    double? Latitude,
    double? Longitude,
    IReadOnlyList<GoogleRecordingSpeaker> Speakers,
    IReadOnlyList<string> Languages)
{
    /// <summary>The recording's page, which plays it for the signed-in person.</summary>
    public string Url => GoogleRecorderClient.WebOrigin + "/" + RecordingId;
}

/// <summary>A speaker of one recording: <paramref name="Name"/> is the name the person gave, or "Speaker 2" without one.</summary>
public sealed record GoogleRecordingSpeaker(int Id, string Name)
{
    public static string DefaultName(int id) => "Speaker " + id.ToString(CultureInfo.InvariantCulture);

    public override string ToString() => Name;
}

/// <summary>Up to one page of recordings, newest first, and the token for the next older ones (null at the end).</summary>
public sealed record GoogleRecordingPage(IReadOnlyList<GoogleRecording> Recordings, string? NextPageToken);

/// <summary>What one speaker said without a break. <paramref name="Speaker"/> is null when Google Recorder named no speaker.</summary>
public sealed record GoogleRecordingTurn(TimeSpan Start, TimeSpan End, string? Speaker, string Text)
{
    /// <summary>The turn as one line: <c>[0:01:23] Speaker 1: text</c>.</summary>
    public override string ToString() =>
        $"[{Clock(Start)}] {(Speaker is null ? "" : Speaker + ": ")}{Text}";

    /// <summary>A time in the recording as <c>h:mm:ss</c>.</summary>
    public static string Clock(TimeSpan at) =>
        string.Create(CultureInfo.InvariantCulture, $"{(int)at.TotalHours}:{at.Minutes:00}:{at.Seconds:00}");
}

/// <summary>A recording's transcript, in turns; none when the recording has no transcript.</summary>
public sealed record GoogleRecordingTranscript(GoogleRecording Recording, IReadOnlyList<GoogleRecordingTurn> Turns)
{
    /// <summary>The transcript as text, one line for each turn, each ended by <c>\n</c>.</summary>
    public string ToText()
    {
        var text = new StringBuilder();
        foreach (var turn in Turns) text.Append(turn).Append('\n');
        return text.ToString();
    }
}
