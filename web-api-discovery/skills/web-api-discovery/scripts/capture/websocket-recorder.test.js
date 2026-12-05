#!/usr/bin/env node
// Behavior tests for issue #262 -- WebSocket traffic in the capture. Zero-dep;
// runs with `node websocket-recorder.test.js`.
//
// The incremental recorder heard only `requestfinished`/`requestfailed`, so a
// socket's handshake and every frame it carried were missing from the assembled
// raw.har -- the only HAR a native or attached browser gets. A site that sends
// its text and receives its answers as frames left nothing to document.
//
// FALSIFIERS (fail before #262, pass after):
//   W1  a closed socket becomes ONE HAR entry: `_resourceType: "websocket"`,
//       GET on the ws URL, the handshake headers (and the cookie decoded),
//       status 101, and every frame in order with type, opcode, data and a
//       wall-clock time in seconds
//   W2  a socket still open when the recording ends is written by flushOpen,
//       marked as open at the end, and is written once -- a later close adds
//       nothing
//   W3  a binary frame keeps its opcode and its base64 payload untouched
//   W4  a frame error is recorded on the entry
//   W5  the handshake request headers Chrome reports with the RESPONSE (the
//       ones it actually sent, cookie included) win over the will-send ones
//   A1  attachWebSocketRecorder records the sockets of an in-scope page, from
//       a page already open and from one opened later, and ignores a page the
//       scope does not admit
//   A2  stopping the recorder writes a socket that is still open
//   A3  a page whose DevTools session cannot be opened costs nothing else
//   A4  one whose session never answers cannot hold the recording's start up
//   A5  a tab closed mid-recording writes its sockets as it closes
//   A6  a socket of a tab out of scope is never buffered

'use strict';

const assert = require('assert');
const path = require('path');
const os = require('os');
const fs = require('fs');
const { EventEmitter } = require('events');

const ws = require(path.join(__dirname, 'websocket-recorder.js'));
const capture = require(path.join(__dirname, 'capture-har.js'));

let passed = 0;
const tests = [];
function test(name, fn) { tests.push({ name, fn }); }

const URL_WS = 'wss://capi.example.test/freews?client=web';

function handshake(t, id = 'ws-1') {
    t.handle('Network.webSocketCreated', { requestId: id, url: URL_WS });
    t.handle('Network.webSocketWillSendHandshakeRequest', {
        requestId: id, timestamp: 100, wallTime: 1767225600,
        request: { headers: { Cookie: 'grauth=fixture-session; theme=dark', Origin: 'https://app.example.test' } }
    });
    t.handle('Network.webSocketHandshakeResponseReceived', {
        requestId: id, timestamp: 100.05,
        response: { status: 101, statusText: 'Switching Protocols', headers: { Upgrade: 'websocket' } }
    });
}

function tracker() {
    const added = [];
    const t = ws.createWebSocketTracker({ buildEntry: capture.buildEntry, add: (e) => added.push(e), nowMs: () => 1767225600000 });
    return { t, added };
}

test('W1: a closed socket becomes one websocket HAR entry with its handshake and every frame', () => {
    const { t, added } = tracker();
    handshake(t);
    t.handle('Network.webSocketFrameSent', { requestId: 'ws-1', timestamp: 101,
        response: { opcode: 1, mask: true, payloadData: '{"action":"submit","text":"Their is a typo."}' } });
    t.handle('Network.webSocketFrameReceived', { requestId: 'ws-1', timestamp: 101.5,
        response: { opcode: 1, mask: false, payloadData: '{"action":"alert","replacements":["There"]}' } });
    assert.strictEqual(added.length, 0, 'nothing is written while the socket is open');
    t.handle('Network.webSocketClosed', { requestId: 'ws-1', timestamp: 102 });

    assert.strictEqual(added.length, 1);
    const e = added[0];
    assert.strictEqual(e._resourceType, 'websocket');
    assert.strictEqual(e.request.method, 'GET');
    assert.strictEqual(e.request.url, URL_WS);
    assert.deepStrictEqual(e.request.queryString, [{ name: 'client', value: 'web' }]);
    assert.ok(e.request.headers.some((h) => h.name === 'Cookie'), 'the handshake cookie is kept');
    assert.deepStrictEqual(e.request.cookies.map((c) => c.name), ['grauth', 'theme']);
    assert.strictEqual(e.response.status, 101);
    assert.strictEqual(e.startedDateTime, '2026-01-01T00:00:00.000Z');
    assert.deepStrictEqual(e._webSocketMessages, [
        { type: 'send', time: 1767225601, opcode: 1, data: '{"action":"submit","text":"Their is a typo."}' },
        { type: 'receive', time: 1767225601.5, opcode: 1, data: '{"action":"alert","replacements":["There"]}' }
    ]);
    assert.strictEqual(e.time, 500);
    assert.ok(!e._webSocketOpenAtEnd);
});

test('W2: a socket still open at the end is written once, marked open', () => {
    const { t, added } = tracker();
    handshake(t);
    t.handle('Network.webSocketFrameSent', { requestId: 'ws-1', timestamp: 101, response: { opcode: 1, payloadData: 'ping' } });
    assert.strictEqual(t.openCount, 1);
    t.flushOpen();
    assert.strictEqual(added.length, 1);
    assert.strictEqual(added[0]._webSocketOpenAtEnd, true);
    assert.strictEqual(added[0]._webSocketMessages.length, 1);
    t.handle('Network.webSocketClosed', { requestId: 'ws-1', timestamp: 102 });
    t.flushOpen();
    assert.strictEqual(added.length, 1, 'a socket is written once');
});

test('W3: a binary frame keeps its opcode and base64 payload', () => {
    const { t, added } = tracker();
    handshake(t);
    t.handle('Network.webSocketFrameReceived', { requestId: 'ws-1', timestamp: 101, response: { opcode: 2, payloadData: 'AAEC/w==' } });
    t.handle('Network.webSocketClosed', { requestId: 'ws-1', timestamp: 102 });
    assert.deepStrictEqual(added[0]._webSocketMessages[0], { type: 'receive', time: 1767225601, opcode: 2, data: 'AAEC/w==' });
});

test('W4: a frame error is recorded on the entry', () => {
    const { t, added } = tracker();
    handshake(t);
    t.handle('Network.webSocketFrameError', { requestId: 'ws-1', timestamp: 101, errorMessage: 'Invalid frame header' });
    t.handle('Network.webSocketClosed', { requestId: 'ws-1', timestamp: 102 });
    assert.strictEqual(added[0]._failure, 'Invalid frame header');
});

test('W5: the request headers reported with the handshake response win', () => {
    const { t, added } = tracker();
    t.handle('Network.webSocketCreated', { requestId: 'ws-2', url: URL_WS });
    t.handle('Network.webSocketWillSendHandshakeRequest', { requestId: 'ws-2', timestamp: 1, wallTime: 1767225600,
        request: { headers: { Origin: 'https://app.example.test' } } });
    t.handle('Network.webSocketHandshakeResponseReceived', { requestId: 'ws-2', timestamp: 1.1,
        response: { status: 101, statusText: '', headers: {}, requestHeaders: { Cookie: 'grauth=x', Origin: 'https://app.example.test' } } });
    t.handle('Network.webSocketClosed', { requestId: 'ws-2', timestamp: 2 });
    assert.deepStrictEqual(added[0].request.cookies, [{ name: 'grauth', value: 'x' }]);
});

test('W6: frames for a socket never announced are ignored, not invented', () => {
    const { t, added } = tracker();
    t.handle('Network.webSocketFrameSent', { requestId: 'nobody', timestamp: 1, response: { opcode: 1, payloadData: 'x' } });
    t.handle('Network.webSocketClosed', { requestId: 'nobody', timestamp: 2 });
    t.flushOpen();
    assert.strictEqual(added.length, 0);
});

// --- the adapter ---------------------------------------------------------------

class FakeCdp extends EventEmitter {
    constructor() { super(); this.sent = []; }
    async send(method) { this.sent.push(method); return {}; }
    async detach() {}
}

class FakePage extends EventEmitter {
    constructor(name) { super(); this.name = name; }
}

class FakeContext extends EventEmitter {
    constructor(pages) { super(); this._pages = pages; this.cdps = new Map(); this.failFor = new Set(); this.hangFor = new Set(); }
    pages() { return this._pages; }
    async newCDPSession(page) {
        if (this.failFor.has(page)) throw new Error('Target closed');
        if (this.hangFor.has(page)) return new Promise(() => {});
        const c = new FakeCdp();
        this.cdps.set(page, c);
        return c;
    }
}

function recorderAt() {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'ws-rec-'));
    return { dir, recorder: new capture.IncrementalRecorder(path.join(dir, 'raw.ndjson'), 60000) };
}

const tick = () => new Promise((r) => setImmediate(r));

function emitSocket(cdp, id) {
    cdp.emit('Network.webSocketCreated', { requestId: id, url: URL_WS });
    cdp.emit('Network.webSocketWillSendHandshakeRequest', { requestId: id, timestamp: 1, wallTime: 1767225600, request: { headers: {} } });
    cdp.emit('Network.webSocketHandshakeResponseReceived', { requestId: id, timestamp: 1, response: { status: 101, statusText: '', headers: {} } });
    cdp.emit('Network.webSocketFrameSent', { requestId: id, timestamp: 2, response: { opcode: 1, payloadData: `hello ${id}` } });
}

test('A1: sockets of in-scope pages are recorded, from open and later pages; out-of-scope pages are not', async () => {
    const inPage = new FakePage('in');
    const laterPage = new FakePage('later');
    const outPage = new FakePage('out');
    const context = new FakeContext([inPage, outPage]);
    const scope = { owns: (p) => p !== outPage };
    const { dir, recorder } = recorderAt();
    try {
        await capture.attachWebSocketRecorder(context, recorder, scope);
        context._pages.push(laterPage);
        context.emit('page', laterPage);
        await tick(); await tick();
        assert.ok(context.cdps.get(inPage).sent.includes('Network.enable'), 'the network domain is enabled');
        emitSocket(context.cdps.get(inPage), 'a');
        emitSocket(context.cdps.get(laterPage), 'b');
        emitSocket(context.cdps.get(outPage), 'c');
        for (const id of ['a', 'b', 'c']) {
            for (const p of [inPage, laterPage, outPage]) context.cdps.get(p).emit('Network.webSocketClosed', { requestId: id, timestamp: 3 });
        }
        await tick(); await tick();
        recorder.stop();
        const logged = capture.readLogEntries(recorder.logPath).entries;
        const frames = logged.map((e) => e._webSocketMessages[0].data).sort();
        assert.deepStrictEqual(frames, ['hello a', 'hello b'], 'only in-scope pages, each socket once');
    } finally {
        fs.rmSync(dir, { recursive: true, force: true });
    }
});

test('A2: stopping the recorder writes a socket that is still open', async () => {
    const page = new FakePage('p');
    const context = new FakeContext([page]);
    const { dir, recorder } = recorderAt();
    try {
        await capture.attachWebSocketRecorder(context, recorder, null);
        emitSocket(context.cdps.get(page), 'open-1');
        await tick();
        recorder.stop();
        const logged = capture.readLogEntries(recorder.logPath).entries;
        assert.strictEqual(logged.length, 1);
        assert.strictEqual(logged[0]._webSocketOpenAtEnd, true);
    } finally {
        fs.rmSync(dir, { recursive: true, force: true });
    }
});

test('A3: a page whose DevTools session cannot open costs the others nothing', async () => {
    const bad = new FakePage('bad');
    const good = new FakePage('good');
    const context = new FakeContext([bad, good]);
    context.failFor.add(bad);
    const { dir, recorder } = recorderAt();
    try {
        await capture.attachWebSocketRecorder(context, recorder, null);
        emitSocket(context.cdps.get(good), 'g');
        context.cdps.get(good).emit('Network.webSocketClosed', { requestId: 'g', timestamp: 3 });
        recorder.stop();
        assert.strictEqual(capture.readLogEntries(recorder.logPath).entries.length, 1);
    } finally {
        fs.rmSync(dir, { recursive: true, force: true });
    }
});

test('A4: a tab whose DevTools session never answers cannot hold the recording up', async () => {
    // In an attached browser every tab of the operator's is in the context,
    // and a stuck or debugger-held one may never answer. Capture start waits
    // on this attach, so it must return regardless.
    const stuck = new FakePage('stuck');
    const good = new FakePage('good');
    const context = new FakeContext([stuck, good]);
    context.hangFor.add(stuck);
    const { dir, recorder } = recorderAt();
    try {
        const started = Date.now();
        await capture.attachWebSocketRecorder(context, recorder, null, { deadlineMs: 200 });
        assert.ok(Date.now() - started < 2000, 'the attach waited on the stuck tab');
        emitSocket(context.cdps.get(good), 'g');
        context.cdps.get(good).emit('Network.webSocketClosed', { requestId: 'g', timestamp: 3 });
        recorder.stop();
        assert.strictEqual(capture.readLogEntries(recorder.logPath).entries.length, 1);
    } finally {
        fs.rmSync(dir, { recursive: true, force: true });
    }
});

test('A5: a tab closed mid-recording writes its sockets then, not as open at the end', async () => {
    const page = new FakePage('p');
    const context = new FakeContext([page]);
    const { dir, recorder } = recorderAt();
    try {
        await capture.attachWebSocketRecorder(context, recorder, null);
        emitSocket(context.cdps.get(page), 'c1');
        page.emit('close', page);
        recorder.flush();
        const logged = capture.readLogEntries(recorder.logPath).entries;
        assert.strictEqual(logged.length, 1, 'the socket was not written when its tab closed');
        assert.ok(!logged[0]._webSocketOpenAtEnd);
        recorder.stop();
        assert.strictEqual(capture.readLogEntries(recorder.logPath).entries.length, 1, 'written twice');
    } finally {
        fs.rmSync(dir, { recursive: true, force: true });
    }
});

test('A6: a socket of an out-of-scope tab is never held, not merely dropped at the end', async () => {
    const out = new FakePage('out');
    const context = new FakeContext([out]);
    const { dir, recorder } = recorderAt();
    try {
        const trackers = await capture.attachWebSocketRecorder(context, recorder, { owns: () => false });
        emitSocket(context.cdps.get(out), 'x');
        assert.strictEqual([...trackers].reduce((n, t) => n + t.openCount, 0), 0,
            'another account\'s traffic was buffered in memory');
        recorder.stop();
    } finally {
        fs.rmSync(dir, { recursive: true, force: true });
    }
});

(async () => {
    for (const { name, fn } of tests) {
        try { await fn(); passed++; console.log(`ok - ${name}`); } catch (e) {
            console.error(`not ok - ${name}\n${e.stack}`);
            process.exitCode = 1;
        }
    }
    console.log(`${passed}/${tests.length} passed`);
})();
