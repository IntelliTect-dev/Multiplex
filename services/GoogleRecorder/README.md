# Google Recorder

Reads the recordings of a [Google Recorder](https://recorder.google.com/) account: the voice recordings a Pixel phone
backs up, with the transcripts Google made of them. An assistant can list them and read what was said. PowerShell can
also download the audio. Nothing here changes a recording.

**Beta: unproven until the owner signs in once.** The calls below come from a capture of the site's own page
(2026-02). The tests use invented data in the same shapes.

## Tools

At `/googlerecorder/mcp`, all read-only, for the signed-in person's own account:

| Tool | What it does |
|---|---|
| `googlerecorder_list_recordings` | Lists recordings, newest first, optionally by a text in the title |
| `googlerecorder_get_recording` | One recording: title, date, duration, place, speakers, languages, and the link that plays it |
| `googlerecorder_get_transcript` | What was said, one line for each speaker's turn; a long transcript comes in parts |

The tools do not return audio: an assistant cannot use it, and it is large. They give the recording's page, which plays
it. Titles are the only thing searched. The site's own search inside transcripts is not built, because its answer was
never captured.

## PowerShell

The `GoogleRecorder` module needs PowerShell 7.6 or later.

```powershell
Import-Module ./services/GoogleRecorder/src/GoogleRecorder.PowerShell/bin/Debug/net10.0/GoogleRecorder.psd1

Get-GoogleRecording -First 10
Save-GoogleRecordingAudio 'Weekly meeting*' -OutputPath ~/Recordings
Get-GoogleRecording | Get-GoogleRecordingTranscript -OutputPath ~/Recordings
```

| Command | What it does |
|---|---|
| `Get-GoogleRecording` | Lists recordings, or finds them by title, pattern or id |
| `Save-GoogleRecordingAudio` | Downloads the audio as `.m4a` |
| `Get-GoogleRecordingTranscript` | The transcript as speaker turns, as text (`-AsText`), or as a `.txt` file (`-OutputPath`) |
| `Connect-GoogleRecorder` / `Disconnect-GoogleRecorder` | Signs in with a Cookie header, or forgets the sign-in |

- **Sign-in.** On a computer with access to the shared Bitwarden sign-ins, the commands use the sign-in made at the
  Google Recorder connector, so `Connect-GoogleRecorder` is not needed. Elsewhere, run `Connect-GoogleRecorder`. It asks
  for the `Cookie` request header of a signed-in recorder.google.com page, as a secure string. Without shared access,
  that sign-in lasts until PowerShell exits.
- **File names.** `-OutputPath` is an existing folder, or a file name with an extension. In a folder, a file is named
  after the recording's title and the first 8 characters of its id, such as `Weekly meeting (0a1b2c3d).m4a`. Characters a
  file name cannot hold become `-`. A recording has the same name each time, so running a backup again saves only the new
  recordings: the others give a "file exists" error and are kept, unless `-Force` is given.
- A file appears only when its download is complete.

## How it works

| Call | Request |
|---|---|
| Who is signed in, and the API key | `GET https://recorder.google.com/clientconfig`, JSON after `)]}'`; signed out, it answers without `email` |
| List | `POST` `GetRecordingList` `[[seconds, nanoseconds], pageSize]`: the recordings made before that time; `[recordings, 1]` when there are more |
| One recording | `POST` `GetRecordingInfo` `["<id>"]` |
| Transcript | `POST` `GetTranscription` `["<id>"]`: segments of `[heard, written, start ms, end ms, , , [flag, speaker id]]`; the speaker can change inside a segment |
| Audio | `GET https://usercontent.recorder.google.com/download/playback/<id>` |

- The `POST` calls go to the address `/clientconfig` names, under
  `/$rpc/java.com.google.wireless.android.pixel.recorder.protos.PlaybackService/`, as `application/json+protobuf`. They
  carry the person's cookies, the API key, and `Authorization: SAPISIDHASH`, computed from the `SAPISID` cookie, as the
  site's own page does.
- Before the first call of a session, the client checks that `/clientconfig` names the session's own account. Otherwise
  it reads nothing.
- Cookies go only to `google.com` addresses, over HTTPS. A download may be redirected to `googleusercontent.com`,
  without cookies.
- Every request goes through one `SiteGate` (at most one or two a second, 2,000 an hour, 10,000 a day). A `429` or a
  "sorry" page pauses every call.

## Sign-in

The connector signs in on Google's own page in the mirrored live browser, and the server renews the session in its
browser when Google ends it. The owner approved both for this service on 2026-12-25. It shares the one Google sign-in
(#439), so a person already signed in for Google Maps can continue as that account. The saved cookies cover the whole
Google account; they are stored encrypted and never logged. No recording is read in the browser.

## Icon

`src/Multiplex.Web/wwwroot/icons/googlerecorder.png` (256x256, at most 10 KB) is the icon in the web app manifest of
recorder.google.com, `https://www.gstatic.com/pixel-recorder-frontend/icons/v2_512.png`, scaled to 256x256 and reduced
to a palette.
