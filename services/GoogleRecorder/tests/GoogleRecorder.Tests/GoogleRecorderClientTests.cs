using System.Net;
using Microsoft.Extensions.Time.Testing;

namespace Multiplex.Sites.GoogleRecorder.Tests;

public sealed class GoogleRecorderClientTests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private readonly FakeGoogleRecorder _site = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
    private readonly GoogleRecorderClient _client;
    private readonly GoogleRecorderSession _session = new(FakeGoogleRecorder.Email, FakeGoogleRecorder.Cookie);

    public GoogleRecorderClientTests() => _client = _site.Client(_time);

    [Fact]
    public async Task A_recording_is_read_with_its_title_date_place_speakers_and_languages()
    {
        var page = await _client.ListPageAsync(_session, 10, null, None);

        var recording = page.Recordings[0];
        Assert.Equal(FakeGoogleRecorder.Standup, recording.RecordingId);
        Assert.Equal("Standup", recording.Title);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1_770_000_300_250), recording.Created);
        Assert.Equal(new TimeSpan(1, 2, 3), recording.Duration);
        Assert.Equal(("Spokane", 47.5, -117.5), (recording.Location, recording.Latitude, recording.Longitude));
        Assert.Equal(["Speaker 1", "Sam"], recording.Speakers.Select(s => s.Name));
        Assert.Equal(["en-US", "de-DE"], recording.Languages);
        Assert.Equal("https://recorder.google.com/" + FakeGoogleRecorder.Standup, recording.Url);
        Assert.Null(page.Recordings[1].Location);
        Assert.Null(page.NextPageToken);
    }

    [Fact]
    public async Task Pages_follow_each_other_to_the_oldest_recording_and_end()
    {
        var first = await _client.ListPageAsync(_session, 2, null, None);
        var second = await _client.ListPageAsync(_session, 2, first.NextPageToken, None);

        Assert.Equal(["Standup", "Interview: part 1/2"], first.Recordings.Select(r => r.Title));
        Assert.Equal(["Silence"], second.Recordings.Select(r => r.Title));
        Assert.Null(second.NextPageToken);
        Assert.Equal("[[1770000200,250000000],2]", _site.Calls("GetRecordingList")[1].Body);
    }

    [Fact]
    public async Task An_account_with_no_recordings_has_an_empty_list()
    {
        _site.Recordings.Clear();

        var page = await _client.ListPageAsync(_session, 10, null, None);

        Assert.Empty(page.Recordings);
        Assert.Null(page.NextPageToken);
    }

    [Fact]
    public async Task Find_stops_at_the_limit_and_goes_on_from_there()
    {
        var first = await _client.FindAsync(_session, "S", 1, null, None);
        var second = await _client.FindAsync(_session, "s", 5, first.NextPageToken, None);

        Assert.Equal(["Standup"], first.Recordings.Select(r => r.Title));
        Assert.Equal(["Silence"], second.Recordings.Select(r => r.Title));
        Assert.Null(second.NextPageToken);
    }

    [Fact]
    public async Task Find_reads_a_bounded_number_of_pages_and_says_that_more_are_unread()
    {
        _site.Recordings.Clear();
        for (var i = 0; i < 150; i++) _site.Recordings.Add(FakeGoogleRecorder.Recording($"0a1b2c3d-0000-4000-8000-{i:000000000000}", "Note", 1_770_000_000 - i));

        var page = await _client.FindAsync(_session, "nothing has this", 20, null, None);

        Assert.Empty(page.Recordings);
        Assert.NotNull(page.NextPageToken);
        Assert.Equal(GoogleRecorderClient.MaxPagesPerFind, _site.Calls("GetRecordingList").Count);
    }

    [Fact]
    public async Task A_transcript_is_split_where_the_speaker_changes_with_times_and_names()
    {
        var transcript = await _client.GetTranscriptAsync(_session, FakeGoogleRecorder.Standup, None);

        Assert.Equal("Standup", transcript.Recording.Title);
        Assert.Equal(
            "[0:00:00] Speaker 1: Good morning.\n[0:00:01] Sam: hi all.\n[1:02:03] Speaker 3: Bye.\n", transcript.ToText());
        Assert.Equal((TimeSpan.Zero, TimeSpan.FromMilliseconds(900)), (transcript.Turns[0].Start, transcript.Turns[0].End));
    }

    [Fact]
    public async Task A_recording_without_a_transcript_has_no_turns() =>
        Assert.Empty((await _client.GetTranscriptAsync(_session, FakeGoogleRecorder.Silence, None)).Turns);

    [Fact]
    public async Task An_unknown_recording_is_not_found() =>
        await Assert.ThrowsAsync<SiteNotFoundException>(() => _client.GetRecordingAsync(_session, "0a1b2c3d-0000-4000-8000-00000000dead", None));

    [Theory]
    [InlineData("")]
    [InlineData("Standup")]
    [InlineData("../../../clientconfig")]
    public async Task An_id_that_is_not_a_uuid_is_refused_before_any_request(string id)
    {
        await Assert.ThrowsAsync<GoogleRecorderInputException>(() => _client.GetRecordingAsync(_session, id, None));
        await Assert.ThrowsAsync<GoogleRecorderInputException>(() => _client.DownloadAudioAsync(_session, id, Stream.Null, None));

        Assert.Empty(_site.Sent);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("1.2")]
    [InlineData("1770000200.250000000],9")]
    public async Task A_page_token_it_did_not_give_is_refused(string token)
    {
        await Assert.ThrowsAsync<GoogleRecorderInputException>(() => _client.ListPageAsync(_session, 10, token, None));

        Assert.Empty(_site.Sent);
    }

    [Fact]
    public async Task A_call_carries_the_cookies_the_key_and_Googles_cookie_authorization()
    {
        await _client.GetRecordingAsync(_session, FakeGoogleRecorder.Standup, None);

        var call = _site.Calls("GetRecordingInfo").Single();
        Assert.Equal($"[\"{FakeGoogleRecorder.Standup}\"]", call.Body);
        Assert.Equal(FakeGoogleRecorder.Cookie, call.Headers["Cookie"]);
        Assert.Equal(FakeGoogleRecorder.ApiKey, call.Headers["x-goog-api-key"]);
        Assert.Equal("https://recorder.google.com", call.Headers["Origin"]);
        Assert.Equal("application/json+protobuf", call.Headers["Content-Type"]);
        // printf '1800000000 fake-sapisid https://recorder.google.com' | sha1sum
        Assert.Equal("SAPISIDHASH 1800000000_996bb46b3802fca67add6e874cf068c56217fcf3", call.Headers["Authorization"]);
    }

    [Fact]
    public async Task The_configuration_is_read_once_for_a_session_and_again_for_another()
    {
        await _client.GetRecordingAsync(_session, FakeGoogleRecorder.Standup, None);
        await _client.GetRecordingAsync(_session, FakeGoogleRecorder.Standup, None);
        Assert.Single(_site.Calls("clientconfig"));

        await _client.GetRecordingAsync(_session with { Cookie = FakeGoogleRecorder.Cookie + "; NID=new" }, FakeGoogleRecorder.Standup, None);
        Assert.Equal(2, _site.Calls("clientconfig").Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("other@example.test")]
    public async Task A_session_not_signed_in_to_its_own_account_reads_nothing(string? signedInAs)
    {
        _site.SignedInAs = _ => signedInAs;

        await Assert.ThrowsAsync<GoogleRecorderSignedOutException>(() => _client.ListPageAsync(_session, 10, null, None));

        Assert.Equal(["clientconfig"], _site.Sent.Select(r => r.Name));
    }

    [Fact]
    public async Task A_refused_session_is_signed_out_and_checked_again_next_time()
    {
        _site.Instead = r => r.Name == "GetRecordingInfo" ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : null;
        await Assert.ThrowsAsync<GoogleRecorderSignedOutException>(() => _client.GetRecordingAsync(_session, FakeGoogleRecorder.Standup, None));

        _site.Instead = _ => null;
        await _client.GetRecordingAsync(_session, FakeGoogleRecorder.Standup, None);
        Assert.Equal(2, _site.Calls("clientconfig").Count);
    }

    [Fact]
    public async Task Cookies_never_go_to_an_address_that_is_not_Googles()
    {
        _site.ApiUrl = "https://google.com.example.test";

        await Assert.ThrowsAsync<SiteLayoutChangedException>(() => _client.ListPageAsync(_session, 10, null, None));

        Assert.Single(_site.Sent);
    }

    [Fact]
    public async Task Too_many_requests_pauses_every_call_until_the_pause_ends()
    {
        _site.Instead = r => r.Name == "GetRecordingInfo" ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) : null;
        await Assert.ThrowsAsync<SiteBlockedException>(() => _client.GetRecordingAsync(_session, FakeGoogleRecorder.Standup, None));
        _site.Instead = _ => null;
        var sent = _site.Sent.Count;

        await Assert.ThrowsAsync<SiteBlockedException>(() => _client.GetRecordingAsync(_session, FakeGoogleRecorder.Standup, None));
        Assert.Equal(sent, _site.Sent.Count);

        _time.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal("Standup", (await _client.GetRecordingAsync(_session, FakeGoogleRecorder.Standup, None)).Title);
    }

    [Theory]
    [InlineData("""{"error":"x"}""")]
    [InlineData("<html>")]
    [InlineData("""[[["only","two"]]]""")]
    public async Task An_answer_in_another_shape_is_an_error_not_a_wrong_recording(string body)
    {
        _site.Instead = r => r.Name == "GetRecordingList" ? FakeGoogleRecorder.Json(body) : null;

        await Assert.ThrowsAsync<SiteLayoutChangedException>(() => _client.ListPageAsync(_session, 10, null, None));
    }

    [Theory]
    [InlineData("99999999999999999")]
    [InlineData("-1")]
    [InlineData("soon")]
    public async Task A_transcript_time_that_cannot_be_one_is_an_error_the_caller_understands(string start)
    {
        _site.Instead = r => r.Name == "GetTranscription" ? FakeGoogleRecorder.Json($"""[[[[["hi","Hi","{start}","300",null,null,[1,1]]],0,"en-US"]]]""") : null;

        await Assert.ThrowsAsync<SiteLayoutChangedException>(() => _client.GetTranscriptAsync(_session, FakeGoogleRecorder.Standup, None));
    }

    [Fact]
    public async Task A_missing_configuration_page_is_not_reported_as_a_missing_recording()
    {
        _site.Instead = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        await Assert.ThrowsAsync<SiteLayoutChangedException>(() => _client.GetRecordingAsync(_session, FakeGoogleRecorder.Standup, None));
    }

    [Fact]
    public async Task Audio_is_downloaded_whole()
    {
        var file = new MemoryStream();

        var length = await _client.DownloadAudioAsync(_session, FakeGoogleRecorder.Standup, file, None);

        Assert.Equal(FakeGoogleRecorder.Audio.Length, length);
        Assert.Equal(FakeGoogleRecorder.Audio, file.ToArray());
        Assert.StartsWith("SAPISIDHASH ", _site.Calls(FakeGoogleRecorder.Standup).Single().Headers["Authorization"]);
    }

    [Fact]
    public async Task A_download_follows_a_redirect_to_Googles_content_host_without_the_cookies()
    {
        _site.Instead = r => r.Url.Host switch
        {
            "usercontent.recorder.google.com" => FakeGoogleRecorder.Redirect("https://x.googleusercontent.com/audio"),
            "x.googleusercontent.com" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) },
            _ => null,
        };
        var file = new MemoryStream();

        Assert.Equal(3, await _client.DownloadAudioAsync(_session, FakeGoogleRecorder.Standup, file, None));

        var last = _site.Sent.Last();
        Assert.False(last.Headers.ContainsKey("Cookie"));
        Assert.False(last.Headers.ContainsKey("Authorization"));
    }

    [Theory]
    [InlineData("https://example.test/audio")]
    [InlineData("http://x.googleusercontent.com/audio")]
    public async Task A_download_never_follows_a_redirect_elsewhere(string to)
    {
        _site.Instead = r => r.Url.Host == "usercontent.recorder.google.com" ? FakeGoogleRecorder.Redirect(to) : null;

        await Assert.ThrowsAsync<SiteLayoutChangedException>(() => _client.DownloadAudioAsync(_session, FakeGoogleRecorder.Standup, new MemoryStream(), None));

        Assert.DoesNotContain(_site.Sent, r => r.Url.AbsoluteUri == to);
    }

    [Fact]
    public async Task A_download_sent_to_the_sign_in_page_is_signed_out()
    {
        _site.Instead = r => r.Url.Host == "usercontent.recorder.google.com" ? FakeGoogleRecorder.Redirect("https://accounts.google.com/ServiceLogin") : null;

        await Assert.ThrowsAsync<GoogleRecorderSignedOutException>(() => _client.DownloadAudioAsync(_session, FakeGoogleRecorder.Standup, new MemoryStream(), None));
    }

    [Fact]
    public async Task A_web_page_is_never_saved_as_audio()
    {
        _site.Instead = r => r.Url.Host == "usercontent.recorder.google.com" ? FakeGoogleRecorder.Json("<html>", "text/html") : null;

        await Assert.ThrowsAsync<SiteLayoutChangedException>(() => _client.DownloadAudioAsync(_session, FakeGoogleRecorder.Standup, new MemoryStream(), None));
    }

    [Fact]
    public async Task A_download_that_stalls_ends_with_an_error()
    {
        _site.Instead = r => r.Url.Host == "usercontent.recorder.google.com" ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) } : null;
        var client = new GoogleRecorderClient(new HttpClient(_site), FakeGoogleRecorder.Gate(_time), _time) { StallLimit = TimeSpan.FromMilliseconds(50) };

        await Assert.ThrowsAsync<SiteUnavailableException>(() =>
            client.DownloadAudioAsync(_session, FakeGoogleRecorder.Standup, new MemoryStream(), None).WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [Theory]
    [InlineData(FakeGoogleRecorder.Cookie)]
    [InlineData("Cookie: " + FakeGoogleRecorder.Cookie)]
    public async Task Signing_in_with_cookies_names_the_account(string cookie)
    {
        var session = await _client.SignInAsync(cookie, None);

        Assert.Equal((FakeGoogleRecorder.Email, FakeGoogleRecorder.Cookie, _time.GetUtcNow()), (session.Email, session.Cookie, session.CapturedAt));
    }

    [Theory]
    [InlineData("")]
    [InlineData("SID=only")]
    [InlineData("SID=a; SAPISID=b\r\nX-Injected: 1")]
    public async Task Text_that_is_not_a_signed_in_Cookie_header_is_refused_before_any_request(string cookie)
    {
        await Assert.ThrowsAsync<GoogleRecorderInputException>(() => _client.SignInAsync(cookie, None));

        Assert.Empty(_site.Sent);
    }

    [Fact]
    public void A_session_survives_its_JSON_and_never_prints_its_cookie()
    {
        var session = new GoogleRecorderSession("someone@example.test", "SAPISID=secret", _time.GetUtcNow());

        Assert.Equal(session, GoogleRecorderSession.FromJson(session.ToJson()));
        Assert.DoesNotContain("secret", session.ToString());
        Assert.Null(GoogleRecorderSession.FromJson("""{"email":"someone@example.test"}"""));
        Assert.Null(GoogleRecorderSession.FromJson("not json"));
        Assert.Null(GoogleRecorderSession.FromJson("""{"email":"someone@example.test","cookie":"SAPISID=a\r\nX-Injected: 1"}"""));
    }
}
