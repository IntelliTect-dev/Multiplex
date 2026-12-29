using System.Text;
using System.Text.Json.Serialization;
using Multiplex.Tests.Identity;
using Multiplex.Server.SignIn;
using PuppeteerSharp;

namespace Multiplex.Tests.SignIn;

/// <summary>
/// The whole connect flow as a phone sees it: a second Chromium, emulating a touch phone and
/// signed in to Multiplex, opens the real connect pages over real HTTP, starts the sign-in and
/// types into the site's own text boxes, which the page lays over the mirrored picture (#224).
/// Covers the page's script, CSP, cookies and the WebSocket on Kestrel. Set
/// MULTIPLEX_SIGNIN_SCREENSHOTS to a folder to keep screenshots.
/// </summary>
[Collection(SignInBrowserCollection.Name)]
public sealed class PhoneBrowserTests
{
    private static readonly TimeSpan s_long = TimeSpan.FromSeconds(90);

    /// <summary>The sign-in's own debug lines, which a failed flow prints: why an input was not replayed, for one.</summary>
    private const string DebugSignInLog = "Logging:LogLevel:Multiplex.Server.SignIn";

    [ChromiumFact]
    public async Task Phone_signs_in_through_the_connect_pages_and_lands_back_in_the_client()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl, Settings = { [DebugSignInLog] = "Debug" } });
        await using var phone = await Phone.OpenAsync(host);

        await phone.RunAsync(async step =>
        {
            var page = phone.Page;
            // Connect page: who is asking, for whom, and the button that starts the site's sign-in.
            await page.GoToAsync(new Uri(phone.BaseUrl, "/connect/stub?p=p1").AbsoluteUri);
            var connectPage = await page.GetContentAsync();
            Assert.Contains("wants to use your", connectPage);
            Assert.Contains(TestPeople.Owner, connectPage);
            await ScreenshotAsync(page, "1-connect");
            await Task.WhenAll(page.WaitForNavigationAsync(), TapAsync(page, "main form[action^='/connect/stub/start'] button[type=submit]"));

            // Live page: wait for a mirrored frame that matches the size the phone asked for.
            step("live page: first frame");
            Assert.Contains("/connect/stub/live?a=", page.Url);
            var attempt = host.Get<LiveSignInRegistry>().FindForPending("p1")!;
            await WaitForFrameAsync(page);
            step("live page: frame fitted to the phone");
            await LiveMirrorTests.WaitForAsync(async () =>
            {
                var remote = await attempt.ActivePage!.EvaluateExpressionAsync<double>("innerWidth / innerHeight");
                var shown = await page.EvaluateExpressionAsync<double>("(() => { const i = document.getElementById('screen'); return i.naturalWidth / i.naturalHeight; })()");
                return Math.Abs(remote - shown) < 0.02;
            });
            await ScreenshotAsync(page, "2-live");
            Assert.Equal(0, await page.EvaluateExpressionAsync<int>("document.documentElement.scrollWidth - innerWidth")); // no sideways scroll
            // The remote viewport was fitted to the phone, so the whole mirrored page is on screen
            // (swipes on the mirror scroll the remote page, not ours).
            Assert.True(await page.EvaluateExpressionAsync<bool>(
                "(() => { const r = document.getElementById('screen').getBoundingClientRect(); return r.bottom <= innerHeight + 2 && Math.abs(r.width - innerWidth) < 2; })()"),
                "The mirror must fill the phone's width and fit its height.");
            Assert.Equal(390, await attempt.ActivePage!.EvaluateExpressionAsync<int>("innerWidth"));

            // The site's own boxes, as real text boxes over the picture, typed for a password manager.
            step("the page's boxes laid over the picture");
            await LiveMirrorTests.WaitForAsync(async () => await page.EvaluateExpressionAsync<int>("document.querySelectorAll('#fields input').length") == 2);
            Assert.Equal("on", await page.EvaluateExpressionAsync<string>("document.getElementById('fields').getAttribute('autocomplete')"));
            // Never submitted, but a form that were would carry a password in a POST body, not in the URL.
            Assert.Equal("post", await page.EvaluateExpressionAsync<string>("document.getElementById('fields').method"));
            var boxes = await page.EvaluateExpressionAsync<Overlay[]>(
                "[...document.querySelectorAll('#fields input')].map(i => { const r = i.getBoundingClientRect(); return { type: i.type, autocomplete: i.getAttribute('autocomplete'), name: i.name, describedBy: i.getAttribute('aria-describedby'), x: r.left + r.width / 2, y: r.top + r.height / 2 }; })");
            Assert.Equal(("email", "username", "username", "type-warning"), (boxes[0].Type, boxes[0].Autocomplete, boxes[0].Name, boxes[0].DescribedBy));
            Assert.Equal(("password", "current-password", "password", "type-warning"), (boxes[1].Type, boxes[1].Autocomplete, boxes[1].Name, boxes[1].DescribedBy));
            AssertNear(await MirrorPointAsync(page, attempt, "#email"), boxes[0]);
            AssertNear(await MirrorPointAsync(page, attempt, "#password"), boxes[1]);

            // The separate type-here box is a fallback behind "Keyboard", masked until "Show" (#110).
            step("the fallback type-here box");
            Assert.True(await page.EvaluateExpressionAsync<bool>("document.getElementById('fallback').hidden"));
            await TapAsync(page, "#kbd");
            Assert.False(await page.EvaluateExpressionAsync<bool>("document.getElementById('fallback').hidden"));
            Assert.Equal("password", await TypeOfFallbackAsync(page));

            step("typing the email into the page's own box");
            await TapAsync(page, "#fields input[name=username]");
            await page.Keyboard.TypeAsync(StubLoginSite.Email);
            await LiveMirrorTests.WaitForAsync(async () =>
                await attempt.ActivePage!.EvaluateExpressionAsync<string>("document.getElementById('email').value") == StubLoginSite.Email);
            // The page's focused box is not a password: the fallback shows what is typed into it.
            await LiveMirrorTests.WaitForAsync(async () => await TypeOfFallbackAsync(page) == "text");

            step("typing the password into the page's own box");
            await TapAsync(page, "#fields input[name=password]");
            // The page's focused box is a password: the fallback masks itself, and "Show" still overrides it.
            await LiveMirrorTests.WaitForAsync(async () => await TypeOfFallbackAsync(page) == "password");
            await TapAsync(page, "#show");
            Assert.Equal("text", await TypeOfFallbackAsync(page));
            await TapAsync(page, "#show");
            Assert.Equal("password", await TypeOfFallbackAsync(page));
            Assert.Equal("password", await page.EvaluateExpressionAsync<string>("document.activeElement.name"));
            await page.Keyboard.TypeAsync(StubLoginSite.Password);
            await ScreenshotAsync(page, "3-typing");
            await page.Keyboard.PressAsync("Enter");

            step("back to the client");
            await LiveMirrorTests.WaitForAsync(() => Task.FromResult(page.Url.StartsWith("https://client.example.test/callback?code=code-for-p1", StringComparison.Ordinal)), s_long);
            await ScreenshotAsync(page, "4-back-in-client");

            step("checks");
            var completed = Assert.Single(host.Completer.Completed);
            Assert.Equal(TestPeople.OwnerOf(), completed.Owner);
            Assert.Equal(StubLoginSite.AccountId, completed.Account?.AccountId);
        });
    }

    [ChromiumFact]
    public async Task A_box_the_page_swaps_for_another_in_the_same_place_starts_empty_and_takes_only_what_is_typed_into_it()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl, Settings = { [DebugSignInLog] = "Debug" } });
        await using var phone = await Phone.OpenAsync(host);

        await phone.RunAsync(async step =>
        {
            var page = phone.Page;
            await page.GoToAsync(new Uri(phone.BaseUrl, "/connect/stub?p=p1").AbsoluteUri);
            await Task.WhenAll(page.WaitForNavigationAsync(), TapAsync(page, "main form[action^='/connect/stub/start'] button[type=submit]"));
            var attempt = host.Get<LiveSignInRegistry>().FindForPending("p1")!;
            await WaitForFrameAsync(page);
            await LiveMirrorTests.WaitForAsync(async () => await page.EvaluateExpressionAsync<int>("document.querySelectorAll('#fields input').length") == 2);
            var remote = attempt.ActivePage!;

            step("typing the email");
            await TapAsync(page, "#fields input[name=username]");
            await page.Keyboard.TypeAsync(StubLoginSite.Email);
            await LiveMirrorTests.WaitForAsync(async () => await remote.EvaluateExpressionAsync<string>("document.getElementById('email').value") == StubLoginSite.Email);

            // The site's next step, straight away: its password box where the email box was.
            step("the page swaps the email box for a password box");
            await remote.EvaluateExpressionAsync("""
                (() => {
                  document.getElementById('password').remove();
                  const next = Object.assign(document.createElement('input'), { id: 'next', type: 'password', placeholder: 'Password' });
                  document.getElementById('email').replaceWith(next);
                })(); 0
                """);
            await LiveMirrorTests.WaitForAsync(async () => await page.EvaluateExpressionAsync<bool>(
                "(() => { const all = document.querySelectorAll('#fields input'); return all.length === 1 && all[0].type === 'password'; })()"));

            step("typing the password into the new box");
            await TapAsync(page, "#fields input[name=password]");
            await page.Keyboard.TypeAsync("pw");
            try
            {
                await LiveMirrorTests.WaitForAsync(async () => await remote.EvaluateExpressionAsync<string>("document.getElementById('next').value") == "pw",
                    TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                Assert.Equal("pw", await remote.EvaluateExpressionAsync<string>("document.getElementById('next').value"));
            }

            // Another element in its place: the phone's box, though it is the one being typed in, goes
            // with the element it stood for, and the new element's box starts empty (#230).
            step("the page swaps the password box for one with another label");
            await remote.EvaluateExpressionAsync("""
                (() => {
                  const confirm = Object.assign(document.createElement('input'), { id: 'confirm', type: 'password', placeholder: 'Confirm password' });
                  document.getElementById('next').replaceWith(confirm);
                })(); 0
                """);
            await LiveMirrorTests.WaitForAsync(async () => await page.EvaluateExpressionAsync<bool>(
                "(() => { const b = document.querySelector('#fields input'); return b.getAttribute('aria-label') === 'Confirm password' && document.activeElement !== b && b.value === ''; })()"),
                TimeSpan.FromSeconds(10));

            step("typing into the box that replaced it");
            await TapAsync(page, "#fields input[name=password]");
            await page.Keyboard.TypeAsync("pw2");
            await LiveMirrorTests.WaitForAsync(async () => await remote.EvaluateExpressionAsync<string>("document.getElementById('confirm').value") == "pw2",
                TimeSpan.FromSeconds(10));
        });
    }

    [ChromiumFact]
    public async Task A_box_whose_label_the_page_changes_as_it_takes_the_focus_is_still_the_one_typed_in()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl, Settings = { [DebugSignInLog] = "Debug" } });
        await using var phone = await Phone.OpenAsync(host);

        await phone.RunAsync(async step =>
        {
            var page = phone.Page;
            await page.GoToAsync(new Uri(phone.BaseUrl, "/connect/stub?p=p1").AbsoluteUri);
            await Task.WhenAll(page.WaitForNavigationAsync(), TapAsync(page, "main form[action^='/connect/stub/start'] button[type=submit]"));
            var attempt = host.Get<LiveSignInRegistry>().FindForPending("p1")!;
            await WaitForFrameAsync(page);
            await LiveMirrorTests.WaitForAsync(async () => await page.EvaluateExpressionAsync<int>("document.querySelectorAll('#fields input').length") == 2);
            var remote = attempt.ActivePage!;
            Task<string> PasswordAsync() => remote.EvaluateExpressionAsync<string>("document.getElementById('password').value");
            // Some pages clear a box's placeholder, which is its label here, as it takes the focus.
            await remote.EvaluateExpressionAsync("document.getElementById('password').addEventListener('focus', e => { e.target.placeholder = ''; }); 0");

            step("typing into the box");
            await TapAsync(page, "#fields input[name=password]");
            await page.Keyboard.TypeAsync("abc");
            await LiveMirrorTests.WaitForAsync(async () => await PasswordAsync() == "abc", TimeSpan.FromSeconds(10));
            await LiveMirrorTests.WaitForAsync(async () =>
                await page.EvaluateExpressionAsync<string>("document.querySelector('#fields input[name=password]').getAttribute('aria-label')") == "password",
                TimeSpan.FromSeconds(10));

            // The same box with another label: the phone's box is not left, and typing goes on.
            step("typing on, after the label went");
            Assert.True(await page.EvaluateExpressionAsync<bool>("document.activeElement === document.querySelector('#fields input[name=password]')"),
                "The phone's box was left, though only the page's label for it changed.");
            await page.Keyboard.TypeAsync("def");
            await LiveMirrorTests.WaitForAsync(async () => await PasswordAsync() == "abcdef", TimeSpan.FromSeconds(10));
        });
    }

    [ChromiumFact]
    public async Task A_box_the_phone_has_left_keeps_what_was_typed_into_it_when_the_page_changes_its_label()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl, Settings = { [DebugSignInLog] = "Debug" } });
        await using var phone = await Phone.OpenAsync(host);

        await phone.RunAsync(async step =>
        {
            var page = phone.Page;
            var remote = await StartLiveAsync(phone, host);
            Task<string> PhonePasswordAsync() => page.EvaluateExpressionAsync<string>("document.querySelector('#fields input[name=password]').value");

            step("the email");
            await TapAsync(page, "#fields input[name=username]");
            await page.Keyboard.TypeAsync(StubLoginSite.Email);

            // A box the page adds above it, while it is typed in, is put before it in the phone's
            // list too, but the box being typed in is not moved: Enter on it still goes to the box
            // after it in the page's order.
            step("a box added above, then Enter to the password box");
            await remote.EvaluateExpressionAsync("""
                (() => {
                  const nick = Object.assign(document.createElement('input'), { id: 'nick', placeholder: 'Nickname' });
                  document.querySelector('form').prepend(nick);
                })(); 0
                """);
            await LiveMirrorTests.WaitForAsync(async () => await page.EvaluateExpressionAsync<int>("document.querySelectorAll('#fields input').length") == 3,
                TimeSpan.FromSeconds(10));
            // In the page's order too, for the phone keyboard's own previous and next: the others are
            // put around the box being typed in, which stays where it is.
            Assert.Equal(["Nickname", "Email", "Password"],
                await page.EvaluateExpressionAsync<string[]>("[...document.querySelectorAll('#fields input')].map(i => i.getAttribute('aria-label'))"));
            Assert.Equal("username", await page.EvaluateExpressionAsync<string>("document.activeElement.name"));
            await page.Keyboard.PressAsync("Enter");
            await LiveMirrorTests.WaitForAsync(async () =>
                await page.EvaluateExpressionAsync<bool>("document.activeElement === document.querySelector('#fields input[name=password]')"));
            await page.Keyboard.TypeAsync("abc");
            await LiveMirrorTests.WaitForAsync(async () => await remote.EvaluateExpressionAsync<string>("document.getElementById('password').value") == "abc",
                TimeSpan.FromSeconds(10));

            step("leaving the password box");
            await TapAsync(page, "#fields input[name=username]");
            await LiveMirrorTests.WaitForAsync(async () => await remote.EvaluateExpressionAsync<string>("document.activeElement.id") == "email",
                TimeSpan.FromSeconds(10));

            // The same element with another label is the same box: what it was sent stays (#230).
            step("the page changes the label of the box the phone left");
            await remote.EvaluateExpressionAsync("document.getElementById('password').placeholder = 'Your password'; 0");
            await LiveMirrorTests.WaitForAsync(async () =>
                await page.EvaluateExpressionAsync<string>("document.querySelector('#fields input[name=password]').getAttribute('aria-label')") == "Your password",
                TimeSpan.FromSeconds(10));
            Assert.Equal("abc", await PhonePasswordAsync());

            step("the box, caught up");
            await Task.Delay(TimeSpan.FromSeconds(3.5));
            Assert.Equal("abc", await PhonePasswordAsync());
            Assert.Equal("abc", await remote.EvaluateExpressionAsync<string>("document.getElementById('password').value"));
        });
    }

    [ChromiumFact]
    public async Task A_box_whose_element_the_page_replaces_with_one_just_like_it_is_left_and_a_tap_types_into_the_new_one()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl, Settings = { [DebugSignInLog] = "Debug" } });
        await using var phone = await Phone.OpenAsync(host);

        await phone.RunAsync(async step =>
        {
            var page = phone.Page;
            var remote = await StartLiveAsync(phone, host);
            Task<string> PasswordAsync() => remote.EvaluateExpressionAsync<string>("document.getElementById('password').value");

            step("typing into the password box");
            await TapAsync(page, "#fields input[name=password]");
            var before = await page.EvaluateExpressionAsync<string>("document.querySelector('#fields input[name=password]').dataset.id");
            await page.Keyboard.TypeAsync("ab");
            await LiveMirrorTests.WaitForAsync(async () => await PasswordAsync() == "ab", TimeSpan.FromSeconds(10));

            // Same kind, label and place, and focused: only the element is new (#230).
            step("the page replaces the box with one just like it");
            await remote.EvaluateExpressionAsync("""
                (() => {
                  const old = document.getElementById('password');
                  const twin = old.cloneNode();
                  twin.value = '';
                  old.replaceWith(twin);
                  twin.focus();
                })(); 0
                """);
            await LiveMirrorTests.WaitForAsync(async () => await page.EvaluateExpressionAsync<bool>($$"""
                (() => {
                  const b = document.querySelector('#fields input[name=password]');
                  return document.querySelectorAll('#fields input').length === 2 && !!b && b.dataset.id !== '{{before}}'
                    && document.activeElement !== b && b.value === '';
                })()
                """), TimeSpan.FromSeconds(10));

            step("typing into the new box");
            await TapAsync(page, "#fields input[name=password]");
            await page.Keyboard.TypeAsync("x");
            await LiveMirrorTests.WaitForAsync(async () => await PasswordAsync() == "x", TimeSpan.FromSeconds(10));
        });
    }

    [ChromiumFact]
    public async Task A_number_box_holding_what_is_not_a_number_yet_keeps_it_on_the_phone_once_left()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl, Settings = { [DebugSignInLog] = "Debug" } });
        await using var phone = await Phone.OpenAsync(host);

        await phone.RunAsync(async step =>
        {
            var page = phone.Page;
            var remote = await StartLiveAsync(phone, host);
            await remote.EvaluateExpressionAsync("""
                (() => {
                  const amount = Object.assign(document.createElement('input'), { id: 'amount', type: 'number' });
                  amount.setAttribute('aria-label', 'Amount');
                  document.body.appendChild(amount);
                })(); 0
                """);
            await LiveMirrorTests.WaitForAsync(async () => await page.EvaluateExpressionAsync<int>("document.querySelectorAll('#fields input').length") == 3,
                TimeSpan.FromSeconds(10));

            // A minus sign, the start of a negative number: the page's box cannot say what it holds.
            step("a minus sign in the number box");
            await TapAsync(page, "#fields input[aria-label=Amount]");
            await page.Keyboard.TypeAsync("-");
            await LiveMirrorTests.WaitForAsync(async () => await remote.EvaluateExpressionAsync<bool>("document.getElementById('amount').validity.badInput"),
                TimeSpan.FromSeconds(10));

            step("leaving the number box");
            await TapAsync(page, "#fields input[name=username]");
            await Task.Delay(TimeSpan.FromSeconds(3.5));
            Assert.Equal("-", await page.EvaluateExpressionAsync<string>("document.querySelector('#fields input[aria-label=Amount]').value"));
            Assert.True(await page.EvaluateExpressionAsync<bool>("document.getElementById('toast').hidden"), "The page did not empty the box.");
        });
    }

    [ChromiumFact]
    public async Task A_box_the_page_turns_into_a_password_box_while_it_is_typed_in_hides_its_text_and_takes_the_rest()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl, Settings = { [DebugSignInLog] = "Debug" } });
        await using var phone = await Phone.OpenAsync(host);

        await phone.RunAsync(async step =>
        {
            var page = phone.Page;
            var remote = await StartLiveAsync(phone, host);
            await remote.EvaluateExpressionAsync("""
                (() => {
                  const later = Object.assign(document.createElement('input'), { id: 'later', placeholder: 'Nickname' });
                  document.body.appendChild(later);
                })(); 0
                """);
            await LiveMirrorTests.WaitForAsync(async () => await page.EvaluateExpressionAsync<int>("document.querySelectorAll('#fields input').length") == 3,
                TimeSpan.FromSeconds(10));
            const string Nickname = "document.querySelector('#fields input[aria-label=Nickname]')";
            Task<string> LaterAsync() => remote.EvaluateExpressionAsync<string>("document.getElementById('later').value");

            step("typing into a text box");
            await TapAsync(page, "#fields input[aria-label=Nickname]");
            Assert.Equal("text", await page.EvaluateExpressionAsync<string>(Nickname + ".type"));
            await page.Keyboard.TypeAsync("ab");
            await LiveMirrorTests.WaitForAsync(async () => await LaterAsync() == "ab", TimeSpan.FromSeconds(10));

            // Some pages make a box a password box once something is typed into it.
            step("the page makes it a password box");
            await remote.EvaluateExpressionAsync("document.getElementById('later').type = 'password'; 0");
            await LiveMirrorTests.WaitForAsync(async () => await page.EvaluateExpressionAsync<string>(Nickname + ".type") == "password",
                TimeSpan.FromSeconds(10));
            Assert.True(await page.EvaluateExpressionAsync<bool>("document.activeElement === " + Nickname),
                "The phone's box was left, though it is the same element of the page.");

            step("typing on");
            await page.Keyboard.TypeAsync("cd");
            await LiveMirrorTests.WaitForAsync(async () => await LaterAsync() == "abcd", TimeSpan.FromSeconds(10));
        });
    }

    [ChromiumFact]
    public async Task Word_heard_twice_that_the_page_emptied_a_box_keeps_what_was_typed_into_it_since()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl, Settings = { [DebugSignInLog] = "Debug" } });
        await using var phone = await Phone.OpenAsync(host);
        await RecordSocketsAsync(phone.Page);

        await phone.RunAsync(async step =>
        {
            var page = phone.Page;
            var remote = await StartLiveAsync(phone, host);
            await TypeAPasswordThePageEmptiesAsync(page, remote, step);

            step("typing it again");
            await TapAsync(page, "#fields input[name=password]");
            await page.Keyboard.TypeAsync("new");
            await LiveMirrorTests.WaitForAsync(async () => await RemotePasswordAsync(remote) == "new", TimeSpan.FromSeconds(10));

            // The same word again, as the server sends it to a tap it refused before the phone had
            // heard: it was heard already, so what was typed since stays (#230).
            step("the same word again");
            var id = await page.EvaluateExpressionAsync<string>(PhonePassword + ".dataset.id");
            await page.EvaluateExpressionAsync($$"""
                window.__sockets.at(-1).onmessage({ data: JSON.stringify({ t: 'emptied', id: '{{id}}', n: 1, msg: 'The page emptied that box. Tap it to type again.' }) }); 0
                """);
            Assert.True(await page.EvaluateExpressionAsync<bool>($"document.activeElement === {PhonePassword} && {PhonePassword}.value === 'new'"),
                "The box was emptied again by a word already heard.");
        });
    }

    [ChromiumFact]
    public async Task A_phone_page_opened_again_types_into_the_box_the_page_emptied_with_one_tap()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl, Settings = { [DebugSignInLog] = "Debug" } });
        await using var phone = await Phone.OpenAsync(host);

        await phone.RunAsync(async step =>
        {
            var page = phone.Page;
            var remote = await StartLiveAsync(phone, host);
            await TypeAPasswordThePageEmptiesAsync(page, remote, step);

            // A new page has heard no word yet, so the server turns its tap away and tells it. Its box
            // holds nothing to take back, so it taps again by itself, and no toast is shown (#230).
            step("the phone page opened again");
            await page.ReloadAsync();
            await WaitForFrameAsync(page);
            await LiveMirrorTests.WaitForAsync(async () => await page.EvaluateExpressionAsync<int>("document.querySelectorAll('#fields input').length") == 2);
            await remote.EvaluateExpressionAsync("document.activeElement.blur(); 0");
            await TapAsync(page, "#fields input[name=password]");
            // The server's click on the box: a tap it turned away clicks nothing.
            await LiveMirrorTests.WaitForAsync(async () => await remote.EvaluateExpressionAsync<string>("document.activeElement.id") == "password",
                TimeSpan.FromSeconds(10));
            await page.Keyboard.TypeAsync("new");
            await LiveMirrorTests.WaitForAsync(async () => await RemotePasswordAsync(remote) == "new", TimeSpan.FromSeconds(10));
            Assert.True(await page.EvaluateExpressionAsync<bool>("document.getElementById('toast').hidden"), "A toast was shown for a box that held nothing.");
        });
    }

    private const string PhonePassword = "document.querySelector('#fields input[name=password]')";

    private static Task<string> RemotePasswordAsync(IPage remote) => remote.EvaluateExpressionAsync<string>("document.getElementById('password').value");

    /// <summary>A password typed, the box left, and then emptied by the page, which the phone is told.</summary>
    private static async Task TypeAPasswordThePageEmptiesAsync(IPage page, IPage remote, Action<string> step)
    {
        step("a password, then the page empties it");
        await TapAsync(page, "#fields input[name=password]");
        await page.Keyboard.TypeAsync("old");
        await LiveMirrorTests.WaitForAsync(async () => await RemotePasswordAsync(remote) == "old", TimeSpan.FromSeconds(10));
        // Done on the phone's keyboard: the box is left, and no other is tapped.
        await page.EvaluateExpressionAsync("document.activeElement.blur(); 0");
        await remote.EvaluateExpressionAsync("document.getElementById('password').value = ''; 0");
        await LiveMirrorTests.WaitForAsync(async () => await page.EvaluateExpressionAsync<bool>(
            $"(() => {{ const t = document.getElementById('toast'); return !t.hidden && t.textContent.includes('emptied that box') && {PhonePassword}.value === ''; }})()"),
            TimeSpan.FromSeconds(10));
    }

    [ChromiumFact]
    public async Task A_box_the_phone_has_left_shows_what_the_page_holds_once_caught_up_even_when_nothing_else_changes()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl, Settings = { [DebugSignInLog] = "Debug" } });
        await using var phone = await Phone.OpenAsync(host);

        await phone.RunAsync(async step =>
        {
            var page = phone.Page;
            await page.GoToAsync(new Uri(phone.BaseUrl, "/connect/stub?p=p1").AbsoluteUri);
            await Task.WhenAll(page.WaitForNavigationAsync(), TapAsync(page, "main form[action^='/connect/stub/start'] button[type=submit]"));
            var attempt = host.Get<LiveSignInRegistry>().FindForPending("p1")!;
            await WaitForFrameAsync(page);
            await LiveMirrorTests.WaitForAsync(async () => await page.EvaluateExpressionAsync<int>("document.querySelectorAll('#fields input').length") == 2);
            var remote = attempt.ActivePage!;

            step("the email, then the password box");
            await TapAsync(page, "#fields input[name=username]");
            await page.Keyboard.TypeAsync(StubLoginSite.Email);
            await LiveMirrorTests.WaitForAsync(async () => await remote.EvaluateExpressionAsync<string>("document.getElementById('email').value") == StubLoginSite.Email);
            await TapAsync(page, "#fields input[name=password]");
            // Moments after the email was sent, while the phone still waits for the list to show it,
            // the page empties the email box; nothing on the page changes after that.
            await remote.EvaluateExpressionAsync("document.getElementById('email').value = ''; 0");

            step("the email box, caught up");
            await LiveMirrorTests.WaitForAsync(async () => await page.EvaluateExpressionAsync<string>("document.querySelector('#fields input[name=username]').value") == "",
                TimeSpan.FromSeconds(10));
        });
    }

    [ChromiumFact]
    public async Task After_a_failed_sign_in_the_phone_password_box_is_empty_too_and_the_retry_types_only_the_new_password()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl, Settings = { [DebugSignInLog] = "Debug" } });
        await using var phone = await Phone.OpenAsync(host);

        await phone.RunAsync(async step =>
        {
            var page = phone.Page;
            await page.GoToAsync(new Uri(phone.BaseUrl, "/connect/stub?p=p1").AbsoluteUri);
            await Task.WhenAll(page.WaitForNavigationAsync(), TapAsync(page, "main form[action^='/connect/stub/start'] button[type=submit]"));
            var attempt = host.Get<LiveSignInRegistry>().FindForPending("p1")!;
            await WaitForFrameAsync(page);
            await LiveMirrorTests.WaitForAsync(async () => await page.EvaluateExpressionAsync<int>("document.querySelectorAll('#fields input').length") == 2);
            int Logins() => site.Requests.Count(r => r == "/login");
            // The phone's password box is empty and not being typed in: a tap starts it again.
            Task<bool> PasswordBoxLeftEmptyAsync() => page.EvaluateExpressionAsync<bool>(
                "(() => { const b = document.querySelector('#fields input[name=password]'); return !!b && b.value === '' && document.activeElement !== b; })()");

            step("the email and a wrong password");
            await TapAsync(page, "#fields input[name=username]");
            await page.Keyboard.TypeAsync(StubLoginSite.Email);
            await LiveMirrorTests.WaitForAsync(async () =>
                await attempt.ActivePage!.EvaluateExpressionAsync<string>("document.getElementById('email').value") == StubLoginSite.Email);
            await TapAsync(page, "#fields input[name=password]");
            await page.Keyboard.TypeAsync("wrong-pass-1");

            Task<string> PasswordBoxIdAsync() => page.EvaluateExpressionAsync<string>("document.querySelector('#fields input[name=password]').dataset.id");

            // Signed in with the page's own button, on the picture: the phone's box is left first. The
            // site answers with a new page, whose password box is another element: its box starts empty.
            step("a failed sign-in from the page's button");
            var before = Logins();
            var typedInto = await PasswordBoxIdAsync();
            await TapMirrorAsync(page, attempt, "#submit");
            await LiveMirrorTests.WaitForAsync(() => Task.FromResult(Logins() > before), TimeSpan.FromSeconds(20));
            await LiveMirrorTests.WaitForAsync(async () => await PasswordBoxIdAsync() != typedInto && await PasswordBoxLeftEmptyAsync(),
                TimeSpan.FromSeconds(10));

            // Go on the phone's keyboard, while its box is still the one being typed in. This time the
            // page itself empties its password box, as a site that checks without leaving the page does.
            step("a failed sign-in with Go");
            await attempt.ActivePage!.EvaluateExpressionAsync("""
                document.querySelector('form').addEventListener('submit', e => {
                  e.preventDefault();
                  document.getElementById('password').value = '';
                }, { once: true }); 0
                """);
            await TapAsync(page, "#fields input[name=password]");
            typedInto = await PasswordBoxIdAsync();
            await page.Keyboard.TypeAsync("wrong-pass-2");
            await LiveMirrorTests.WaitForAsync(async () =>
                await attempt.ActivePage!.EvaluateExpressionAsync<string>("document.getElementById('password').value") == "wrong-pass-2",
                TimeSpan.FromSeconds(10));
            await page.Keyboard.PressAsync("Enter");
            // Told so by the server, not only caught up with the page 3 s after the last send: a tap
            // straight after the failure would otherwise bring the old password back.
            await LiveMirrorTests.WaitForAsync(async () => await PasswordBoxLeftEmptyAsync() && await page.EvaluateExpressionAsync<bool>(
                "(() => { const t = document.getElementById('toast'); return !t.hidden && t.textContent.includes('emptied that box'); })()"),
                TimeSpan.FromSeconds(10));
            Assert.Equal(typedInto, await PasswordBoxIdAsync());

            step("the right password");
            await TapAsync(page, "#fields input[name=password]");
            await page.Keyboard.TypeAsync(StubLoginSite.Password);
            await LiveMirrorTests.WaitForAsync(async () =>
                await attempt.ActivePage!.EvaluateExpressionAsync<string>("document.getElementById('password').value") == StubLoginSite.Password,
                TimeSpan.FromSeconds(10));
            await page.Keyboard.PressAsync("Enter");

            step("back to the client");
            await LiveMirrorTests.WaitForAsync(() => Task.FromResult(page.Url.StartsWith("https://client.example.test/callback?code=code-for-p1", StringComparison.Ordinal)), s_long);
        });
    }

    [ChromiumFact]
    public async Task Send_keeps_text_that_did_not_reach_the_server_and_a_connection_that_stopped_answering_is_replaced()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl, Settings = { [DebugSignInLog] = "Debug" } });
        await using var phone = await Phone.OpenAsync(host);
        await RecordSocketsAsync(phone.Page);

        await phone.RunAsync(async step =>
        {
            var page = phone.Page;
            await page.GoToAsync(new Uri(phone.BaseUrl, "/connect/stub?p=p1").AbsoluteUri);
            await Task.WhenAll(page.WaitForNavigationAsync(), TapAsync(page, "main form[action^='/connect/stub/start'] button[type=submit]"));
            var attempt = host.Get<LiveSignInRegistry>().FindForPending("p1")!;
            await WaitForFrameAsync(page);
            await TapAsync(page, "#kbd");
            await page.TypeAsync("#txt", "kept@example.test");

            // The connection drops (the phone switched apps): Send keeps the text and says why.
            step("Send while not connected");
            await page.EvaluateExpressionAsync("window.__sockets.at(-1).close(); 0");
            await TapAsync(page, "#send");
            Assert.Equal("kept@example.test", await page.EvaluateExpressionAsync<string>("document.getElementById('txt').value"));
            Assert.Contains("Not connected", await page.EvaluateExpressionAsync<string>("document.getElementById('toast').textContent"));

            // Once it has reconnected, Send delivers it.
            step("Send after reconnecting");
            await LiveMirrorTests.WaitForAsync(async () => await page.EvaluateExpressionAsync<bool>("window.__sockets.length === 2 && window.__sockets[1].readyState === 1"),
                TimeSpan.FromSeconds(20));
            await TapMirrorAsync(page, attempt, "#email");
            await TapAsync(page, "#send");
            await LiveMirrorTests.WaitForAsync(async () =>
                await attempt.ActivePage!.EvaluateExpressionAsync<string>("document.getElementById('email').value") == "kept@example.test");
            Assert.Equal("", await page.EvaluateExpressionAsync<string>("document.getElementById('txt').value"));

            // A connection that stopped answering without closing (half-open, after an app switch) is
            // noticed when the page is shown again, and replaced.
            step("a connection that stopped answering");
            await page.EvaluateExpressionAsync("window.__deafen(window.__sockets.at(-1)); document.dispatchEvent(new Event('visibilitychange')); 0");
            await LiveMirrorTests.WaitForAsync(async () => await page.EvaluateExpressionAsync<bool>("window.__sockets.length === 3 && window.__sockets[2].readyState === 1"),
                TimeSpan.FromSeconds(30));

            // The new connection does not start the box Send typed into again, which would clear it.
            step("what Send typed, after the connection was replaced");
            await Task.Delay(TimeSpan.FromSeconds(2));
            Assert.Equal("kept@example.test", await attempt.ActivePage!.EvaluateExpressionAsync<string>("document.getElementById('email').value"));
        });
    }

    /// <summary>
    /// The keyboard row and the "Not connected" message take room from the picture. Were the smaller size told on
    /// reconnecting, the page would shrink just as the person taps, and the tap could miss its box (#463).
    /// </summary>
    [ChromiumFact]
    public async Task A_connection_that_comes_back_leaves_the_mirrored_page_its_size_unless_the_phone_was_turned()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl });
        await using var phone = await Phone.OpenAsync(host);
        await RecordSocketsAsync(phone.Page);

        await phone.RunAsync(async step =>
        {
            var page = phone.Page;
            var remote = await StartLiveAsync(phone, host);
            var size = await SizeOfAsync(remote);
            await page.EvaluateExpressionAsync("""
                (() => {
                  const send = WebSocket.prototype.send;
                  window.__sizes = [];
                  WebSocket.prototype.send = function (m) { const j = JSON.parse(m); if (j.t === 'viewport') window.__sizes.push(j.w + 'x' + j.h); return send.call(this, m); };
                })()
                """);

            step("reconnecting with the keyboard row and the message shown");
            await TapAsync(page, "#kbd");
            await page.TypeAsync("#txt", "x");
            await page.EvaluateExpressionAsync("window.__sockets.at(-1).close(); 0");
            await TapAsync(page, "#send");
            Assert.False(await page.EvaluateExpressionAsync<bool>("document.getElementById('toast').hidden"));
            await LiveMirrorTests.WaitForAsync(async () => await page.EvaluateExpressionAsync<int>("window.__sizes.length") == 1);
            Assert.Equal(size, await page.EvaluateExpressionAsync<string>("window.__sizes[0]"));

            step("turning the phone while not connected");
            await page.EvaluateExpressionAsync("window.__sockets.at(-1).close(); 0");
            await page.SetViewportAsync(new ViewPortOptions { Width = 760, Height = 390, DeviceScaleFactor = 3, IsMobile = true, HasTouch = true });
            await LiveMirrorTests.WaitForAsync(async () => (await SizeOfAsync(remote)).StartsWith("760x", StringComparison.Ordinal));
        });
    }

    // ---------------------------------------------------------------- helpers

    private static Task<string> SizeOfAsync(IPage page) => page.EvaluateExpressionAsync<string>("innerWidth + 'x' + innerHeight");

    private static Task<string> TypeOfFallbackAsync(IPage page) => page.EvaluateExpressionAsync<string>("document.getElementById('txt').type");

    /// <summary>Starts the sign-in from the connect page and waits for the login page's two boxes; returns the remote page.</summary>
    private static async Task<IPage> StartLiveAsync(Phone phone, SignInTestHost host)
    {
        var page = phone.Page;
        await page.GoToAsync(new Uri(phone.BaseUrl, "/connect/stub?p=p1").AbsoluteUri);
        await Task.WhenAll(page.WaitForNavigationAsync(), TapAsync(page, "main form[action^='/connect/stub/start'] button[type=submit]"));
        var attempt = host.Get<LiveSignInRegistry>().FindForPending("p1")!;
        await WaitForFrameAsync(page);
        await LiveMirrorTests.WaitForAsync(async () => await page.EvaluateExpressionAsync<int>("document.querySelectorAll('#fields input').length") == 2);
        return attempt.ActivePage!;
    }

    /// <summary>
    /// Every WebSocket the page opens, kept in <c>window.__sockets</c> where the test can drop it, make
    /// it stop hearing (<c>window.__deafen</c>), or hand the page a message (its <c>onmessage</c>).
    /// </summary>
    private static Task RecordSocketsAsync(IPage page) => page.EvaluateExpressionOnNewDocumentAsync("""
        (() => {
          const Real = window.WebSocket;
          const onmessage = Object.getOwnPropertyDescriptor(Real.prototype, 'onmessage');
          window.__sockets = [];
          window.__deafen = s => { s.__deaf = true; };
          window.WebSocket = function (url, protocols) {
            const s = protocols === undefined ? new Real(url) : new Real(url, protocols);
            window.__sockets.push(s);
            Object.defineProperty(s, 'onmessage', {
              configurable: true,
              get() { return onmessage.get.call(s); },
              set(fn) { onmessage.set.call(s, fn ? e => { if (!s.__deaf) fn.call(s, e); } : null); },
            });
            return s;
          };
          window.WebSocket.prototype = Real.prototype;
        })();
        """);

    private static Task WaitForFrameAsync(IPage page) => LiveMirrorTests.WaitForAsync(async () =>
        await page.EvaluateExpressionAsync<bool>("document.getElementById('stage').classList.contains('has-frame')"));

    private static async Task TapAsync(IPage page, string selector)
    {
        var box = await (await page.WaitForSelectorAsync(selector)).BoundingBoxAsync();
        await page.Touchscreen.TapAsync(box.X + box.Width / 2, box.Y + box.Height / 2);
    }

    /// <summary>Where on the phone's picture <paramref name="selector"/> sits on the remote page.</summary>
    private static async Task<(double X, double Y)> MirrorPointAsync(IPage page, LiveSignInAttempt attempt, string selector)
    {
        var target = await LiveMirrorTests.CenterOfAsync(attempt, selector);
        var image = await page.EvaluateExpressionAsync<Rect>(
            "(() => { const r = document.getElementById('screen').getBoundingClientRect(); return { x: r.left, y: r.top, w: r.width, h: r.height }; })()");
        return (image.X + target.X * image.W, image.Y + target.Y * image.H);
    }

    /// <summary>Taps the mirrored image where <paramref name="selector"/> sits on the remote page.</summary>
    private static async Task TapMirrorAsync(IPage page, LiveSignInAttempt attempt, string selector)
    {
        var (x, y) = await MirrorPointAsync(page, attempt, selector);
        await page.Touchscreen.TapAsync((decimal)x, (decimal)y);
        await Task.Delay(300);
    }

    private static void AssertNear((double X, double Y) expected, Overlay box)
    {
        Assert.InRange(box.X, expected.X - 4, expected.X + 4);
        Assert.InRange(box.Y, expected.Y - 4, expected.Y + 4);
    }

    private static async Task ScreenshotAsync(IPage page, string name)
    {
        if (Environment.GetEnvironmentVariable("MULTIPLEX_SIGNIN_SCREENSHOTS") is not { Length: > 0 } folder) return;
        Directory.CreateDirectory(folder);
        await page.ScreenshotAsync(Path.Combine(folder, name + ".png"), new ScreenshotOptions { FullPage = true });
    }

    /// <summary>
    /// A phone: Chromium at phone size with touch, signed in to Multiplex on a real Kestrel, with the
    /// client's (unreal) redirect URI answered locally. Any failure in <see cref="RunAsync"/> names the
    /// step, the attempt's state and the page's console.
    /// </summary>
    private sealed class Phone : IAsyncDisposable
    {
        private readonly SignInTestHost _host;
        private readonly string _profile;
        private readonly IBrowser _browser;
        private readonly StringBuilder _console = new();

        private Phone(SignInTestHost host, string profile, IBrowser browser, IPage page, Uri baseUrl)
        {
            _host = host;
            _profile = profile;
            _browser = browser;
            Page = page;
            BaseUrl = baseUrl;
            page.Console += (_, e) => _console.AppendLine(e.Message.Type + ": " + e.Message.Text);
            page.PageError += (_, e) => _console.AppendLine("pageerror: " + e.Message);
        }

        public IPage Page { get; }

        public Uri BaseUrl { get; }

        public static async Task<Phone> OpenAsync(SignInTestHost host)
        {
            var baseUrl = host.StartKestrel();
            host.Completer.Add("p1", "stub", clientName: "Claude");
            var profile = Path.Combine(Path.GetTempPath(), "multiplex-phone-tests", Guid.NewGuid().ToString("N"));
            var browser = await Puppeteer.LaunchAsync(new LaunchOptions
            {
                HeadlessMode = HeadlessMode.True,
                ExecutablePath = ChromiumLocator.Path,
                UserDataDir = profile,
                Args = ["--no-first-run", "--no-default-browser-check"],
            });
            var page = (await browser.PagesAsync()).First();
            await page.SetViewportAsync(new ViewPortOptions { Width = 390, Height = 760, DeviceScaleFactor = 3, IsMobile = true, HasTouch = true });

            // The client's redirect URI is not real; answer it locally.
            await page.SetRequestInterceptionAsync(true);
            page.Request += (_, e) => _ = e.Request.Url.StartsWith("https://client.example.test/", StringComparison.Ordinal)
                ? e.Request.RespondAsync(new ResponseData { Status = System.Net.HttpStatusCode.OK, ContentType = "text/html", Body = "<h1>Back in the app</h1>" })
                : e.Request.ContinueAsync();

            // The phone is signed in to Multiplex (as if it had just come back from Microsoft).
            var (_, cookie) = await TestPeople.SignInAsync(host.Services);
            var separator = cookie.IndexOf('=');
            await page.SetCookieAsync(new CookieParam
            {
                Name = cookie[..separator],
                Value = cookie[(separator + 1)..],
                Url = baseUrl.AbsoluteUri,
                HttpOnly = true,
            });
            return new Phone(host, profile, browser, page, baseUrl);
        }

        public async Task RunAsync(Func<Action<string>, Task> flow)
        {
            var step = "connect page";
            try
            {
                await flow(s => step = s);
            }
            catch (Exception ex)
            {
                var attempt = _host.Get<LiveSignInRegistry>().FindForPending("p1");
                throw new Xunit.Sdk.XunitException(
                    $"Phone flow failed at '{step}': {ex.GetType().Name}: {ex.Message}\nphone url: {Page.Url}\n" +
                    $"attempt: {attempt?.State} ({attempt?.StatusMessage}) remote url: {attempt?.ActivePage?.Url}\n" +
                    $"phone: {await StateAsync(Page, PhoneStateScript)}\nremote page: {await StateAsync(attempt?.ActivePage, RemoteStateScript)}\n" +
                    $"console:\n{_console}\nserver log (sign-in):\n" +
                    string.Join("\n", _host.Logs.Entries.Where(e => e.Category.Contains("SignIn", StringComparison.Ordinal)).TakeLast(40).Select(e => $"{e.Level}: {e.Message}")));
            }
            Assert.DoesNotContain("pageerror", _console.ToString());
            Assert.DoesNotContain("Content Security Policy", _console.ToString());
        }

        // What a failure needs to be understood without running it again; never a password's value.
        private const string PhoneStateScript = """
            JSON.stringify({
              sockets: (window.__sockets || []).map(s => s.readyState + (s.__deaf ? ' deaf' : '')),
              focused: document.activeElement && (document.activeElement.id || document.activeElement.name || document.activeElement.tagName),
              toast: document.getElementById('toast') && !document.getElementById('toast').hidden ? document.getElementById('toast').textContent : null,
              status: document.getElementById('status') && document.getElementById('status').textContent,
              boxes: document.querySelectorAll('#fields input').length,
            })
            """;

        private const string RemoteStateScript = """
            JSON.stringify({
              focused: document.activeElement && (document.activeElement.id || document.activeElement.tagName),
              email: document.getElementById('email') && document.getElementById('email').value,
            })
            """;

        private static async Task<string> StateAsync(IPage? page, string script)
        {
            if (page is null) return "(none)";
            try
            {
                return await page.EvaluateExpressionAsync<string>(script).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex)
            {
                return $"({ex.GetType().Name})";
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _browser.DisposeAsync();
            for (var i = 0; i < 20 && Directory.Exists(_profile); i++)
            {
                try { Directory.Delete(_profile, recursive: true); }
                catch (IOException) { await Task.Delay(250); }
            }
        }
    }

    private sealed class Rect
    {
        [JsonPropertyName("x")] public double X { get; set; }
        [JsonPropertyName("y")] public double Y { get; set; }
        [JsonPropertyName("w")] public double W { get; set; }
        [JsonPropertyName("h")] public double H { get; set; }
    }

    private sealed class Overlay
    {
        [JsonPropertyName("type")] public string Type { get; set; } = "";
        [JsonPropertyName("autocomplete")] public string? Autocomplete { get; set; }
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("describedBy")] public string? DescribedBy { get; set; }
        [JsonPropertyName("x")] public double X { get; set; }
        [JsonPropertyName("y")] public double Y { get; set; }
    }
}
