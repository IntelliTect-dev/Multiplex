#!/usr/bin/env node
// End-to-end tests for THE PHONE VIEW OF A HAND-OVER IN THE AGENT'S OWN TAB
// (#168): a real capture under -AI, a real (headless) Chrome, the stream-json
// stub agent, a local fixture site, and the phone played over HTTP -- with
// Tailscale faked onto loopback (the stub's seam), so no test touches a real
// tailnet. Zero-dep; runs with `node capture-ai-phone-view.test.js`.
//
// THE SHAPE (#168): an extension-driven agent browses in a tab of its own --
// a second tab, in the recorder's window, in front -- and the recorder's own
// tab (the one opened for --uri) is left behind it. A block is met in the
// agent's tab. The person opens the link later, on the phone.
//
// FALSIFIERS (fail before this change, pass after):
//   P1  a DataDome-shaped 403 in the agent's own tab: the phone, opening the
//       link after the hand-over began, gets a picture OF THAT TAB (the white
//       block page, not the recorder's blue start page); the recorder says the
//       link was opened and that the picture reached the phone, in lines that
//       never carry the token; and the token is in neither session.json nor
//       the agent's log
//   P2  a block the recorder hears of with NO TAB attached -- the site's
//       service worker fetched it, and Cloudflare's header alone says what it
//       is -- is still shown from the agent's tab, the newest of the capture's
//       tabs, never the recorder's first tab merely because it is first
//   U1  which tab: the response's own; else the newest open tab of this
//       capture -- never a closed one, and never a tab that is not the
//       capture's (it would be shown, and brought in front): none, then
//   U2  A TAB THAT DOES NOT ANSWER (reviews of #168): attaching to it is
//       bounded, and the phone view still starts -- without a picture --
//       with a plain line for the recorder; a session the browser hands over
//       late is let go
//   P3  end to end: the hand-over line still carries the link, the recorder
//       says the view has no picture of the tab, the phone gets the words
//       and "I'm done, continue" hands back -- the capture never sits paused
//       with no link and no reason

'use strict';

const assert = require('assert');
const fs = require('fs');
const path = require('path');

const { createE2eKit } = require(path.join(__dirname, 'capture-ai-e2e.test-support.js'));
const capture = require(path.join(__dirname, 'capture-har.js'));

const kit = createE2eKit('capture-ai-phone-view-');
const {
    makeRepo, pathWithoutAgent, agentOnPath, driverEnv, integrationBlocker, blockedOrSkipped, readJson,
    waitFor, pidAlive, killTree, fixtureServer, startStubDrivenCapture, waitForRecordingSession, phoneRequest
} = kit;

const queued = [];
function test(name, fn) { queued.push({ name, fn }); }

const LOOPBACK_TAILSCALE = JSON.stringify({ BackendState: 'Running', Self: { TailscaleIPs: ['127.0.0.1'] } });

/** The colour of a frame's top-left corner, read by a browser (a JPEG needs decoding). */
async function cornerColour(repo, jpegBase64) {
    const pw = require(capture.resolvePlaywright({ cwd: repo, env: driverEnv() }).path);
    const browser = await pw.chromium.launch({ executablePath: capture.findChromeExecutable().path, headless: true });
    try {
        const page = await browser.newPage();
        return await page.evaluate(async (d) => {
            const img = new Image();
            img.src = 'data:image/jpeg;base64,' + d;
            await img.decode();
            const canvas = document.createElement('canvas');
            canvas.width = img.width;
            canvas.height = img.height;
            const ctx = canvas.getContext('2d');
            ctx.drawImage(img, 0, 0);
            return Array.from(ctx.getImageData(5, 5, 1, 1).data.slice(0, 3));
        }, jpegBase64);
    } finally {
        await browser.close();
    }
}

/** An SSE reader on the phone's live stream: every frame, as it comes. */
function watch(stream) {
    const seen = { frames: [], events: [] };
    let buf = '';
    stream.setEncoding('utf8');
    stream.on('data', (d) => {
        buf += d;
        let i;
        while ((i = buf.indexOf('\n\n')) >= 0) {
            const block = buf.slice(0, i);
            buf = buf.slice(i + 2);
            const ev = /^event: (.+)$/m.exec(block);
            const data = /^data: (.+)$/m.exec(block);
            if (!ev || !data) continue;
            seen.events.push(ev[1]);
            if (ev[1] === 'frame') seen.frames.push(JSON.parse(data[1]));
        }
    });
    return seen;
}

/**
 * The agent's own tab meets `blockPath`; the phone opens the link a while
 * after the hand-over began, watches, and hands back. Returns what the phone
 * saw and what the recorder wrote.
 */
async function handOverInTheAgentsTab(name, mode, blockPath) {
    const repo = makeRepo(name);
    if (blockedOrSkipped(name, integrationBlocker(repo))) return null;
    const { server, uri } = await fixtureServer();
    const pruned = pathWithoutAgent();
    assert.ok(!agentOnPath(pruned), 'the agent must be reachable only through the stub');
    const childEnv = driverEnv({ PATH: pruned, HAR_STUB_AGENT_MODE: mode, HAR_STUB_AGENT_BLOCK_PATH: blockPath,
        HAR_CAPTURE_TAILSCALE: 'tailscale', HAR_STUB_TAILSCALE_JSON: LOOPBACK_TAILSCALE });
    let recorder = null;
    let browserPid = null;
    let agentPid = null;
    let stream = null;
    try {
        // The recorder's own tab: a solid blue start page.
        recorder = startStubDrivenCapture(repo, uri + 'start', childEnv);
        let recorderErr = '';
        recorder.stderr.on('data', (d) => { recorderErr += d; });
        recorder.stdout.on('data', () => {});
        const { sessionDir, session } = await waitForRecordingSession(repo, recorder, () => recorderErr);
        browserPid = session.browserPid;

        const linked = await waitFor(() => /Open on your phone: (http:\/\/\S+)/.test(recorderErr), 120000);
        assert.ok(linked, `no phone link was given:\n${recorderErr}`);
        const link = /Open on your phone: (http:\/\/\S+)/.exec(recorderErr)[1];
        // THE PERSON OPENS IT LATER -- after the hand-over's first picture.
        await new Promise((r) => setTimeout(r, 2000));
        const page = await phoneRequest(link);
        assert.strictEqual(page.status, 200);
        const cookie = String(page.headers['set-cookie']).split(';')[0];
        stream = await phoneRequest(link + 'events', { stream: true, headers: { cookie } });
        const seen = watch(stream);
        assert.ok(await waitFor(() => seen.frames.length > 0, 15000),
            `a phone that opens the link after the hand-over began gets the current picture (events: ${seen.events}):\n${recorderErr}`);
        const colour = await cornerColour(repo, seen.frames[0].d);

        const done = await phoneRequest(link + 'input', { method: 'POST', body: '{"t":"done"}',
            headers: { cookie, 'content-type': 'application/json', origin: new URL(link).origin } });
        assert.strictEqual(done.status, 204);
        const ended = await waitFor(() => recorder.exitCode !== null, 120000);
        assert.ok(ended, `the recording never ended after the phone handed back:\n${recorderErr}`);
        const finalSession = readJson(path.join(sessionDir, 'session.json'));
        agentPid = finalSession.agentPid;
        return {
            colour, link, token: new URL(link).pathname.split('/')[2], recorderErr,
            sessionText: fs.readFileSync(path.join(sessionDir, 'session.json'), 'utf8'),
            agentLog: fs.readFileSync(session.agentLogPath, 'utf8'), finalSession
        };
    } finally {
        if (stream) stream.destroy();
        server.close();
        if (agentPid && pidAlive(agentPid)) killTree(agentPid);
        if (browserPid) killTree(browserPid);
        if (recorder && recorder.exitCode === null) recorder.kill();
    }
}

const isWhite = (rgb) => rgb.every((c) => c > 200);

test('U1: the tab a hand-over shows -- the response\'s own; else the newest of the capture\'s; never a closed one', () => {
    const tab = (name, closed = false) => ({ name, isClosed: () => closed });
    const first = tab('recorder');
    const agents = tab('agent');
    const other = tab('somebody else');
    const owned = new Set([first, agents]);
    const scope = { owns: (p) => owned.has(p) };
    const pick = (pages, info, s) => (capture.handOverPage(pages, info, s) || {}).name;
    assert.strictEqual(pick([first, agents], { page: first }, scope), 'recorder', 'the tab the response came from');
    assert.strictEqual(pick([first, agents], { page: tab('gone', true) }, scope), 'agent', 'not a closed one');
    assert.strictEqual(pick([first, agents], { page: null }, scope), 'agent',
        'no tab named (a service worker\'s fetch): the newest of the capture\'s, not the first');
    assert.strictEqual(pick([first, agents, other], {}, scope), 'agent', 'never a tab that is not the capture\'s');
    assert.strictEqual(pick([first, tab('agent', true)], null, scope), 'recorder');
    assert.strictEqual(capture.handOverPage([other], {}, scope), null,
        'no tab of the capture\'s: none -- never somebody else\'s tab on the phone');
    assert.strictEqual(pick([first, agents], {}, null), 'agent', 'a browser this run owns outright: all its tabs');
    assert.strictEqual(capture.handOverPage([tab('x', true)], {}, null), null, 'nothing open: nothing');
});

test('P1: a DataDome block in the agent\'s own tab -- the late phone sees THAT tab, and the recorder says so without the token',
    async () => {
        const r = await handOverInTheAgentsTab('P1', 'second-tab-block', '/blocked');
        if (!r) return;
        assert.ok(isWhite(r.colour),
            `the phone's picture is the white block page in the agent's tab, not the recorder's blue tab: rgb ${r.colour}`);
        assert.strictEqual(r.finalSession.handOver.signature, '403 DataDome CAPTCHA');
        // THE RECORDER SAYS what happened on the phone's side.
        assert.match(r.recorderErr, /capture-har: the hand-over link was opened -- the phone view is now held by that browser\./);
        assert.match(r.recorderErr, /capture-har: the phone view is live: the first picture of the capture browser was sent to it\./);
        // THE TOKEN: on the hand-over line, which is the link -- and nowhere else.
        const withToken = r.recorderErr.split('\n').filter((l) => l.includes(r.token));
        assert.deepStrictEqual(withToken.map((l) => /Open on your phone: /.test(l)), [true],
            `the token is on the link line only:\n${withToken.join('\n')}`);
        assert.ok(!r.sessionText.includes(r.token), 'the token never goes into session.json -- the agent reads that file');
        assert.ok(!r.agentLog.includes(r.token) && !r.agentLog.includes('/m/'), 'nor into the agent\'s log');
        assert.strictEqual(r.finalSession.endedBy, 'agent-finished', `the agent carried on and finished:\n${r.recorderErr}`);
    });

test('P2: a block heard of with no tab attached (the site\'s service worker fetched it) is shown from the agent\'s tab',
    async () => {
        const r = await handOverInTheAgentsTab('P2', 'second-tab-worker-block', '/blocked-cf');
        if (!r) return;
        assert.strictEqual(r.finalSession.handOver.signature, 'Cloudflare challenge (cf-mitigated)');
        assert.ok(isWhite(r.colour),
            `the phone's picture is the challenge in the agent's tab, not the recorder's blue first tab: rgb ${r.colour}`);
    });

test('U2: a tab that does not answer the attach -- bounded, and the phone view starts without a picture; a late session is let go',
    async () => {
        const mirror = require(path.join(__dirname, 'mirror.js'));
        mirror.allowLoopbackForTests(true);
        let detached = 0;
        let answer = null;
        const page = { isClosed: () => false };
        const context = { newCDPSession: () => new Promise((r) => { answer = r; }) };
        let timer;
        const outcome = await Promise.race([
            capture.openPhoneView(context, page, { host: '127.0.0.1' }, 200).then((v) => ({ value: v }), (e) => ({ error: e })),
            new Promise((r) => { timer = setTimeout(() => r('still waiting'), 3000); })
        ]);
        clearTimeout(timer);
        assert.notStrictEqual(outcome, 'still waiting', 'it does not wait on the tab for ever');
        assert.ok(outcome.value, `the phone view starts anyway: ${outcome.error}`);
        try {
            assert.strictEqual(outcome.value.pictureless,
                'the phone view has no picture of the tab (the browser did not answer for the tab); its two buttons still work.');
            assert.ok(!outcome.value.pictureless.includes(outcome.value.token), 'a plain line, never the token');
            // The browser answers after all: that session is let go, not leaked.
            answer({ detach: async () => { detached++; } });
            await new Promise((r) => setTimeout(r, 50));
            assert.strictEqual(detached, 1, 'a session handed over late is detached');
        } finally {
            await outcome.value.close();
        }
    });

test('P3: a tab that does not answer the phone view -- the link is still given, the phone has words and buttons, and hands back',
    async () => {
        const repo = makeRepo('P3');
        if (blockedOrSkipped('P3', integrationBlocker(repo))) return;
        const { server, uri } = await fixtureServer();
        const pruned = pathWithoutAgent();
        const childEnv = driverEnv({ PATH: pruned, HAR_STUB_AGENT_MODE: 'second-tab-block',
            HAR_CAPTURE_TAILSCALE: 'tailscale', HAR_STUB_TAILSCALE_JSON: LOOPBACK_TAILSCALE });
        let recorder = null;
        let browserPid = null;
        let agentPid = null;
        let stream = null;
        try {
            recorder = startStubDrivenCapture(repo, uri + 'start', childEnv,
                { preloads: [path.join(__dirname, 'capture-hung-tab.test-support.js')] });
            let recorderErr = '';
            recorder.stderr.on('data', (d) => { recorderErr += d; });
            recorder.stdout.on('data', () => {});
            const { sessionDir, session } = await waitForRecordingSession(repo, recorder, () => recorderErr);
            browserPid = session.browserPid;
            const linked = await waitFor(() => /Open on your phone: (http:\/\/\S+)/.test(recorderErr), 120000);
            assert.ok(linked, `no phone link was given -- a tab that does not answer still gets the view, without a picture:\n${recorderErr}`);
            const link = /Open on your phone: (http:\/\/\S+)/.exec(recorderErr)[1];
            const token = new URL(link).pathname.split('/')[2];
            assert.match(recorderErr, /capture-har: the phone view has no picture of the tab \(the browser did not answer for the tab\); its two buttons still work\./);
            assert.doesNotMatch(recorderErr, /No phone link/);
            const page = await phoneRequest(link);
            assert.strictEqual(page.status, 200);
            const cookie = String(page.headers['set-cookie']).split(';')[0];
            stream = await phoneRequest(link + 'events', { stream: true, headers: { cookie } });
            const seen = watch(stream);
            assert.ok(await waitFor(() => seen.events.includes('noframe'), 15000),
                `the phone is told in words there is no picture (events: ${seen.events})`);
            const done = await phoneRequest(link + 'input', { method: 'POST', body: '{"t":"done"}',
                headers: { cookie, 'content-type': 'application/json', origin: new URL(link).origin } });
            assert.strictEqual(done.status, 204);
            const ended = await waitFor(() => recorder.exitCode !== null, 120000);
            assert.ok(ended, `the recording never ended after the phone handed back:\n${recorderErr}`);
            const finalSession = readJson(path.join(sessionDir, 'session.json'));
            agentPid = finalSession.agentPid;
            assert.strictEqual(finalSession.endedBy, 'agent-finished', `the agent carried on and finished:\n${recorderErr}`);
            const [h] = finalSession.pauses || [];
            assert.ok(h && h.kind === 'hand-over' && h.resumedBy === 'phone' && h.phone === true, JSON.stringify(finalSession.pauses));
            assert.deepStrictEqual(recorderErr.split('\n').filter((l) => l.includes(token)).map((l) => /Open on your phone: /.test(l)),
                [true], 'the token is on the link line only');
            assert.ok(!JSON.stringify(finalSession).includes(token), 'nor in session.json');
        } finally {
            if (stream) stream.destroy();
            server.close();
            if (agentPid && pidAlive(agentPid)) killTree(agentPid);
            if (browserPid) killTree(browserPid);
            if (recorder && recorder.exitCode === null) recorder.kill();
        }
    });

// ---------------------------------------------------------------------------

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
    kit.cleanup();
    if (failures.length) {
        process.stderr.write(`\n${failures.length} of ${queued.length} capture-ai-phone-view tests FAILED:\n` +
            failures.map((f) => `  - ${f}\n`).join(''));
        process.exit(1);
    }
    console.log(`All capture-ai-phone-view tests passed (${passed})` +
        (kit.skipped.length ? ` -- SKIPPED: ${kit.skipped.join(', ')}` : ''));
    process.exit(0);
})();
