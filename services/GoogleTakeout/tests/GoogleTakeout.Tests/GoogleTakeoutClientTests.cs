using System.Net;
using Microsoft.Extensions.Time.Testing;

namespace Multiplex.Sites.GoogleTakeout.Tests;

public sealed class GoogleTakeoutClientTests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private readonly FakeGoogleTakeout _site = new();
    private readonly FakeTimeProvider _time = new(FakeGoogleTakeout.Made.AddHours(1));
    private readonly GoogleTakeoutClient _client;
    private readonly GoogleTakeoutSession _session = new(FakeGoogleTakeout.Email, FakeGoogleTakeout.Cookie);

    public GoogleTakeoutClientTests() => _client = _site.Client(_time);

    [Fact]
    public async Task The_products_come_from_the_page_with_the_one_Google_leaves_out_by_default()
    {
        var products = await _client.ListProductsAsync(_session, None);

        Assert.Equal([new("bond", "Access Log Activity", false), new("photos", "Google Photos", true), new TakeoutProduct("tasks", "Tasks", true)], products);
        Assert.Equal(["page"], _site.Sent.Select(r => r.Name));
    }

    [Fact]
    public async Task A_products_choices_are_asked_for_until_Google_has_them_all()
    {
        var photos = await _client.ListChoicesAsync(_session, " Photos ", None);

        Assert.Equal("Google Photos", photos.Product.Name);
        Assert.Equal([new("EgUyAwjqDw", "Photos from 2026"), new TakeoutChoice("album-1", "Lake trip")], photos.Choices);
        Assert.True(photos.Complete);
        Assert.Equal(3, _site.Calls("OIek4b").Count);
        Assert.Single(_site.Calls("page"));
    }

    [Fact]
    public async Task Choices_Google_never_finishes_are_returned_as_incomplete()
    {
        _site.Payloads["OIek4b"] = () => """["ac.t.lcr",[["x","photos",[["album-1","Lake trip"]]]],false]""";

        var photos = await _client.ListChoicesAsync(_session, "photos", None);

        Assert.False(photos.Complete);
        Assert.Single(photos.Choices);
        Assert.Equal(GoogleTakeoutClient.MaxChoiceCalls, _site.Calls("OIek4b").Count);
    }

    [Fact]
    public async Task A_product_without_parts_has_no_choices() => Assert.Empty((await _client.ListChoicesAsync(_session, "tasks", None)).Choices);

    [Fact]
    public async Task An_unknown_product_is_not_found_before_its_choices_are_asked_for()
    {
        await Assert.ThrowsAsync<SiteNotFoundException>(() => _client.ListChoicesAsync(_session, "nothing", None));

        Assert.Empty(_site.Calls("OIek4b"));
    }

    [Fact]
    public async Task The_exports_are_listed_with_their_state_and_files()
    {
        var history = await _client.ListExportsAsync(_session, None);

        Assert.Equal([TakeoutExportStatus.InProgress, TakeoutExportStatus.Canceled, TakeoutExportStatus.Ready], history.Exports.Select(e => e.Status));
        var done = history.Exports[2];
        Assert.Equal((FakeGoogleTakeout.Done, 53069L, true), (done.ExportId, done.TotalBytes, done.LinkByEmail));
        Assert.Equal(FakeGoogleTakeout.Made, done.Created);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1_798_983_084_147), done.Expires);
        Assert.Equal([new TakeoutExportedProduct("tasks", "Tasks", 348)], done.Products);
        Assert.Equal([new("takeout-1-001.zip", 441, 1, 5, false), new TakeoutFile("takeout-001.zip", 52628, 0, 5, true)], done.Files);
        Assert.Empty(history.Schedules);
    }

    [Fact]
    public async Task A_schedule_is_listed_with_its_next_date()
    {
        _site.HasSchedule = true;

        Assert.Equal([new TakeoutSchedule("00000000-0000-4000-8000-000000000004", "February 27, 2027")], (await _client.ListExportsAsync(_session, None)).Schedules);
    }

    [Fact]
    public async Task An_account_that_never_exported_has_an_empty_list()
    {
        _site.Exports.Clear();

        Assert.Empty((await _client.ListExportsAsync(_session, None)).Exports);
    }

    [Fact]
    public async Task One_export_is_read_the_same_as_in_the_list()
    {
        var listed = (await _client.ListExportsAsync(_session, None)).Exports[2];
        var one = await _client.GetExportAsync(_session, FakeGoogleTakeout.Done, None);

        Assert.Equal(listed.Files, one.Files);
        Assert.Equal((listed.Status, listed.Created, listed.Finished, listed.Expires), (one.Status, one.Created, one.Finished, one.Expires));
        Assert.Null(one.ProgressPercent);
        Assert.Equal($"""["ac.t.saq","{FakeGoogleTakeout.Done}"]""", _site.Calls("jODH4c").Single().Arguments);
    }

    [Fact]
    public async Task An_export_in_progress_says_how_far_it_is()
    {
        _site.Exports[FakeGoogleTakeout.Running][9] = 40;

        var export = await _client.GetExportAsync(_session, FakeGoogleTakeout.Running, None);

        Assert.Equal((TakeoutExportStatus.InProgress, 40), (export.Status, export.ProgressPercent));
    }

    [Fact]
    public async Task An_export_past_its_date_is_expired()
    {
        _time.Advance(TimeSpan.FromDays(8));

        Assert.Equal(TakeoutExportStatus.Expired, (await _client.GetExportAsync(_session, FakeGoogleTakeout.Done, None)).Status);
    }

    [Fact]
    public async Task An_export_that_ended_without_a_file_is_not_called_ready()
    {
        _site.Exports[FakeGoogleTakeout.Done][8] = null;

        Assert.Equal(TakeoutExportStatus.Unknown, (await _client.GetExportAsync(_session, FakeGoogleTakeout.Done, None)).Status);
    }

    [Fact]
    public async Task An_unknown_export_is_not_found() =>
        await Assert.ThrowsAsync<SiteNotFoundException>(() => _client.GetExportAsync(_session, "0a1b2c3d-0000-4000-8000-00000000dead", None));

    [Theory]
    [InlineData("")]
    [InlineData("\",\"x")]
    public async Task What_is_not_an_export_id_is_refused_before_any_request(string id)
    {
        await Assert.ThrowsAsync<GoogleTakeoutInputException>(() => _client.GetExportAsync(_session, id, None));
        await Assert.ThrowsAsync<GoogleTakeoutInputException>(() => _client.CancelExportAsync(_session, id, None));

        Assert.Empty(_site.Sent);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task An_export_in_progress_is_canceled_once_and_read_until_Google_shows_it(int slow)
    {
        _site.SlowCancel = slow;

        var export = await _client.CancelExportAsync(_session, FakeGoogleTakeout.Running, None);

        Assert.Equal(TakeoutExportStatus.Canceled, export.Status);
        Assert.Equal($"""["ac.t.ct","{FakeGoogleTakeout.Running}"]""", _site.Calls("PYuuZe").Single().Arguments);
    }

    [Fact]
    public async Task A_cancellation_Google_is_slow_to_apply_is_not_sent_again()
    {
        _site.SlowCancel = 100;

        Assert.Equal(TakeoutExportStatus.InProgress, (await _client.CancelExportAsync(_session, FakeGoogleTakeout.Running, None)).Status);
        Assert.Single(_site.Calls("PYuuZe"));
    }

    [Theory]
    [InlineData("PYuuZe", HttpStatusCode.BadGateway, "may or may not be canceled")]
    [InlineData("PYuuZe", HttpStatusCode.Unauthorized, "may or may not be canceled")]
    [InlineData("jODH4c", HttpStatusCode.BadGateway, "accepted the cancellation")]
    [InlineData("jODH4c", HttpStatusCode.Unauthorized, "accepted the cancellation")]
    public async Task An_error_after_a_cancellation_was_sent_says_so(string failing, HttpStatusCode status, string said)
    {
        _site.Instead = r => r.Name == failing && _site.Calls("PYuuZe").Count > 0 ? new HttpResponseMessage(status) : null;

        var error = await Assert.ThrowsAsync<GoogleTakeoutCancelUncheckedException>(() => _client.CancelExportAsync(_session, FakeGoogleTakeout.Running, None));

        Assert.Contains(said, error.Message);
        Assert.Single(_site.Calls("PYuuZe"));
    }

    [Fact]
    public async Task A_cancellation_Google_refuses_is_reported_as_refused()
    {
        _site.Instead = r => r.Name == "PYuuZe" ? FakeGoogleTakeout.Answer("PYuuZe", null) : null;

        await Assert.ThrowsAsync<Multiplex.Sites.Google.Web.SiteRpcException>(() => _client.CancelExportAsync(_session, FakeGoogleTakeout.Running, None));
    }

    [Fact]
    public async Task A_cancellation_that_never_got_its_turn_does_not_say_it_may_have_been_sent()
    {
        _site.Instead = r => r.Name == "PYuuZe" ? throw new SiteBusyException("Busy.") : null;

        await Assert.ThrowsAsync<SiteBusyException>(() => _client.CancelExportAsync(_session, FakeGoogleTakeout.Running, None));
    }

    [Fact]
    public async Task An_id_is_read_in_either_letter_case() =>
        Assert.Equal(FakeGoogleTakeout.Done, (await _client.GetExportAsync(_session, FakeGoogleTakeout.Done.ToUpperInvariant(), None)).ExportId);

    [Fact]
    public async Task The_exports_come_newest_first_whatever_Googles_order()
    {
        _site.Exports[FakeGoogleTakeout.Done][22] = FakeGoogleTakeout.Made.AddMinutes(1).ToUnixTimeMilliseconds();

        Assert.Equal(FakeGoogleTakeout.Done, (await _client.ListExportsAsync(_session, None)).Exports[0].ExportId);
    }

    [Theory]
    [InlineData(FakeGoogleTakeout.Done)]
    [InlineData(FakeGoogleTakeout.Stopped)]
    public async Task An_export_that_has_ended_is_not_canceled(string id)
    {
        await Assert.ThrowsAsync<GoogleTakeoutInputException>(() => _client.CancelExportAsync(_session, id, None));

        Assert.Empty(_site.Calls("PYuuZe"));
    }

    [Fact]
    public async Task A_call_carries_the_pages_tokens_and_the_persons_cookies()
    {
        await _client.ListExportsAsync(_session, None);

        var call = _site.Calls("fhjYTc").Single();
        Assert.Contains("f.sid=-123456789", call.Url.Query);
        Assert.Contains("bl=boq_takeoutuiserver_20261220.00_p0", call.Url.Query);
        Assert.Equal((FakeGoogleTakeout.Cookie, "1", "https://takeout.google.com"), (call.Headers["Cookie"], call.Headers["x-same-domain"], call.Headers["Origin"]));
        Assert.StartsWith("application/x-www-form-urlencoded", call.Headers["Content-Type"]);
    }

    [Fact]
    public async Task A_session_signed_in_to_another_account_reads_and_changes_nothing()
    {
        _site.SignedInAs = _ => "other@example.test";

        await Assert.ThrowsAsync<GoogleTakeoutSignedOutException>(() => _client.ListExportsAsync(_session, None));
        await Assert.ThrowsAsync<GoogleTakeoutSignedOutException>(() => _client.CancelExportAsync(_session, FakeGoogleTakeout.Running, None));

        Assert.All(_site.Sent, r => Assert.Equal("page", r.Name));
    }

    [Fact]
    public async Task An_ended_session_is_signed_out()
    {
        _site.SignedInAs = _ => null;

        await Assert.ThrowsAsync<GoogleTakeoutSignedOutException>(() => _client.ListProductsAsync(_session, None));
    }

    [Fact]
    public async Task The_page_may_move_within_Takeout_but_the_cookies_go_nowhere_else()
    {
        _site.Instead = r => r.Url.AbsolutePath == "/" ? FakeGoogleTakeout.Redirect("/settings/takeout") : null;
        Assert.Equal(3, (await _client.ListProductsAsync(_session, None)).Count);

        _site.Instead = _ => FakeGoogleTakeout.Redirect("https://example.test/");
        await Assert.ThrowsAsync<SiteLayoutChangedException>(() => _client.ListProductsAsync(_session, None));
        Assert.All(_site.Sent, r => Assert.Equal("takeout.google.com", r.Url.Host));
    }

    [Fact]
    public async Task A_page_that_always_redirects_is_given_up()
    {
        _site.Instead = _ => FakeGoogleTakeout.Redirect("/again");

        await Assert.ThrowsAsync<SiteLayoutChangedException>(() => _client.ListProductsAsync(_session, None));
    }

    [Theory]
    [InlineData("fhjYTc", "{}")]
    [InlineData("fhjYTc", "[]")]
    [InlineData("fhjYTc", """[[[null,["something else"]]],null,null,"1"]""")]
    [InlineData("jODH4c", """[["something else"]]""")]
    [InlineData("OIek4b", "[]")]
    public async Task An_answer_in_another_shape_is_an_error_not_a_wrong_result(string call, string payload)
    {
        _site.Payloads[call] = () => payload;

        await Assert.ThrowsAsync<SiteLayoutChangedException>(() => call switch
        {
            "fhjYTc" => _client.ListExportsAsync(_session, None),
            "jODH4c" => _client.GetExportAsync(_session, FakeGoogleTakeout.Done, None),
            _ => (Task)_client.ListChoicesAsync(_session, "photos", None),
        });
    }

    [Theory]
    [InlineData("<html></html>", typeof(GoogleTakeoutSignedOutException))]
    [InlineData("""<script>{"SNlM0e":"fake-at-token"}</script>""", typeof(SiteLayoutChangedException))]
    [InlineData("""<script>{"SNlM0e":"fake-at-token","oPEP7c":"someone@example.test"} AF_initDataCallback({data:oops</script>""", typeof(SiteLayoutChangedException))]
    public async Task A_page_without_its_account_or_products_is_an_error(string html, Type error)
    {
        _site.Instead = _ => FakeGoogleTakeout.Html(html);

        await Assert.ThrowsAsync(error, () => _client.ListProductsAsync(_session, None));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, null)]
    [InlineData(HttpStatusCode.Found, "https://accounts.google.com/ServiceLogin")]
    public async Task A_session_that_ends_between_the_page_and_the_call_is_signed_out(HttpStatusCode status, string? to)
    {
        _site.Instead = r => r.Name == "page" ? null : to is null ? new HttpResponseMessage(status) : FakeGoogleTakeout.Redirect(to);

        await Assert.ThrowsAsync<GoogleTakeoutSignedOutException>(() => _client.ListExportsAsync(_session, None));
    }

    [Fact]
    public async Task A_refused_call_is_an_error()
    {
        _site.Instead = r => r.Name == "fhjYTc" ? FakeGoogleTakeout.Answer("fhjYTc", null) : null;

        await Assert.ThrowsAsync<Multiplex.Sites.Google.Web.SiteRpcException>(() => _client.ListExportsAsync(_session, None));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, null)]
    [InlineData(HttpStatusCode.Found, "https://www.google.com/sorry/index")]
    public async Task A_refusal_pauses_every_request(HttpStatusCode status, string? to)
    {
        _site.Instead = _ => to is null ? new HttpResponseMessage(status) : FakeGoogleTakeout.Redirect(to);
        await Assert.ThrowsAsync<SiteBlockedException>(() => _client.ListProductsAsync(_session, None));

        _site.Instead = _ => null;
        await Assert.ThrowsAsync<SiteBlockedException>(() => _client.ListProductsAsync(_session, None));
        Assert.Single(_site.Sent);
    }

    [Fact]
    public async Task A_server_error_says_to_try_later()
    {
        _site.Instead = _ => new HttpResponseMessage(HttpStatusCode.BadGateway);

        await Assert.ThrowsAsync<SiteUnavailableException>(() => _client.ListProductsAsync(_session, None));
    }

    [Fact]
    public void A_session_survives_storage_and_never_prints_its_cookie()
    {
        var session = _session with { CapturedAt = FakeGoogleTakeout.Made };

        Assert.Equal(session, GoogleTakeoutSession.FromJson(session.ToJson()));
        Assert.DoesNotContain("fake-sid", session.ToString());
        Assert.Null(GoogleTakeoutSession.FromJson("""{"email":"someone@example.test"}"""));
        Assert.Null(GoogleTakeoutSession.FromJson("not json"));
    }
}
