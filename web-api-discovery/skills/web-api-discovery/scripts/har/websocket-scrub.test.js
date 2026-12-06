#!/usr/bin/env node
// Behavior tests for issue #262 -- WebSocket frames are held to the scrub a
// body is held to. Zero-dep; runs with `node websocket-scrub.test.js`.
//
// A socket's frames are where some sites carry what a person typed and what
// came back (a grammar checker sends the text, and receives its suggestions,
// as frames). The recorder now keeps them in `_webSocketMessages`, so the scrub
// must treat a frame's data as it treats a request or response body. Most
// passes already walk every string in an entry; three did not -- typed PII by
// key, the bare-number rewrite and parse parity read only `postData.text` and
// `content.text` -- and a value they would have replaced in a body stood
// untouched in a frame. A binary frame's base64 hid its text from all of them.
//
// THE PROPERTY: the same JSON payload, scrubbed once as a response body and
// once as a received frame (and once as a sent one), leaves the SAME of its
// values standing. A frame is never scrubbed less than a body.
//
// FALSIFIERS (fail before #262, pass after):
//   F1  every payload below loses as much in a frame as in a body
//   F5  the parse-parity guard reports a frame whose JSON the scrub broke
//   F6  a binary (opcode 2) frame carrying UTF-8 text loses what a text frame
//       loses
//   F7  an identifier as a bare JSON number in a frame is scrubbed, as in a
//       body, rather than refusing the scrub (exit 6)
//   F8  a multi-line frame replaced whole is not reported as broken
//   F9  a token sent as a subprotocol (Sec-WebSocket-Protocol) is scrubbed
//       and gated, as one under Authorization is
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
    // Google's <token>:<ms> session token (#292), as a frame may carry it.
    msSession: { action: 'resume', sid: 'Zx9Qw3Er7Ty1Ui5Op2As6Df8Gh4Jk0LzXcV:1767225600123' },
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

function socketEntry(messages, opcode = 1) {
    const e = httpEntry('wss://capi.a.test/freews', '');
    e.response.status = 101;
    e.response.content = { size: 0, mimeType: 'x-unknown' };
    e._resourceType = 'websocket';
    e._webSocketMessages = messages.map(([type, data], i) => ({ type, time: 1767225600 + i, opcode, data: opcode === 2 ? Buffer.from(data, 'utf8').toString('base64') : data }));
    return e;
}

function project(literals = {}) {
    const root = makeTempRepo('ws-scrub-');
    fs.appendFileSync(path.join(root, '.gitignore'), '.har-remembered.json\n');
    fs.writeFileSync(path.join(root, '.har-profile.json'), JSON.stringify({ salt: 'ws-scrub-salt', literals }));
    return root;
}

function scrub(entries, literals) {
    const root = project(literals);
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

test('F6: a binary frame carrying UTF-8 text is scrubbed as a text frame is', () => {
    // A site that sends its JSON as an ArrayBuffer gets opcode 2 and base64:
    // read as opaque, it passed through every scrub and the gate untouched.
    const gaps = [];
    for (const [name, payload] of Object.entries(PAYLOADS)) {
        const text = JSON.stringify(payload);
        const values = leaves(payload);
        const asText = scrub([socketEntry([['receive', text]])]);
        const textLeft = survivors(asText.log.entries[0]._webSocketMessages[0].data, values);
        const asBinary = scrub([socketEntry([['receive', text]], 2)]);
        const m = asBinary.log.entries[0]._webSocketMessages[0];
        const shown = m.opcode === 2 && /^[A-Za-z0-9+/]+=*$/.test(m.data) ? Buffer.from(m.data, 'base64').toString('utf8') : m.data;
        const extra = survivors(shown, values).filter((v) => !textLeft.includes(v));
        if (extra.length) gaps.push(`${name}: ${extra.length} value(s) a text frame would have lost`);
    }
    assert.deepStrictEqual(gaps, []);
});

test('F7: an identifier standing as a bare JSON number in a frame is scrubbed, not refused', () => {
    const literals = { '100012345678': '<UserId>' };
    const out = scrub([socketEntry([['send', '{"userID":100012345678,"k":"x"}']])], literals);
    const data = out.log.entries[0]._webSocketMessages[0].data;
    assert.ok(!data.includes('100012345678'), 'the identifier survived');
    assert.doesNotThrow(() => JSON.parse(data));
});

test('F8: a multi-line frame replaced whole by a fake is a redaction, not a break', () => {
    const jsonParity = require(path.join(__dirname, 'json-parity.js'));
    const before = socketEntry([['receive', '{"a":1}\n{"b":2}']]);
    const snap = jsonParity.snapshot(before);
    const after = JSON.parse(JSON.stringify(before));
    after._webSocketMessages[0].data = 'redacted-fake-0001';
    assert.deepStrictEqual(jsonParity.brokenPieces(snap, after, { isReplacement: (t) => t === 'redacted-fake-0001' }), []);
});

test('F9: a token sent as a WebSocket subprotocol is scrubbed, and the gate refuses it raw', () => {
    // JS cannot set a socket's handshake headers, so a page authenticates one
    // with `new WebSocket(url, ['bearer', token])` -- which travels as the
    // Sec-WebSocket-Protocol header. An opaque token there matched no name and
    // no shape.
    const TOKEN = 'Zx9Qw3Er7Ty1Ui5Op2As6Df8Gh4Jk0LzXc';
    const raw = () => {
        const e = socketEntry([['send', '{"action":"start"}']]);
        e.request.headers.push({ name: 'Sec-WebSocket-Protocol', value: `bearer, ${TOKEN}` });
        return e;
    };
    const out = scrub([raw()]);
    assert.ok(!JSON.stringify(out).includes(TOKEN), 'the subprotocol token survived the scrub');
    assert.strictEqual(gate([raw()]), 3, 'the gate passed a subprotocol token');
});

console.log(`${passed}/${Number(8) + 1} passed`);
