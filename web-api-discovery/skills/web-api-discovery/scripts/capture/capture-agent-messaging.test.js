#!/usr/bin/env node
// Behavior tests for the conversation with the -AI agent: the recorder TELLS
// it about a pause, the end of a pause, a hand-over and the end of the capture
// -- and never ends it. Zero-dep; runs with `node capture-agent-messaging.test.js`.
//
// Every case drives capture-har.js's own driveWithAgent against a FAKE agent
// (the injected `spawn`), speaking the stream-json the CLI speaks -- measured
// against claude 2.1.325, see agent-stream.js.
//
// FALSIFIERS (fail before this change, pass after):
//   G1  the prompt goes in as the first stream-json message on stdin, and
//       stdin stays open
//   G2  a pause: the agent is told, its turn ending meanwhile is a YIELD (the
//       drive goes on), the end of the pause is told, and only a turn that
//       ends with nothing waiting and every message acknowledged is the agent
//       finishing -- then stdin is closed and it exits by itself
//   G3  a hand-over and a hand-back are told; the end of the capture is told
//       and stdin closed
//   G4  NOTHING IS EVER KILLED: no kill() on the child in any path, and no
//       terminating call anywhere in capture-har.js
//   G5  the step log stays READABLE: the agent's words, one line per tool call
//       (never what it typed, never a query string), one per turn, the
//       recorder's messages -- no JSON; the raw events go to a side file with
//       screenshots dropped
//   G6  a turn that ends while a message is still unacknowledged is not the
//       end -- and an acknowledgement that never comes is waited for only so long
//   G7  a child gone from under its stdin (EPIPE) does not crash the recorder
//   G8  the messages say what the owner asked them to say
//   G9  once the message the grace was waiting for is acknowledged, the agent
//       is working: a quiet stretch longer than the grace does not end it
//   G10 who is driving: without -AI it is a person, terminal or not (advice,
//       never a hold); under -AI an agent whose input is closed is not told,
//       and one that has exited is not driving
//   G11 a multi-byte character split across two chunks of output arrives whole

'use strict';

const assert = require('assert');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { EventEmitter } = require('events');
const { Writable } = require('stream');

const capture = require(path.join(__dirname, 'capture-har.js'));
const agentStream = require(path.join(__dirname, 'agent-stream.js'));

const queued = [];
function test(name, fn) { queued.push({ name, fn }); }

const tmpRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'capture-agent-msg-'));
let seq = 0;
function sessionFor(name) {
    const dir = path.join(tmpRoot, `${name}-${seq++}`);
    fs.mkdirSync(dir, { recursive: true });
    return {
        agent: 'claude', sessionDir: dir,
        agentLogPath: path.join(dir, 'agent-log.txt'),
        agentStreamPath: path.join(dir, 'agent-stream.jsonl'),
        agentPromptPath: path.join(dir, 'agent-prompt.md')
    };
}

const tick = (ms = 10) => new Promise((r) => setTimeout(r, ms));

/**
 * A fake `claude -p --input-format stream-json ...`: it records what arrives
 * on stdin, replays each message the way --replay-user-messages does, and
 * exits 0 when stdin closes -- unless killed, which it counts.
 */
function fakeAgent() {
    const proc = new EventEmitter();
    proc.pid = 5150;
    proc.stdout = new EventEmitter();
    proc.stderr = new EventEmitter();
    const received = [];
    const state = { kills: 0, stdinEnded: false, args: null, options: null };
    let buf = '';
    proc.stdin = new Writable({
        write(chunk, enc, cb) {
            buf += chunk.toString();
            let i;
            while ((i = buf.indexOf('\n')) >= 0) {
                const line = buf.slice(0, i);
                buf = buf.slice(i + 1);
                const ev = JSON.parse(line);
                received.push(ev);
                // The acknowledgement, on the agent's own schedule.
                setImmediate(() => out(Object.assign({}, ev, { isReplay: true })));
            }
            cb();
        },
        final(cb) {
            state.stdinEnded = true;
            setTimeout(() => { proc.emit('exit', 0, null); proc.emit('close', 0, null); }, 5);
            cb();
        }
    });
    proc.kill = () => { state.kills++; return true; };
    const out = (ev) => proc.stdout.emit('data', JSON.stringify(ev) + '\n');
    const text = (t) => out({ type: 'assistant', message: { content: [{ type: 'text', text: t }] } });
    const result = (over) => out(Object.assign({ type: 'result', subtype: 'success', is_error: false }, over));
    const spawn = (command, args, options) => { state.args = args; state.options = options; return proc; };
    const texts = () => received.map((ev) => ev.message.content[0].text);
    return { proc, spawn, received, texts, state, out, text, result };
}

function drive(name, fake, opts = {}) {
    const session = sessionFor(name);
    const control = {};
    const done = capture.driveWithAgent(session, 'THE PROMPT', Object.assign(
        { spawn: fake.spawn, drainMs: 50, ackGraceMs: 200, control }, opts));
    return { session, control, done, log: () => fs.readFileSync(session.agentLogPath, 'utf8') };
}

// ---------------------------------------------------------------------------

test('G1: the prompt is the first stream-json message on stdin, and stdin stays open', async () => {
    const fake = fakeAgent();
    const { control, done } = drive('g1', fake);
    await tick();
    assert.deepStrictEqual(fake.state.options.stdio, ['pipe', 'pipe', 'pipe'], 'stdin is a pipe now, not ignored');
    assert.ok(!fake.state.options.shell, 'still no shell');
    assert.deepStrictEqual(fake.received[0], { type: 'user', message: { role: 'user', content: [{ type: 'text', text: 'THE PROMPT' }] } });
    assert.ok(fake.state.args.includes('--input-format') && fake.state.args.includes('stream-json'));
    assert.strictEqual(control.messaging, true);
    assert.strictEqual(fake.state.stdinEnded, false, 'stdin stays open for the drive');
    control.end('bye');
    await done;
});

test('G2: a pause is told, a turn ending meanwhile is a yield, and the agent finishing closes its session', async () => {
    const fake = fakeAgent();
    const { control, done, log } = drive('g2', fake);
    let resolved = false;
    done.then(() => { resolved = true; });
    await tick();
    fake.text('STEP: searched DCA to IAD');
    // The site said 429: the recorder tells the agent to wait...
    const pause = agentStream.agentMessages.pause({ status: 429, waitMs: 300000, until: '10:42', named: true });
    assert.strictEqual(control.wait(pause), true);
    await tick();
    assert.strictEqual(fake.texts()[1], pause);
    // ...and the agent ends its turn, as told. That is a yield, not the end.
    fake.result();
    await tick(50);
    assert.strictEqual(fake.state.stdinEnded, false, 'a turn that ends during a pause is the agent waiting');
    assert.strictEqual(resolved, false);
    // The pause runs out: the recorder tells it to carry on.
    const resume = agentStream.agentMessages.resume({ pausedMs: 300000 });
    control.carryOn(resume);
    await tick();
    assert.strictEqual(fake.texts()[2], resume);
    fake.text('STEP: re-checked the page; continuing');
    fake.text('SUMMARY: done');
    fake.result();
    const result = await done;
    assert.strictEqual(fake.state.stdinEnded, true, 'finished: stdin closed, so the session ends by itself');
    assert.strictEqual(result.status, 0);
    assert.strictEqual(result.finishedWork, true);
    assert.strictEqual(capture.agentExitEnding(result, null).reason, 'agent-finished');
    assert.strictEqual(fake.state.kills, 0, 'never killed');
    assert.match(log(), /capture-har: the agent has finished; closing its session\./);
});

test('G3: a hand-over and a hand-back are told; the end of the capture is told and stdin closed', async () => {
    const fake = fakeAgent();
    const { control, done } = drive('g3', fake);
    await tick();
    const handOver = agentStream.agentMessages.handOver({ reason: agentStream.handOverPhrase({ why: 'challenge' }) });
    control.wait(handOver);
    fake.result();
    await tick(50);
    control.carryOn(agentStream.agentMessages.handBack());
    await tick();
    fake.text('STEP: the check is gone; continuing');
    control.end(agentStream.agentMessages.ended());
    const result = await done;
    assert.deepStrictEqual(fake.texts().slice(1), [
        'The site showed a "prove you\'re human" check. A person is taking over the browser. Don\'t use the ' +
            'browser; end your turn and wait. I\'ll tell you when they are done.',
        'The person has finished. Re-check the page and continue where you left off.',
        'The capture has ended; stop. Don\'t use the browser again, and end your turn.'
    ]);
    assert.strictEqual(fake.state.stdinEnded, true);
    assert.strictEqual(result.status, 0, 'it ended by itself');
    assert.strictEqual(fake.state.kills, 0, 'never killed');
    assert.strictEqual(control.carryOn('too late'), false, 'nothing can be sent once stdin is closed');
});

test('G4: nothing is ever killed -- not the child, and nothing in capture-har.js terminates a process', async () => {
    // Every path through the drive, by a fake that counts kills.
    const fake = fakeAgent();
    const { control, done } = drive('g4', fake);
    await tick();
    control.wait('pause');
    control.wait('hand-over');
    control.end('end');
    await done;
    assert.strictEqual(fake.state.kills, 0);
    // And the source: the one kill() that used to be here is gone -- from the
    // recorder AND from every module it runs a pause or a hand-over through.
    for (const file of ['capture-har.js', 'capture-pause.js', 'mirror.js', 'agent-stream.js', 'pacing.js']) {
        const source = fs.readFileSync(path.join(__dirname, file), 'utf8');
        assert.ok(!/proc\.kill\(|\.kill\(\)/.test(source), `no child.kill() anywhere in ${file}`);
        for (const m of source.matchAll(/process\.kill\(([^)]*)\)/g)) {
            assert.match(m[1], /,\s*0\s*$/, `${file}: process.kill(${m[1]}) must be a liveness probe (signal 0)`);
        }
        assert.ok(!/SIGKILL|SIGTERM|taskkill/.test(source), `no terminating signal in ${file}`);
    }
    // The terminate paths that remain are TIMEOUTS ON SHORT CLIS the recorder
    // itself started to ask a question -- `tailscale status --json` in
    // mirror.js, and the agent's `--version` probe in capture-har.js: spawnSync
    // ends that child if it hangs. Never the agent, never the browser. Pinned
    // by name, so a new one is a decision rather than a drift.
    const timed = [];
    for (const file of ['capture-har.js', 'mirror.js', 'capture-pause.js', 'agent-stream.js']) {
        const source = fs.readFileSync(path.join(__dirname, file), 'utf8');
        for (const m of source.matchAll(/spawnSync\(([^)]*?),[^;]*?timeout:/gs)) timed.push(`${file}: ${m[1].trim()}`);
    }
    assert.deepStrictEqual(timed.sort(), ['capture-har.js: AGENT_CLAUDE', 'mirror.js: exe'],
        'spawnSync with a timeout only for the agent probe and the tailscale CLI');
});

test('G5: the step log is readable text; the raw events go beside it', async () => {
    const fake = fakeAgent();
    const { session, control, done, log } = drive('g5', fake);
    await tick();
    fake.out({ type: 'system', subtype: 'init', model: 'claude-test' });
    fake.out({ type: 'system', subtype: 'hook_started' });
    fake.text('I will search for one-way rentals.');
    fake.out({ type: 'assistant', message: { content: [
        { type: 'thinking', thinking: 'secret reasoning' },
        { type: 'tool_use', name: 'mcp__claude-in-chrome__navigate',
            input: { url: 'https://www.example.com/search?email=someone%40example.com&q=DCA' } },
        { type: 'tool_use', name: 'mcp__claude-in-chrome__computer', input: { action: 'type', text: 'Washington Dulles' } },
        { type: 'tool_use', name: 'mcp__claude-in-chrome__computer', input: { action: 'left_click', coordinate: [120, 300] } }
    ] } });
    fake.out({ type: 'user', message: { content: [{ type: 'tool_result', is_error: true,
        content: [{ type: 'text', text: 'Navigation timed out\nstack...' }] }] } });
    fake.out({ type: 'user', message: { content: [{ type: 'tool_result', content: [
        { type: 'image', source: { type: 'base64', data: 'A'.repeat(5000) } }] }] } });
    fake.text('SUMMARY: searched once.');
    fake.result();
    await done;
    const text = log();
    assert.match(text, /\[agent\] session started \(claude-test\)/);
    assert.match(text, /I will search for one-way rentals\./);
    assert.match(text, /  > navigate https:\/\/www\.example\.com\/search\n/, `the tool line: \n${text}`);
    assert.match(text, /  > computer type \(17 chars typed\)/);
    assert.match(text, /  > computer left_click at 120,300/);
    assert.match(text, /  ! the tool failed: Navigation timed out\n/);
    assert.match(text, /SUMMARY: searched once\./);
    assert.match(text, /\[agent\] turn ended \(success\)/);
    assert.match(text, /capture-har -> agent: \(the prompt in agent-prompt\.md\)/, 'the prompt is named, not pasted');
    assert.doesNotMatch(text, /Washington Dulles|email|q=DCA|secret reasoning|hook_started/,
        'never what it typed, never a query string, never its thinking or bookkeeping');
    assert.ok(!text.split('\n').some((l) => l.trimStart().startsWith('{')), `no JSON in the step log:\n${text}`);
    const raw = fs.readFileSync(session.agentStreamPath, 'utf8');
    assert.ok(raw.split('\n').filter(Boolean).every((l) => JSON.parse(l)), 'the side file is JSON lines');
    assert.match(raw, /\[5000 characters omitted\]/, 'a screenshot is not kept');
    assert.strictEqual(control.inputOpen(), false, 'and after the end, nothing more can be sent');
});

test('G6: a turn ending with a message unacknowledged is not the end; a missing ack is waited for only so long', async () => {
    const fake = fakeAgent();
    // An agent that does NOT acknowledge the resume (as if it arrived as the turn ended).
    const realOut = fake.out;
    let swallow = false;
    fake.proc.stdout.emit = ((orig) => function (event, data) {
        if (swallow && event === 'data' && /"isReplay":true/.test(String(data))) return true;
        return orig.call(this, event, data);
    })(fake.proc.stdout.emit);
    const { control, done } = drive('g6', fake, { ackGraceMs: 300 });
    let resolved = false;
    done.then(() => { resolved = true; });
    await tick();
    swallow = true;
    control.carryOn('The wait is over.');
    await tick();
    fake.result();
    await tick(100);
    assert.strictEqual(fake.state.stdinEnded, false, 'a message is still on its way: another turn is coming');
    await tick(400);
    assert.strictEqual(fake.state.stdinEnded, true, 'but not for ever');
    await done;
    assert.ok(resolved);
    void realOut;
});

test('G9: once the awaited message is acknowledged the agent is working, however long it then stays quiet', async () => {
    // The grace for an unacknowledged message is armed when a turn ends with
    // one outstanding. When that acknowledgement ARRIVES, the agent has taken
    // the message in and a turn is starting on it -- and a turn may be quiet
    // for longer than the grace (a long first thinking block). It must not be
    // declared finished, and its stdin closed, in the middle of that turn.
    const fake = fakeAgent();
    const held = [];
    let holdAcks = false;
    fake.proc.stdout.emit = ((orig) => function (event, data) {
        if (holdAcks && event === 'data' && /"isReplay":true/.test(String(data))) { held.push(data); return true; }
        return orig.call(this, event, data);
    })(fake.proc.stdout.emit);
    const { control, done, log } = drive('g9', fake, { ackGraceMs: 200 });
    await tick();
    holdAcks = true;
    control.carryOn('The wait is over.');   // sent as the turn was ending
    await tick();
    fake.result();                          // the turn ends with it unacknowledged: the grace starts
    await tick(50);
    holdAcks = false;
    for (const d of held.splice(0)) fake.proc.stdout.emit('data', d);   // ...and now it is acknowledged
    await tick(450);                        // then nothing at all, for twice the grace
    assert.strictEqual(fake.state.stdinEnded, false, 'mid-turn: its stdin must not be closed');
    assert.doesNotMatch(log(), /the agent has finished/);
    fake.text('STEP: re-checked the page; continuing');
    fake.result();
    await done;
    assert.strictEqual(fake.state.stdinEnded, true, 'the turn that ends with everything acknowledged is the end');
    assert.match(log(), /the agent has finished/);
});

test('G10: who is driving -- without -AI it is a person, terminal or not; an agent that cannot be told is not told', () => {
    const d = (over) => capture.captureDriver(Object.assign(
        { ai: false, agentLaunched: false, agentRunning: false, canMessage: false }, over));
    // WITHOUT -AI IT IS A PERSON'S CAPTURE. No TTY is not evidence of
    // automation: an AI session or a scheduled task that starts the recorder
    // for somebody to browse by hand has none either. Advice, never a hold.
    assert.strictEqual(d({}), 'you');
    assert.strictEqual(capture.captureDriver({ ai: false, humanAtTerminal: false }), 'you', 'whatever else is said');
    // Under -AI: not launched yet, running and reachable, running and not.
    assert.strictEqual(d({ ai: true }), 'agent-unstarted');
    assert.strictEqual(d({ ai: true, agentLaunched: true, agentRunning: true, canMessage: true }), 'agent');
    assert.strictEqual(d({ ai: true, agentLaunched: true, agentRunning: true, canMessage: false }), 'agent-unmessaged',
        'an agent whose input has closed is not "told to wait"');
    assert.strictEqual(d({ ai: true, agentLaunched: true, agentRunning: false }), 'agent-gone',
        'an agent that has exited is not driving');
});

test('G11: a character split across two chunks of the agent\'s output arrives whole', () => {
    // A pipe hands output over in chunks of bytes, and a chunk can end in the
    // middle of a multi-byte character. Decoding each chunk alone turns both
    // halves into U+FFFD, in the step log and in the raw log.
    const written = [];
    const raws = [];
    const renderer = agentStream.createStreamRenderer({ write: (t) => written.push(t), raw: (l) => raws.push(l) });
    const bytes = Buffer.from(JSON.stringify({ type: 'assistant',
        message: { content: [{ type: 'text', text: 'Zürich → Genève, 5 €' }] } }) + '\n', 'utf8');
    const cut = bytes.indexOf(Buffer.from('→', 'utf8')) + 1;   // inside the arrow's three bytes
    renderer.push(bytes.subarray(0, cut));
    renderer.push(bytes.subarray(cut));
    const text = written.join('');
    assert.match(text, /Zürich → Genève, 5 €/, `whole: ${JSON.stringify(text)}`);
    assert.ok(!text.includes('�') && !raws.join('').includes('�'), 'no replacement characters anywhere');
});

test('G7: a child gone from under its stdin does not take the recorder down', async () => {
    const fake = fakeAgent();
    const { control, done, log } = drive('g7', fake);
    await tick();
    fake.proc.stdin.emit('error', Object.assign(new Error('write EPIPE'), { code: 'EPIPE' }));
    assert.strictEqual(control.wait('pause'), false, 'nothing more is sent');
    assert.strictEqual(control.messaging, true, 'messaging was on; the input is what closed');
    fake.proc.emit('exit', 1, null);
    fake.proc.emit('close', 1, null);
    const result = await done;
    assert.strictEqual(result.status, 1);
    assert.match(log(), /the agent's input closed \(EPIPE\)/);
});

test('G8: the messages say what the owner asked them to say', () => {
    const m = agentStream.agentMessages;
    assert.strictEqual(m.pause({ status: 429, waitMs: 300000, until: '10:42', named: true }),
        'The site asked us to slow down (HTTP 429, wait 300 s). The capture is paused until 10:42 local. ' +
        'Don\'t use the browser; end your turn and wait; I\'ll tell you when to continue.');
    assert.strictEqual(m.resume({ pausedMs: 300000 }),
        'The wait is over (paused 5 min). Re-check the page, then continue where you left off.');
    assert.match(m.pause({ status: 429, waitMs: 60000, until: '10:38', named: false }),
        /named no wait, so the capture backs off for 60 s\. The capture is paused until 10:38 local/);
    assert.match(m.handOver({ reason: agentStream.handOverPhrase({ why: 'blocked' }) }),
        /^The site showed a block page .* A person is taking over the browser\. Don't use the browser; end your turn and wait\./);
    assert.strictEqual(m.handBack(), 'The person has finished. Re-check the page and continue where you left off.');
    assert.match(m.ended(), /^The capture has ended; stop\./);
    // Every reason a hand-over can have is said as itself, not as the catch-all.
    assert.match(m.handOver({ reason: agentStream.handOverPhrase({ why: 'sign-in' }) }),
        /^The site showed a sign-in page\. A person is taking over the browser\./);
    for (const why of ['challenge', 'blocked', 'persistent', 'zero-wait', 'retry-after-too-long', 'sign-in']) {
        assert.notStrictEqual(agentStream.handOverPhrase({ why }), agentStream.handOverPhrase({ why: 'unknown' }),
            `'${why}' has its own phrase`);
    }
});

// ---------------------------------------------------------------------------
// #265 -- an agent that never touched a page
// ---------------------------------------------------------------------------

const DEVICE_ID = '0b7c6a52-3d1e-4f8a-9c2b-5e6d7f8a9b0c';
let toolSeq = 0;
/** One tool call and its result, the way the CLI streams them. */
function call(fake, name, opts = {}) {
    const id = `toolu_${++toolSeq}`;
    fake.out({ type: 'assistant', message: { content: [{ type: 'tool_use', id, name, input: opts.input || {} }] } });
    fake.out({ type: 'user', message: { content: [{ type: 'tool_result', tool_use_id: id, is_error: !!opts.error,
        content: [{ type: 'text', text: opts.error ? 'Navigation timed out' : 'ok' }] }] } });
}
const LIST = 'mcp__claude-in-chrome__list_connected_browsers';
/** A drive that never ends is a failure, not a runner that runs out of work and exits quietly. */
function within(promise, ms, what) {
    let timer;
    return Promise.race([promise, new Promise((_, reject) => { timer = setTimeout(() => reject(new Error(`timed out: ${what}`)), ms); })])
        .finally(() => clearTimeout(timer));
}
const extensionSession = (over) => Object.assign({ chromeExtension: true, captureBrowserDeviceId: DEVICE_ID }, over);
function driveFor(name, fake, sessionOver, opts) {
    const session = Object.assign(sessionFor(name), sessionOver || {});
    const control = {};
    const done = capture.driveWithAgent(session, 'THE PROMPT', Object.assign(
        { spawn: fake.spawn, drainMs: 50, ackGraceMs: 200, control }, opts || {}));
    return { session, control, done };
}

test('G12: a capture browser not listed yet is asked about again, by the recorder, on its own clock (#265 I1)', async () => {
    // MEASURED 2026-12-05: the extension connected about 80 s after the agent's
    // only look. The recorder has the clock, so the recorder waits and asks again.
    const fake = fakeAgent();
    const { control, done } = driveFor('g12', fake, extensionSession(), { recheckMs: 30, recheckWindowMs: 60000 });
    let resolved = false;
    done.then(() => { resolved = true; });
    await tick();
    call(fake, LIST);
    fake.text('The capture browser is not among the connected browsers; handing back.');
    fake.result();
    await tick(10);
    assert.strictEqual(fake.state.stdinEnded, false, 'a not-yet-listed browser is not the end of the drive');
    assert.strictEqual(resolved, false);
    await tick(80);
    assert.strictEqual(fake.texts().length, 2, 'after the wait the agent is asked again');
    assert.match(fake.texts()[1], /list_connected_browsers/);
    assert.match(fake.texts()[1], /device ID/);
    // THIS time it is there: it selects, drives, finishes.
    call(fake, LIST);
    call(fake, 'mcp__claude-in-chrome__select_browser', { input: { deviceId: DEVICE_ID } });
    call(fake, 'mcp__claude-in-chrome__navigate', { input: { url: 'https://example.test/' } });
    fake.result();
    const result = await done;
    assert.strictEqual(result.finishedWork, true);
    assert.ok(!result.noPageAction, 'it acted in the end');
    assert.strictEqual(capture.agentExitEnding(result, null, { session: extensionSession() }).warning, null);
    assert.strictEqual(fake.state.kills, 0);
    assert.ok(control);
});

test('G12b: the asking stops at the window; then the run is flagged, with advice that fits the run (#265 I1, M2)', async () => {
    // The window is measured from the agent's start: past it, the next empty
    // turn is the end.
    const fake = fakeAgent();
    let clock = 0;
    const { done } = driveFor('g12b', fake, extensionSession(),
        { recheckMs: 20, recheckWindowMs: 1000, now: () => clock });
    await tick();
    call(fake, LIST);
    fake.result();
    await tick(60);
    assert.strictEqual(fake.texts().length, 2, 'asked once, inside the window');
    clock = 5000;
    call(fake, LIST);
    fake.result();
    const result = await within(done, 2000, 'past the window, an empty turn ends the drive');
    assert.strictEqual(fake.texts().length, 2, 'not asked again past the window');
    assert.strictEqual(result.noPageAction, true);

    // KNOWN ID, recorder-launched browser: the not-connected case and -Attach.
    const known = capture.agentExitEnding(result, null, { session: extensionSession() });
    assert.strictEqual(known.reason, 'agent-finished', 'still a finish: same exit code, post-processed');
    assert.strictEqual(known.noPageAction, true);
    assert.match(known.warning, /no page action/i);
    assert.match(known.warning, /not connected/i);
    assert.match(known.warning, /-Attach/);
    assert.match(known.warning, /3 minutes/, 'the bound it states is the recorder\'s real one');
    // ALREADY ATTACHED: no advice to attach.
    const attached = capture.agentExitEnding(result, null, { session: extensionSession({ attached: true }) });
    assert.ok(!/-Attach/.test(attached.warning), attached.warning);
    assert.match(attached.warning, /not connected/i);
    // UNKNOWN ID: the reason already logged, not the not-connected story.
    const unknown = capture.agentExitEnding(result, null, { session: extensionSession({
        captureBrowserDeviceId: null, captureBrowserDeviceIdReason: 'Claude in Chrome is not running in the capture browser' }) });
    assert.match(unknown.warning, /device ID was unknown/i);
    assert.ok(unknown.warning.includes('Claude in Chrome is not running in the capture browser'));
    assert.ok(!/not connected to your Claude account/i.test(unknown.warning), unknown.warning);
    // NO EXTENSION (--no-chrome, or none in the profile): no extension advice.
    const playwright = capture.agentExitEnding(result, null, { session: { chromeExtension: false } });
    assert.match(playwright.warning, /no page action/i);
    assert.ok(!/Claude in Chrome/.test(playwright.warning), playwright.warning);
});

test('G12c: no re-asking without a known device ID or without the extension (#265 I1)', async () => {
    for (const [name, over] of [['unknown-id', { captureBrowserDeviceId: null }], ['no-extension', { chromeExtension: false }]]) {
        const fake = fakeAgent();
        const { done } = driveFor(`g12c-${name}`, fake, extensionSession(over), { recheckMs: 20, recheckWindowMs: 60000 });
        await tick();
        call(fake, LIST);
        fake.result();
        const result = await within(done, 2000, `: the drive ends at once`);
        assert.strictEqual(fake.texts().length, 1, `${name}: nothing to wait for, so not asked again`);
        assert.strictEqual(result.noPageAction, true, name);
    }
});

test('G13: which calls are page actions -- an explicit set, and only calls that succeeded (#265 M1, M4)', async () => {
    for (const t of ['navigate', 'computer', 'find', 'form_input', 'read_page', 'get_page_text', 'javascript_tool']) {
        assert.strictEqual(agentStream.isPageAction(`mcp__claude-in-chrome__${t}`), true, t);
    }
    for (const t of ['browser_navigate', 'browser_click', 'browser_type', 'browser_snapshot', 'browser_take_screenshot']) {
        assert.strictEqual(agentStream.isPageAction(`mcp__playwright__${t}`), true, t);
    }
    for (const t of ['list_connected_browsers', 'select_browser', 'tabs_context_mcp', 'tabs_create_mcp',
        'tabs_close_mcp', 'resize_window', 'switch_browser', 'some_future_tool']) {
        assert.strictEqual(agentStream.isPageAction(`mcp__claude-in-chrome__${t}`), false, t);
    }
    assert.strictEqual(agentStream.isPageAction('Bash'), false);

    // Each of these runs touched no page, so each is flagged.
    const runs = {
        'selection only': (f) => { call(f, LIST); call(f, 'mcp__claude-in-chrome__select_browser'); },
        'tabs context only': (f) => { call(f, 'mcp__claude-in-chrome__tabs_context_mcp'); },
        'tab created only': (f) => { call(f, 'mcp__claude-in-chrome__tabs_create_mcp'); },
        'a navigate that failed': (f) => { call(f, 'mcp__claude-in-chrome__navigate', { error: true }); }
    };
    for (const [name, act] of Object.entries(runs)) {
        const fake = fakeAgent();
        const { done } = driveFor(`g13-${name.replace(/ /g, '-')}`, fake, { chromeExtension: false });
        await tick();
        act(fake);
        fake.result();
        assert.strictEqual((await done).noPageAction, true, name);
    }
    // And these acted.
    for (const name of ['mcp__claude-in-chrome__find', 'mcp__playwright__browser_snapshot']) {
        const fake = fakeAgent();
        const { done } = driveFor('g13-acted', fake, { chromeExtension: false });
        await tick();
        call(fake, name);
        fake.result();
        assert.ok(!(await done).noPageAction, name);
    }
    // AN AGENT THAT CALLED NO TOOL AT ALL is not judged: the stream says
    // nothing about what it did (a stub, an older CLI).
    const quiet = fakeAgent();
    const q = driveFor('g13-quiet', quiet, extensionSession(), { recheckMs: 20 });
    await tick();
    quiet.text('SUMMARY: done');
    quiet.result();
    assert.ok(!(await q.done).noPageAction);
});

test('G14: a person who drove, or an agent that failed, is not a no-page-action warning (#265 M4)', () => {
    const result = { status: 0, noPageAction: true };
    // A HAND-OVER: a person used the browser, so the recording is not empty.
    const personDrove = capture.agentExitEnding(result, null, { session: extensionSession(), personDrove: true });
    assert.strictEqual(personDrove.reason, 'agent-finished');
    assert.strictEqual(personDrove.warning, null);
    assert.ok(!personDrove.noPageAction);
    assert.strictEqual(capture.agentExitEnding(result, null, { handedOver: true }), null);
    // A failed agent keeps its own warning.
    const failed = capture.agentExitEnding({ status: 3, noPageAction: true }, null, { session: extensionSession() });
    assert.match(failed.warning, /exited 3/);
    assert.ok(!failed.noPageAction);
});

test('G15: the flag is kept in session.json and reported by status (#265 I2)', () => {
    const session = sessionFor('g15');
    session.uri = 'https://example.test/';
    session.endedUtc = '2026-12-05T19:20:00.000Z';
    capture.noteAgentExit(session, { status: 0, noPageAction: true },
        { reason: 'agent-finished', warning: 'w', noPageAction: true });
    assert.strictEqual(session.agentExitCode, 0);
    fs.writeFileSync(path.join(session.sessionDir, 'session.json'), JSON.stringify(session));
    const { spawnSync } = require('child_process');
    const run = spawnSync(process.execPath, [path.join(__dirname, 'capture-har.js'), 'status', '--session', session.sessionDir],
        { encoding: 'utf8' });
    assert.strictEqual(run.status, 0, run.stderr);
    const report = JSON.parse(run.stdout);
    assert.strictEqual(report.agentNoPageAction, true, 'status reads it back from session.json');
    // A drive that acted leaves no flag behind.
    const clean = sessionFor('g15-clean');
    capture.noteAgentExit(clean, { status: 0 }, { reason: 'agent-finished', warning: null, noPageAction: false });
    assert.ok(!('agentNoPageAction' in clean));
});
// ---------------------------------------------------------------------------
// #176 review I2 -- the recorder signing in while the agent drives
// ---------------------------------------------------------------------------

/** A hold on the drive's control, as `start` wires it: the agent may be told, and nothing else holds the browser. */
function holdFor(control, over) {
    return capture.createSignInHold(Object.assign({
        control, settleMs: 30, canTell: () => true, say: () => {}
    }, over || {}));
}

test('G16: the recorder\'s fill finishes before the agent ends its turn -- told to wait, then to carry on (#176 I2)', async () => {
    const fake = fakeAgent();
    const { control, done } = drive('g16', fake);
    await tick();
    const hold = holdFor(control);
    hold.step('www.example.com');
    assert.strictEqual(hold.active(), true, 'a pause or hand-back that ends now leaves the agent waiting (review M9)');
    assert.strictEqual(fake.texts().length, 2, 'told before the recorder starts on the form');
    assert.match(fake.texts()[1], /signing in/i);
    assert.match(fake.texts()[1], /end your turn and wait/i);
    hold.settled('filled');
    await tick(80);
    assert.strictEqual(fake.texts().length, 3, 'and when the step has settled, told to carry on');
    assert.strictEqual(hold.active(), false);
    assert.match(fake.texts()[2], /signed in/i);
    assert.match(fake.texts()[2], /reload/i);
    // It carries on and finishes: the drive ends then, not before.
    fake.text('STEP: reloaded; signed in');
    fake.result();
    const result = await done;
    assert.strictEqual(result.finishedWork, true);
});

test('G16b: the agent ends its turn first, then the fill finishes -- that turn is a yield, not the end (#176 I2)', async () => {
    const fake = fakeAgent();
    const { control, done } = drive('g16b', fake);
    let resolved = false;
    done.then(() => { resolved = true; });
    await tick();
    const hold = holdFor(control);
    hold.step('www.example.com');
    // A multi-step sign-in: the next step begins before the last one's settle
    // time runs out, and the agent is not told twice.
    hold.settled('filled');
    hold.step('www.example.com');
    await tick(10);
    fake.text('STEP: waiting, as told');
    fake.result();
    await tick(80);
    assert.strictEqual(resolved, false, 'a turn that ends while the recorder signs in does not end the drive');
    assert.strictEqual(fake.state.stdinEnded, false);
    assert.strictEqual(fake.texts().length, 2, 'one wait, however many steps');
    hold.settled('filled');
    await tick(80);
    assert.strictEqual(fake.texts().length, 3, 'told to carry on once it settled');
    fake.result();
    assert.strictEqual((await done).finishedWork, true);
});

test('G16c: a sign-in handed to a person, or nothing to tell, leaves the agent to that (#176 I2)', async () => {
    // HANDED OVER: the hand-over tells the agent itself; no "carry on" here.
    const fake = fakeAgent();
    const { control, done } = drive('g16c', fake);
    await tick();
    const hold = holdFor(control);
    hold.step('www.example.com');
    hold.settled('handed-over');
    await tick(80);
    assert.strictEqual(fake.texts().length, 2, 'no carry-on over a hand-over');
    // NOT FILLED: told at once that it was not, and what that means.
    const fake2 = fakeAgent();
    const d2 = drive('g16c2', fake2);
    await tick();
    const hold2 = holdFor(d2.control);
    hold2.step('www.example.com');
    hold2.settled('not-filled');
    await tick(10);
    assert.strictEqual(fake2.texts().length, 3);
    assert.match(fake2.texts()[2], /could not sign in/i);
    // NOBODY TO TELL (the agent is not driving, or something else holds the browser): nothing sent.
    const fake3 = fakeAgent();
    const d3 = drive('g16c3', fake3);
    await tick();
    const hold3 = holdFor(d3.control, { canTell: () => false });
    hold3.step('www.example.com');
    hold3.settled('filled');
    await tick(80);
    assert.strictEqual(fake3.texts().length, 1, 'only the prompt');
    for (const c of [control, d2.control, d3.control]) c.end('bye');
    await Promise.all([done, d2.done, d3.done]);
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
    try { fs.rmSync(tmpRoot, { recursive: true, force: true }); } catch (e) { void e; }
    if (failures.length) {
        process.stderr.write(`\n${failures.length} of ${queued.length} capture-agent-messaging tests FAILED:\n` +
            failures.map((f) => `  - ${f}\n`).join(''));
        process.exit(1);
    }
    console.log(`All capture-agent-messaging tests passed (${passed})`);
})();
