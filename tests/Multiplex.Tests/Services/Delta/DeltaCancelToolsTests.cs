using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol;
using Multiplex.Hosting;
using Multiplex.Sites.Delta.Tests;
using Multiplex.Web.Services.Delta;

namespace Multiplex.Tests.Services.Delta;

/// <summary>
/// The cancel tools (#518) against a fake cancel page with invented data: the preview cancels nothing; the cancel needs
/// the preview's token, for exactly that booking and option, and Delta's fresh preview must still match it, or nothing
/// is sent. No test here reaches delta.com.
/// </summary>
public class DeltaCancelToolsTests
{
    private static readonly DeltaPageProfile Profile = new("owner-1", "9000000001");
    private readonly EphemeralDataProtectionProvider _protection = new();
    private readonly ConfirmTokens _tokens;
    private readonly FakeCancelPage _page = new();

    public DeltaCancelToolsTests() => _tokens = new ConfirmTokens(_protection, TimeProvider.System);

    private async Task<JsonElement> PreviewAsync(string caller = "me") =>
        JsonDocument.Parse(await DeltaCancelAnswers.PreviewAsync(_page, _tokens, caller, "zzz999", "Alex", "Sample", Profile, default)).RootElement;

    private static string TokenFor(JsonElement preview, string option) =>
        preview.GetProperty("refund_options").EnumerateArray().Single(o => o.GetProperty("refund_option").GetString() == option)
            .GetProperty("confirm_token").GetString()!;

    private Task<string> CancelAsync(string option, string token, string caller = "me") =>
        DeltaCancelAnswers.CancelAsync(_page, _tokens, caller, "ZZZ999", "alex", "SAMPLE", option, token, Profile, default);

    [Fact]
    public async Task The_preview_shows_each_refund_option_with_its_own_token_and_cancels_nothing()
    {
        var preview = await PreviewAsync();

        Assert.False(preview.GetProperty("cancelled").GetBoolean());
        Assert.Equal("ZZZ999", preview.GetProperty("confirmation").GetString());
        Assert.Equal(412.30m, preview.GetProperty("total_refund").GetProperty("amount").GetDecimal());
        var options = preview.GetProperty("refund_options").EnumerateArray().ToList();
        Assert.Equal(["ECREDIT", "REFUND_TO_OFOP"], options.Select(o => o.GetProperty("refund_option").GetString()));
        Assert.Equal("Visa ending 0000", options[1].GetProperty("refunds")[0].GetProperty("to").GetString());
        Assert.NotEqual(TokenFor(preview, "ECREDIT"), TokenFor(preview, "REFUND_TO_OFOP"));
        Assert.Contains("yes", preview.GetProperty("next_step").GetString(), StringComparison.Ordinal);
        Assert.Equal(("ZZZ999", "Alex", "Sample"), Assert.Single(_page.Previews));
        Assert.Empty(_page.Sent);
    }

    [Fact]
    public async Task The_chosen_option_is_cancelled_with_its_token_and_the_body_built_from_the_fresh_preview()
    {
        var preview = await PreviewAsync();

        var result = JsonDocument.Parse(await CancelAsync("refund_to_ofop", TokenFor(preview, "REFUND_TO_OFOP"))).RootElement;

        Assert.True(result.GetProperty("cancelled").GetBoolean());
        Assert.Equal("Visa ending 0000", result.GetProperty("card_refunds")[0].GetProperty("to").GetString());
        var body = JsonDocument.Parse(Assert.Single(_page.Sent)).RootElement;
        Assert.Equal(("REFUND_TO_OFOP", "ORDER-0001", false), (body.GetProperty("optionType").GetString(), body.GetProperty("orderId").GetString(),
            body.GetProperty("mockResponse").GetBoolean()));
    }

    [Fact]
    public async Task A_token_for_the_other_option_cancels_nothing()
    {
        var preview = await PreviewAsync();

        var e = await Assert.ThrowsAsync<McpException>(() => CancelAsync("REFUND_TO_OFOP", TokenFor(preview, "ECREDIT")));

        Assert.Contains("does not match", e.Message, StringComparison.Ordinal);
        Assert.Contains("delta_skymiles_preview_cancel", e.Message, StringComparison.Ordinal);
        Assert.Empty(_page.Sent);
    }

    [Fact]
    public async Task A_refund_that_changed_since_the_preview_cancels_nothing()
    {
        var preview = await PreviewAsync();
        _page.Orders = CancelFixtures.Orders.Replace("\"totalRefundAmount\":{\"currencyPrice\":{\"currencyAmount\":412.3",
            "\"totalRefundAmount\":{\"currencyPrice\":{\"currencyAmount\":300.0", StringComparison.Ordinal);

        await Assert.ThrowsAsync<McpException>(() => CancelAsync("ECREDIT", TokenFor(preview, "ECREDIT")));

        Assert.Empty(_page.Sent);
    }

    [Fact]
    public async Task A_preview_of_another_booking_is_not_shown()
    {
        _page.Orders = CancelFixtures.Orders.Replace("ZZZ999", "AAA111", StringComparison.Ordinal);

        var e = await Assert.ThrowsAsync<McpException>(() => PreviewAsync());

        Assert.Contains("another booking", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_token_works_once()
    {
        var token = TokenFor(await PreviewAsync(), "ECREDIT");
        await CancelAsync("ECREDIT", token);

        var e = await Assert.ThrowsAsync<McpException>(() => CancelAsync("ECREDIT", token));

        Assert.Contains("already been used", e.Message, StringComparison.Ordinal);
        Assert.Single(_page.Sent);
    }

    [Fact]
    public async Task An_expired_token_cancels_nothing()
    {
        // Data Protection checks expiry against the real clock, so the token is issued as if 5 minutes and a second ago.
        var past = new ConfirmTokens(_protection, new FakeTimeProvider(DateTimeOffset.UtcNow - ConfirmTokens.Lifetime - TimeSpan.FromSeconds(1)));
        var preview = JsonDocument.Parse(await DeltaCancelAnswers.PreviewAsync(_page, past, "me", "ZZZ999", "Alex", "Sample", Profile, default)).RootElement;

        var e = await Assert.ThrowsAsync<McpException>(() =>
            DeltaCancelAnswers.CancelAsync(_page, past, "me", "ZZZ999", "Alex", "Sample", "ECREDIT", TokenFor(preview, "ECREDIT"), Profile, default));

        Assert.Contains("expired", e.Message, StringComparison.Ordinal);
        Assert.Empty(_page.Sent);
    }

    [Fact]
    public async Task Another_persons_token_cancels_nothing()
    {
        var token = TokenFor(await PreviewAsync(caller: "someone-else"), "ECREDIT");

        await Assert.ThrowsAsync<McpException>(() => CancelAsync("ECREDIT", token));

        Assert.Empty(_page.Sent);
    }

    [Theory]
    [InlineData("ECREDIT", "")]
    [InlineData("", "some-token")]
    public async Task A_cancel_without_a_token_or_option_opens_no_page(string option, string token)
    {
        await Assert.ThrowsAsync<McpException>(() => CancelAsync(option, token));

        Assert.Equal(0, _page.Opened);
    }

    [Theory]
    [InlineData("12", "Alex", "Sample")]
    [InlineData("ZZZ999", " ", "Sample")]
    public async Task A_bad_booking_is_refused_before_any_page_opens(string confirmation, string first, string last)
    {
        await Assert.ThrowsAsync<McpException>(() =>
            DeltaCancelAnswers.PreviewAsync(_page, _tokens, "me", confirmation, first, last, Profile, default));

        Assert.Equal(0, _page.Opened);
    }

    [Fact]
    public async Task A_failed_cancel_call_says_delta_may_have_cancelled()
    {
        var token = TokenFor(await PreviewAsync(), "ECREDIT");
        _page.CancelAnswer = new DeltaPageAnswer("<html>oops</html>", true, HttpStatusCode.BadGateway);

        var e = await Assert.ThrowsAsync<McpException>(() => CancelAsync("ECREDIT", token));

        Assert.Contains("may or may not", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deltas_own_error_on_the_preview_reaches_the_person()
    {
        _page.Orders = """{"errors":[{"message":"We could not find that trip."}]}""";

        var e = await Assert.ThrowsAsync<McpException>(() => PreviewAsync());

        Assert.Contains("could not find that trip", e.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was cancelled", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://www.delta.com/newtripcancel/orders", "POST", 200, true, false)]
    [InlineData("https://www.delta.com/newtripcancel/orders", "POST", 444, true, true)]
    [InlineData("https://mytrips-api.delta.com/v1/encrypt/r-1", "POST", 200, true, false)]
    [InlineData("https://mytrips-api.delta.com/v1/encrypt/r-1", "POST", 444, true, true)]
    [InlineData("https://mytrips-api.delta.com/v1/mytrips/travelreservations", "POST", 201, true, false)]
    [InlineData("https://www.delta.com/v1/encrypt/r-1", "POST", 200, false, false)]
    [InlineData("https://www.delta.com/newtripcancel/orders", "GET", 200, false, false)]
    [InlineData("https://www.delta.com/newtripcancel/cancel", "POST", 200, false, false)]
    [InlineData("https://evil.example/newtripcancel/orders", "POST", 200, false, false)]
    public void Only_the_calls_that_lead_to_deltas_cancel_preview_are_read(string url, string method, int status, bool read, bool refused)
    {
        var seen = DeltaCancelPage.Read(url, method, (HttpStatusCode)status, null);

        Assert.Equal(read, seen is not null);
        if (seen is { } s) Assert.Equal(refused, s.Refused);
    }

    [Fact]
    public void A_failed_preview_without_deltas_errors_is_a_clear_failure() =>
        Assert.Contains("HTTP 500", Assert.Throws<DeltaPageException>(() =>
            DeltaCancelPage.Checked(new DeltaPageAnswer("", true, HttpStatusCode.InternalServerError))).Message);

    [Fact]
    public void A_refused_cancel_call_stops_every_delta_page_and_says_to_check_the_booking()
    {
        var e = Assert.Throws<DeltaPageException>(() => DeltaCancelPage.Answered("""{"status":444,"text":""}""", true));

        Assert.True(e.ShieldRefused);
        Assert.Contains("may or may not have cancelled", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_cancel_call_keeps_its_warning_through_the_shield_pause()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var pause = new DeltaShieldPause(clock);
        var guarded = new ShieldGuardedCancelPage(new RefusedCancelPage(), new DeltaPageTurn(pause, clock));

        var e = await Assert.ThrowsAsync<DeltaPageException>(() => guarded.CancelAsync("ZZZ999", "A", "S", _ => "ECREDIT", Profile, default));

        Assert.Contains("may or may not have cancelled", e.Message, StringComparison.Ordinal);
        Assert.Contains("opens no Delta page until", e.Message, StringComparison.Ordinal);
        Assert.NotNull(pause.Until);
    }

    [Fact]
    public void A_403_on_the_cancel_call_starts_no_pause() =>
        Assert.Equal(HttpStatusCode.Forbidden, DeltaCancelPage.Answered("""{"status":403,"text":"{}"}""", true).Status);

    [Fact]
    public async Task A_preview_that_is_not_approved_sends_nothing()
    {
        var sent = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() => DeltaCancelPage.SendApprovedAsync(new DeltaPageAnswer(CancelFixtures.Orders, true), CancelFixtures.Link,
            _ => throw new InvalidOperationException("no"), (_, _) => { sent++; return Task.FromResult(""); }, TimeSpan.FromSeconds(5), Log, default));

        Assert.Equal(0, sent);
    }

    [Fact]
    public async Task The_approved_body_is_sent_and_deltas_answer_returned()
    {
        string? body = null;

        var answer = await DeltaCancelPage.SendApprovedAsync(new DeltaPageAnswer(CancelFixtures.Orders, true), CancelFixtures.Link, _ => "ECREDIT",
            (b, _) => { body = b; return Task.FromResult(JsonSerializer.Serialize(new { status = 200, text = CancelFixtures.Cancelled })); },
            TimeSpan.FromSeconds(5), Log, default);

        Assert.Equal("ECREDIT", JsonDocument.Parse(body!).RootElement.GetProperty("optionType").GetString());
        Assert.Equal(CancelFixtures.Cancelled, answer.Json);
    }

    [Fact]
    public async Task A_browser_failure_during_the_send_says_delta_may_have_cancelled()
    {
        var e = await Assert.ThrowsAsync<DeltaPageException>(() => DeltaCancelPage.SendApprovedAsync(new DeltaPageAnswer(CancelFixtures.Orders, true), CancelFixtures.Link,
            _ => "ECREDIT", (_, _) => throw new PuppeteerSharp.EvaluationFailedException("fetch failed"), TimeSpan.FromSeconds(5), Log, default));

        Assert.Contains("may or may not have cancelled", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Any_other_failure_during_the_send_says_delta_may_have_cancelled()
    {
        var e = await Assert.ThrowsAsync<DeltaPageException>(() => DeltaCancelPage.SendApprovedAsync(new DeltaPageAnswer(CancelFixtures.Orders, true), CancelFixtures.Link,
            _ => "ECREDIT", (_, _) => throw new IOException("socket closed"), TimeSpan.FromSeconds(5), Log, default));

        Assert.Contains("may or may not have cancelled", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_send_delta_never_answers_times_out_and_says_delta_may_have_cancelled()
    {
        var e = await Assert.ThrowsAsync<DeltaPageException>(() => DeltaCancelPage.SendApprovedAsync(new DeltaPageAnswer(CancelFixtures.Orders, true), CancelFixtures.Link,
            _ => "ECREDIT", async (_, t) => { await Task.Delay(Timeout.Infinite, t); return ""; }, TimeSpan.FromMilliseconds(100), Log, default));

        Assert.Contains("did not answer", e.Message, StringComparison.Ordinal);
        Assert.Contains("may or may not have cancelled", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<html>sign in</html>", 200)]
    [InlineData("""{"status":"x"}""", 200)]
    [InlineData("<html>\"errors\"</html>", 502)]
    [InlineData("", 200)]
    public void An_answer_to_the_cancel_call_that_is_not_deltas_says_it_may_have_cancelled(string json, int status)
    {
        var e = Assert.Throws<McpException>(() => DeltaCancelAnswers.Interpret(new DeltaPageAnswer(json, true, (HttpStatusCode)status)));

        Assert.Contains("may or may not have cancelled", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Nothing was cancelled", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Deltas_own_error_on_the_cancel_call_says_it_did_not_cancel() =>
        Assert.Contains("Delta did not cancel the booking: Too late", Assert.Throws<McpException>(() =>
            DeltaCancelAnswers.Interpret(new DeltaPageAnswer("""{"errors":[{"message":"Too late."}]}""", true, HttpStatusCode.BadRequest))).Message);

    [Fact]
    public async Task A_token_for_another_booking_cancels_nothing()
    {
        var token = TokenFor(await PreviewAsync(), "ECREDIT");

        await Assert.ThrowsAsync<McpException>(() =>
            DeltaCancelAnswers.CancelAsync(_page, _tokens, "me", "AAA111", "Alex", "Sample", "ECREDIT", token, Profile, default));

        Assert.Empty(_page.Sent);
    }

    [Fact]
    public async Task A_token_for_another_name_cancels_nothing()
    {
        var token = TokenFor(await PreviewAsync(), "ECREDIT");

        await Assert.ThrowsAsync<McpException>(() =>
            DeltaCancelAnswers.CancelAsync(_page, _tokens, "me", "ZZZ999", "Jamie", "Sample", "ECREDIT", token, Profile, default));

        Assert.Empty(_page.Sent);
    }

    private static readonly Microsoft.Extensions.Logging.ILogger Log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    private sealed class RefusedCancelPage : IDeltaCancelPage
    {
        public Task<DeltaPageAnswer> PreviewAsync(string confirmation, string firstName, string lastName, DeltaPageProfile profile, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<DeltaPageAnswer> CancelAsync(string confirmation, string firstName, string lastName, Func<JsonElement, string> approve,
            DeltaPageProfile profile, CancellationToken ct) => Task.FromResult(DeltaCancelPage.Answered("""{"status":444,"text":""}""", true));
    }

    /// <summary>A cancel page with invented data. "Sends" a cancel only after approve accepts the fresh preview.</summary>
    public sealed class FakeCancelPage : IDeltaCancelPage
    {
        public string Orders { get; set; } = CancelFixtures.Orders;
        public DeltaPageAnswer CancelAnswer { get; set; } = new(CancelFixtures.Cancelled, true);
        public List<(string, string, string)> Previews { get; } = [];
        public List<string> Sent { get; } = [];
        public int Opened { get; private set; }

        public Task<DeltaPageAnswer> PreviewAsync(string confirmation, string firstName, string lastName, DeltaPageProfile profile, CancellationToken ct)
        {
            Opened++;
            Previews.Add((confirmation, firstName, lastName));
            return Task.FromResult(new DeltaPageAnswer(Orders, true));
        }

        public Task<DeltaPageAnswer> CancelAsync(string confirmation, string firstName, string lastName, Func<JsonElement, string> approve,
            DeltaPageProfile profile, CancellationToken ct)
        {
            Opened++;
            using var doc = JsonDocument.Parse(Orders);
            var option = approve(doc.RootElement);
            Sent.Add(Multiplex.Sites.Delta.Cancel.DeltaCancel.Request(doc.RootElement, option, CancelFixtures.Link).ToJsonString());
            return Task.FromResult(CancelAnswer);
        }
    }
}
