using System.Management.Automation;
using System.Net;
using Microsoft.Extensions.Time.Testing;
using Multiplex.PowerShell;
using Multiplex.Sites.GoogleRecorder.PowerShell;
using PS = System.Management.Automation.PowerShell;

namespace Multiplex.Sites.GoogleRecorder.Tests;

/// <summary>The commands, run in-process against the stand-in site. They share one process-wide client, so one test class holds them all.</summary>
public sealed class GoogleRecorderCmdletTests : IDisposable
{
    private const string StandupFile = "Standup (0a1b2c3d)";

    private readonly FakeGoogleRecorder _site = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
    private readonly ISessionHolder _sessions = new InMemorySessionHolder();
    private readonly string _folder = Directory.CreateTempSubdirectory("recorder-").FullName;

    public GoogleRecorderCmdletTests()
    {
        GoogleRecorderCmdlet.ClientFactory = () => _site.Client(_time);
        GoogleRecorderCmdlet.ResetClient();
        GoogleRecorderCmdlet.Sessions = _sessions;
        Hold(new GoogleRecorderSession(FakeGoogleRecorder.Email, FakeGoogleRecorder.Cookie));
    }

    public void Dispose()
    {
        GoogleRecorderCmdlet.ResetClient();
        Directory.Delete(_folder, true);
    }

    private void Hold(GoogleRecorderSession session) => _sessions.SaveAsync(session.ToJson(), CancellationToken.None).GetAwaiter().GetResult();

    private void Forget() => _sessions.RemoveAsync(CancellationToken.None).GetAwaiter().GetResult();

    private string? Held => _sessions.LoadAsync(CancellationToken.None).GetAwaiter().GetResult();

    private string[] Files => [.. Directory.GetFiles(_folder).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];

    private (List<PSObject> Output, List<ErrorRecord> Errors, List<string> Warnings) Run(string script)
    {
        using var ps = PS.Create();
        ps.AddScript($"Import-Module '{typeof(GoogleRecorderCmdlet).Assembly.Location}'; $folder = '{_folder}'\n{script}");
        var output = new List<PSObject>();
        var errors = new List<ErrorRecord>();
        try
        {
            output.AddRange(ps.Invoke());
        }
        catch (RuntimeException e)
        {
            errors.Add(e.ErrorRecord);
        }
        return (output, [.. ps.Streams.Error, .. errors], [.. ps.Streams.Warning.Select(w => w.Message)]);
    }

    private List<PSObject> Good(string script)
    {
        var (output, errors, _) = Run(script);
        Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => $"{e.FullyQualifiedErrorId}: {e}")));
        return output;
    }

    private static string Id(ErrorRecord e) => e.FullyQualifiedErrorId.Split(',')[0];

    private static List<string> Titles(IEnumerable<PSObject> output) => [.. output.Select(o => ((GoogleRecording)o.BaseObject).Title)];

    [Fact]
    public void Get_GoogleRecording_lists_every_recording_over_all_pages() =>
        Assert.Equal(["Standup", "Interview: part 1/2", "Silence"], Titles(Good("Get-GoogleRecording -PageSize 1")));

    [Fact]
    public void Get_GoogleRecording_limits_by_count_and_by_pages()
    {
        Assert.Equal(["Standup"], Titles(Good("Get-GoogleRecording -First 1 -PageSize 1")));
        Assert.Single(_site.Calls("GetRecordingList"));
        Assert.Equal(["Standup", "Interview: part 1/2"], Titles(Good("Get-GoogleRecording -PageSize 1 -MaxPages 2")));
    }

    [Theory]
    [InlineData("s*", "Standup", "Silence")]
    [InlineData("standup", "Standup")]
    [InlineData("[Draft] Plan", "[Draft] Plan")]
    public void Get_GoogleRecording_finds_by_title_or_pattern(string title, params string[] expected)
    {
        _site.Recordings.Add(FakeGoogleRecorder.Recording("0a1b2c3d-0000-4000-8000-000000000004", "[Draft] Plan", 1_770_000_000));

        Assert.Equal(expected, Titles(Good($"Get-GoogleRecording '{title}'")));
        Assert.Equal(expected, Titles(Good($"Get-GoogleRecording -Name '{title}'")));
    }

    [Fact]
    public void A_title_that_matches_nothing_is_an_error() =>
        Assert.Equal("GoogleRecorder.NotFound", Id(Assert.Single(Run("Get-GoogleRecording 'No such title'").Errors)));

    [Fact]
    public void Get_GoogleRecordingTranscript_gives_turns_or_text()
    {
        var turns = Good("Get-GoogleRecording -First 1 | Get-GoogleRecordingTranscript");
        Assert.Equal(["Speaker 1", "Sam", "Speaker 3"], turns.Select(t => ((GoogleRecordingTurn)t.BaseObject).Speaker));

        var text = Assert.Single(Good("Get-GoogleRecordingTranscript Standup -AsText"));
        Assert.StartsWith("[0:00:00] Speaker 1: Good morning.\n[0:00:01] Sam: hi all.\n", text.ToString());
    }

    [Fact]
    public void Every_transcript_is_saved_under_its_title_and_one_without_text_only_warns()
    {
        var (output, errors, warnings) = Run("Get-GoogleRecording | Get-GoogleRecordingTranscript -OutputPath $folder");

        Assert.Empty(errors);
        Assert.Equal(["Interview- part 1-2 (0a1b2c3d).txt", StandupFile + ".txt"], Files);
        Assert.Equal(2, output.Count);
        Assert.StartsWith("[0:00:00] Speaker 1: Good morning.\n", File.ReadAllText(Path.Combine(_folder, StandupFile + ".txt")));
        Assert.Contains("Silence", Assert.Single(warnings));
    }

    [Fact]
    public void Save_GoogleRecordingAudio_downloads_the_file_and_returns_it()
    {
        var file = (FileInfo)Assert.Single(Good("Save-GoogleRecordingAudio Standup -OutputPath $folder")).BaseObject;

        Assert.Equal(StandupFile + ".m4a", file.Name);
        Assert.Equal(FakeGoogleRecorder.Audio, File.ReadAllBytes(file.FullName));
        Assert.Equal([StandupFile + ".m4a"], Files);
    }

    [Fact]
    public void A_file_path_is_used_as_given_relative_to_PowerShells_folder()
    {
        Good("Set-Location $folder; Get-GoogleRecording -First 1 | Save-GoogleRecordingAudio -OutputPath ./mine.m4a");

        Assert.Equal(["mine.m4a"], Files);
    }

    [Fact]
    public void A_later_recording_with_the_same_title_is_saved_beside_the_first_one_also_in_a_later_run()
    {
        Good("Get-GoogleRecording -First 1 | Save-GoogleRecordingAudio -OutputPath $folder");
        _site.Recordings.Insert(0, FakeGoogleRecorder.Recording("ffffffff-0000-4000-8000-000000000004", "Standup", 1_770_000_400));

        var errors = Run("Save-GoogleRecordingAudio Standup -OutputPath $folder").Errors;

        Assert.Equal("GoogleRecorder.FileExists", Id(Assert.Single(errors)));
        Assert.Equal([StandupFile + ".m4a", "Standup (ffffffff).m4a"], Files);
    }

    [Fact]
    public async Task Stopping_a_download_ends_it_and_leaves_no_file()
    {
        var stream = new StalledStream();
        _site.Instead = r => r.Url.Host == "usercontent.recorder.google.com" ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) } : null;
        using var ps = PS.Create();
        ps.AddScript($"Import-Module '{typeof(GoogleRecorderCmdlet).Assembly.Location}'; Save-GoogleRecordingAudio Standup -OutputPath '{_folder}'");
        var running = ps.BeginInvoke();
        await stream.Reading.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Single(Files);

        await ps.StopAsync(null, null).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(PSInvocationState.Stopped, ps.InvocationStateInfo.State);
        Assert.Throws<PipelineStoppedException>(() => ps.EndInvoke(running));
        Assert.Empty(Files);
    }

    [Fact]
    public void Several_recordings_never_overwrite_one_given_file()
    {
        var errors = Run("Get-GoogleRecording -First 2 | Save-GoogleRecordingAudio -OutputPath $folder/one.m4a -Force").Errors;

        Assert.Equal("GoogleRecorder.FileWritten", Id(Assert.Single(errors)));
    }

    [Fact]
    public void A_file_that_exists_is_kept_unless_forced()
    {
        var path = Path.Combine(_folder, StandupFile + ".m4a");
        File.WriteAllText(path, "mine");

        Assert.Equal("GoogleRecorder.FileExists", Id(Assert.Single(Run("Save-GoogleRecordingAudio Standup -OutputPath $folder").Errors)));
        Assert.Equal("mine", File.ReadAllText(path));

        Good("Save-GoogleRecordingAudio Standup -OutputPath $folder -Force");
        Assert.Equal(FakeGoogleRecorder.Audio.Length, new FileInfo(path).Length);
    }

    [Fact]
    public void A_failed_download_leaves_no_file_keeps_the_old_one_and_the_next_recording_is_saved()
    {
        File.WriteAllText(Path.Combine(_folder, StandupFile + ".m4a"), "mine");
        _site.Instead = r => r.Url.AbsoluteUri.EndsWith("playback/" + FakeGoogleRecorder.Standup, StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : null;

        var errors = Run("Get-GoogleRecording -First 2 | Save-GoogleRecordingAudio -OutputPath $folder -Force").Errors;

        Assert.Equal("GoogleRecorder.Unavailable", Id(Assert.Single(errors)));
        Assert.Equal(["Interview- part 1-2 (0a1b2c3d).m4a", StandupFile + ".m4a"], Files);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(_folder, StandupFile + ".m4a")));
    }

    [Fact]
    public void WhatIf_downloads_nothing()
    {
        Good("Save-GoogleRecordingAudio Standup -OutputPath $folder -WhatIf; Get-GoogleRecordingTranscript Standup -OutputPath $folder -WhatIf");

        Assert.Empty(Files);
        Assert.Empty(_site.Calls(FakeGoogleRecorder.Standup));
    }

    [Theory]
    [InlineData("none/a.m4a")]
    [InlineData("none")]
    [InlineData("none/")]
    public void A_folder_that_does_not_exist_is_an_error_and_nothing_is_written(string path)
    {
        Assert.Equal("GoogleRecorder.FolderNotFound", Id(Assert.Single(Run($"Save-GoogleRecordingAudio Standup -OutputPath $folder/{path}").Errors)));
        Assert.Empty(Files);
    }

    [Fact]
    public void Connect_keeps_the_sign_in_and_shows_the_account_never_the_cookie()
    {
        Forget();

        var output = Good($"Connect-GoogleRecorder -CookieHeader (ConvertTo-SecureString '{FakeGoogleRecorder.Cookie}' -AsPlainText -Force)");

        Assert.Equal(new GoogleRecorderSignedIn(FakeGoogleRecorder.Email), Assert.Single(output).BaseObject);
        Assert.Equal(FakeGoogleRecorder.Cookie, GoogleRecorderSession.FromJson(Held)!.Cookie);
    }

    [Fact]
    public void A_failed_Connect_keeps_the_earlier_sign_in()
    {
        var before = Held;

        var errors = Run("Connect-GoogleRecorder -CookieHeader (ConvertTo-SecureString 'SAPISID=expired' -AsPlainText -Force)").Errors;

        Assert.Equal("GoogleRecorder.NotSignedIn", Id(Assert.Single(errors)));
        Assert.Equal(before, Held);
    }

    [Fact]
    public void Disconnect_forgets_the_sign_in_and_the_next_command_says_to_connect()
    {
        Good("Disconnect-GoogleRecorder");

        Assert.Null(Held);
        var error = Assert.Single(Run("Get-GoogleRecording").Errors);
        Assert.Equal("GoogleRecorder.NotSignedIn", Id(error));
        Assert.Contains("Connect-GoogleRecorder", error.ErrorDetails.Message);
    }

    [Fact]
    public void A_refused_sign_in_stops_the_pipeline_after_one_error_and_is_not_removed()
    {
        _site.Instead = r => r.Name == "GetRecordingInfo" ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : null;

        var errors = Run("Get-GoogleRecording | Save-GoogleRecordingAudio -OutputPath $folder").Errors;

        Assert.Equal("GoogleRecorder.NotSignedIn", Id(Assert.Single(errors)));
        Assert.Single(_site.Calls("GetRecordingInfo"));
        Assert.NotNull(Held);
    }

    [Theory]
    [InlineData("Plan", "Plan")]
    [InlineData("a/b\\c:d*e?f\"g<h>i|j\tk", "a-b-c-d-e-f-g-h-i-j-k")]
    [InlineData(" Ends with dots... ", "Ends with dots")]
    [InlineData("CON", "_CON")]
    [InlineData("com1.notes", "_com1.notes")]
    [InlineData("Command", "Command")]
    [InlineData("...", "Untitled")]
    public void A_title_becomes_a_file_name_that_works_everywhere(string title, string expected) => Assert.Equal(expected, OutputFiles.SafeName(title));

    [Theory]
    [InlineData("a", 180)]
    [InlineData("\u6f22", 60)]
    [InlineData("\U0001F600", 45)]
    public void A_long_title_is_cut_to_what_a_disk_allows_without_breaking_a_character(string character, int kept)
    {
        var title = string.Concat(Enumerable.Repeat(character, 300));

        Assert.Equal(string.Concat(Enumerable.Repeat(character, kept)), OutputFiles.SafeName(title));
    }

    private static string Source(params string[] path) =>
        Path.Combine([AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "GoogleRecorder.PowerShell", .. path]);

    [Fact]
    public void Committed_help_is_what_the_module_generates()
    {
        var path = Source("en-US", GoogleRecorderHelp.FileName);
        Assert.True(File.Exists(path), $"Generate the help first: {path}");
        Assert.Equal(GoogleRecorderHelp.Generate(), File.ReadAllText(path));
    }

    [Fact]
    public void The_module_loads_from_its_manifest_exports_every_command_and_shows_recordings_as_a_table()
    {
        var state = System.Management.Automation.Runspaces.InitialSessionState.CreateDefault2();
        // Windows runs the format file only under a policy that allows it; elsewhere there is no policy to set.
        if (OperatingSystem.IsWindows()) state.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;
        using var ps = PS.Create(state);
        var manifest = Path.Combine(Path.GetDirectoryName(typeof(GoogleRecorderCmdlet).Assembly.Location)!, "GoogleRecorder.psd1");
        ps.AddScript($"Import-Module '{manifest}'; (Get-Command -Module GoogleRecorder).Name -join ','; Get-GoogleRecording | Out-String -Width 200; Get-GoogleRecordingTranscript Standup | Out-String -Width 200");

        var output = ps.Invoke().Select(o => o.ToString()).ToList();

        Assert.Empty(ps.Streams.Error);
        Assert.Equal(MamlHelp.Commands(typeof(GoogleRecorderCmdlet).Assembly).Count(), output[0].Split(',').Length);
        Assert.Matches(@"Standup\s.*\s1:02:03\s+Spokane\s+Speaker 1, Sam", output[1]);
        Assert.Matches(@"0:00:01\s+Sam\s+hi all\.", output[2]);
    }
}
