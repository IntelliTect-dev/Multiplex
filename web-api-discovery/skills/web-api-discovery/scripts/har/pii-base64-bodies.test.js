#!/usr/bin/env node
// Behavior tests for issue #82 -- the PII text pass rewrote base64 content.
//
// Zero-dep, runs with `node pii-base64-bodies.test.js`.
//
// THE DEFECT. A field-only PII value (a name enrolled because it sat under a
// name field) is replaced wherever it occurs as a whole word. Base64 text is
// made of letters with `+` and `/` between them, so the same letters turn up
// inside image and font bodies and inside `data:` URIs, and a fake name --
// often with a space in it, which base64 cannot hold -- was written there.
// The bytes no longer decoded to the image, and nothing reported it.
//
// The letters inside base64 text are not the value: they decode to unrelated
// bytes. So base64 is ENCODING, and the PII text pass leaves it alone:
//
//   1. a response body stored with `encoding: "base64"` comes back
//      byte-identical, whatever its media type;
//   2. the payload of a `data:<type>;base64,` URI inside a text body -- CSS,
//      HTML, a JSON string, with `/` or the JSON-escaped `\/` -- comes back
//      byte-identical;
//   3. the same value as a word anywhere else in the same capture is still
//      replaced (the control: the pass did run), including inside a data URI
//      that is NOT base64, whose payload is the text itself.
//
// Every value here is synthetic, generated from a fixed seed.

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

function mulberry32(seed) {
    let a = seed >>> 0;
    return () => {
        a = (a + 0x6D2B79F5) >>> 0;
        let t = a;
        t = Math.imul(t ^ (t >>> 15), t | 1);
        t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
        return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
    };
}
const rand = mulberry32(82);
const B64 = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/';
const run = (n) => { let s = ''; while (s.length < n) s += B64[Math.floor(rand() * 64)]; return s; };
// Made-up names: no dictionary a detector might hold, letters only.
const SYLLABLES = ['qua', 'vel', 'mor', 'tix', 'bra', 'zun', 'kel', 'dro', 'pim', 'sor'];
const used = new Set();
function name() {
    for (;;) {
        let s = '';
        for (let i = 0; i < 3; i++) s += SYLLABLES[Math.floor(rand() * SYLLABLES.length)];
        s = s[0].toUpperCase() + s.slice(1);
        if (!used.has(s)) { used.add(s); return s; }
    }
}
/** Base64 text holding `word` at a word edge: after `/` or `+`, before `+`, `/` or `=`. */
function b64With(word, where) {
    const before = where === 'start' ? '' : `${run(8 + Math.floor(rand() * 40))}${rand() < 0.5 ? '/' : '+'}`;
    const after = where === 'end' ? '=' : `${rand() < 0.5 ? '+' : '/'}${run(8 + Math.floor(rand() * 40))}`;
    return `${before}${word}${after}`;
}

function entry(url, { reqText, resText, mimeType = 'application/json', encoding } = {}) {
    return {
        startedDateTime: '2026-01-01T00:00:00.000Z', time: 1, cache: {}, timings: { send: 0, wait: 1, receive: 0 },
        request: { method: reqText ? 'POST' : 'GET', url, httpVersion: 'HTTP/1.1', headers: [], queryString: [], cookies: [],
            headersSize: -1, bodySize: reqText ? reqText.length : 0,
            ...(reqText ? { postData: { mimeType: 'application/json', text: reqText } } : {}) },
        response: { status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: [], cookies: [],
            content: { size: (resText || '').length, mimeType, text: resText || '{}', ...(encoding ? { encoding } : {}) },
            redirectURL: '', headersSize: -1, bodySize: -1 },
    };
}

function scrub(entries) {
    const tmp = makeTempRepo('pii-base64-');
    try {
        const dir = path.join(tmp, '.har-captures', 'c');
        fs.mkdirSync(dir, { recursive: true });
        const profile = path.join(tmp, '.har-profile.json');
        fs.writeFileSync(profile, JSON.stringify({ salt: 'pii-base64-salt', literals: {} }));
        const raw = path.join(dir, 'raw.har');
        fs.writeFileSync(raw, JSON.stringify({ log: { version: '1.2', creator: { name: 't', version: '1' }, entries } }));
        const out = path.join(dir, 'scrubbed.har');
        const r = spawnSync(process.execPath, [SANITIZE, '--in', raw, '--out', out,
            '--subs', path.join(dir, 'subs.json'), '--pii-subs', path.join(dir, 'pii-subs.json'),
            '--profile', profile, '--fixed-time', '2026-01-01T00:00:00.000Z'], { encoding: 'utf8' });
        assert.strictEqual(r.status, 0, `scrub failed:\n${r.stderr}`);
        const v = spawnSync(process.execPath, [VERIFY, '--in', out, '--profile', profile], { encoding: 'utf8' });
        return { entries: JSON.parse(fs.readFileSync(out, 'utf8')).log.entries, verify: v };
    } finally {
        fs.rmSync(tmp, { recursive: true, force: true });
    }
}

// --- The capture --------------------------------------------------------------
// Entry 0 enrols every name through a name field. Then, per name, one case.
const names = Array.from({ length: 24 }, name);
const entries = [entry('https://a.test/profile', {
    reqText: JSON.stringify({ people: names.map((n, i) => (i % 2 ? { firstName: n } : { lastName: n })) }) })];
const cases = [];
const MEDIA = ['image/png', 'font/woff2', 'application/octet-stream', 'application/json', 'text/plain'];
const WHERE = ['start', 'middle', 'end'];
names.forEach((n, i) => {
    const kind = i % 6;
    const where = WHERE[i % 3];
    const payload = b64With(n, where);
    let resText; let mimeType = 'text/css'; let encoding;
    let expectSame;
    if (kind === 0 || kind === 1) {
        // A body stored as base64, under media types binary and textual alike.
        resText = payload; mimeType = MEDIA[i % MEDIA.length]; encoding = 'base64';
        expectSame = (t) => t === payload;
    } else if (kind === 2) {
        resText = `.x{background:url(data:image/png;base64,${payload})}\n.y{color:red}`;
        expectSame = (t) => t.includes(`base64,${payload})`);
    } else if (kind === 3) {
        // A JSON string, the slash escaped as an inline script writes it.
        const escaped = payload.replace(/\//g, '\\/');
        resText = `{"icon":"data:image/svg+xml;charset=utf-8;base64,${escaped}","n":1}`;
        mimeType = 'application/json';
        expectSame = (t) => t.includes(`base64,${escaped}"`);
    } else if (kind === 4) {
        // The media type is optional (RFC 2397): `data:;base64,` alternates with it.
        resText = `<img alt="" src='data:${i % 12 === 4 ? 'image/gif' : ''};base64,${payload}'>`;
        mimeType = 'text/html';
        expectSame = (t) => t.includes(`base64,${payload}'`);
    } else {
        // CONTROL: a data URI that is not base64 carries the text itself, and
        // the same name as a plain word: both are still replaced.
        resText = `<a href="data:text/plain,${n}">${n} wrote this</a>`;
        mimeType = 'text/html';
        expectSame = null;
    }
    cases.push({ n, kind, where, index: entries.length, expectSame });
    entries.push(entry(`https://a.test/asset/${i}`, { resText, mimeType, encoding }));
});

const result = scrub(entries);

test('0. the names were enrolled and replaced at their fields (the pass ran)', () => {
    const people = JSON.parse(result.entries[0].request.postData.text).people;
    people.forEach((p, i) => {
        const v = p.firstName || p.lastName;
        assert.notStrictEqual(v, names[i], `name ${i} was not replaced at its field; nothing below tests anything`);
    });
});

test('1. a body stored as base64 comes back byte-identical, binary or textual media type', () => {
    for (const c of cases.filter((x) => x.kind <= 1)) {
        assert.ok(c.expectSame(result.entries[c.index].response.content.text),
            `case ${c.index} (${c.where}, ${result.entries[c.index].response.content.mimeType}): the base64 body changed`);
    }
});

test('2. a data:...;base64, payload in CSS, a JSON string or HTML comes back byte-identical', () => {
    for (const c of cases.filter((x) => x.kind >= 2 && x.kind <= 4)) {
        assert.ok(c.expectSame(result.entries[c.index].response.content.text),
            `case ${c.index} (kind ${c.kind}, ${c.where}): the data URI payload changed`);
    }
});

test('3. control: the same name in a non-base64 data URI and as a word is still replaced', () => {
    for (const c of cases.filter((x) => x.kind === 5)) {
        const t = result.entries[c.index].response.content.text;
        assert.ok(!t.includes(c.n), `case ${c.index}: the name survived outside base64`);
    }
});

test('4. the scrubbed capture verifies clean', () => {
    assert.strictEqual(result.verify.status, 0, `${result.verify.stdout}\n${result.verify.stderr}`);
});

console.log(`\n${passed} passed`);
