namespace Multiplex.Sites.GoogleRecorder;

/// <summary>
/// Every description the Google Recorder MCP tools, PowerShell commands and client methods show. A host defines no
/// description text of its own (#305).
/// </summary>
public static class GoogleRecorderDocs
{
    /// <summary>Said by every tool, as the service's Beta stage requires.</summary>
    private const string Unproven =
        " Beta: unproven until the owner signs in once; Google may change these calls without notice.";

    private const string WhatIsListed =
        "recordingId, title, when it was made (UTC), duration, place, speakers, transcript languages and url, the page on " +
        "recorder.google.com that plays it for the signed-in person";

    // ---- MCP tools ----

    public const string ListRecordings =
        "Lists the signed-in person's own Google Recorder recordings (made on a Pixel phone and backed up to their Google " +
        "account), newest first. Use it to find a recording by title or date before the other googlerecorder tools. Each one has its " +
        WhatIsListed + ". An empty list with no nextPageToken means no recording matched; with a nextPageToken, older " +
        "recordings are still unread, so ask again with it. To find words said in a recording, read its transcript: this " +
        "searches titles only. Read-only." + Unproven;

    public const string GetRecording =
        "Gets one of the signed-in person's own Google Recorder recordings by recordingId, from " +
        "googlerecorder_list_recordings: its " + WhatIsListed + ". It does not return the audio: give the person the url to " +
        "listen. For what was said, use googlerecorder_get_transcript. An unknown recordingId is an error. Read-only." + Unproven;

    public const string GetTranscript =
        "Reads what was said in one of the signed-in person's own Google Recorder recordings, by recordingId from " +
        "googlerecorder_list_recordings. It returns the title and text with one line for each speaker's turn, as " +
        "\"[h:mm:ss] Speaker: words\", timed from the start of the recording. A speaker the person has not named is " +
        "\"Speaker 1\", \"Speaker 2\" and so on. A long transcript comes in parts: when nextTurn is present, ask again with " +
        "it as startTurn. totalTurns is 0 when the recording has no transcript. Speech recognition wrote it, so words can " +
        "be wrong. Read-only." + Unproven;

    public const string TitleContains =
        "Only recordings whose title contains this text, ignoring case. Leave out for every recording.";

    public const string Limit = "The most recordings to return: 1 to 50, 20 by default.";

    public const string PageToken =
        "nextPageToken from an earlier answer, for the older recordings after it. Pass the same titleContains with it. Leave out to start at the newest.";

    public const string RecordingId =
        "The recording's id, a UUID such as 0a1b2c3d-0000-4000-8000-000000000000, from googlerecorder_list_recordings. It is also the last part of the recording's url.";

    public const string StartTurn = "The first turn to return, counted from 0: nextTurn from an earlier answer. 0 by default.";

    // ---- PowerShell commands ----

    public const string ConnectCommand =
        "Signs this module in to Google Recorder with the Cookie header of a signed-in recorder.google.com page. " +
        "It is not needed on a computer with access to the shared Bitwarden sign-in once Google Recorder is connected in " +
        "Multiplex: the commands then use that sign-in. With shared access, this sign-in is stored there too, for every " +
        "computer; without it, it lasts until PowerShell exits. Returns the account's email, never the cookie.";

    public const string DisconnectCommand =
        "Forgets the Google Recorder sign-in. With the shared Bitwarden sign-in, that signs out every computer that uses it, " +
        "and the Multiplex server.";

    public const string GetRecordingCommand =
        "Gets the signed-in person's own Google Recorder recordings, newest first: title, date, duration, place, speakers and " +
        "link. With no parameter it gets every recording. Pipe the result to Save-GoogleRecordingAudio or Get-GoogleRecordingTranscript.";

    public const string GetTranscriptCommand =
        "Gets a recording's transcript: one object for each speaker's turn, with its start, end, speaker and text. -AsText gives " +
        "it as one text, and -OutputPath saves that text as a file. A recording without a transcript gives a warning.";

    public const string SaveAudioCommand =
        "Downloads a recording's audio as an .m4a file and returns the file. The file appears only when the download is complete.";

    public const string CookieHeader =
        "The value of the Cookie request header that a browser signed in to Google sends to recorder.google.com, copied from its " +
        "developer tools. It gives access to the whole Google account, so it is a secure string. Left out, PowerShell asks for it.";

    public const string RecordingIdCommand = "The recording's id (a UUID), from Get-GoogleRecording. It can come from the pipeline.";

    public const string TitleCommand = "The recording's title, or a pattern with * and ?. Every recording that matches is used.";

    public const string First = "Get only this many recordings, the newest ones.";

    public const string PageSize = "How many recordings to ask Google for at a time: 1 to 100, 10 by default.";

    public const string MaxPages = "The most pages to read: 1 to 10000. Without it, every page.";

    public const string AsText = "Return the transcript as one text, a line for each turn, instead of objects.";

    public const string OutputPath =
        "Where to save: an existing folder, or a file name with an extension. In a folder, the file is named after the recording's " +
        "title and the start of its id, such as \"My meeting (0a1b2c3d).m4a\", so recordings with the same title stay apart.";

    public const string Force = "Replace a file that exists already.";

    // ---- Client methods ----

    public const string ClientSignIn = "Reads which account a Cookie header is signed in to, and makes a session of it.";

    public const string ClientListPage = "Gets one page of the session's own recordings, newest first, with the token for the next older page.";

    public const string ClientFind =
        "Gets the session's own recordings, newest first, optionally only those whose title contains a text. It reads a limited " +
        "number of pages; a next page token says that older recordings are unread.";

    public const string ClientGetRecording = "Gets one of the session's own recordings by its id. An unknown id is a not-found error.";

    public const string ClientGetTranscript = "Gets a recording and its transcript in speaker turns; no turns when it has no transcript.";

    public const string ClientDownloadAudio = "Writes a recording's audio, an .m4a file, to a stream and returns how many bytes it wrote.";
}
