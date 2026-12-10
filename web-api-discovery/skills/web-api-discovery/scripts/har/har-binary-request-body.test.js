#!/usr/bin/env node
// A binary request body is dropped by the scrub and described instead
// (Multiplex #382).
//
// Zero-dep, runs with `node har-binary-request-body.test.js`.
//
// THE DEFECT. Google Photos' web client POSTs `application/binary` bodies
// (protobuf bytes). They reach the HAR as text that belongs to no wire
// grammar, so gate 7 reported 14 entries of one recording and 38 of another
// as placeholders standing in for a body -- and the rule is that nobody reads
// a recording that fails the gate, so the whole API stayed undocumented. They
// are not placeholders: they are real payloads no secret gate can read.
//
// THE FIX keeps every gate as strict as it is. The SCRUB, which reads the raw
// capture anyway, removes a body that is declared binary AND belongs to no
// grammar, and records the existing unretained-body descriptor (#442) in its
// place: declared, not kept, with its mime type and declared length. Never the
// bytes, never a hash, never a prefix. Gate 7 then has nothing to judge,
// exactly as for an upload the recorder never retained.
//
// What must NOT change:
//   - a body labelled binary that IS text in a known grammar (JSON sent as
//     octet-stream) keeps its body, so the secret gates still read it;
//   - a placeholder under a text type is still reported by gate 7;
//   - a binary-labelled body the scrub never saw (a hand-edited reference) is
//     still reported by gate 7 -- the gate trusts no label.

'use strict';

const assert = require('assert');
const fs = require('fs');
const path = require('path');
const { spawnSync } = require('child_process');
const { makeTempRepo } = require(path.join(__dirname, 'har-test-repo.test-support.js'));
const { DESCRIPTOR_KEY: KEY } = require(path.join(__dirname, '..', 'capture', 'request-body-descriptor.js'));

const sanitize = path.join(__dirname, 'sanitize-har.js');
const verifyRef = path.join(__dirname, 'verify-har-reference.js');
const tmp = makeTempRepo('har-binary-body-');

function runNode(script, args, cwd) {
    const r = spawnSync(process.execPath, [script, ...args], {
        encoding: 'utf8', cwd: cwd || tmp, stdio: ['ignore', 'pipe', 'pipe'],
    });
    return { code: r.status ?? 1, stdout: r.stdout ?? '', stderr: r.stderr ?? '' };
}

// Synthetic protobuf-like bytes (high bit set, so no ASCII separator can make
// them look like a form or JSON by chance), read as Latin-1 the way a recorder turns
// bytes it cannot decode into a string. A planted token sits inside one of
// them, so a body that survived the scrub would be visible.
function syntheticBytes(n, seed) {
    let s = seed;
    return Buffer.from(Array.from({ length: n }, () => (((s = (Math.imul(s, 1103515245) + 12345) & 0x7fffffff) >>> 16) & 0xff) | 0x80));
}
const PLANTED = 'PLANTEDBINARYMARKER7f3a';
const protoBody = Buffer.concat([Buffer.from([0x0a, 0x12]), syntheticBytes(300, 7)]).toString('latin1');
const protoWithToken = Buffer.concat([syntheticBytes(40, 3), Buffer.from(PLANTED), syntheticBytes(40, 5)]).toString('latin1');
const jpegBody = Buffer.concat([Buffer.from([0xff, 0xd8, 0xff, 0xe0]), syntheticBytes(500, 11)]).toString('latin1');
const JSON_AS_OCTETS = '{"alpha":"one","beta":"two"}';
const PLACEHOLDER = '[removed]';

function request(mimeType, text, extraHeaders = []) {
    return {
        method: 'POST',
        url: 'https://example.invalid/rpc',
        httpVersion: 'HTTP/1.1',
        headers: [{ name: 'content-type', value: mimeType }, ...extraHeaders],
        queryString: [], cookies: [], headersSize: -1,
        bodySize: Buffer.byteLength(text, 'latin1'),
        postData: { mimeType, text },
    };
}

function entry(req) {
    return {
        startedDateTime: '2026-12-10T00:00:00.000Z', time: 1,
        request: req,
        response: {
            status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: [], cookies: [],
            content: { size: 2, mimeType: 'application/json', text: '{}' },
            redirectURL: '', headersSize: -1, bodySize: 2,
        },
        cache: {}, timings: { send: 0, wait: 1, receive: 0 },
    };
}

// A secret-shaped parameter that sits ONLY in postData.mimeType (the header
// says something else): the scrub reached it there on main, so dropping the
// body must not carry it into the descriptor raw.
const MIME_SECRET = 'ZZsecretparamvalue0123456789abcdef';
const capturedDescriptor = {
    bodyRetained: false, declaredLength: 99999, retainedLength: 500,
    mimeType: 'video/mp4', parts: null,
};

const entries = [
    entry(request('application/binary', protoBody, [{ name: 'content-length', value: String(Buffer.byteLength(protoBody, 'latin1')) }])),
    entry(request('image/jpeg', jpegBody)),
    entry(request('application/x-protobuf; charset=binary', protoWithToken)),
    entry(request('application/octet-stream', JSON_AS_OCTETS)),
    entry(request('application/x-www-form-urlencoded', PLACEHOLDER)),
    entry({ ...request('Application/OCTET-STREAM; access_token=' + MIME_SECRET, protoBody), headers: [{ name: 'content-type', value: 'application/octet-stream' }] }),
    entry({ ...request('video/mp4', jpegBody), [KEY]: capturedDescriptor }),
    entry({ ...request('', protoBody, []), headers: [{ name: 'Content-Type', value: 'application/binary' }] }),
];

function writeHar(file, list) {
    fs.writeFileSync(file, JSON.stringify({ log: { version: '1.2', creator: { name: 't', version: '1' }, pages: [], entries: list } }, null, 2), 'utf8');
}

fs.writeFileSync(path.join(tmp, '.har-profile.json'),
    JSON.stringify({ salt: 'synthetic-binary-body-salt', literals: {} }, null, 2), 'utf8');
const rawPath = path.join(tmp, 'raw.har');
writeHar(rawPath, entries);
const outPath = path.join(tmp, 'scrubbed.har');
const scrub = runNode(sanitize, ['--in', rawPath, '--out', outPath, '--profile', path.join(tmp, '.har-profile.json')]);

const tests = [];
function test(name, fn) { tests.push([name, fn]); }
const scrubbed = () => JSON.parse(fs.readFileSync(outPath, 'utf8')).log.entries;

// Gate 7's findings, by entry index.
function hollowIndexes(output) {
    return [...output.matchAll(/entry (\d+): request body is present but carries NO payload structure/g)]
        .map((m) => Number(m[1])).sort((a, b) => a - b);
}
function gateOver(list, name) {
    const dir = path.join(tmp, name);
    fs.mkdirSync(dir, { recursive: true });
    fs.copyFileSync(path.join(tmp, '.har-profile.json'), path.join(dir, '.har-profile.json'));
    writeHar(path.join(dir, 'reference.har'), list);
    const r = runNode(verifyRef, ['--dir', dir], dir);
    return { ...r, said: r.stdout + r.stderr };
}

test('the scrub runs to completion', () => {
    assert.strictEqual(scrub.code, 0, `sanitize-har failed:\n${scrub.stderr}`);
});

test('a binary body with no grammar is removed and described, never kept', () => {
    const list = scrubbed();
    for (const i of [0, 1, 2]) {
        const req = list[i].request;
        assert.strictEqual(req.postData, undefined, `entry ${i}: the binary body is still in the scrubbed HAR`);
        assert.strictEqual(req.bodySize, -1, `entry ${i}: bodySize should say "not available"`);
        const d = req[KEY];
        assert.ok(d, `entry ${i}: no descriptor says a body was sent`);
        assert.strictEqual(d.bodyRetained, false);
        assert.strictEqual(d.retainedLength, 0);
        assert.strictEqual(d.droppedBy, 'scrub');
    }
    assert.strictEqual(list[0].request[KEY].mimeType, 'application/binary');
    assert.strictEqual(list[0].request[KEY].declaredLength, Buffer.byteLength(protoBody, 'latin1'));
    assert.strictEqual(list[1].request[KEY].declaredLength, null, 'no content-length header: the length is unknown, not zero');
    assert.strictEqual(list[2].request[KEY].mimeType, 'application/x-protobuf; charset=binary');
});

test('the descriptor holds exactly the #442 fields plus droppedBy -- no bytes, hash or prefix', () => {
    for (const i of [0, 1, 2]) {
        assert.deepStrictEqual(Object.keys(scrubbed()[i].request[KEY]).sort(),
            ['bodyRetained', 'declaredLength', 'droppedBy', 'mimeType', 'retainedLength']);
    }
});

test('FALSIFIER: a secret only in the declared type of a dropped body does not survive the scrub', () => {
    const list = scrubbed();
    assert.strictEqual(list[5].request.postData, undefined, 'an upper-case binary type was not recognised');
    assert.ok(!fs.readFileSync(outPath, 'utf8').includes(MIME_SECRET), 'the declared type carried a secret past the scrub');
});

test('an existing capture descriptor is kept, with what the capture knew', () => {
    const d = scrubbed()[6].request[KEY];
    assert.strictEqual(scrubbed()[6].request.postData, undefined);
    assert.strictEqual(d.declaredLength, 99999);
    assert.strictEqual(d.retainedLength, 0);
    assert.ok('parts' in d, 'the parts from the capture were discarded');
});

test('a body with no type of its own is judged by its Content-Type header', () => {
    const req = scrubbed()[7].request;
    assert.strictEqual(req.postData, undefined, 'a body declared binary only in its header was kept');
    assert.strictEqual(req[KEY].mimeType, 'application/binary');
});

test('the gate reports a non-string declared type instead of crashing', () => {
    const odd = entry(request('application/x-www-form-urlencoded', PLACEHOLDER));
    odd.request.postData.mimeType = 5;
    const g = gateOver([odd], 'ref-odd-type');
    assert.deepStrictEqual(hollowIndexes(g.said), [0], g.said.slice(0, 800));
    assert.ok(!/TypeError/.test(g.said), 'the gate crashed');
});

test('FALSIFIER: nothing of a dropped body reaches the scrubbed file', () => {
    const text = fs.readFileSync(outPath, 'utf8');
    assert.ok(!text.includes(PLANTED), 'bytes from a dropped binary body survived the scrub');
});

test('GUARD: a body labelled binary that is JSON keeps its body, so the gates still read it', () => {
    const req = scrubbed()[3].request;
    assert.ok(req.postData && typeof req.postData.text === 'string', 'a readable body was dropped');
    assert.strictEqual(req[KEY], undefined);
});

test('GUARD: a placeholder under a text type is left for gate 7', () => {
    const req = scrubbed()[4].request;
    assert.strictEqual(req.postData.text, PLACEHOLDER);
});

test('the gate passes the binary entries of the scrubbed file and still reports the placeholder', () => {
    const g = gateOver(scrubbed(), 'ref-scrubbed');
    assert.deepStrictEqual(hollowIndexes(g.said), [4], g.said.slice(0, 1500));
});

test('GUARD: the gate trusts no label -- a binary-typed body the scrub never saw is still reported', () => {
    const g = gateOver(entries, 'ref-unscrubbed');
    const found = hollowIndexes(g.said);
    for (const i of [0, 1, 2, 4]) assert.ok(found.includes(i), `entry ${i} was not reported: ${found}`);
    assert.ok(!found.includes(3), 'JSON labelled binary was reported as hollow');
});

test('the gate names the declared type and size of a body it reports, never the body', () => {
    const g = gateOver(entries, 'ref-unscrubbed-2');
    assert.ok(/entry 0: request body is present but carries NO payload structure \(application\/binary, \d+ chars\)/.test(g.said), g.said.slice(0, 600));
    assert.ok(!g.said.includes(PLACEHOLDER), 'the gate printed a body');
});

let failed = 0;
for (const [name, fn] of tests) {
    try { fn(); console.log(`  ok   ${name}`); }
    catch (e) { failed++; console.log(`  FAIL ${name}`); console.log(`       ${e.message}`); }
}
try { fs.rmSync(tmp, { recursive: true, force: true }); } catch (_) { /* best effort */ }
console.log(`${tests.length - failed}/${tests.length} passed`);
if (!failed) console.log('All har-binary-request-body tests passed');
process.exit(failed ? 1 : 0);
