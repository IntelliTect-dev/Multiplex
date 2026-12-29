using Multiplex.PowerShell;

namespace Multiplex.Sites.GoogleRecorder.PowerShell;

/// <summary>The module's MAML help: the commands' own descriptions (from <see cref="GoogleRecorderDocs"/>) and these examples.</summary>
public static class GoogleRecorderHelp
{
    public static string FileName => MamlHelp.FileName(typeof(GoogleRecorderHelp).Assembly);

    public static readonly IReadOnlyDictionary<string, (string Code, string Remarks)[]> Examples = new Dictionary<string, (string, string)[]>
    {
        ["Connect-GoogleRecorder"] = [("Connect-GoogleRecorder", "Asks for the Cookie header, which is not shown as you type, and signs in with it.")],
        ["Disconnect-GoogleRecorder"] = [("Disconnect-GoogleRecorder", "Forgets the sign-in.")],
        ["Get-GoogleRecording"] = [("Get-GoogleRecording -First 5", "The five newest recordings."),
            ("Get-GoogleRecording 'Standup*'", "Every recording whose title starts with Standup."),
            ("Get-GoogleRecording | Where-Object Created -ge (Get-Date).AddDays(-7)", "The recordings of the last week.")],
        ["Get-GoogleRecordingTranscript"] = [("Get-GoogleRecordingTranscript 'My meeting' -AsText", "What was said, with times and speakers."),
            ("Get-GoogleRecording | Get-GoogleRecordingTranscript -OutputPath ./transcripts", "Saves every transcript in the existing folder transcripts, one .txt file each.")],
        ["Save-GoogleRecordingAudio"] = [("Save-GoogleRecordingAudio 'My meeting' -OutputPath ./audio", "Saves the recording in the existing folder audio, such as ./audio/My meeting (0a1b2c3d).m4a."),
            ("Get-GoogleRecording -First 10 | Save-GoogleRecordingAudio -OutputPath ./audio", "Downloads the ten newest recordings. Recordings saved earlier give an error and are kept.")],
    };

    public static string Generate() => MamlHelp.Generate(typeof(GoogleRecorderHelp).Assembly, Examples);
}
