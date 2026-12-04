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

        // The page moves the focus itself (as a site does after "Next"): the phone hears it, and the
        // boxes keep their generation, because they have not moved.
        await attempt.ActivePage!.EvaluateExpressionAsync("document.getElementById('email').focus(); 0");
        var refocused = await WaitForFieldsAsync(mirror, m => FocusedKind(m) == "username", "the email box focused");
        Assert.Equal(fields.GetProperty("g").GetInt32(), refocused.GetProperty("g").GetInt32());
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
        await mirror.SendAsync(new { t = "focus", g = fields.GetProperty("g").GetInt32(), i = code.GetProperty("i").GetInt32() });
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

        await mirror.SendAsync(new { t = "focus", g = fields.GetProperty("g").GetInt32(), i = 0 });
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

        await mirror.SendAsync(new { t = "focus", g = fields.GetProperty("g").GetInt32(), i = 0 });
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
        await mirror.SendAsync(new { t = "focus", g = fields.GetProperty("g").GetInt32(), i = 1 });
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
        await mirror.SendAsync(new { t = "focus", g = fields.GetProperty("g").GetInt32(), i = 0 });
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

        // The phone typed into a box from a list the page has since replaced: the person is told,
        // and an Enter would submit the form without what they typed.
        await mirror.SendAsync(new { t = "focus", g = 9999, i = 0 });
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
    public async Task A_focus_from_a_list_the_page_has_changed_since_goes_to_that_box_where_it_is_now_or_is_lost()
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
        var seen = (await WaitForFieldsAsync(mirror, m => Boxes(m) is [var e, _] && Str(e, "v") == "keep@example.test", "the email box filled in")).GetProperty("g").GetInt32();

        // An error above the form pushes it down a box: the email box is where the password box was
        // when the phone tapped it. The tap still goes to the password box, where it is now.
        await page.EvaluateExpressionAsync("""
            (() => {
              const shift = document.getElementById('password').getBoundingClientRect().top - document.getElementById('email').getBoundingClientRect().top;
              document.body.insertAdjacentHTML('afterbegin', `<div style="height:${shift}px;margin:0">Wrong password</div>`);
            })(); 0
            """);
        var moved = (await WaitForFieldsAsync(mirror, m => m.GetProperty("g").GetInt32() > seen, "the boxes moved")).GetProperty("g").GetInt32();
        await mirror.SendAsync(new { t = "focus", g = seen, i = 1 });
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
        await WaitForFieldsAsync(mirror, m => m.GetProperty("g").GetInt32() > moved, "the code box");
        var losts = mirror.Messages.Count(m => m.GetProperty("t").GetString() == "lost");
        await mirror.SendAsync(new { t = "focus", g = moved, i = 1 });
        await mirror.SendAsync(new { t = "value", v = "pw-2" });
        await PingAsync(mirror);
        Assert.Equal(losts + 1, mirror.Messages.Count(m => m.GetProperty("t").GetString() == "lost"));
        Assert.Equal(("keep@example.test", "123"), (await ValueOfAsync("email"), await ValueOfAsync("code")));
    }

    [ChromiumFact]
    public async Task A_focus_from_an_older_list_on_one_of_several_boxes_alike_is_lost_not_guessed()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        var client = host.NewClient();
        var attempt = await StartAsync(host, client);
        await using var mirror = await client.OpenMirrorAsync(attempt.Id);
        await mirror.WaitForStatusAsync("live", s_long);
        await LiveMirrorTests.CenterOfAsync(attempt, "#email");
        var page = attempt.ActivePage!;
        // Boxes nothing tells apart: no type, name or label, as split code boxes often are.
        await page.EvaluateExpressionAsync("document.querySelector('form').innerHTML = '<input id=\"a\"><input id=\"b\">'; 0");
        var seen = (await WaitForFieldsAsync(mirror, m => Boxes(m) is [var a, var b] && Str(a, "l") == "" && Str(b, "l") == "", "two boxes alike"))
            .GetProperty("g").GetInt32();

        // Another box like them appears above them: where the box the phone tapped was is now the box above it.
        await page.EvaluateExpressionAsync("document.querySelector('form').insertAdjacentHTML('afterbegin', '<input id=\"c\">'); 0");
        await WaitForFieldsAsync(mirror, m => Boxes(m).Length == 3, "the third box");
        await mirror.SendAsync(new { t = "focus", g = seen, i = 1 });
        await mirror.SendAsync(new { t = "value", v = "typed" });

        await mirror.WaitForAsync(m => m.GetProperty("t").GetString() == "lost", TimeSpan.FromSeconds(20), "the box lost");
        await PingAsync(mirror);
        string[] empty = ["", "", ""];
        Assert.Equal(empty, await page.EvaluateExpressionAsync<string[]>("['a', 'b', 'c'].map(id => document.getElementById(id).value)"));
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
        var seen = (await WaitForFieldsAsync(mirror, m => Boxes(m).Length == 2, "the two boxes")).GetProperty("g").GetInt32();
        await mirror.SendAsync(new { t = "focus", g = seen, i = 1 });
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

        // The phone is told which of its boxes that was, in the list that shows it empty.
        var emptied = await mirror.WaitForAsync(m => m.GetProperty("t").GetString() == "emptied", TimeSpan.FromSeconds(20), "the box emptied");
        var (g, i) = (emptied.GetProperty("g").GetInt32(), emptied.GetProperty("i").GetInt32());
        Assert.True(g > seen, $"The list the page changed is generation {g}; the phone tapped generation {seen}.");
        Assert.Equal(1, i);
        Assert.Contains(mirror.Messages, m => IsFields(m) && m.GetProperty("g").GetInt32() == g && Boxes(m)[1].GetProperty("n").GetInt32() == 0);
        Assert.False(string.IsNullOrWhiteSpace(emptied.GetProperty("msg").GetString()));

        // What the phone sends before it hears is not added to the page's box: it is let go until a tap.
        await mirror.SendAsync(new { t = "value", v = "wrong-1x" });
        await PingAsync(mirror);
        Assert.Equal("", await PasswordAsync());

        // A box the phone has left is still watched: the page's own Sign in button, tapped on the
        // picture, fails the same way once the phone's box has been left.
        int Emptieds() => mirror.Messages.Count(m => m.GetProperty("t").GetString() == "emptied");
        var before = Emptieds();
        await mirror.SendAsync(new { t = "focus", g, i = 1 });
        await mirror.SendAsync(new { t = "value", v = "wrong-2" });
        await LiveMirrorTests.WaitForAsync(async () => await PasswordAsync() == "wrong-2", TimeSpan.FromSeconds(20));
        await mirror.SendAsync(new { t = "blur" });
        // Left twice over (a blur repeated without a focus between) is still left with text in it.
        await mirror.SendAsync(new { t = "blur" });
        await PingAsync(mirror);
        await page.EvaluateExpressionAsync("document.getElementById('password').value = ''; 0");
        await LiveMirrorTests.WaitForAsync(() => Task.FromResult(Emptieds() > before), TimeSpan.FromSeconds(20));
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
