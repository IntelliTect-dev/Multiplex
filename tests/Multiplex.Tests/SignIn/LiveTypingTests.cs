using System.Text.Json;
using Microsoft.Extensions.Logging;
using Multiplex.Server.SignIn;

namespace Multiplex.Tests.SignIn;

/// <summary>
/// Typing into the page's own text boxes (#224), against a real Chromium and the stub login site:
/// the server tells the phone where the boxes are, and replays what the phone's box holds into
/// the page's box as key presses. The test plays the phone over the connect page's WebSocket.
/// </summary>
[Collection(SignInBrowserCollection.Name)]
public sealed class LiveTypingTests
{
    private static readonly TimeSpan s_long = TimeSpan.FromSeconds(90);

    [ChromiumFact]
    public async Task Phone_is_told_where_the_page_boxes_are_and_what_they_are_for_but_never_a_password()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        var client = host.NewClient();
        var attempt = await StartAsync(host, client);
        await using var mirror = await client.OpenMirrorAsync(attempt.Id);
        await mirror.WaitForStatusAsync("live", s_long);
        var emailAt = await LiveMirrorTests.CenterOfAsync(attempt, "#email");
        var passwordAt = await LiveMirrorTests.CenterOfAsync(attempt, "#password");
        await attempt.ActivePage!.EvaluateExpressionAsync(
            "document.getElementById('email').value = 'shown@example.test'; document.getElementById('password').value = 'never-sent-1'; document.getElementById('password').focus(); 0");

        var fields = await WaitForFieldsAsync(mirror,
            m => Boxes(m) is [_, var p] && p.GetProperty("n").GetInt32() == 12 && FocusedKind(m) == "password",
            "both boxes, with the password filled in and focused");

        var (email, password) = (Boxes(fields)[0], Boxes(fields)[1]);
        Assert.Equal(("username", "email", "username", "shown@example.test"), (Str(email, "k"), Str(email, "t"), Str(email, "ac"), Str(email, "v")));
        Assert.Equal(("password", "password", "current-password"), (Str(password, "k"), Str(password, "t"), Str(password, "ac")));
        Assert.False(password.TryGetProperty("v", out _));
        AssertCentredOn(emailAt, email);
        AssertCentredOn(passwordAt, password);

        // The page moves the focus itself (as a site does after "Next"): the phone hears it, and each
        // box keeps its element's id, one of its own.
        await attempt.ActivePage!.EvaluateExpressionAsync("document.getElementById('email').focus(); 0");
        var refocused = await WaitForFieldsAsync(mirror, m => FocusedKind(m) == "username", "the email box focused");
        Assert.Equal(Boxes(fields).Select(Id), Boxes(refocused).Select(Id));
        Assert.Equal(2, Boxes(fields).Select(Id).Distinct().Count());
        Assert.DoesNotContain("never-sent-1", string.Join("\n", mirror.Messages.Select(m => m.GetRawText())));

        // A phone that connects again is told the boxes straight away, and can check it is heard, even
        // though its old connection never answers the server's close (this test client does not, as a
        // half-open connection after an app switch would not, #60).
        await using var again = await client.OpenMirrorAsync(attempt.Id);
        await again.WaitForAsync(m => IsFields(m) && Boxes(m).Length == 2, TimeSpan.FromSeconds(5), "the boxes, on connecting");
        await again.SendAsync(new { t = "ping" });
        await again.WaitForAsync(m => m.GetProperty("t").GetString() == "pong", TimeSpan.FromSeconds(10), "a pong");
    }

    [ChromiumFact]
    public async Task A_box_in_a_frame_from_another_origin_is_listed_where_it_is_on_the_page_and_typed_into()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        var client = host.NewClient();
        var attempt = await StartAsync(host, client);
        await using var mirror = await client.OpenMirrorAsync(attempt.Id);
        await mirror.WaitForStatusAsync("live", s_long);
        await LiveMirrorTests.CenterOfAsync(attempt, "#email");
        var page = attempt.ActivePage!;
        await page.GoToAsync(new Uri(site.BaseUrl, "/framed").AbsoluteUri);

        var fields = await WaitForFieldsAsync(mirror, m => Boxes(m).Any(b => Str(b, "k") == "otp"), "the code box in the frame");

        var code = Boxes(fields).Single(b => Str(b, "k") == "otp");
        Assert.Equal(("text", "one-time-code", "numeric"), (Str(code, "t"), Str(code, "ac"), Str(code, "im")));
        // The frame's content starts at 10+4+6 across and 24+4+6 down; the box is at 12,30 inside it, 200 by 40.
        var size = await page.EvaluateExpressionAsync<double[]>("[innerWidth, innerHeight]");
        Assert.InRange(code.GetProperty("x").GetDouble(), (32 / size[0]) - 0.002, (32 / size[0]) + 0.002);
        Assert.InRange(code.GetProperty("y").GetDouble(), (64 / size[1]) - 0.002, (64 / size[1]) + 0.002);
        Assert.InRange(code.GetProperty("w").GetDouble(), (200 / size[0]) - 0.002, (200 / size[0]) + 0.002);
        Assert.InRange(code.GetProperty("h").GetDouble(), (40 / size[1]) - 0.002, (40 / size[1]) + 0.002);

        // Straight away, as the frame has just loaded: a click then can go to the page around the frame.
        await mirror.SendAsync(new { t = "focus", id = Id(code) });
        await mirror.SendAsync(new { t = "value", v = "123456" });

        var frame = page.Frames.Single(f => f.Url.EndsWith("/frame-form", StringComparison.Ordinal));
        await LiveMirrorTests.WaitForAsync(async () => await frame.EvaluateExpressionAsync<string>("document.getElementById('code').value") == "123456",
            TimeSpan.FromSeconds(20));
    }

    [ChromiumFact]
    public async Task A_box_the_first_click_does_not_leave_focused_is_clicked_again_before_typing()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        var client = host.NewClient();
        var attempt = await StartAsync(host, client);
        await using var mirror = await client.OpenMirrorAsync(attempt.Id);
        await mirror.WaitForStatusAsync("live", s_long);
        await LiveMirrorTests.CenterOfAsync(attempt, "#email");
        var page = attempt.ActivePage!;
        await page.GoToAsync(new Uri(site.BaseUrl, "/shy-box").AbsoluteUri);
        var fields = await WaitForFieldsAsync(mirror, m => Boxes(m) is [var b] && Str(b, "l") == "Name", "the shy box");

        await mirror.SendAsync(new { t = "focus", id = Id(Boxes(fields)[0]) });
        await mirror.SendAsync(new { t = "value", v = "Ada" });

        await LiveMirrorTests.WaitForAsync(async () => await page.EvaluateExpressionAsync<string>("document.getElementById('shy').value") == "Ada",
            TimeSpan.FromSeconds(20));
        Assert.Equal(2, await page.EvaluateExpressionAsync<int>("window.__focuses"));
    }

    [ChromiumFact]
    public async Task Deleting_what_the_browser_draws_as_one_character_clears_the_box_and_types_it_again()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        var client = host.NewClient();
        var attempt = await StartAsync(host, client);
        await using var mirror = await client.OpenMirrorAsync(attempt.Id);
        await mirror.WaitForStatusAsync("live", s_long);
        await LiveMirrorTests.CenterOfAsync(attempt, "#email");
        var page = attempt.ActivePage!;
        await page.GoToAsync(new Uri(site.BaseUrl, "/plain-box").AbsoluteUri);
        var fields = await WaitForFieldsAsync(mirror, m => Boxes(m) is [var b] && Str(b, "l") == "Plain", "the plain box");
        async Task<string> ValueAsync() => await page.EvaluateExpressionAsync<string>("document.getElementById('plain').value");

        await mirror.SendAsync(new { t = "focus", id = Id(Boxes(fields)[0]) });
        await mirror.SendAsync(new { t = "value", v = "René" });
        await LiveMirrorTests.WaitForAsync(async () => await ValueAsync() == "René", TimeSpan.FromSeconds(20));

        // The accent mark deleted on its own: Backspace's idea of a character is not the server's, so
        // the box is cleared and typed again, and ends up what the phone shows.
        await mirror.SendAsync(new { t = "value", v = "Ren" });
        await LiveMirrorTests.WaitForAsync(async () => await ValueAsync() == "Ren", TimeSpan.FromSeconds(20));
    }

    [ChromiumFact]
    public async Task A_box_that_never_takes_the_focus_is_lost_and_no_other_box_is_cleared_or_typed_into()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        var client = host.NewClient();
        var attempt = await StartAsync(host, client);
        await using var mirror = await client.OpenMirrorAsync(attempt.Id);
        await mirror.WaitForStatusAsync("live", s_long);
        await LiveMirrorTests.CenterOfAsync(attempt, "#email");
        var page = attempt.ActivePage!;
        await page.GoToAsync(new Uri(site.BaseUrl, "/stubborn-box").AbsoluteUri);
        var fields = await WaitForFieldsAsync(mirror, m => Boxes(m) is [_, var b] && Str(b, "l") == "Stubborn", "the two boxes");

        // The click on the stubborn box leaves the other box focused: that one is not the box asked for.
        await mirror.SendAsync(new { t = "focus", id = Id(Boxes(fields)[1]) });
        await mirror.SendAsync(new { t = "value", v = "typed" });
        await mirror.WaitForAsync(m => m.GetProperty("t").GetString() == "lost", TimeSpan.FromSeconds(20), "the box lost");
        await PingAsync(mirror);

        Assert.Equal("keep me", await page.EvaluateExpressionAsync<string>("document.getElementById('other').value"));
        Assert.Equal("", await page.EvaluateExpressionAsync<string>("document.getElementById('stubborn').value"));
    }

    [ChromiumFact]
    public async Task What_a_connection_sent_before_another_replaced_it_still_reaches_the_page_in_turn()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        var client = host.NewClient();
        var attempt = await StartAsync(host, client);
        await using var first = await client.OpenMirrorAsync(attempt.Id);
        await first.WaitForStatusAsync("live", s_long);
        await LiveMirrorTests.CenterOfAsync(attempt, "#email");
        var page = attempt.ActivePage!;
        await page.EvaluateExpressionAsync("document.getElementById('email').focus(); 0");
        async Task<string> EmailAsync() => await page.EvaluateExpressionAsync<string>("document.getElementById('email').value");

        // The phone sends text, then more, while the server is still typing the first; then it gives up
        // on that connection (it was slow to answer) and opens another, which types too.
        var slow = new string('a', 60);
        await first.SendAsync(new { t = "text", v = slow });
        await first.SendAsync(new { t = "text", v = "-sent-before" });
        await using var second = await client.OpenMirrorAsync(attempt.Id);
        await second.WaitForStatusAsync("live", TimeSpan.FromSeconds(10));
        Assert.False((await EmailAsync()).EndsWith("-sent-before", StringComparison.Ordinal), "The second connection came too late to test anything.");
        await second.SendAsync(new { t = "text", v = "-then-new" });

        // Nothing the first sent is lost, and the two never type over each other.
        var expected = slow + "-sent-before-then-new";
        try
        {
            await LiveMirrorTests.WaitForAsync(async () => await EmailAsync() == expected, TimeSpan.FromSeconds(30));
        }
        catch (TimeoutException)
        {
            Assert.Equal(expected, await EmailAsync());
        }
    }

    [ChromiumFact]
    public async Task A_box_masked_by_its_style_or_named_for_a_password_is_a_password_and_its_value_never_read()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        var client = host.NewClient();
        var attempt = await StartAsync(host, client);
        await using var mirror = await client.OpenMirrorAsync(attempt.Id);
        await mirror.WaitForStatusAsync("live", s_long);
        await LiveMirrorTests.CenterOfAsync(attempt, "#email");
        await attempt.ActivePage!.EvaluateExpressionAsync("""
            document.querySelector('form').insertAdjacentHTML('afterbegin',
              '<input id="masked" type="text" style="-webkit-text-security:disc" value="masked-secret-1">' +
              '<input id="pw" name="pw" type="text" value="named-secret-2">' +
              '<input id="senha" name="senha" value="named-secret-3">'); 0
            """);

        var fields = await WaitForFieldsAsync(mirror, m => Boxes(m).Length == 5, "the three new boxes and the two sign-in boxes");

        foreach (var box in Boxes(fields)[..3])
        {
            Assert.Equal(("password", "password"), (Str(box, "k"), Str(box, "t")));
            Assert.False(box.TryGetProperty("v", out _));
        }
        Assert.DoesNotContain("secret-", string.Join("\n", mirror.Messages.Select(m => m.GetRawText())));
    }

    [ChromiumFact]
    public async Task Typing_into_a_listed_box_clears_it_then_replays_only_each_edit_as_key_presses()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        var client = host.NewClient();
        var attempt = await StartAsync(host, client);
        await using var mirror = await client.OpenMirrorAsync(attempt.Id);
        await mirror.WaitForStatusAsync("live", s_long);
        await LiveMirrorTests.CenterOfAsync(attempt, "#email");
        var page = attempt.ActivePage!;
        await page.EvaluateExpressionAsync(
            "document.getElementById('email').value = 'stale@example.test'; window.__keys = []; window.__times = []; document.getElementById('email').addEventListener('keydown', e => { window.__keys.push(e.key); window.__times.push(e.timeStamp); }); 0");
        var fields = await WaitForFieldsAsync(mirror, m => Boxes(m) is [var e, _] && e.TryGetProperty("v", out var v) && v.GetString() == "stale@example.test",
            "the email box with its old text");
        async Task<string> EmailAsync() => await page.EvaluateExpressionAsync<string>("document.getElementById('email').value");
        async Task<string[]> KeysAsync() => await page.EvaluateExpressionAsync<string[]>("window.__keys");

        // Focus clears what the page's box held; the phone's whole text follows, a key press per character, at a typing pace.
        const string typo = "tester@exmple.test";
        await mirror.SendAsync(new { t = "focus", id = Id(Boxes(fields)[0]) });
        await mirror.SendAsync(new { t = "value", v = typo });
        await LiveMirrorTests.WaitForAsync(async () => await EmailAsync() == typo, TimeSpan.FromSeconds(20));
        Assert.Equal(typo.Select(c => c.ToString()), (await KeysAsync())[^typo.Length..]);
        var times = (await page.EvaluateExpressionAsync<double[]>("window.__times"))[^typo.Length..];
        var shortestGap = times.Zip(times.Skip(1), (a, b) => b - a).Min();
        Assert.True(shortestGap >= LiveSignInAttempt.KeystrokePause.TotalMilliseconds * 0.8,
            $"Key presses {shortestGap:F0} ms apart; expected about {LiveSignInAttempt.KeystrokePause.TotalMilliseconds} ms.");

        // A typo fixed in the middle: the caret goes back past the shared end, only the missing letter is typed, then End.
        await page.EvaluateExpressionAsync("window.__keys = []; 0");
        await mirror.SendAsync(new { t = "value", v = "tester@example.test" });
        await LiveMirrorTests.WaitForAsync(async () => await EmailAsync() == "tester@example.test", TimeSpan.FromSeconds(20));
        string[] fixedTypo = [.. Enumerable.Repeat("ArrowLeft", 9), "a", "End"];
        Assert.Equal(fixedTypo, await KeysAsync());

        // The last character deleted: one Backspace.
        await page.EvaluateExpressionAsync("window.__keys = []; 0");
        await mirror.SendAsync(new { t = "value", v = "tester@example.tes" });
        await LiveMirrorTests.WaitForAsync(async () => await EmailAsync() == "tester@example.tes", TimeSpan.FromSeconds(20));
        string[] oneBackspace = ["Backspace"];
        Assert.Equal(oneBackspace, await KeysAsync());

        // After the box is left, a value goes nowhere.
        await mirror.SendAsync(new { t = "blur" });
        await mirror.SendAsync(new { t = "value", v = "after-blur" });
        await PingAsync(mirror);
        Assert.Equal("tester@example.tes", await EmailAsync());

        // That typing happened is logged, so a failed sign-in can be followed; what was typed never is.
        Assert.Contains(host.Logs.Entries, e => e.Level == LogLevel.Information && e.Message.StartsWith("Typed into a username box on the stub sign-in page", StringComparison.Ordinal));
        Assert.DoesNotContain("tester@ex", host.Logs.AllText);
        Assert.DoesNotContain("after-blur", host.Logs.AllText);
    }

    [ChromiumFact]
    public async Task A_focus_on_a_box_that_is_gone_is_lost_and_the_Enter_after_it_waits_for_a_tap()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        var client = host.NewClient();
        var attempt = await StartAsync(host, client);
        await using var mirror = await client.OpenMirrorAsync(attempt.Id);
        await mirror.WaitForStatusAsync("live", s_long);
        var emailAt = await LiveMirrorTests.CenterOfAsync(attempt, "#email");
        await attempt.ActivePage!.EvaluateExpressionAsync("document.getElementById('email').focus(); 0");
        int Logins() => site.Requests.Count(r => r == "/login");
        var before = Logins();

        // The phone typed into a box whose element the page has since dropped: the person is told,
        // and an Enter would submit the form without what they typed.
        await mirror.SendAsync(new { t = "focus", id = "gone-1" });
        var lost = await mirror.WaitForAsync(m => m.GetProperty("t").GetString() == "lost", TimeSpan.FromSeconds(20), "the box lost");
        Assert.False(string.IsNullOrWhiteSpace(lost.GetProperty("msg").GetString()));
        await mirror.SendAsync(new { t = "key", k = "Enter" });
        await PingAsync(mirror);
        await Task.Delay(1000);
        Assert.Equal(before, Logins());

        // A tap on the picture is a new start: Enter submits again.
        await mirror.SendAsync(new { t = "tap", x = emailAt.X, y = emailAt.Y });
        await mirror.SendAsync(new { t = "key", k = "Enter" });
        await LiveMirrorTests.WaitForAsync(() => Task.FromResult(Logins() > before), TimeSpan.FromSeconds(30));
    }

    [ChromiumFact]
    public async Task A_focus_goes_to_its_box_where_it_is_now_or_is_lost_once_another_box_took_its_place()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        var client = host.NewClient();
        var attempt = await StartAsync(host, client);
        await using var mirror = await client.OpenMirrorAsync(attempt.Id);
        await mirror.WaitForStatusAsync("live", s_long);
        await LiveMirrorTests.CenterOfAsync(attempt, "#email");
        var page = attempt.ActivePage!;
        Task<string> ValueOfAsync(string id) => page.EvaluateFunctionAsync<string>("id => document.getElementById(id).value", id);
        await page.EvaluateExpressionAsync("document.getElementById('email').value = 'keep@example.test'; 0");
        var seen = await WaitForFieldsAsync(mirror, m => Boxes(m) is [var e, _] && Str(e, "v") == "keep@example.test", "the email box filled in");
        var (password, emailY) = (Id(Boxes(seen)[1]), Boxes(seen)[0].GetProperty("y").GetDouble());

        // An error above the form pushes it down a box: the email box is where the password box was
        // when the phone tapped it. The tap still goes to the password box, where it is now.
        await page.EvaluateExpressionAsync("""
            (() => {
              const shift = document.getElementById('password').getBoundingClientRect().top - document.getElementById('email').getBoundingClientRect().top;
              document.body.insertAdjacentHTML('afterbegin', `<div style="height:${shift}px;margin:0">Wrong password</div>`);
            })(); 0
            """);
        await WaitForFieldsAsync(mirror, m => Boxes(m) is [var e, _] && e.GetProperty("y").GetDouble() > emailY + 0.01, "the boxes moved");
        await mirror.SendAsync(new { t = "focus", id = password });
        await mirror.SendAsync(new { t = "value", v = "pw-1" });
        await PingAsync(mirror);
        Assert.Equal(("keep@example.test", "pw-1"), (await ValueOfAsync("email"), await ValueOfAsync("password")));

        // The next step swaps the password box for a code box in the same place: a tap on the password
        // box it replaced is lost, and the code box is neither cleared nor typed into.
        await page.EvaluateExpressionAsync("""
            (() => {
              const code = Object.assign(document.createElement('input'), { id: 'code', value: '123', placeholder: 'Code' });
              code.setAttribute('autocomplete', 'one-time-code');
              document.getElementById('password').replaceWith(code);
            })(); 0
            """);
        await WaitForFieldsAsync(mirror, m => Boxes(m).Any(b => Str(b, "k") == "otp"), "the code box");
        var losts = mirror.Messages.Count(m => m.GetProperty("t").GetString() == "lost");
        await mirror.SendAsync(new { t = "focus", id = password });
        await mirror.SendAsync(new { t = "value", v = "pw-2" });
        await PingAsync(mirror);
        Assert.Equal(losts + 1, mirror.Messages.Count(m => m.GetProperty("t").GetString() == "lost"));
        Assert.Equal(("keep@example.test", "123"), (await ValueOfAsync("email"), await ValueOfAsync("code")));
    }

    [ChromiumFact]
    public async Task One_of_several_boxes_alike_is_still_the_box_tapped_after_others_like_it_appear_above_it()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        var client = host.NewClient();
        var attempt = await StartAsync(host, client);
        await using var mirror = await client.OpenMirrorAsync(attempt.Id);
        await mirror.WaitForStatusAsync("live", s_long);
        await LiveMirrorTests.CenterOfAsync(attempt, "#email");
        var page = attempt.ActivePage!;
        Task<string[]> ValuesAsync() => page.EvaluateExpressionAsync<string[]>("[...document.querySelectorAll('form input')].map(i => i.id + '=' + i.value)");
        // Boxes nothing tells apart: no type, name or label, as split code boxes often are.
        await page.EvaluateExpressionAsync("document.querySelector('form').innerHTML = '<input id=\"a\"><input id=\"b\">'; 0");
        var seen = await WaitForFieldsAsync(mirror, m => Boxes(m) is [var a, var b] && Str(a, "l") == "" && Str(b, "l") == "", "two boxes alike");
        var tapped = Id(Boxes(seen)[1]);

        // Another box like them appears above them: where the box the phone tapped was is now the box
        // above it. The tap still goes to the box it was on (#230).
        await page.EvaluateExpressionAsync("document.querySelector('form').insertAdjacentHTML('afterbegin', '<input id=\"c\">'); 0");
        await WaitForFieldsAsync(mirror, m => Boxes(m).Length == 3, "the third box");
        await mirror.SendAsync(new { t = "focus", id = tapped });
        await mirror.SendAsync(new { t = "value", v = "123" });
        await PingAsync(mirror);
        string[] typed = ["c=", "a=", "b=123"];
        Assert.Equal(typed, await ValuesAsync());
        Assert.DoesNotContain(mirror.Messages, m => m.GetProperty("t").GetString() == "lost");

        // The page empties it, and puts yet another box alike above them as it does: the phone is told
        // it was that box.
        await page.EvaluateExpressionAsync(
            "document.getElementById('b').value = ''; document.querySelector('form').insertAdjacentHTML('afterbegin', '<input id=\"d\">'); 0");
        var emptied = await mirror.WaitForAsync(m => m.GetProperty("t").GetString() == "emptied", TimeSpan.FromSeconds(20), "the box emptied");
        Assert.Equal(tapped, Str(emptied, "id"));
    }

    [ChromiumFact]
    public async Task A_box_the_page_empties_while_it_is_typed_into_is_let_go_and_the_phone_told_which_it_was()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        var client = host.NewClient();
        var attempt = await StartAsync(host, client);
        await using var mirror = await client.OpenMirrorAsync(attempt.Id);
        await mirror.WaitForStatusAsync("live", s_long);
        await LiveMirrorTests.CenterOfAsync(attempt, "#email");
        var page = attempt.ActivePage!;
        async Task<string> PasswordAsync() => await page.EvaluateExpressionAsync<string>("document.getElementById('password').value");
        var password = Id(Boxes(await WaitForFieldsAsync(mirror, m => Boxes(m).Length == 2, "the two boxes"))[1]);
        await mirror.SendAsync(new { t = "focus", id = password, e = 0 });
        await mirror.SendAsync(new { t = "value", v = "wrong-1" });
        await LiveMirrorTests.WaitForAsync(async () => await PasswordAsync() == "wrong-1", TimeSpan.FromSeconds(20));

        // The sign-in fails: the page puts an error above the form, which moves it down, and empties
        // its password box (#226).
        await page.EvaluateExpressionAsync("""
            (() => {
              document.body.insertAdjacentHTML('afterbegin', '<p style="height:40px;margin:0">Wrong password</p>');
              document.getElementById('password').value = '';
            })(); 0
            """);

        // The phone is told which of its boxes that was, after the list that shows it empty: the first
        // box the page emptied.
        var emptied = await mirror.WaitForAsync(m => m.GetProperty("t").GetString() == "emptied", TimeSpan.FromSeconds(20), "the box emptied");
        Assert.Equal((password, 1), (Str(emptied, "id"), emptied.GetProperty("n").GetInt32()));
        Assert.Contains(mirror.Messages, m => IsFields(m) && Boxes(m).Any(b => Id(b) == password && b.GetProperty("n").GetInt32() == 0));
        Assert.False(string.IsNullOrWhiteSpace(emptied.GetProperty("msg").GetString()));

        // What the phone sends before it hears is not added to the page's box: it is let go until a tap.
        await mirror.SendAsync(new { t = "value", v = "wrong-1x" });
        await PingAsync(mirror);
        Assert.Equal("", await PasswordAsync());

        // A box the phone has left is still watched: the page's own Sign in button, tapped on the
        // picture, fails the same way once the phone's box has been left.
        int Emptieds() => mirror.Messages.Count(m => m.GetProperty("t").GetString() == "emptied");
        var before = Emptieds();
        await mirror.SendAsync(new { t = "focus", id = password, e = 1 });
        await mirror.SendAsync(new { t = "value", v = "wrong-2" });
        await LiveMirrorTests.WaitForAsync(async () => await PasswordAsync() == "wrong-2", TimeSpan.FromSeconds(20));
        await mirror.SendAsync(new { t = "blur" });
        // Left twice over (a blur repeated without a focus between) is still left with text in it.
        await mirror.SendAsync(new { t = "blur" });
        await PingAsync(mirror);
        await page.EvaluateExpressionAsync("document.getElementById('password').value = ''; 0");
        await LiveMirrorTests.WaitForAsync(() => Task.FromResult(Emptieds() > before), TimeSpan.FromSeconds(20));
    }

    [ChromiumFact]
    public async Task A_tap_on_a_box_the_page_emptied_from_a_phone_that_had_not_heard_so_types_nothing_and_it_is_told_again()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        var client = host.NewClient();
        var attempt = await StartAsync(host, client);
        await using var mirror = await client.OpenMirrorAsync(attempt.Id);
        await mirror.WaitForStatusAsync("live", s_long);
        await LiveMirrorTests.CenterOfAsync(attempt, "#email");
        var page = attempt.ActivePage!;
        async Task<string> PasswordAsync() => await page.EvaluateExpressionAsync<string>("document.getElementById('password').value");
        var password = Id(Boxes(await WaitForFieldsAsync(mirror, m => Boxes(m).Length == 2, "the two boxes"))[1]);
        int TellsOn(MirrorClient c) => c.Messages.Count(m => m.GetProperty("t").GetString() == "emptied" && Str(m, "id") == password);
        await mirror.SendAsync(new { t = "focus", id = password, e = 0 });
        await mirror.SendAsync(new { t = "value", v = "old-pass" });
        await LiveMirrorTests.WaitForAsync(async () => await PasswordAsync() == "old-pass", TimeSpan.FromSeconds(20));
        await mirror.SendAsync(new { t = "blur" });
        await PingAsync(mirror);
        await page.EvaluateExpressionAsync("document.getElementById('password').value = ''; 0");
        await LiveMirrorTests.WaitForAsync(() => Task.FromResult(TellsOn(mirror) == 1), TimeSpan.FromSeconds(20));

        // Tapped again before the phone heard (its focus says it has heard of none): its box still
        // holds the old password, which it sends next. Nothing is typed, and it is told again (#230).
        await mirror.SendAsync(new { t = "focus", id = password, e = 0 });
        await mirror.SendAsync(new { t = "value", v = "old-pass" });
        await PingAsync(mirror);
        Assert.Equal(2, TellsOn(mirror));
        Assert.Equal("", await PasswordAsync());

        // Back on a new connection, the word having gone with the old one: the phone starts its box
        // again, as it does on reconnecting. Nothing is typed, and it is told on the new connection.
        await using var again = await client.OpenMirrorAsync(attempt.Id);
        await again.WaitForStatusAsync("live", TimeSpan.FromSeconds(10));
        await again.SendAsync(new { t = "focus", id = password, e = 0 });
        await again.SendAsync(new { t = "value", v = "old-pass" });
        await PingAsync(again);
        Assert.Equal(1, TellsOn(again));
        Assert.Equal("", await PasswordAsync());

        // Once it has heard, a tap starts the box.
        await again.SendAsync(new { t = "focus", id = password, e = 1 });
        await again.SendAsync(new { t = "value", v = "new-pass" });
        await LiveMirrorTests.WaitForAsync(async () => await PasswordAsync() == "new-pass", TimeSpan.FromSeconds(20));
    }

    [ChromiumFact]
    public async Task A_box_whose_element_the_page_replaces_with_one_just_like_it_is_typed_into_no_more()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        var client = host.NewClient();
        var attempt = await StartAsync(host, client);
        await using var mirror = await client.OpenMirrorAsync(attempt.Id);
        await mirror.WaitForStatusAsync("live", s_long);
        await LiveMirrorTests.CenterOfAsync(attempt, "#email");
        var page = attempt.ActivePage!;
        var seen = Boxes(await WaitForFieldsAsync(mirror, m => Boxes(m).Length == 2, "the two boxes"))[1];
        await mirror.SendAsync(new { t = "focus", id = Id(seen) });
        await PingAsync(mirror);

        // Before anything is typed, the page puts another box just like it in its place, and focuses
        // that one: what the phone sends now would land in a box it never tapped (#230).
        await page.EvaluateExpressionAsync("""
            (() => {
              const twin = Object.assign(document.createElement('input'), { id: 'twin', name: 'password', type: 'password', placeholder: 'Password' });
              document.getElementById('password').replaceWith(twin);
              twin.focus();
            })(); 0
            """);
        var twin = Boxes(await WaitForFieldsAsync(mirror, m => Boxes(m) is [_, var b] && Id(b) != Id(seen), "the box in its place"))[1];
        Assert.Equal(
            (Str(seen, "k"), Str(seen, "t"), Str(seen, "l"), seen.GetProperty("x").GetDouble(), seen.GetProperty("y").GetDouble()),
            (Str(twin, "k"), Str(twin, "t"), Str(twin, "l"), twin.GetProperty("x").GetDouble(), twin.GetProperty("y").GetDouble()));
        await mirror.SendAsync(new { t = "value", v = "typed" });
        await PingAsync(mirror);

        Assert.Equal("", await page.EvaluateExpressionAsync<string>("document.getElementById('twin').value"));
    }

    [ChromiumFact]
    public async Task A_box_whose_element_left_the_page_is_typed_into_no_more_even_when_the_read_that_found_it_gone_was_overlapped()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        var client = host.NewClient();
        var attempt = await StartAsync(host, client);
        await using var mirror = await client.OpenMirrorAsync(attempt.Id);
        await mirror.WaitForStatusAsync("live", s_long);
        await LiveMirrorTests.CenterOfAsync(attempt, "#email");
        var page = attempt.ActivePage!;
        var seen = Id(Boxes(await WaitForFieldsAsync(mirror, m => Boxes(m).Length == 2, "the two boxes"))[1]);
        await mirror.SendAsync(new { t = "focus", id = seen });
        await PingAsync(mirror);

        // The read that first finds the box gone is overlapped by typing, so it lets go of nothing; the
        // reads after it are held back, as a slow page holds them, so none does either.
        var reads = 0;
        var overlapped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        attempt.FieldReader = async p =>
        {
            if (overlapped.Task.IsCompleted) await held.Task;
            var read = await MirrorFields.ReadAsync(p);
            Interlocked.Increment(ref reads);
            if (!overlapped.Task.IsCompleted && MirrorFields.ForPhone(read).All(b => b.Id != seen))
            {
                await attempt.HandleInputAsync(new ValueInput(""));
                overlapped.TrySetResult();
            }
            return read;
        };
        try
        {
            await LiveMirrorTests.WaitForAsync(() => Task.FromResult(Volatile.Read(ref reads) >= 1), TimeSpan.FromSeconds(20));
            await page.EvaluateExpressionAsync("""
                (() => {
                  const twin = Object.assign(document.createElement('input'), { id: 'twin', name: 'password', type: 'password', placeholder: 'Password' });
                  document.getElementById('password').replaceWith(twin);
                  twin.focus();
                })(); 0
                """);
            await overlapped.Task.WaitAsync(TimeSpan.FromSeconds(20));

            // Sent before the phone heard: the box is no longer on the page, so nothing is typed (#230).
            await mirror.SendAsync(new { t = "value", v = "typed" });
            await PingAsync(mirror);
            Assert.Equal("", await page.EvaluateExpressionAsync<string>("document.getElementById('twin').value"));
        }
        finally
        {
            held.TrySetResult();
        }
    }

    [ChromiumFact]
    public async Task A_box_whose_element_left_the_page_and_came_back_empty_is_not_said_to_be_emptied()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        var client = host.NewClient();
        var attempt = await StartAsync(host, client);
        await using var mirror = await client.OpenMirrorAsync(attempt.Id);
        await mirror.WaitForStatusAsync("live", s_long);
        await LiveMirrorTests.CenterOfAsync(attempt, "#email");
        var page = attempt.ActivePage!;
        var password = Id(Boxes(await WaitForFieldsAsync(mirror, m => Boxes(m).Length == 2, "the two boxes"))[1]);
        await mirror.SendAsync(new { t = "focus", id = password });
        await mirror.SendAsync(new { t = "value", v = "ab" });
        await LiveMirrorTests.WaitForAsync(async () => await page.EvaluateExpressionAsync<string>("document.getElementById('password').value") == "ab",
            TimeSpan.FromSeconds(20));
        await PingAsync(mirror);

        // The page takes the box away, so the phone, told the boxes without it, leaves its own, and
        // later puts the same element back, empty (#230).
        await page.EvaluateExpressionAsync("window.__kept = document.getElementById('password'); window.__kept.remove(); 0");
        await WaitForFieldsAsync(mirror, m => Boxes(m).All(b => Id(b) != password), "the boxes without it");
        await page.EvaluateExpressionAsync("window.__kept.value = ''; document.getElementById('submit').before(window.__kept); 0");
        await WaitForFieldsAsync(mirror, m => Boxes(m).Any(b => Id(b) == password), "the box back");

        // The phone's box for it is a new, empty one: it is not told the page emptied it.
        var reads = 0;
        attempt.FieldReader = async p =>
        {
            Interlocked.Increment(ref reads);
            return await MirrorFields.ReadAsync(p);
        };
        await LiveMirrorTests.WaitForAsync(() => Task.FromResult(Volatile.Read(ref reads) >= 3), TimeSpan.FromSeconds(20));
        Assert.DoesNotContain(mirror.Messages, m => m.GetProperty("t").GetString() == "emptied");
    }

    [ChromiumFact]
    public async Task A_number_box_holding_what_is_not_a_number_yet_is_not_taken_for_one_the_page_emptied()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        var client = host.NewClient();
        var attempt = await StartAsync(host, client);
        await using var mirror = await client.OpenMirrorAsync(attempt.Id);
        await mirror.WaitForStatusAsync("live", s_long);
        await LiveMirrorTests.CenterOfAsync(attempt, "#email");
        var page = attempt.ActivePage!;
        await page.EvaluateExpressionAsync("document.querySelector('form').insertAdjacentHTML('afterbegin', '<input id=\"amount\" type=\"number\" placeholder=\"Amount\">'); 0");
        var amount = Id(Boxes(await WaitForFieldsAsync(mirror, m => Boxes(m).Any(b => Str(b, "l") == "Amount"), "the number box")).Single(b => Str(b, "l") == "Amount"));

        // A minus sign, the start of a negative number: the page's box reads as holding no number at all.
        await mirror.SendAsync(new { t = "focus", id = amount });
        await mirror.SendAsync(new { t = "value", v = "-" });
        await LiveMirrorTests.WaitForAsync(async () => await page.EvaluateExpressionAsync<bool>("document.getElementById('amount').validity.badInput"),
            TimeSpan.FromSeconds(20));
        await mirror.SendAsync(new { t = "blur" });

        // Which is not an empty box: the phone is told it holds something, and nothing is said emptied (#230).
        var shown = await WaitForFieldsAsync(mirror, m => Boxes(m).Any(b => Id(b) == amount && b.GetProperty("n").GetInt32() == -1), "the box holding something");
        Assert.False(Boxes(shown).Single(b => Id(b) == amount).TryGetProperty("v", out _));
        var reads = 0;
        attempt.FieldReader = async p =>
        {
            Interlocked.Increment(ref reads);
            return await MirrorFields.ReadAsync(p);
        };
        await LiveMirrorTests.WaitForAsync(() => Task.FromResult(Volatile.Read(ref reads) >= 3), TimeSpan.FromSeconds(20));
        Assert.DoesNotContain(mirror.Messages, m => m.GetProperty("t").GetString() == "emptied");
    }

    [ChromiumFact]
    public async Task A_read_of_the_boxes_that_typing_overlapped_never_says_the_box_was_emptied()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        var client = host.NewClient();
        var attempt = await StartAsync(host, client);
        await using var mirror = await client.OpenMirrorAsync(attempt.Id);
        await mirror.WaitForStatusAsync("live", s_long);
        await LiveMirrorTests.CenterOfAsync(attempt, "#email");
        var page = attempt.ActivePage!;
        var password = Id(Boxes(await WaitForFieldsAsync(mirror, m => Boxes(m).Length == 2, "the two boxes"))[1]);
        await mirror.SendAsync(new { t = "focus", id = password });
        await PingAsync(mirror);

        // A read that finds the box empty, as the tap left it, and the phone's text typed while that
        // read is on its way: what it found is older than what was typed (#230).
        var overlapped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var after = 0;
        attempt.FieldReader = async p =>
        {
            var read = await MirrorFields.ReadAsync(p);
            if (!overlapped.Task.IsCompleted)
            {
                await attempt.HandleInputAsync(new ValueInput("secret"));
                overlapped.TrySetResult();
            }
            else
            {
                Interlocked.Increment(ref after);
            }
            return read;
        };
        await overlapped.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await LiveMirrorTests.WaitForAsync(() => Task.FromResult(Volatile.Read(ref after) >= 2), TimeSpan.FromSeconds(20));

        Assert.DoesNotContain(mirror.Messages, m => m.GetProperty("t").GetString() == "emptied");
        Assert.Equal("secret", await page.EvaluateExpressionAsync<string>("document.getElementById('password').value"));
    }

    // ---------------------------------------------------------------- helpers

    private static async Task<LiveSignInAttempt> StartAsync(SignInTestHost host, ConnectClient client)
    {
        host.Completer.Add("p1", "stub");
        await client.SignInAsync();
        var (started, _) = await client.StartSignInAsync("p1");
        return LiveMirrorTests.Attempt(host, started);
    }

    /// <summary>A pong comes after every input sent before the ping has been replayed: the server handles them in order.</summary>
    private static async Task PingAsync(MirrorClient mirror)
    {
        var pongs = mirror.Messages.Count(m => m.GetProperty("t").GetString() == "pong");
        await mirror.SendAsync(new { t = "ping" });
        await LiveMirrorTests.WaitForAsync(() => Task.FromResult(mirror.Messages.Count(m => m.GetProperty("t").GetString() == "pong") > pongs),
            TimeSpan.FromSeconds(30));
    }

    private static bool IsFields(JsonElement m) => m.GetProperty("t").GetString() == "fields";

    private static JsonElement[] Boxes(JsonElement m) => [.. m.GetProperty("f").EnumerateArray()];

    private static string? FocusedKind(JsonElement m) => m.GetProperty("fk").GetString();

    private static string? Str(JsonElement box, string name) => box.TryGetProperty(name, out var v) ? v.GetString() : null;

    /// <summary>The id of the box's element, which a focus names it by.</summary>
    private static string Id(JsonElement box) => box.GetProperty("id").GetString()!;

    private static Task<JsonElement> WaitForFieldsAsync(MirrorClient mirror, Func<JsonElement, bool> what, string description) =>
        mirror.WaitForAsync(m => IsFields(m) && what(m), s_long, description);

    private static void AssertCentredOn((double X, double Y) expected, JsonElement box)
    {
        var x = box.GetProperty("x").GetDouble() + (box.GetProperty("w").GetDouble() / 2);
        var y = box.GetProperty("y").GetDouble() + (box.GetProperty("h").GetDouble() / 2);
        Assert.InRange(x, expected.X - 0.01, expected.X + 0.01);
        Assert.InRange(y, expected.Y - 0.01, expected.Y + 0.01);
    }
}
