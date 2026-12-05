#!/usr/bin/env node
// Behavior tests for issue #262 -- WebSocket frames are held to the scrub a
// body is held to. Zero-dep; runs with `node websocket-scrub.test.js`.
//
// A socket's frames are where some sites carry what a person typed and what
// came back (a grammar checker sends the text, and receives its suggestions,
// as frames). The recorder now keeps them in `_webSocketMessages`, so the scrub
// must treat a frame's data as it treats a request or response body: the
// structural passes -- typed PII by key, the harvest, parse parity -- read only
// `postData.text` and `content.text`, and a value they would have replaced in
// a body stood untouched in a frame.
//
// THE PROPERTY: the same JSON payload, scrubbed once as a response body and
// once as a received frame (and once as a sent one), leaves the SAME of its
// values standing. A frame is never scrubbed less than a body.
//
// FALSIFIERS (fail before #262, pass after):
//   F1  every payload below loses as much in a frame as in a body
//   F5  the parse-parity guard reports a frame whose JSON the scrub broke
//
// GUARDS (held before #262 too, and must keep holding): the generic walk and
// the gate already read every string in an entry.
//   F2  the leak gate refuses a secret left only in a frame
//   F3  a frame's JSON still parses after the scrub
//   F4  the leak gate reaches the same verdict on a payload in a frame as on
//       the same payload in a body
//
// Every value here is synthetic.

'use strict';

const assert = require('assert');
const fs = require('fs');
const path = require('path');
const { spawnSync } = require('child_process');
const { makeTempRepo } = require(path.join(__dirname, 'har-test-repo.test-support.js'));

const SANITIZE = path.join(__dirname, 'sanitize-har.js');
const VERIFY = path.join(__dirname, 'verify-scrub.js');

let passed = 0;
function test(name, fn) {
    try { fn(); passed++; console.log(`ok - ${name}`); } catch (e) {
        console.error(`not ok - ${name}\n${e.stack}`);
        process.exitCode = 1;
    }
}

const PAYLOADS = {
    email: { action: 'user', email: 'alexandra.riverwood@example.org' },
    token: { action: 'auth', access_token: 'tkn8Hq2vL9xR4mN7pW3sK6dF', refresh_token: 'rfr5Gt1yU8iO2pA4sD6fH9jK' },
    names: { firstName: 'Alexandrina', lastName: 'Riverwoodsen', displayName: 'Alexandrina Riverwoodsen' },
    phone: { phone: '+1 425 555 0142', phoneNumber: '4255550199' },
    birth: { dateOfBirth: '1980-04-12', passportNumber: 'X12345678' },
    nested: { action: 'start', payload: JSON.stringify({ password: 'hunter2hunter2', userEmail: 'jordan.blake@example.net' }) },
    jwt: { action: 'connect', token: 'eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dBjftJeZ4CVPmB92K27uhbUJU1p1r_wW1gFWFOEjXk' },
};

function leaves(obj, out = []) {
    for (const v of Object.values(obj)) {
        if (typeof v === 'string') {
            let inner = null;
            try { inner = JSON.parse(v); } catch { inner = null; }
            if (inner && typeof inner === 'object') leaves(inner, out); else out.push(v);
        } else if (v && typeof v === 'object') leaves(v, out);
    }
    return out;
}

function httpEntry(url, resText) {
    return {
        startedDateTime: '2026-01-01T00:00:00.000Z', time: 1,
        request: { method: 'GET', url, httpVersion: 'HTTP/1.1', headers: [], queryString: [], cookies: [], headersSize: -1, bodySize: 0 },
        response: { status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: [], cookies: [],
            content: { size: resText.length, mimeType: 'application/json', text: resText },
            redirectURL: '', headersSize: -1, bodySize: -1 },
        cache: {}, timings: { send: 0, wait: 1, receive: 0 },
    };
}

function socketEntry(messages) {
    const e = httpEntry('wss://capi.a.test/freews', '');
    e.response.status = 101;
    e.response.content = { size: 0, mimeType: 'x-unknown' };
    e._resourceType = 'websocket';
    e._webSocketMessages = messages.map(([type, data], i) => ({ type, time: 1767225600 + i, opcode: 1, data }));
    return e;
}

function project() {
    const root = makeTempRepo('ws-scrub-');
    fs.appendFileSync(path.join(root, '.gitignore'), '.har-remembered.json\n');
    fs.writeFileSync(path.join(root, '.har-profile.json'), JSON.stringify({ salt: 'ws-scrub-salt', literals: {} }));
    return root;
}

function scrub(entries) {
    const root = project();
    try {
        const dir = path.join(root, '.har-captures', 'www.a.test', 's1');
        fs.mkdirSync(dir, { recursive: true });
        const raw = path.join(dir, 'raw.har');
        fs.writeFileSync(raw, JSON.stringify({ log: { version: '1.2', creator: { name: 't', version: '1' }, entries } }));
        const out = path.join(dir, 'scrubbed.har');
        const profile = path.join(root, '.har-profile.json');
        const s = spawnSync(process.execPath, [SANITIZE, '--in', raw, '--out', out, '--profile', profile,
            '--fixed-time', '2026-01-01T00:00:00.000Z'], { cwd: root, encoding: 'utf8' });
        assert.strictEqual(s.status, 0, `sanitize-har exited ${s.status}: ${s.stderr}`);
        return JSON.parse(fs.readFileSync(out, 'utf8'));
    } finally {
        fs.rmSync(root, { recursive: true, force: true });
    }
}

function gate(entries) {
    const root = project();
    try {
        const file = path.join(root, '.har-captures', 'www.a.test', 's1', 'scrubbed.har');
        fs.mkdirSync(path.dirname(file), { recursive: true });
        fs.writeFileSync(file, JSON.stringify({ log: { version: '1.2', creator: { name: 't', version: '1' }, entries } }));
        const v = spawnSync(process.execPath, [VERIFY, '--in', file, '--profile', path.join(root, '.har-profile.json')],
            { cwd: root, encoding: 'utf8' });
        return v.status;
    } finally {
        fs.rmSync(root, { recursive: true, force: true });
    }
}

const survivors = (text, values) => values.filter((v) => text.includes(v));

test('F1: a frame loses as much of a payload as the same payload does as a body', () => {
    // Each payload scrubbed on its own, so one payload's values cannot be swept
    // out of another by the run-wide sweeps and hide a gap.
    const gaps = [];
    for (const [name, payload] of Object.entries(PAYLOADS)) {
        const text = JSON.stringify(payload);
        const values = leaves(payload);
        const asBody = scrub([httpEntry('https://www.a.test/api/x', text)]);
        const bodyLeft = survivors(asBody.log.entries[0].response.content.text, values);
        for (const type of ['receive', 'send']) {
            const asFrame = scrub([socketEntry([[type, text]])]);
            const frameLeft = survivors(asFrame.log.entries[0]._webSocketMessages[0].data, values);
            const extra = frameLeft.filter((v) => !bodyLeft.includes(v));
            if (extra.length) gaps.push(`${name} (${type}): ${extra.length} value(s) a body would have lost`);
        }
    }
    assert.deepStrictEqual(gaps, []);
});

test('F2: the leak gate refuses a secret left only in a frame', () => {
    const status = gate([socketEntry([['receive', JSON.stringify(PAYLOADS.jwt)]])]);
    assert.strictEqual(status, 3, `verify-scrub exited ${status}; a JWT in a frame must gate`);
});

test('F3: a frame\'s JSON still parses after the scrub', () => {
    const all = Object.values(PAYLOADS).map((p) => ['receive', JSON.stringify(p)]);
    const out = scrub([socketEntry(all)]);
    for (const m of out.log.entries[0]._webSocketMessages) {
        assert.doesNotThrow(() => JSON.parse(m.data), 'a scrubbed frame no longer parses');
    }
});

test('F4: the leak gate judges a payload in a frame as it judges it in a body', () => {
    const differ = [];
    for (const [name, payload] of Object.entries(PAYLOADS)) {
        const text = JSON.stringify(payload);
        const asBody = gate([httpEntry('https://www.a.test/api/x', text)]);
        const asFrame = gate([socketEntry([['receive', text]])]);
        if (asBody !== asFrame) differ.push(`${name}: body ${asBody}, frame ${asFrame}`);
    }
    assert.deepStrictEqual(differ, []);
});

test('F5: the parse-parity guard reports a frame whose JSON the scrub broke', () => {
    const jsonParity = require(path.join(__dirname, 'json-parity.js'));
    const before = socketEntry([['send', '{"text":"fine"}'], ['receive', '{"a":"b"}']]);
    const snap = jsonParity.snapshot(before);
    assert.ok(snap, 'a frame carrying JSON is held to parsing');
    const after = JSON.parse(JSON.stringify(before));
    after._webSocketMessages[1].data = '{"a":redacted-0000}';
    const broken = jsonParity.brokenPieces(snap, after);
    assert.deepStrictEqual(broken.map((b) => b.where), ['frame#1:body']);
    const intact = JSON.parse(JSON.stringify(before));
    intact._webSocketMessages[1].data = '{"a":"redacted-0000"}';
    assert.deepStrictEqual(jsonParity.brokenPieces(snap, intact), []);
});

console.log(`${passed}/5 passed`);
