#!/usr/bin/env node
// Behavior tests for mirror.js -- the capture browser, live and private, on the
// owner's phone during a hand-over. Zero-dep; runs with `node mirror.test.js`.
//
// FALSIFIERS (fail before this change, pass after):
//   T1  the address is this PC's Tailscale IPv4, read from `tailscale status
//       --json` at run time -- and when Tailscale is missing or not running,
//       there is no address and the reason says which; an address Tailscale
//       reports that is NOT a tailnet one (a LAN address, loopback) is refused
//       with the reason, never used
//   T2  it never listens on a wildcard, a name, a LAN address or loopback --
//       only on a tailnet address (100.64.0.0/10, fd7a:115c:a1e0::/48), with
//       loopback only through the in-process test switch
//   T3  it listens ONLY on the address it was given
//   T4  the link is SINGLE-USE: without the token every request is a bare
//       404; the first browser to open it gets the one cookie the server
//       issues, and the link is spent -- a second holder gets a one-line
//       "already opened on another device" page (410) and nothing else, and
//       404 for the stream and input; a wrong token is still a bare 404; a
//       cookie the server never issued is nobody; the browser that holds it
//       can reload and reconnect
//   T5  frames: the screencast starts, each frame is acknowledged and reaches
//       the phone; closing stops the screencast, ends the page and stops
//       listening
//   T6  input: taps, press/move/release, scroll, typing, keys and Back reach
//       the page through CDP, in order -- typing as ONE KEY PRESS PER
//       CHARACTER, never Input.insertText (a site's bot protection reads key
//       events: #61); a cross-origin or non-JSON post is refused; the two
//       buttons call back
//   T7  a view that cannot listen leaves nothing running: no screencast, no
//       frame listener, the CDP session let go; malformed HTTP is a bare 404;
//       one browser cannot pile up live streams
//   E1  end to end, against a real browser: a frame of a real page reaches the
//       phone view, and a tap and typing from it land in that page
//   E2  the phone page's own script, in a real browser emulating a phone
//       (touch, mobile viewport): live frames, a touch tap on the picture,
//       typing through its fallback keyboard box -- masked until "Show", and
//       what is sent from it masked reaches the scrub (re-review of #155) --
//       a press-drag-release that moves a slider, and "I'm done, continue"
//   T8  THE PAGE'S OWN TEXT BOXES (#155): the boxes the recorder lists reach
//       the phone as fractions of the picture, with what each is for and the
//       autocomplete a password manager looks for; a password's value never
//       does, even from a lister that offers one; an unchanged list is not
//       sent again; a changed VALUE is sent under the SAME generation (typing
//       must not age out the box being typed in -- found in CI: a slow typing
//       replay outlived the generations kept, the next box's focus was
//       dropped, and Enter submitted the form from the wrong box); changed
//       BOXES get a new generation
//   T9  typing into a box: focus taps the box in the page and CLEARS it
//       (select all, Backspace) -- the phone then sends what its own box
//       shows, so the page's box ends up exactly as the phone shows it,
//       whatever a stale list said it held; each change is replayed as key
//       presses -- an append is the new characters, a deletion Backspace, an
//       edit in the middle arrows to it -- and a character no key types is
//       inserted whole; nothing happens without a focus
//   T10 what the person typed into a password or sign-in-name box reaches the
//       scrub (onTyped) once it is FINAL -- the box left, Enter, done, or the
//       view closed -- never a prefix of it, never a one-time code, an email
//       or plain text, never twice
//   T11 the phone's status line says what to do: sign in yourself, or answer
//       the check
//   T12 THE FALLBACK BOX (review of #155): text sent from it while it is
//       masked (a password field was tapped) reaches the scrub too, the
//       pieces as one value, Backspace taken off -- once final; unmasked
//       text does not
//   T13 a tap on the picture (the page's own Sign-in button) makes what was
//       typed in a box final BEFORE the tap reaches the page
//   T14 "End the capture" acts at once, even behind a long typing replay,
//       and the replay stops
//   E4  the phone page: a box the password manager filled while another was
//       being typed in -- and a refresh of the list in between -- is sent
//       before a tap on the picture's Sign-in button; the page gets both
//   E3  the phone page in a real browser at a phone's size, over a real
//       sign-in form: a real box of the right type over each of the page's,
//       filling them (as a password manager does) types into the page as key
//       presses, Enter submits the form, and the password reaches the scrub
//   T15 THE RECORDER IS TOLD (#168), in lines that never carry the token or
//       the link: the link was opened (once, not on a reload), the first
//       picture reached the phone (once), and a second browser opened the
//       spent link and was refused; a wrong token is not a line
//   T16 NO PICTURE (#168): when the browser sends none in time, the recorder
//       says so and the phone is told in words that name its two buttons --
//       a phone that connects later at once; a picture that comes after is
//       shown, and a view whose picture came in time never says there is none;
//       when Chrome reported the tab hidden, the line says that is why
//   T17 A TAB THAT DOES NOT ANSWER (reviews of #168): the view still starts,
//       in ONE bounded wait for the whole start, without a picture -- the
//       phone told so in words naming both buttons, nothing relayed to the
//       tab, its text boxes not read, the session let go, "I'm done" working,
//       and a plain line for the recorder; a screencast the browser starts
//       late is stopped; bringing the tab in front is best effort; the
//       no-picture wait counts from when the screencast started
//   T18 a tab that stops answering mid-hand-over: input after a stuck step
//       still reaches the page, "I'm done, continue" does not wait behind
//       stuck input, and the view still closes, all in bounded time
//   T19 a read of the text boxes the tab is slow to answer: no second read
//       piles up behind it, and reads go on once it answers
//   T20 once "I'm done" has handed the browser back, nothing the person sent
//       before reaches the page -- not even when the stuck tab wakes up
//   E5  the phone page in a real browser at a phone's size, with no picture:
//       it says so in words, shows no empty picture, and "I'm done, continue"
//       and "End the capture" are there -- and the first works

'use strict';

const assert = require('assert');
const http = require('http');
const os = require('os');
const path = require('path');
const { EventEmitter } = require('events');

const mirror = require(path.join(__dirname, 'mirror.js'));

const queued = [];
function test(name, fn) { queued.push({ name, fn }); }
const skipped = [];

// Tailnet-shaped addresses (Tailscale's 100.64.0.0/10 and fd7a:115c:a1e0::/48)
// that no test ever listens on.
const FAKE_V4 = '100.101.102.103';
const FAKE_V6 = 'fd7a:115c:a1e0::10';

// Every view below plays the phone on THIS PC, so it listens on loopback --
// through the in-process test switch, which nothing in the product reaches.
// T1 and T2 turn it off to prove loopback is refused without it.
mirror.allowLoopbackForTests(true);

/** A CDP session that records what it was asked, and can emit events. */
function fakeCdp(history) {
    const cdp = new EventEmitter();
    cdp.calls = [];
    cdp.detached = false;
    cdp.send = async (method, params) => {
        cdp.calls.push({ method, params });
        if (method === 'Page.getNavigationHistory') return history || { currentIndex: 1, entries: [{ id: 7 }, { id: 8 }] };
        return {};
    };
    cdp.detach = async () => { cdp.detached = true; };
    cdp.frame = (w, h, data = 'AAAA', sessionId = 1) =>
        cdp.emit('Page.screencastFrame', { data, sessionId, metadata: { deviceWidth: w, deviceHeight: h } });
    return cdp;
}

function request(url, opts = {}) {
    return new Promise((resolve, reject) => {
        const u = new URL(url);
        const req = http.request({ host: u.hostname, port: u.port, path: u.pathname + u.search,
            method: opts.method || 'GET', headers: opts.headers || {} }, (res) => {
            let body = '';
            res.setEncoding('utf8');
            res.on('data', (d) => { body += d; });
            res.on('end', () => resolve({ status: res.statusCode, headers: res.headers, body }));
        });
        req.on('error', reject);
        if (opts.body) req.write(opts.body);
        req.end();
    });
}

/** Open the page as a browser would: its own cookie. */
async function openPage(view) {
    const r = await request(view.url);
    assert.strictEqual(r.status, 200, 'the link is the page');
    return String(r.headers['set-cookie']).split(';')[0];
}

/** Open the page and start watching -- which is what claims the view. */
async function claim(view) {
    const cookie = await openPage(view);
    const stream = events(view.url + 'events', cookie);
    await stream.next('status');
    return { cookie, stream };
}

/** An SSE reader: resolves events as they arrive. */
function events(url, cookie) {
    const got = [];
    const waiters = [];
    let res = null;
    const req = http.get(url, { headers: { cookie } }, (r) => {
        res = r;
        let buf = '';
        r.setEncoding('utf8');
        r.on('data', (d) => {
            buf += d;
            let i;
            while ((i = buf.indexOf('\n\n')) >= 0) {
                const block = buf.slice(0, i);
                buf = buf.slice(i + 2);
                const ev = /^event: (.+)$/m.exec(block);
                const data = /^data: (.+)$/m.exec(block);
                if (!ev || !data) continue;
                got.push({ event: ev[1], data: JSON.parse(data[1]) });
                for (const w of waiters.slice()) w();
            }
        });
        r.on('end', () => { for (const w of waiters.slice()) w(); });
    });
    req.on('error', () => {});
    return {
        got,
        status: () => res && res.statusCode,
        async next(event, timeoutMs = 10000) {
            const deadline = Date.now() + timeoutMs;
            for (;;) {
                const found = got.find((g) => g.event === event && !g.taken);
                if (found) { found.taken = true; return found.data; }
                if (Date.now() > deadline) throw new Error(`no '${event}' event within ${timeoutMs} ms (got ${got.map((g) => g.event)})`);
                await new Promise((r) => { waiters.push(r); setTimeout(r, 100); });
            }
        },
        close: () => req.destroy()
    };
}

const post = (view, cookie, doc, headers = {}) => request(view.url + 'input', {
    method: 'POST', body: typeof doc === 'string' ? doc : JSON.stringify(doc),
    headers: Object.assign({ cookie, 'content-type': 'application/json',
        origin: `http://127.0.0.1:${view.port}` }, headers)
});

const settle = () => new Promise((r) => setTimeout(r, 50));

// ---------------------------------------------------------------------------

test('T1: the address is this PC\'s Tailscale IPv4, read at run time -- or the reason there is none', () => {
    const status = (doc) => () => ({ status: 0, stdout: JSON.stringify(doc) });
    const running = { BackendState: 'Running', Self: { TailscaleIPs: [FAKE_V6, FAKE_V4] } };
    assert.deepStrictEqual(mirror.findTailnetAddress({ env: {}, run: status(running) }), { address: FAKE_V4 },
        'the IPv4 one, whatever order Tailscale lists them in');
    const asked = [];
    mirror.findTailnetAddress({ env: {}, run: (exe, args) => { asked.push([exe, ...args]); return status(running)(); } });
    assert.deepStrictEqual(asked, [['tailscale', 'status', '--json']]);

    const stopped = mirror.findTailnetAddress({ env: {}, run: status({ BackendState: 'Stopped', Self: {} }) });
    assert.strictEqual(stopped.address, null);
    assert.match(stopped.reason, /not connected .*Stopped/);
    const enoent = () => ({ error: Object.assign(new Error('spawn ENOENT'), { code: 'ENOENT' }) });
    const missing = mirror.findTailnetAddress({ env: {}, platform: 'linux', run: enoent });
    assert.deepStrictEqual(missing, { address: null, reason: 'Tailscale is not installed on this PC' });
    assert.match(mirror.findTailnetAddress({ env: {}, run: () => ({ status: 1, stdout: 'failed to connect' }) }).reason,
        /not running/);
    assert.match(mirror.findTailnetAddress({ env: {}, run: status({ BackendState: 'Running', Self: { TailscaleIPs: [FAKE_V6] } }) }).reason,
        /no IPv4/);

    // ON WINDOWS the CLI is often not on PATH: the install folder is tried next.
    const tried = [];
    const win = mirror.findTailnetAddress({ env: { ProgramFiles: 'C:\\PF' }, platform: 'win32',
        run: (exe) => { tried.push(exe); return exe === 'tailscale' ? enoent() : status(running)(); } });
    assert.strictEqual(win.address, FAKE_V4);
    assert.deepStrictEqual(tried, ['tailscale', path.join('C:\\PF', 'Tailscale', 'tailscale.exe')]);
    // And HAR_CAPTURE_TAILSCALE names it outright (a test points it nowhere).
    assert.deepStrictEqual(mirror.tailscaleCandidates({ HAR_CAPTURE_TAILSCALE: 'X:\\nowhere\\tailscale.exe' }, 'win32'),
        ['X:\\nowhere\\tailscale.exe']);

    // ONLY A TAILNET ADDRESS. Whatever the CLI that answered says -- a
    // stand-in on PATH, a misconfigured one -- a LAN address or loopback is
    // never the phone view's address, and the reason says what was refused.
    mirror.allowLoopbackForTests(false);
    try {
        for (const ip of ['192.168.1.10', '10.0.0.5', '172.16.4.4', '127.0.0.1', '100.63.255.255', '100.128.0.1',
            '0.0.0.0']) {
            const r = mirror.findTailnetAddress({ env: {}, run: status({ BackendState: 'Running', Self: { TailscaleIPs: [ip] } }) });
            assert.strictEqual(r.address, null, `${ip} is not a tailnet address`);
            assert.match(r.reason, new RegExp(`Tailscale reported ${ip.replace(/\./g, '\\.')} for this PC, which is not a tailnet address`));
        }
        assert.strictEqual(mirror.findTailnetAddress({ env: {}, run: status({ BackendState: 'Running',
            Self: { TailscaleIPs: ['100.64.0.1'] } }) }).address, '100.64.0.1', 'the bottom of 100.64.0.0/10');
        assert.strictEqual(mirror.findTailnetAddress({ env: {}, run: status({ BackendState: 'Running',
            Self: { TailscaleIPs: ['100.127.255.254'] } }) }).address, '100.127.255.254', 'and the top');
    } finally {
        mirror.allowLoopbackForTests(true);
    }
    // The in-process test switch lets loopback through -- and nothing else.
    assert.strictEqual(mirror.findTailnetAddress({ env: {}, run: status({ BackendState: 'Running',
        Self: { TailscaleIPs: ['127.0.0.1'] } }) }).address, '127.0.0.1');
    assert.strictEqual(mirror.findTailnetAddress({ env: {}, run: status({ BackendState: 'Running',
        Self: { TailscaleIPs: ['192.168.1.10'] } }) }).address, null, 'a LAN address, even for a test');
});

test('T2: it listens only on a tailnet address -- never a wildcard, a name, a LAN address or loopback', async () => {
    mirror.allowLoopbackForTests(false);
    try {
        for (const host of ['0.0.0.0', '::', '0:0:0:0:0:0:0:0', '', 'localhost', undefined, '192.168.1.10',
            '10.0.0.5', '127.0.0.1', '::1', '2001:db8::10']) {
            await assert.rejects(mirror.startMirror({ host, cdp: fakeCdp() }),
                /listens only on this PC's Tailscale address/, `'${host}' must be refused`);
        }
    } finally {
        mirror.allowLoopbackForTests(true);
    }
    for (const host of ['0.0.0.0', '::', '192.168.1.10']) {
        await assert.rejects(mirror.startMirror({ host, cdp: fakeCdp() }),
            /listens only on this PC's Tailscale address/, `'${host}' is refused even with the test switch on`);
    }
    assert.ok(mirror.isTailnetAddress(FAKE_V4) && mirror.isTailnetAddress(FAKE_V6), 'both tailnet ranges count');
});

test('T3: it listens ONLY on the address it was given', async () => {
    const view = await mirror.startMirror({ host: '127.0.0.1', cdp: fakeCdp() });
    try {
        assert.strictEqual(view.host, '127.0.0.1');
        assert.ok(view.url.startsWith(`http://127.0.0.1:${view.port}/m/`), view.url);
        // Another of this machine's own addresses, same port: nothing there.
        const other = Object.values(os.networkInterfaces()).flat()
            .find((i) => i && i.family === 'IPv4' && !i.internal);
        if (!other) {
            skipped.push('T3 other-interface check (this machine has only loopback)');
            return;
        }
        const err = await request(`http://${other.address}:${view.port}/`).then(() => null, (e) => e);
        assert.ok(err && /ECONNREFUSED|ETIMEDOUT|EHOSTUNREACH/.test(err.code || err.message),
            `the view answered on ${other.address}, which it was never given: ${err}`);
    } finally {
        await view.close();
    }
});

/** Resolves with the HTTP status of an SSE request, without waiting for it to end. */
function streamStatus(url, cookie) {
    return new Promise((resolve, reject) => {
        const req = http.get(url, { headers: cookie ? { cookie } : {} }, (res) => {
            resolve(res.statusCode);
            req.destroy();
        });
        req.on('error', (e) => { if (e.code !== 'ECONNRESET') reject(e); });
    });
}

test('T4: the link is single-use -- the first browser holds the one cookie; a second holder is told it was spent', async () => {
    const view = await mirror.startMirror({ host: '127.0.0.1', cdp: fakeCdp() });
    try {
        assert.ok(view.token.length >= 43, 'a long random token (32 bytes)');
        const origin = `http://127.0.0.1:${view.port}`;
        const wrong = view.token.slice(0, -1) + (view.token.endsWith('A') ? 'B' : 'A');
        for (const p of ['/', '/m/', `/m/${wrong}/`, `/m/${view.token}`, `/m/${view.token}x/`, '/favicon.ico',
            `/m/${view.token}/events`, `/m/${view.token}/input`]) {
            const r = await request(origin + p);
            assert.strictEqual(r.status, 404, `${p.replace(view.token, '<token>')} must be 404, got ${r.status}`);
            assert.strictEqual(r.body, 'Not found', 'and say nothing more');
        }
        // The stream before anyone opened the page: nobody holds it yet.
        assert.strictEqual(await streamStatus(view.url + 'events', null), 404);

        // THE FIRST BROWSER TO OPEN THE LINK gets the one cookie -- a credential
        // the server issued, HttpOnly and SameSite=Strict -- and the link is spent.
        const first = await request(view.url);
        assert.strictEqual(first.status, 200);
        const setCookie = String(first.headers['set-cookie']);
        assert.match(setCookie, /HttpOnly/);
        assert.match(setCookie, /SameSite=Strict/);
        assert.match(first.headers['content-security-policy'], /default-src 'none'/);
        assert.match(first.body, /I'm done, continue/);
        assert.match(first.body, /End the capture/);
        const a = setCookie.split(';')[0];

        // A SECOND HOLDER OF THE LINK -- a transcript, a log, scrollback -- gets
        // nothing: not the page, not a cookie, not the stream, not input. The
        // GENUINE link, spent, says so -- and nothing beyond that -- so a person
        // who reopens it knows why it does not work.
        const second = await request(view.url);
        assert.strictEqual(second.status, 410, 'the link is spent');
        assert.match(second.body,
            /This link was already opened on another device\. Use that device, or the terminal on the PC\./);
        assert.doesNotMatch(second.body, /<script|<form|<a\b|<img|href=|src=/i, 'a page that reveals nothing beyond itself');
        assert.ok(!second.body.includes(view.token), 'not even the token it was asked with');
        assert.match(second.headers['content-security-policy'], /default-src 'none'/);
        assert.strictEqual(second.headers['cache-control'], 'no-store');
        assert.ok(!second.headers['set-cookie'], 'and no cookie');
        // A WRONG or unknown token is still a bare 404, spent link or not.
        for (const p of [`/m/${wrong}/`, '/m/', `/m/${view.token}x/`]) {
            const r = await request(origin + p);
            assert.strictEqual(r.status, 404, `${p.replace(view.token, '<token>')} after the link was spent`);
            assert.strictEqual(r.body, 'Not found');
        }
        // A cookie this server never issued is nobody, whatever its shape.
        const forged = `hm=${'A'.repeat(43)}`;
        assert.strictEqual(await streamStatus(view.url + 'events', forged), 404, 'a forged cookie is nobody');
        assert.strictEqual(await streamStatus(view.url + 'events', 'hm=guess'), 404);
        assert.strictEqual((await post(view, forged, { t: 'text', v: 'x' })).status, 404, 'nor can it type');
        assert.strictEqual((await request(view.url, { headers: { cookie: forged } })).status, 410,
            'a forged cookie on the page gets the spent page, never the view');

        // THE BROWSER THAT HOLDS IT can reload the page and reconnect the
        // stream -- a phone back from another app -- and it alone gives input.
        const again = await request(view.url, { headers: { cookie: a } });
        assert.strictEqual(again.status, 200, 'a reload in the same browser');
        assert.ok(!again.headers['set-cookie'], 'keeps the cookie it has');
        const watch = events(view.url + 'events', a);
        await watch.next('status');
        watch.close();
        await settle();
        const rewatch = events(view.url + 'events', a);
        await rewatch.next('status');
        assert.strictEqual((await post(view, a, { t: 'done' })).status, 204, 'the holder can');
        rewatch.close();
        // Even with the holder's stream closed, the link stays spent.
        await settle();
        assert.strictEqual((await request(view.url)).status, 410);
        assert.strictEqual(await streamStatus(view.url + 'events', forged), 404);
    } finally {
        await view.close();
    }
});

test('T5: frames reach the phone; closing stops the screencast, ends the page and stops listening', async () => {
    const cdp = fakeCdp();
    const view = await mirror.startMirror({ host: '127.0.0.1', cdp,
        status: { state: 'handed-over', text: 'Handed over to you: a check.' } });
    const start = cdp.calls.find((c) => c.method === 'Page.startScreencast');
    assert.ok(start, 'the screencast starts with the view');
    assert.strictEqual(start.params.format, 'jpeg');
    const { cookie, stream } = await claim(view);
    try {
        assert.deepStrictEqual(stream.got[0].data, { state: 'handed-over', text: 'Handed over to you: a check.' });
        cdp.frame(800, 600, '/9j/AAAA', 41);
        assert.deepStrictEqual(await stream.next('frame'), { d: '/9j/AAAA', w: 800, h: 600 });
        await settle();
        assert.ok(cdp.calls.some((c) => c.method === 'Page.screencastFrameAck' && c.params.sessionId === 41),
            'every frame is acknowledged, or Chrome stops sending them');
        view.setStatus({ text: 'still yours' });
        assert.strictEqual((await stream.next('status')).text, 'still yours');
        // The same browser reconnecting (a phone back from another app) is
        // sent the last frame at once.
        const late = events(view.url + 'events', cookie);
        assert.strictEqual((await late.next('frame')).d, '/9j/AAAA');
        late.close();
        assert.ok(cdp.calls.some((c) => c.method === 'Page.bringToFront'), 'the tab is brought on top, so it renders');

        await view.close('The capture carries on. You can close this page.');
        assert.strictEqual((await stream.next('end')).text, 'The capture carries on. You can close this page.');
        assert.ok(cdp.calls.some((c) => c.method === 'Page.stopScreencast'), 'the screencast stops');
        assert.ok(cdp.detached, 'the CDP session is let go');
        const after = await request(view.url).then(() => null, (e) => e);
        assert.ok(after, 'nothing listens once it is closed');
        await view.close();   // twice is harmless
    } finally {
        stream.close();
        await view.close();
    }
});

test('T6: taps, drags, scrolls, typing, keys and Back reach the page in order; the buttons call back', async () => {
    const cdp = fakeCdp();
    const calls = { done: 0, end: 0 };
    const view = await mirror.startMirror({ host: '127.0.0.1', cdp, keyGapMs: 0,
        onDone: () => { calls.done++; }, onEnd: () => { calls.end++; } });
    let watching = null;
    try {
        const claimed = await claim(view);
        const cookie = claimed.cookie;
        watching = claimed.stream;
        // Before any frame there is no size to scale a tap by: ignored.
        assert.strictEqual((await post(view, cookie, { t: 'tap', x: 0.5, y: 0.5 })).status, 204);
        await settle();
        assert.ok(!cdp.calls.some((c) => c.method === 'Input.dispatchMouseEvent'));
        cdp.frame(800, 600);
        const mark = cdp.calls.length;
        for (const doc of [
            { t: 'tap', x: 0.5, y: 0.25 },
            { t: 'down', x: 0.1, y: 0.5 }, { t: 'move', x: 0.6, y: 0.5 }, { t: 'up', x: 0.6, y: 0.5 },
            { t: 'scroll', x: 0.5, y: 0.5, dx: 0, dy: 0.5 },
            { t: 'text', v: 'hello' },
            { t: 'key', k: 'Enter' },
            { t: 'back' }
        ]) assert.strictEqual((await post(view, cookie, doc)).status, 204, JSON.stringify(doc));
        await settle();
        const sent = cdp.calls.slice(mark).filter((c) => c.method !== 'Page.screencastFrameAck');
        const brief = sent.map((c) => c.params && c.params.type
            ? `${c.method.split('.')[1]}:${c.params.type}@${c.params.x},${c.params.y}` : c.method.split('.')[1]);
        assert.deepStrictEqual(brief.slice(0, 7), [
            'dispatchMouseEvent:mouseMoved@400,150', 'dispatchMouseEvent:mousePressed@400,150',
            'dispatchMouseEvent:mouseReleased@400,150',
            'dispatchMouseEvent:mouseMoved@80,300', 'dispatchMouseEvent:mousePressed@80,300',
            'dispatchMouseEvent:mouseMoved@480,300', 'dispatchMouseEvent:mouseReleased@480,300'
        ], 'a tap, then a press-drag-release -- what a "Press & Hold" or a slider needs');
        const wheel = sent.find((c) => c.params && c.params.type === 'mouseWheel');
        assert.strictEqual(wheel.params.deltaY, 300, 'half a frame down is 300 CSS px');
        assert.ok(!sent.some((c) => c.method === 'Input.insertText'),
            'typing is key presses, never inserted text: bot protection reads key events (#61)');
        const keys = sent.filter((c) => c.method === 'Input.dispatchKeyEvent');
        assert.deepStrictEqual(keys.map((k) => `${k.params.type}:${k.params.key}`), [
            'keyDown:h', 'keyUp:h', 'keyDown:e', 'keyUp:e', 'keyDown:l', 'keyUp:l', 'keyDown:l', 'keyUp:l',
            'keyDown:o', 'keyUp:o', 'keyDown:Enter', 'keyUp:Enter'
        ], 'one key press per character, then Enter');
        assert.strictEqual(keys[0].params.text, 'h', 'each key press types its character');
        assert.strictEqual(keys[0].params.code, 'KeyH');
        assert.strictEqual(keys[10].params.text, '\r', 'Enter submits a form, as a keyboard would');
        assert.deepStrictEqual(sent.find((c) => c.method === 'Page.navigateToHistoryEntry').params, { entryId: 7 },
            'Back is the previous history entry');

        // Refused: from another origin, not JSON, a key outside the list, too big.
        const before = cdp.calls.length;
        assert.strictEqual((await post(view, cookie, { t: 'text', v: 'x' }, { origin: 'http://evil.example' })).status, 404);
        assert.strictEqual((await post(view, cookie, { t: 'text', v: 'x' }, { 'content-type': 'text/plain' })).status, 404);
        assert.strictEqual((await post(view, cookie, { t: 'key', k: 'F12' })).status, 400);
        assert.strictEqual((await post(view, cookie, { t: 'text', v: 'x'.repeat(10000) })).status, 413);
        assert.strictEqual((await post(view, 'hm=guess', { t: 'text', v: 'x' })).status, 404, 'not without the claim');
        await settle();
        assert.strictEqual(cdp.calls.slice(before).filter((c) => c.method.startsWith('Input.')).length, 0);

        assert.strictEqual((await post(view, cookie, { t: 'done' })).status, 204);
        assert.strictEqual((await post(view, cookie, { t: 'end' })).status, 204);
        assert.deepStrictEqual(calls, { done: 1, end: 1 });
    } finally {
        if (watching) watching.close();
        await view.close();
    }
});

test('T7: a view that cannot listen leaves nothing running; malformed HTTP is a 404; streams do not pile up', async () => {
    // A port already taken: the view cannot start, and starts nothing.
    const blocker = http.createServer(() => {});
    await new Promise((r) => blocker.listen(0, '127.0.0.1', r));
    const cdp = fakeCdp();
    try {
        await assert.rejects(mirror.startMirror({ host: '127.0.0.1', port: blocker.address().port, cdp }), /EADDRINUSE/);
        assert.ok(!cdp.calls.some((c) => c.method === 'Page.startScreencast') ||
            cdp.calls.some((c) => c.method === 'Page.stopScreencast'), 'no screencast is left running');
        assert.strictEqual(cdp.listenerCount('Page.screencastFrame'), 0, 'no frame listener is left attached');
        assert.ok(cdp.detached, 'the CDP session is let go');
    } finally {
        blocker.close();
    }

    const view = await mirror.startMirror({ host: '127.0.0.1', cdp: fakeCdp() });
    try {
        // Not HTTP at all: the same bare 404 as everything else, not Node's 400.
        const raw = await new Promise((resolve, reject) => {
            const socket = require('net').connect(view.port, '127.0.0.1', () => socket.write('NOT HTTP\r\n\r\n'));
            let got = '';
            socket.setEncoding('utf8');
            socket.on('data', (d) => { got += d; });
            socket.on('end', () => resolve(got));
            socket.on('error', reject);
        });
        assert.match(raw, /^HTTP\/1\.1 404 /, raw);

        // ONE BROWSER, NOT A PILE OF STREAMS: the holder reconnecting again and
        // again keeps a few live streams at most -- the oldest go.
        const { cookie, stream } = await claim(view);
        const more = [];
        for (let i = 0; i < 6; i++) {
            const s = events(view.url + 'events', cookie);
            await s.next('status');
            more.push(s);
        }
        await settle();
        assert.ok(view.clients() <= mirror.MAX_STREAMS, `${view.clients()} live streams for one browser`);
        assert.strictEqual(view.clients(), mirror.MAX_STREAMS);
        for (const s of [stream, ...more]) s.close();
    } finally {
        await view.close();
    }
});

// ---------------------------------------------------------------------------
// E1 -- a real browser
// ---------------------------------------------------------------------------

// ---------------------------------------------------------------------------
// The page's own text boxes (#155)
// ---------------------------------------------------------------------------

/** A lister that answers what `state.list` holds -- the recorder's mirror-fields.readFields. */
function fakeFields(state) {
    return async () => ({ vw: 400, vh: 300, fields: state.list });
}

const EMAIL_BOX = { x: 40, y: 30, w: 200, h: 30, kind: 'username', type: 'email', value: 'a@b.invalid',
    length: 11, maxLength: 512, label: 'Email' };
const PASSWORD_BOX = { x: 40, y: 90, w: 200, h: 30, kind: 'password', type: 'password', length: 3,
    maxLength: 512, label: 'Password' };

/** Key events since `mark`, as `type:key`. */
function keyLog(cdp, mark) {
    return cdp.calls.slice(mark).filter((c) => c.method === 'Input.dispatchKeyEvent' || c.method === 'Input.insertText')
        .map((c) => (c.method === 'Input.insertText' ? `insert:${c.params.text}` : `${c.params.type}:${c.params.key}`));
}

test('T8: the page\'s text boxes reach the phone -- placed, typed, no password value -- and only when they change', async () => {
    const cdp = fakeCdp();
    // A lister that misbehaves and offers a password's value: it is not passed on.
    const state = { list: [EMAIL_BOX, Object.assign({ value: 'leaked-pw' }, PASSWORD_BOX)] };
    const view = await mirror.startMirror({ host: '127.0.0.1', cdp, fields: fakeFields(state), fieldPollMs: 30 });
    let watching = null;
    try {
        const claimed = await claim(view);
        watching = claimed.stream;
        const first = await watching.next('fields');
        assert.strictEqual(typeof first.g, 'number');
        assert.deepStrictEqual(first.f[0], { i: 0, x: 0.1, y: 0.1, w: 0.5, h: 0.1, k: 'username', t: 'email',
            ac: 'username', v: 'a@b.invalid', n: 11, ml: 512, l: 'Email' }, 'as fractions of the picture');
        assert.strictEqual(first.f[1].k, 'password');
        assert.strictEqual(first.f[1].t, 'password');
        assert.strictEqual(first.f[1].ac, 'current-password', 'what a password manager fills');
        assert.strictEqual(first.f[1].n, 3, 'whether it holds something');
        assert.ok(!('v' in first.f[1]), 'a password\'s value never reaches the phone');
        assert.ok(!JSON.stringify(watching.got).includes('leaked-pw'), 'not anywhere in the stream');
        // Unchanged: nothing more is sent.
        await new Promise((r) => setTimeout(r, 200));
        assert.strictEqual(watching.got.filter((g) => g.event === 'fields').length, 1, 'an unchanged list is sent once');
        // A VALUE changed (the person is typing): sent again, the same
        // generation -- the boxes are the same boxes.
        for (let n = 1; n <= 8; n++) {
            state.list = [Object.assign({}, EMAIL_BOX, { value: 'a@b.invalid'.slice(0, n), length: n }), PASSWORD_BOX];
            const typing = await watching.next('fields');
            assert.strictEqual(typing.g, first.g, `value change ${n}: the same generation`);
            assert.strictEqual(typing.f[0].v, 'a@b.invalid'.slice(0, n));
        }
        // The BOXES changed: a new generation.
        state.list = [EMAIL_BOX];
        const second = await watching.next('fields');
        assert.ok(second.g > first.g, 'a new generation');
        assert.strictEqual(second.f.length, 1);
    } finally {
        if (watching) watching.close();
        await view.close();
    }
});

test('T9: typing into a box -- cleared on focus, then each change as key presses', async () => {
    const cdp = fakeCdp();
    const state = { list: [EMAIL_BOX, PASSWORD_BOX] };
    const view = await mirror.startMirror({ host: '127.0.0.1', cdp, fields: fakeFields(state), fieldPollMs: 30, keyGapMs: 0 });
    let watching = null;
    try {
        const claimed = await claim(view);
        const cookie = claimed.cookie;
        watching = claimed.stream;
        cdp.frame(400, 300);
        const { g } = await watching.next('fields');

        // No focus yet: a value goes nowhere.
        let mark = cdp.calls.length;
        assert.strictEqual((await post(view, cookie, { t: 'value', v: 'nowhere' })).status, 204);
        await settle();
        assert.deepStrictEqual(keyLog(cdp, mark), [], 'nothing is typed without a box');

        // FOCUS the email box: a tap in its middle, then the box cleared --
        // select all, on any platform, then Backspace.
        mark = cdp.calls.length;
        assert.strictEqual((await post(view, cookie, { t: 'focus', g, i: 0 })).status, 204);
        await settle();
        const pressed = cdp.calls.slice(mark).find((c) => c.params && c.params.type === 'mousePressed');
        assert.ok(Math.abs(pressed.params.x - 140) < 0.01 && Math.abs(pressed.params.y - 45) < 0.01,
            `the middle of the box, in the page: ${pressed.params.x},${pressed.params.y}`);
        const cleared = cdp.calls.slice(mark).filter((c) => c.method === 'Input.dispatchKeyEvent');
        assert.deepStrictEqual(cleared[0].params.commands, ['selectAll'], 'select all, on any platform');
        assert.deepStrictEqual(keyLog(cdp, mark).slice(2), ['rawKeyDown:Backspace', 'keyUp:Backspace']);
        // The phone sends what its box shows: typed in whole.
        mark = cdp.calls.length;
        await post(view, cookie, { t: 'value', v: 'a@b.invalid' });
        await settle();
        assert.strictEqual(keyLog(cdp, mark).filter((k) => k.startsWith('keyDown:')).length, 11, 'one key per character');

        // An APPEND is just the new characters.
        mark = cdp.calls.length;
        await post(view, cookie, { t: 'value', v: 'a@b.invalidX!' });
        await settle();
        assert.deepStrictEqual(keyLog(cdp, mark), ['keyDown:X', 'keyUp:X', 'keyDown:!', 'keyUp:!']);
        const bang = cdp.calls.slice(mark).find((c) => c.params && c.params.key === '!');
        assert.strictEqual(bang.params.code, 'Digit1', 'the key that types it');
        // A DELETION at the end is Backspace.
        mark = cdp.calls.length;
        await post(view, cookie, { t: 'value', v: 'a@b.invalidX' });
        await settle();
        assert.deepStrictEqual(keyLog(cdp, mark), ['rawKeyDown:Backspace', 'keyUp:Backspace']);
        // An EDIT IN THE MIDDLE: arrow back to it, delete, type, back to the end.
        mark = cdp.calls.length;
        await post(view, cookie, { t: 'value', v: 'a@c.invalidX' });
        await settle();
        const edit = keyLog(cdp, mark);
        assert.deepStrictEqual(edit.filter((k) => k === 'rawKeyDown:ArrowLeft').length, 9, 'back past ".invalidX"');
        assert.deepStrictEqual(edit.slice(18), ['rawKeyDown:Backspace', 'keyUp:Backspace', 'keyDown:c', 'keyUp:c',
            'rawKeyDown:End', 'keyUp:End']);
        // A CHARACTER NO KEY TYPES is inserted whole.
        mark = cdp.calls.length;
        await post(view, cookie, { t: 'value', v: 'a@c.invalidXé' });
        await settle();
        assert.deepStrictEqual(keyLog(cdp, mark), ['insert:é']);

        // FOCUS the password box: cleared the same way.
        mark = cdp.calls.length;
        await post(view, cookie, { t: 'focus', g, i: 1 });
        await settle();
        assert.deepStrictEqual(keyLog(cdp, mark).slice(2), ['rawKeyDown:Backspace', 'keyUp:Backspace']);
        mark = cdp.calls.length;
        await post(view, cookie, { t: 'value', v: 'Pw9' });
        await settle();
        assert.deepStrictEqual(keyLog(cdp, mark), ['keyDown:P', 'keyUp:P', 'keyDown:w', 'keyUp:w', 'keyDown:9', 'keyUp:9']);

        // A focus on a box from a generation nobody has: nothing -- and the
        // Enter after it is NOT pressed (it would submit the form from the
        // box before, without this one: found in CI), and the phone is told
        // to tap the box again.
        mark = cdp.calls.length;
        await post(view, cookie, { t: 'focus', g: g + 1000, i: 0 });
        await post(view, cookie, { t: 'value', v: 'stale' });
        await post(view, cookie, { t: 'key', k: 'Enter' });
        await settle();
        assert.ok(!cdp.calls.slice(mark).some((c) => c.method.startsWith('Input.')), 'an unknown box is nothing, nor its Enter');
        const lost = await watching.next('lost');
        assert.match(lost.text, /tap it again/);
        // A phone that reconnects meanwhile is told too.
        const again = events(view.url + 'events', cookie);
        try {
            assert.match((await again.next('lost')).text, /tap it again/, 'a reconnected phone is told');
        } finally {
            again.close();
        }
        // A box found again: Enter works as before.
        mark = cdp.calls.length;
        await post(view, cookie, { t: 'focus', g, i: 0 });
        await post(view, cookie, { t: 'key', k: 'Enter' });
        await settle();
        assert.ok(keyLog(cdp, mark).includes('keyDown:Enter'), 'after a focus that landed, Enter is pressed');
        // Malformed messages are refused.
        assert.strictEqual((await post(view, cookie, { t: 'focus', g: -1, i: 0 })).status, 400);
        assert.strictEqual((await post(view, cookie, { t: 'focus', g, i: 'x' })).status, 400);
        assert.strictEqual((await post(view, cookie, { t: 'value', v: 'x'.repeat(513) })).status, 400);
    } finally {
        if (watching) watching.close();
        await view.close();
    }
});

test('T10: a typed password or sign-in name reaches the scrub once it is final -- never a prefix', async () => {
    const cdp = fakeCdp();
    const OTP_BOX = Object.assign({}, EMAIL_BOX, { y: 150, kind: 'otp', type: 'text', value: '', length: 0 });
    const TEXT_BOX = Object.assign({}, EMAIL_BOX, { y: 200, kind: 'email', value: '', length: 0 });
    const state = { list: [Object.assign({}, EMAIL_BOX, { value: '', length: 0 }), PASSWORD_BOX, OTP_BOX, TEXT_BOX] };
    const typed = [];
    let done = 0;
    const view = await mirror.startMirror({ host: '127.0.0.1', cdp, fields: fakeFields(state), fieldPollMs: 30,
        keyGapMs: 0, onTyped: (t) => typed.push(t), onDone: () => { done++; } });
    let watching = null;
    try {
        const claimed = await claim(view);
        const cookie = claimed.cookie;
        watching = claimed.stream;
        cdp.frame(400, 300);
        const { g } = await watching.next('fields');
        // The sign-in name, typed a character at a time: nothing until it is left.
        await post(view, cookie, { t: 'focus', g, i: 0 });
        for (const v of ['o', 'ow', 'own', 'owne', 'owner']) await post(view, cookie, { t: 'value', v });
        await settle();
        assert.deepStrictEqual(typed, [], 'not while it is being typed');
        // Left for the password box: the name is final.
        await post(view, cookie, { t: 'focus', g, i: 1 });
        for (const v of ['s', 'se', 'sec', 'secret-1']) await post(view, cookie, { t: 'value', v });
        await settle();
        assert.deepStrictEqual(typed, [{ kind: 'username', value: 'owner' }]);
        // Enter: the password is final.
        await post(view, cookie, { t: 'key', k: 'Enter' });
        await settle();
        assert.deepStrictEqual(typed, [{ kind: 'username', value: 'owner' }, { kind: 'password', value: 'secret-1' }]);
        // A one-time code and an email box are not secrets the scrub is given.
        await post(view, cookie, { t: 'focus', g, i: 2 });
        await post(view, cookie, { t: 'value', v: '123456' });
        await post(view, cookie, { t: 'blur' });
        await post(view, cookie, { t: 'focus', g, i: 3 });
        await post(view, cookie, { t: 'value', v: 'news@example.invalid' });
        await post(view, cookie, { t: 'blur' });
        // The same password again, then "I'm done": not reported twice.
        await post(view, cookie, { t: 'focus', g, i: 1 });
        await post(view, cookie, { t: 'value', v: 'secret-1' });
        await post(view, cookie, { t: 'done' });
        await settle();
        assert.strictEqual(done, 1);
        assert.deepStrictEqual(typed, [{ kind: 'username', value: 'owner' }, { kind: 'password', value: 'secret-1' }]);
    } finally {
        if (watching) watching.close();
        await view.close();
    }
    // Closing makes whatever is in a box final. (A view of its own: once "I'm
    // done" has handed the browser back, nothing more is typed into it -- T20.)
    const cdp2 = fakeCdp();
    const typed2 = [];
    const view2 = await mirror.startMirror({ host: '127.0.0.1', cdp: cdp2, fields: fakeFields(state), fieldPollMs: 30,
        keyGapMs: 0, onTyped: (t) => typed2.push(t) });
    let watching2 = null;
    try {
        const claimed = await claim(view2);
        watching2 = claimed.stream;
        cdp2.frame(400, 300);
        const { g } = await watching2.next('fields');
        await post(view2, claimed.cookie, { t: 'focus', g, i: 1 });
        await post(view2, claimed.cookie, { t: 'value', v: 'second-pw' });
        await settle();
        assert.deepStrictEqual(typed2, [], 'not while it is being typed');
        await view2.close();
        assert.deepStrictEqual(typed2, [{ kind: 'password', value: 'second-pw' }], 'closing makes it final');
    } finally {
        if (watching2) watching2.close();
        await view2.close();
    }
});

test('T11: the phone\'s status line says what to do -- sign in yourself, or answer the check', () => {
    const signInStatus = mirror.handOverStatus({ reason: 'the site asks you to sign in', why: 'sign-in' });
    assert.match(signInStatus.text, /^Handed over to you: the site asks you to sign in\./);
    assert.match(signInStatus.text, /Sign in yourself: tap a box in the page to type in it/);
    assert.doesNotMatch(signInStatus.text, /Answer it/);
    const check = mirror.handOverStatus({ reason: 'the site put up a bot check', why: 'challenge' });
    assert.match(check.text, /Answer it yourself if you choose to/);
});

test('T12: text from the masked fallback box reaches the scrub -- as one value, once final; unmasked text does not', async () => {
    const cdp = fakeCdp();
    const typed = [];
    const view = await mirror.startMirror({ host: '127.0.0.1', cdp, keyGapMs: 0, onTyped: (t) => typed.push(t) });
    let watching = null;
    try {
        const claimed = await claim(view);
        const cookie = claimed.cookie;
        watching = claimed.stream;
        cdp.frame(400, 300);
        // Typed in pieces, a mistake taken back with Delete, then Enter.
        await post(view, cookie, { t: 'text', v: 'fall', s: true });
        await post(view, cookie, { t: 'text', v: 'backX', s: true });
        await post(view, cookie, { t: 'key', k: 'Backspace' });
        await post(view, cookie, { t: 'text', v: '-pw', s: true });
        await settle();
        assert.deepStrictEqual(typed, [], 'not before it is final');
        await post(view, cookie, { t: 'key', k: 'Enter' });
        await settle();
        assert.deepStrictEqual(typed, [{ kind: 'password', value: 'fallback-pw' }]);
        // Unmasked text (a search box) is not a secret.
        await post(view, cookie, { t: 'text', v: 'one-way flights' });
        await post(view, cookie, { t: 'key', k: 'Enter' });
        // A masked piece left in the box when the view closes is final then.
        await post(view, cookie, { t: 'text', v: 'second-secret', s: true });
        await settle();
        await view.close();
        assert.deepStrictEqual(typed, [{ kind: 'password', value: 'fallback-pw' }, { kind: 'password', value: 'second-secret' }]);
        assert.strictEqual(mirror.parseInput({ t: 'text', v: 'x', s: 'yes' }).s, false, 'only true masks');
    } finally {
        if (watching) watching.close();
        await view.close();
    }
});

test('T13: a tap on the picture makes what was typed final BEFORE the tap reaches the page', async () => {
    const cdp = fakeCdp();
    const state = { list: [Object.assign({}, EMAIL_BOX, { value: '', length: 0 }), PASSWORD_BOX] };
    const order = [];
    const send = cdp.send;
    cdp.send = async (method, params) => {
        if (method === 'Input.dispatchMouseEvent' && params.type === 'mousePressed') order.push(`press@${Math.round(params.y)}`);
        return send(method, params);
    };
    const view = await mirror.startMirror({ host: '127.0.0.1', cdp, fields: fakeFields(state), fieldPollMs: 30,
        keyGapMs: 0, onTyped: (t) => order.push(`typed:${t.kind}`) });
    let watching = null;
    try {
        const claimed = await claim(view);
        const cookie = claimed.cookie;
        watching = claimed.stream;
        cdp.frame(400, 300);
        const { g } = await watching.next('fields');
        await post(view, cookie, { t: 'focus', g, i: 1 });
        await post(view, cookie, { t: 'value', v: 'tapped-pw' });
        // The page's own "Sign in" button, tapped in the picture.
        await post(view, cookie, { t: 'tap', x: 0.5, y: 0.8 });
        await settle();
        assert.deepStrictEqual(order, ['press@105', 'typed:password', 'press@240'],
            'the box was tapped, then the password was final, then the button was tapped');
        // The tap moved the page's focus: later text is not added to that box.
        await post(view, cookie, { t: 'value', v: 'tapped-pw-and-more' });
        await settle();
        await view.close();
        assert.deepStrictEqual(order.filter((o) => o.startsWith('typed')), ['typed:password']);
    } finally {
        if (watching) watching.close();
        await view.close();
    }
});

test('T14: "End the capture" acts at once, even behind a long typing replay -- and the replay stops', async () => {
    const cdp = fakeCdp();
    let ended = 0;
    const view = await mirror.startMirror({ host: '127.0.0.1', cdp, keyGapMs: 50, onEnd: () => { ended++; } });
    let watching = null;
    try {
        const claimed = await claim(view);
        const cookie = claimed.cookie;
        watching = claimed.stream;
        cdp.frame(400, 300);
        // 200 characters at 50 ms each: ten seconds of typing.
        await post(view, cookie, { t: 'text', v: 'x'.repeat(200) });
        await new Promise((r) => setTimeout(r, 200));
        const started = Date.now();
        await post(view, cookie, { t: 'end' });
        while (!ended && Date.now() - started < 3000) await settle();
        assert.strictEqual(ended, 1, `"End the capture" waited ${Date.now() - started} ms behind the typing`);
        await view.close();
        const keys = cdp.calls.filter((c) => c.method === 'Input.dispatchKeyEvent' && c.params.type === 'keyDown').length;
        assert.ok(keys < 100, `the replay stopped when the view closed: ${keys} of 200 keys were pressed`);
    } finally {
        if (watching) watching.close();
        await view.close();
    }
});

test('T15: the recorder is told -- never the token -- that the link was opened, that the picture reaches the phone, and of a second opener', async () => {
    // #168: a phone saw only white and the recorder's output said nothing
    // about it, so nobody could tell a phone that never arrived from a view
    // that sent it nothing.
    const cdp = fakeCdp();
    const said = [];
    const view = await mirror.startMirror({ host: '127.0.0.1', cdp, say: (line) => said.push(line) });
    const { cookie, stream } = await claim(view);
    try {
        assert.strictEqual(said.filter((l) => /hand-over link was opened -- the phone view is now held/.test(l)).length, 1,
            `the opening is said, once:\n${said.join('\n')}`);
        assert.ok(!said.some((l) => /is live/.test(l)), 'no picture has reached the phone yet');
        cdp.frame(800, 600, '/9j/AAAA', 1);
        await stream.next('frame');
        cdp.frame(800, 600, '/9j/BBBB', 2);
        await stream.next('frame');
        assert.strictEqual(said.filter((l) => /phone view is live: the first picture of the capture browser was sent to it/.test(l)).length, 1,
            `the first picture is said, once:\n${said.join('\n')}`);
        // The browser holding the view reloading and reconnecting is not news.
        assert.strictEqual((await request(view.url, { headers: { cookie } })).status, 200);
        const again = events(view.url + 'events', cookie);
        await again.next('frame');
        again.close();
        assert.strictEqual(said.length, 2, `a reload says nothing new:\n${said.join('\n')}`);
        // A SECOND HOLDER of the link: refused, and the recorder says so -- a
        // link preview that got there first is how a phone ends up shut out.
        assert.strictEqual((await request(view.url)).status, 410);
        assert.ok(said.some((l) => /opened again by another browser and refused/.test(l)), said.join('\n'));
        // A WRONG token is nobody: not a line.
        assert.strictEqual((await request(view.url.replace(view.token, 'A'.repeat(view.token.length)))).status, 404);
        assert.strictEqual(said.length, 3, said.join('\n'));
        for (const line of said) {
            assert.ok(!line.includes(view.token) && !line.includes('/m/') && !line.includes(String(view.port)),
                `a line about the phone view never carries the link: ${line}`);
        }
    } finally {
        stream.close();
        await view.close();
    }
});

test('T16: no picture from the browser -- the recorder and the phone are told in words; a picture that comes later is shown', async () => {
    // A view whose picture comes in time never says there is none.
    const quick = fakeCdp();
    const quickSaid = [];
    const fine = await mirror.startMirror({ host: '127.0.0.1', cdp: quick, firstFrameWaitMs: 200,
        say: (line) => quickSaid.push(line) });
    quick.frame(800, 600, '/9j/SOON', 1);
    const watching = await claim(fine);
    await new Promise((r) => setTimeout(r, 400));
    assert.ok(!quickSaid.some((l) => /no picture/.test(l)), quickSaid.join('\n'));
    assert.ok(!watching.stream.got.some((g) => g.event === 'noframe'), 'a phone with a picture is not told there is none');
    watching.stream.close();
    await fine.close();

    const cdp = fakeCdp();
    const said = [];
    const view = await mirror.startMirror({ host: '127.0.0.1', cdp, firstFrameWaitMs: 200, say: (line) => said.push(line) });
    const { cookie, stream } = await claim(view);
    try {
        const words = await stream.next('noframe', 5000);
        assert.match(words.text, /No picture of the capture browser has arrived/);
        assert.match(words.text, /"I'm done, continue" or "End the capture"/, 'the buttons are named: they still work');
        assert.ok(said.some((l) => /capture browser has sent no picture of the page in \d+ s; the phone view says so/.test(l)),
            said.join('\n'));
        // A PHONE THAT CONNECTS AFTER is told at once -- not a blank wait.
        const late = events(view.url + 'events', cookie);
        assert.match((await late.next('noframe', 2000)).text, /No picture/);
        late.close();
        // The picture comes after all: it is shown, and said.
        cdp.frame(800, 600, '/9j/LATE', 1);
        assert.strictEqual((await stream.next('frame')).d, '/9j/LATE');
        assert.ok(said.some((l) => /phone view is live/.test(l)), said.join('\n'));
        const later = events(view.url + 'events', cookie);
        assert.strictEqual((await later.next('frame')).d, '/9j/LATE', 'a phone that connects now gets the picture');
        assert.ok(!later.got.some((g) => g.event === 'noframe'), 'and not the words');
        later.close();
    } finally {
        stream.close();
        await view.close();
    }

    // WHY, when Chrome says: a tab it reports hidden sends no picture, and
    // the line says so -- the next real run tells "hidden" from "no reason".
    const hiddenCdp = fakeCdp();
    const hiddenSaid = [];
    const hidden = await mirror.startMirror({ host: '127.0.0.1', cdp: hiddenCdp, firstFrameWaitMs: 200,
        say: (line) => hiddenSaid.push(line) });
    try {
        hiddenCdp.emit('Page.screencastVisibilityChanged', { visible: false });
        await new Promise((r) => setTimeout(r, 400));
        assert.ok(hiddenSaid.some((l) => /sent no picture of the page in \d+ s \(Chrome reports the tab as hidden\)/.test(l)),
            hiddenSaid.join('\n'));
        assert.ok(!said.some((l) => /hidden/.test(l)), 'a tab never reported hidden is not said to be');
    } finally {
        await hidden.close();
    }
});

/** A fake CDP session on which `methods` are never answered -- a tab that does not answer. */
function hungCdp(methods, after = {}) {
    const cdp = fakeCdp();
    const answer = cdp.send;
    cdp.send = (method, params) => {
        if (methods.includes(method)) { cdp.calls.push({ method, params }); return new Promise(() => {}); }
        if (after[method]) {
            cdp.calls.push({ method, params });
            return new Promise((r) => setTimeout(() => r({}), after[method]));
        }
        return answer(method, params);
    };
    return cdp;
}

/** `promise`'s outcome, or 'still waiting' after `ms` -- so a hang fails an assertion, not the run. */
function within(promise, ms) {
    let timer;
    return Promise.race([
        Promise.resolve(promise).then((v) => ({ value: v }), (e) => ({ error: e })),
        new Promise((r) => { timer = setTimeout(() => r('still waiting'), ms); })
    ]).finally(() => clearTimeout(timer));
}

/** A port nothing listens on now. */
async function freePort() {
    const s = http.createServer();
    await new Promise((r) => s.listen(0, '127.0.0.1', r));
    const port = s.address().port;
    await new Promise((r) => s.close(r));
    return port;
}

const PICTURELESS = 'the phone view has no picture of the tab (the browser did not answer for the tab); its two buttons still work.';

test('T17: a tab that does not answer -- the view still starts, in ONE bounded wait, with words and both buttons and nothing relayed', async () => {
    // Reviews of #168: a tab another debugging client holds (an extension's)
    // may never answer Page.startScreencast. The view gives up on the picture
    // -- one deadline for the whole start, not one per call -- and serves the
    // phone anyway: it says so in words, and its two buttons work.
    const cdp = hungCdp(['Page.bringToFront', 'Page.startScreencast']);
    const said = [];
    let done = 0;
    let fieldReads = 0;
    const t0 = Date.now();
    const started = await within(mirror.startMirror({ host: '127.0.0.1', cdp, deadlineMs: 1000, firstFrameWaitMs: 100,
        keyGapMs: 0, fieldPollMs: 50, say: (line) => said.push(line), onDone: () => { done++; },
        fields: async () => { fieldReads++; return { vw: 400, vh: 300, fields: [] }; } }), 5000);
    assert.notStrictEqual(started, 'still waiting', 'the start is bounded');
    assert.ok(started.value, `the view starts without its picture: ${started.error}`);
    const elapsed = Date.now() - t0;
    assert.ok(elapsed < 1600, `one deadline for the whole start, not one per call: ${elapsed} ms`);
    const view = started.value;
    try {
        assert.strictEqual(view.pictureless, PICTURELESS, 'the recorder is given a plain line to say');
        assert.strictEqual(cdp.listenerCount('Page.screencastFrame'), 0, 'no frame listener is left attached');
        const { cookie, stream } = await claim(view);
        const words = await stream.next('noframe', 2000);
        assert.match(words.text, /no picture of the capture browser/i);
        assert.match(words.text, /"I'm done, continue" or "End the capture"/, 'the buttons are named: they work');
        // Nothing reaches a tab there is no picture of.
        await post(view, cookie, { t: 'tap', x: 0.5, y: 0.5 });
        await post(view, cookie, { t: 'key', k: 'Enter' });
        await new Promise((r) => setTimeout(r, 300));
        assert.ok(!cdp.calls.some((c) => /^Input\./.test(c.method)), 'no input is relayed to it');
        assert.strictEqual(fieldReads, 0, 'and its text boxes are not read');
        assert.ok(cdp.detached, 'the session is let go');
        assert.strictEqual((await post(view, cookie, { t: 'done' })).status, 204);
        const deadline = Date.now() + 3000;
        while (!done && Date.now() < deadline) await settle();
        assert.strictEqual(done, 1, '"I\'m done, continue" still works');
        assert.ok(!said.some((l) => /sent no picture/.test(l)), `no second, timed no-picture line: ${JSON.stringify(said)}`);
        stream.close();
    } finally {
        await view.close();
    }

    // A screencast the browser starts LATE, after the view gave up on it, is stopped.
    const sleepy = hungCdp([], { 'Page.startScreencast': 400 });
    const late = await mirror.startMirror({ host: '127.0.0.1', cdp: sleepy, deadlineMs: 200 });
    try {
        assert.strictEqual(late.pictureless, PICTURELESS);
        await new Promise((r) => setTimeout(r, 700));
        assert.ok(sleepy.calls.some((c) => c.method === 'Page.stopScreencast'), 'the late screencast is stopped');
    } finally {
        await late.close();
    }

    // Bringing the tab in front is best effort: unanswered, the view still has its picture.
    const front = hungCdp(['Page.bringToFront']);
    const frontStart = await within(mirror.startMirror({ host: '127.0.0.1', cdp: front, deadlineMs: 1000 }), 3000);
    assert.ok(frontStart.value, `an unanswered bringToFront does not stop the view: ${frontStart.error || frontStart}`);
    assert.strictEqual(frontStart.value.pictureless, null, 'the screencast started: it has its picture');
    await frontStart.value.close();

    // THE NO-PICTURE WAIT COUNTS FROM WHEN THE BROWSER STARTED THE
    // SCREENCAST: a slow start is not "no picture" when the picture comes.
    const slow = hungCdp([], { 'Page.startScreencast': 500 });
    const slowSaid = [];
    const view2 = await mirror.startMirror({ host: '127.0.0.1', cdp: slow, firstFrameWaitMs: 300, deadlineMs: 2000,
        say: (line) => slowSaid.push(line) });
    try {
        setTimeout(() => slow.frame(800, 600), 100);
        await new Promise((r) => setTimeout(r, 600));
        assert.ok(!slowSaid.some((l) => /sent no picture/.test(l)),
            `a picture that came 100 ms after a slow start is not "no picture": ${JSON.stringify(slowSaid)}`);
    } finally {
        await view2.close();
    }
});

test('T18: a tab that stops answering never makes the buttons dead -- input moves on, "done" hands back, the view closes', async () => {
    // Review of #168: every relayed input waited in one queue on CDP calls
    // nothing bounded, and "I'm done, continue" and close() waited behind it.
    const cdp = hungCdp(['Input.dispatchMouseEvent']);
    let done = 0;
    const view = await mirror.startMirror({ host: '127.0.0.1', cdp, keyGapMs: 0, deadlineMs: 300, onDone: () => { done++; } });
    const { cookie, stream } = await claim(view);
    try {
        cdp.frame(800, 600);
        await stream.next('frame');
        // Input after a stuck tap still reaches the page.
        await post(view, cookie, { t: 'tap', x: 0.5, y: 0.5 });
        await post(view, cookie, { t: 'key', k: 'Escape' });
        const deadline = Date.now() + 8000;
        while (!cdp.calls.some((c) => c.method === 'Input.dispatchKeyEvent') && Date.now() < deadline) await settle();
        assert.ok(cdp.calls.some((c) => c.method === 'Input.dispatchKeyEvent'), 'the key after a stuck tap reached the page');
        // A frustrated person taps a page that answers nothing, ten times.
        for (let i = 0; i < 10; i++) assert.strictEqual((await post(view, cookie, { t: 'tap', x: 0.5, y: 0.5 })).status, 204);
        const tapped = Date.now();
        assert.strictEqual((await post(view, cookie, { t: 'done' })).status, 204);
        while (!done && Date.now() - tapped < 5000) await settle();
        assert.strictEqual(done, 1, '"I\'m done, continue" reached the recorder');
        assert.ok(Date.now() - tapped < 1500, `"I'm done" did not wait behind the stuck taps: ${Date.now() - tapped} ms`);
        for (let i = 0; i < 10; i++) await post(view, cookie, { t: 'tap', x: 0.5, y: 0.5 });
        assert.notStrictEqual(await within(view.close(), 1500), 'still waiting', 'close() does not wait behind the stuck taps');
    } finally {
        stream.close();
        void view.close();
    }
});

test('T19: a read of the text boxes the tab is slow to answer -- no second read piles up behind it, and reads go on after', async () => {
    let inFlight = 0;
    let most = 0;
    let reads = 0;
    const fields = () => {
        reads++;
        inFlight++;
        most = Math.max(most, inFlight);
        const ms = reads === 1 ? 1000 : 0;
        return new Promise((r) => setTimeout(() => {
            inFlight--;
            r({ vw: 400, vh: 300, fields: [{ x: 10, y: 10, w: 100, h: 20, kind: 'username', type: 'text' }] });
        }, ms));
    };
    const view = await mirror.startMirror({ host: '127.0.0.1', cdp: fakeCdp(), fields, fieldPollMs: 50, deadlineMs: 200 });
    const { stream } = await claim(view);
    try {
        const got = await stream.next('fields', 5000);
        assert.strictEqual(got.f.length, 1, 'the box list arrived after a read the tab was slow to answer');
        assert.strictEqual(most, 1, 'no second read was started while one was unanswered');
    } finally {
        stream.close();
        await view.close();
    }
});

test('T20: nothing the person sent reaches the page after "I\'m done" handed it back -- not even when the tab wakes', async () => {
    // Re-review of #168: taps queued behind a stuck one were relayed after
    // "I'm done, continue" had handed the browser back -- into the agent's turn.
    const cdp = fakeCdp();
    const answer = cdp.send;
    let wake;
    const woken = new Promise((r) => { wake = r; });
    let seq = 0;
    cdp.send = (method, params) => {
        if (/^Input\./.test(method)) {
            cdp.calls.push({ method, params, n: ++seq });
            return method === 'Input.dispatchMouseEvent' ? woken.then(() => ({})) : Promise.resolve({});
        }
        return answer(method, params);
    };
    // The order of events, not the clock: everything relayed after this
    // number was relayed after the hand-back. The tab wakes the moment the
    // browser is handed back -- the worst moment.
    let doneN = 0;
    const view = await mirror.startMirror({ host: '127.0.0.1', cdp, keyGapMs: 0, deadlineMs: 300,
        onDone: () => { doneN = seq; wake(); } });
    const { cookie, stream } = await claim(view);
    try {
        cdp.frame(800, 600);
        await stream.next('frame');
        for (let i = 0; i < 5; i++) await post(view, cookie, { t: 'tap', x: 0.5, y: 0.5 });
        await post(view, cookie, { t: 'key', k: 'Enter' });
        await post(view, cookie, { t: 'text', v: 'late' });
        // "I'm done" half a step later, so that when it hands back, the second
        // tap is IN FLIGHT -- its first event sent, the tab not yet answering
        // -- and the rest are still queued: both must stop.
        await new Promise((r) => setTimeout(r, 150));
        await post(view, cookie, { t: 'done' });
        const deadline = Date.now() + 5000;
        while (!doneN && Date.now() < deadline) await settle();
        assert.ok(doneN, '"I\'m done, continue" handed back');
        const last = cdp.calls.find((c) => c.n === doneN);
        assert.ok(last && last.params.type === 'mouseMoved', `a tap was in flight when it handed back: ${JSON.stringify(last)}`);
        await new Promise((r) => setTimeout(r, 2500));
        const after = cdp.calls.filter((c) => c.n > doneN)
            .map((c) => `${c.method.split('.')[1]}${c.params && c.params.type ? ':' + c.params.type : ''}`);
        assert.deepStrictEqual(after, [], 'nothing reached the page once it was handed back');
    } finally {
        stream.close();
        await view.close();
    }
});

function integrationRequired(ciValue) {
    if (ciValue === undefined || ciValue === null) return false;
    const value = String(ciValue).trim();
    return !!value && value.toLowerCase() !== 'false';
}

function browserBlocker() {
    const capture = require(path.join(__dirname, 'capture-har.js'));
    const env = Object.assign({}, process.env,
        { NODE_PATH: process.env.HAR_CAPTURE_TEST_NODE_PATH || process.env.NODE_PATH || '' });
    const resolved = capture.resolvePlaywright({ cwd: process.cwd(), env });
    if (!resolved.found) return { why: 'the playwright module is not installed' };
    const chrome = capture.findChromeExecutable();
    if (!chrome.path) return { why: 'Google Chrome is not installed' };
    return { playwright: require(resolved.path), chrome: chrome.path };
}

test('E1: a real page reaches the phone view, and a tap and typing from it land in that page', async () => {
    const found = browserBlocker();
    if (found.why) {
        if (integrationRequired(process.env.CI)) throw new Error(`E1 cannot run: ${found.why} -- in CI that is a failure`);
        skipped.push(`E1 (${found.why})`);
        return;
    }
    // Headless, in a test only: the product never launches this browser.
    const browser = await found.playwright.chromium.launch({ executablePath: found.chrome, headless: true });
    let view = null;
    try {
        const page = await browser.newPage({ viewport: { width: 400, height: 300 } });
        await page.setContent('<html><body style="margin:0">' +
            '<button id="b" style="position:absolute;left:0;top:0;width:200px;height:100px" ' +
            'onclick="document.title=\'tapped\'">tap me</button>' +
            '<input id="i" style="position:absolute;left:200px;top:150px;width:200px;height:50px">' +
            '</body></html>');
        const cdp = await page.context().newCDPSession(page);
        view = await mirror.startMirror({ host: '127.0.0.1', cdp });
        const { cookie, stream } = await claim(view);
        try {
            const frame = await stream.next('frame', 15000);
            assert.ok(frame.d.startsWith('/9j/'), 'a JPEG of the live page');
            assert.deepStrictEqual([frame.w, frame.h], [400, 300], 'sized in CSS pixels, so a tap lands where it was aimed');
            // The button fills the top-left quarter: tap its middle.
            await post(view, cookie, { t: 'tap', x: 0.25, y: 1 / 6 });
            await page.waitForFunction(() => document.title === 'tapped', null, { timeout: 10000 });
            // Tap the field, then type into it -- Input.insertText, as a phone keyboard.
            await post(view, cookie, { t: 'tap', x: 0.75, y: 175 / 300 });
            await post(view, cookie, { t: 'text', v: 'typed on a phone' });
            await page.waitForFunction(() => document.getElementById('i').value === 'typed on a phone', null,
                { timeout: 10000 });
        } finally {
            stream.close();
        }
    } finally {
        if (view) await view.close();
        await browser.close();
    }
});

test('E2: the phone page itself, in a real browser: it shows the live page, and its taps, typing and button work', async () => {
    // E1 plays the phone over HTTP. This runs the PAGE'S OWN SCRIPT -- the
    // EventSource, the pointer handling, the text box, "I'm done, continue" --
    // in a real browser at a phone's size, against a real mirrored page.
    const found = browserBlocker();
    if (found.why) {
        if (integrationRequired(process.env.CI)) throw new Error(`E2 cannot run: ${found.why} -- in CI that is a failure`);
        skipped.push(`E2 (${found.why})`);
        return;
    }
    const browser = await found.playwright.chromium.launch({ executablePath: found.chrome, headless: true });
    let view = null;
    try {
        const site = await browser.newPage({ viewport: { width: 400, height: 300 } });
        await site.setContent('<html><body style="margin:0">' +
            '<button id="b" style="position:absolute;left:0;top:0;width:200px;height:100px" ' +
            'onclick="document.title=\'tapped\'">tap me</button>' +
            '<input id="i" style="position:absolute;left:200px;top:150px;width:200px;height:50px">' +
            '<input id="r" type="range" min="0" max="100" value="0" ' +
            'style="position:absolute;left:10px;top:240px;width:380px;height:40px;margin:0">' +
            '</body></html>');
        let done = 0;
        const typed = [];
        view = await mirror.startMirror({ host: '127.0.0.1', cdp: await site.context().newCDPSession(site),
            status: { state: 'handed-over', text: 'Handed over to you: a check.' }, onDone: () => { done++; },
            onTyped: (t) => typed.push(t), keyGapMs: 5 });
        // The phone: its own context (its own cookies), at a phone's width.
        const phoneContext = await browser.newContext({ viewport: { width: 390, height: 800 }, hasTouch: true, isMobile: true });
        const phone = await phoneContext.newPage();
        await phone.goto(view.url);
        await phone.waitForFunction(() => document.getElementById('status').textContent.includes('Handed over to you'),
            null, { timeout: 15000 });
        await phone.waitForFunction(() => (document.getElementById('screen').src || '').startsWith('data:image/jpeg'),
            null, { timeout: 15000 });
        const box = await phone.locator('#screen').boundingBox();
        // A TOUCH tap (a touch screen, a mobile viewport) on the picture of the
        // button lands on the button.
        await phone.touchscreen.tap(box.x + box.width * 0.25, box.y + box.height / 6);
        await site.waitForFunction(() => document.title === 'tapped', null, { timeout: 10000 });
        // Tap the picture of the field, open the fallback keyboard box, type, Send.
        await phone.touchscreen.tap(box.x + box.width * 0.75, box.y + box.height * (175 / 300));
        assert.strictEqual(await phone.isVisible('#txt'), false, 'the fallback box is out of the way until asked for');
        await phone.click('#kbd');
        // MASKED until "Show": the fallback is for a field the recorder could
        // not list -- which may be a password nobody can recognise.
        assert.strictEqual(await phone.getAttribute('#txt', 'type'), 'password', 'masked by default');
        await phone.fill('#txt', 'from the phone page');
        await phone.click('#send');
        await site.waitForFunction(() => document.getElementById('i').value === 'from the phone page', null,
            { timeout: 10000 });
        // "Show": plain text, and not a secret.
        await phone.click('#show');
        assert.strictEqual(await phone.getAttribute('#txt', 'type'), 'text');
        await phone.fill('#txt', ' shown');
        await phone.click('#send');
        await site.waitForFunction(() => document.getElementById('i').value === 'from the phone page shown', null,
            { timeout: 10000 });
        assert.deepStrictEqual(typed, [{ kind: 'password', value: 'from the phone page' }],
            'what was sent masked reached the scrub; what was shown did not');
        // PRESS & DRAG mode: a press, a drag and a release -- what a slider
        // check needs -- move the page's slider from one end to the other.
        await phone.click('#mode');
        assert.strictEqual(await phone.textContent('#mode'), 'Press & drag');
        // The fallback box pushed the picture down: measure it again.
        Object.assign(box, await phone.locator('#screen').boundingBox());
        const y = box.y + box.height * (260 / 300);
        await phone.mouse.move(box.x + box.width * (14 / 400), y);
        await phone.mouse.down();
        for (let i = 1; i <= 8; i++) {
            await phone.mouse.move(box.x + box.width * ((14 + i * 47) / 400), y);
            await new Promise((r) => setTimeout(r, 60));
        }
        await phone.mouse.up();
        await site.waitForFunction(() => Number(document.getElementById('r').value) > 80, null, { timeout: 10000 });
        // A BUTTON WHOSE MESSAGE DID NOT GET THERE says so, and can be tapped
        // again -- not "Handing the browser back..." for ever.
        await phone.route('**/input', (r) => r.fulfill({ status: 500, body: '' }));
        await phone.click('#done');
        await phone.waitForFunction(() => document.getElementById('status').textContent.includes('did not reach the capture'),
            null, { timeout: 10000 });
        assert.strictEqual(await phone.isDisabled('#done'), false, 'the button can be tapped again');
        assert.strictEqual(done, 0);
        await phone.unroute('**/input');
        await phone.click('#done');
        const deadline = Date.now() + 10000;
        while (!done && Date.now() < deadline) await settle();
        assert.strictEqual(done, 1, '"I\'m done, continue" reached the recorder');
        await view.close('Handed back.');
        await phone.waitForFunction(() => !document.getElementById('over').hidden, null, { timeout: 10000 });
        assert.match(await phone.textContent('#over-msg'), /Handed back/);
    } finally {
        if (view) await view.close();
        await browser.close();
    }
});

test('E3: the phone page lays real boxes over a real sign-in form; filling them types into the page as key presses', async () => {
    // The owner's case (#155): a sign-in page in the capture browser, the
    // person on their phone. The phone page's own script, in a real browser at
    // a phone's size, over a real form read by mirror-fields.js.
    const found = browserBlocker();
    if (found.why) {
        if (integrationRequired(process.env.CI)) throw new Error(`E3 cannot run: ${found.why} -- in CI that is a failure`);
        skipped.push(`E3 (${found.why})`);
        return;
    }
    const fieldsOf = require(path.join(__dirname, 'mirror-fields.js'));
    const browser = await found.playwright.chromium.launch({ executablePath: found.chrome, headless: true });
    let view = null;
    try {
        const site = await browser.newPage({ viewport: { width: 400, height: 300 } });
        await site.setContent('<html><body style="margin:0">' +
            '<form id="f" onsubmit="event.preventDefault(); document.title = \'submitted\'">' +
            '<input id="u" type="email" autocomplete="username" value="stale@example.invalid" ' +
            '  style="position:absolute;left:50px;top:40px;width:300px;height:40px">' +
            '<input id="p" type="password" value="old" style="position:absolute;left:50px;top:120px;width:300px;height:40px">' +
            '<button style="position:absolute;left:50px;top:200px">Sign in</button>' +
            '</form><script>window.keys = 0; addEventListener("keydown", () => { window.keys++; }, true);</script>' +
            '</body></html>');
        const typed = [];
        view = await mirror.startMirror({ host: '127.0.0.1', cdp: await site.context().newCDPSession(site),
            fields: () => fieldsOf.readFields(site), keyGapMs: 5, onTyped: (t) => typed.push(t),
            status: { state: 'handed-over', text: 'Handed over to you: the site asks you to sign in.' } });
        const phoneContext = await browser.newContext({ viewport: { width: 390, height: 800 }, hasTouch: true, isMobile: true });
        const phone = await phoneContext.newPage();
        await phone.goto(view.url);
        await phone.waitForFunction(() => (document.getElementById('screen').src || '').startsWith('data:image/jpeg'),
            null, { timeout: 15000 });
        // A REAL BOX OVER EACH of the page's, of the same kind.
        await phone.waitForFunction(() => document.querySelectorAll('#fields input').length === 2, null, { timeout: 15000 });
        const user = phone.locator('#fields input[autocomplete="username"]');
        const pass = phone.locator('#fields input[type="password"]');
        assert.strictEqual(await user.getAttribute('type'), 'email');
        assert.strictEqual(await pass.getAttribute('autocomplete'), 'current-password', 'what a password manager fills');
        assert.strictEqual(await phone.evaluate(() => document.querySelector('#fields input').form.id), 'fields',
            'one form, so a password manager fills both');
        // Placed over the picture of the page's box.
        const shot = await phone.locator('#screen').boundingBox();
        const ub = await user.boundingBox();
        assert.ok(Math.abs(ub.x - (shot.x + shot.width * (50 / 400))) <= 2 &&
            Math.abs(ub.y - (shot.y + shot.height * (40 / 300))) <= 2, `over the page's box: ${JSON.stringify({ ub, shot })}`);
        assert.strictEqual(await user.inputValue(), 'stale@example.invalid', 'the phone\'s box shows what the page\'s does');
        assert.strictEqual(await pass.inputValue(), '', 'but never a password');
        // TAP IT AND TYPE, as a person does -- through the phone's own box. The
        // page's box ends up exactly as the phone's shows it.
        await user.tap();
        await user.fill('');
        await user.pressSequentially('owner@example.invalid', { delay: 10 });
        await site.waitForFunction(() => document.getElementById('u').value === 'owner@example.invalid', null,
            { timeout: 15000 });
        assert.ok(await site.evaluate(() => window.keys) >= 'owner@example.invalid'.length,
            'the page saw a key press for every character -- not inserted text (#61)');
        // A PASSWORD MANAGER fills the box that is NOT being typed in, at the
        // same moment -- then Enter on the one that is. The page gets both.
        await pass.evaluate((el) => { el.value = 'Hunter2-phone'; el.dispatchEvent(new Event('input', { bubbles: true })); });
        await user.press('Enter');
        await site.waitForFunction(() => document.getElementById('p').value === 'Hunter2-phone', null, { timeout: 15000 });
        // The username's Enter was "Next" (a password follows): on to the
        // password box, whose Enter submits.
        await phone.waitForFunction(() => document.activeElement && document.activeElement.type === 'password');
        await pass.press('Enter');
        await site.waitForFunction(() => document.title === 'submitted', null, { timeout: 15000 });
        const deadline = Date.now() + 5000;
        while (typed.length < 2 && Date.now() < deadline) await settle();
        assert.deepStrictEqual(typed, [{ kind: 'username', value: 'owner@example.invalid' },
            { kind: 'password', value: 'Hunter2-phone' }], 'the final values reach the scrub');
    } finally {
        if (view) await view.close();
        await browser.close();
    }
});

test('E4: a box the password manager filled is sent before a tap on the picture\'s Sign-in button', async () => {
    const found = browserBlocker();
    if (found.why) {
        if (integrationRequired(process.env.CI)) throw new Error(`E4 cannot run: ${found.why} -- in CI that is a failure`);
        skipped.push(`E4 (${found.why})`);
        return;
    }
    const fieldsOf = require(path.join(__dirname, 'mirror-fields.js'));
    const browser = await found.playwright.chromium.launch({ executablePath: found.chrome, headless: true });
    let view = null;
    try {
        const site = await browser.newPage({ viewport: { width: 400, height: 300 } });
        await site.setContent('<html><body style="margin:0">' +
            '<form id="f" onsubmit="event.preventDefault(); document.title = \'submitted:\' + ' +
            'document.getElementById(\'u\').value + \'/\' + document.getElementById(\'p\').value">' +
            '<input id="u" type="email" autocomplete="username" ' +
            '  style="position:absolute;left:50px;top:40px;width:300px;height:40px">' +
            '<input id="p" type="password" style="position:absolute;left:50px;top:120px;width:300px;height:40px">' +
            '<button style="position:absolute;left:50px;top:200px;width:300px;height:60px">Sign in</button>' +
            '</form></body></html>');
        const typed = [];
        view = await mirror.startMirror({ host: '127.0.0.1', cdp: await site.context().newCDPSession(site),
            fields: () => fieldsOf.readFields(site), keyGapMs: 5, fieldPollMs: 100, onTyped: (t) => typed.push(t) });
        const phoneContext = await browser.newContext({ viewport: { width: 390, height: 800 }, hasTouch: true, isMobile: true });
        const phone = await phoneContext.newPage();
        await phone.goto(view.url);
        await phone.waitForFunction(() => document.querySelectorAll('#fields input').length === 2, null, { timeout: 15000 });
        const user = phone.locator('#fields input[autocomplete="username"]');
        const pass = phone.locator('#fields input[type="password"]');
        await user.tap();
        await user.fill('owner@example.invalid');
        // The password manager fills the OTHER box too, and nobody focuses it.
        await pass.evaluate((el) => { el.value = 'Autofilled-pw-155'; el.dispatchEvent(new Event('input', { bubbles: true })); });
        await site.waitForFunction(() => document.getElementById('u').value === 'owner@example.invalid', null, { timeout: 15000 });
        // The list of boxes is read again in between (it is, every 100 ms here).
        await new Promise((r) => setTimeout(r, 400));
        assert.strictEqual(await pass.inputValue(), 'Autofilled-pw-155', 'a refresh of the list kept what was filled');
        // A TAP ON THE PICTURE of the page's own Sign-in button.
        const shot = await phone.locator('#screen').boundingBox();
        await phone.touchscreen.tap(shot.x + shot.width * 0.5, shot.y + shot.height * (230 / 300));
        await site.waitForFunction(() => document.title.startsWith('submitted:'), null, { timeout: 15000 });
        assert.strictEqual(await site.title(), 'submitted:owner@example.invalid/Autofilled-pw-155',
            'both boxes reached the page before the button did');
        const deadline = Date.now() + 5000;
        while (typed.length < 2 && Date.now() < deadline) await settle();
        assert.deepStrictEqual(typed.map((t) => t.kind).sort(), ['password', 'username'], 'both reached the scrub');
    } finally {
        if (view) await view.close();
        await browser.close();
    }
});

test('E5: with no picture of the browser, the phone page says so in words, and its two buttons are there and work', async () => {
    // #168: a phone saw a page with nothing to read and nothing to tap. When
    // no picture comes, the page itself -- in a real browser at a phone's
    // size -- says so, and "I'm done, continue" and "End the capture" stay.
    const found = browserBlocker();
    if (found.why) {
        if (integrationRequired(process.env.CI)) throw new Error(`E5 cannot run: ${found.why} -- in CI that is a failure`);
        skipped.push(`E5 (${found.why})`);
        return;
    }
    const browser = await found.playwright.chromium.launch({ executablePath: found.chrome, headless: true });
    let view = null;
    try {
        let done = 0;
        // A browser that never sends a picture.
        view = await mirror.startMirror({ host: '127.0.0.1', cdp: fakeCdp(), firstFrameWaitMs: 300,
            status: mirror.handOverStatus({ reason: 'the site refused the visitor' }), onDone: () => { done++; } });
        const phoneContext = await browser.newContext({ viewport: { width: 412, height: 915 }, hasTouch: true, isMobile: true });
        const phone = await phoneContext.newPage();
        const errors = [];
        phone.on('pageerror', (e) => errors.push(e.message));
        await phone.goto(view.url);
        await phone.waitForFunction(() => /No picture of the capture browser has arrived/
            .test(document.getElementById('stage').innerText), null, { timeout: 15000 });
        assert.ok(await phone.isVisible('.stage .loading'), 'the words are on screen');
        assert.strictEqual(await phone.isVisible('#screen'), false, 'no empty picture, and no broken-image icon');
        assert.ok(await phone.isVisible('#done') && await phone.isEnabled('#done'), '"I\'m done, continue" is there');
        assert.ok(await phone.isVisible('#end') && await phone.isEnabled('#end'), '"End the capture" is there');
        assert.match(await phone.textContent('#status'), /Handed over to you/);
        await phone.click('#done');
        const deadline = Date.now() + 10000;
        while (!done && Date.now() < deadline) await settle();
        assert.strictEqual(done, 1, '"I\'m done, continue" reached the recorder');
        assert.deepStrictEqual(errors, [], 'no script error on the phone page');
    } finally {
        if (view) await view.close();
        await browser.close();
    }
});

(async () => {
    let passed = 0;
    const failures = [];
    for (const { name, fn } of queued) {
        try { await fn(); passed++; } catch (e) {
            failures.push(name);
            process.stderr.write(`FAIL: ${name}\n  ${e.message}\n`);
            if (e.stack) process.stderr.write(e.stack.split('\n').slice(1, 4).join('\n') + '\n');
        }
    }
    if (failures.length) {
        process.stderr.write(`\n${failures.length} of ${queued.length} mirror tests FAILED:\n` +
            failures.map((f) => `  - ${f}\n`).join(''));
        process.exit(1);
    }
    console.log(`All mirror tests passed (${passed})` + (skipped.length ? ` -- SKIPPED: ${skipped.join(', ')}` : ''));
    process.exit(0);
})();
