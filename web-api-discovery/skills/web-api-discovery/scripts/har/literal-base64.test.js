#!/usr/bin/env node
// Behavior tests for issue #190 -- an operator literal survived the scrub
// BASE64-ENCODED, and the gate passed it.
//
// Zero-dep, runs with `node literal-base64.test.js`.
//
// THE DEFECT. An analytics request carried the operator's own identifier as a
// JSON field whose value was the identifier's base64. The literal pass looked
// for its plain, JSON-escaped and percent-encoded spellings only, so it was
// left standing; the gate's literal check reads the SAME list of spellings
// (`har-literals.js` `encodedForms`), so it reported nothing.
//
// WHAT IS PINNED:
//   1. The base64 spellings of a literal -- standard and URL-safe, padded and
//      not, and the standard one percent-encoded -- are spellings of it: the
//      scrub replaces each, the gate finds each, and one value counts once.
//   2. Only spellings of at least BASE64_MIN_LENGTH characters: a short one
//      is a run that random base64 (tokens, images) carries by chance, and
//      this pass replaces what it finds.
//
// Every value here is synthetic.

'use strict';

const assert = require('assert');
const fs = require('fs');
const path = require('path');
const { spawnSync } = require('child_process');
const { makeTempRepo } = require(path.join(__dirname, 'har-test-repo.test-support.js'));
const lits = require(path.join(__dirname, 'har-literals.js'));

const SANITIZE = path.join(__dirname, 'sanitize-har.js');
const VERIFY = path.join(__dirname, 'verify-scrub.js');

let passed = 0;
function test(name, fn) {
    try { fn(); passed++; console.log(`ok - ${name}`); } catch (e) {
        console.error(`not ok - ${name}\n${e.stack}`);
        process.exitCode = 1;
    }
}

const b64 = (s) => Buffer.from(s, 'utf8').toString('base64');
const spellings = (s) => {
    const std = b64(s);
    const bare = std.replace(/=+$/, '');
    return {
        'standard padded': std,
        'standard unpadded': bare,
        'url-safe padded': std.replace(/\+/g, '-').replace(/\//g, '_'),
        'url-safe unpadded': bare.replace(/\+/g, '-').replace(/\//g, '_'),
        'standard, percent-encoded': encodeURIComponent(std),
    };
};

// Literals whose lengths cover each padding case (0, 1, 2 `=`), one carrying
// `+` and `/` in its base64 so the URL-safe spelling differs, and a non-ASCII
// one (UTF-8 bytes are what is encoded).
const LITERALS = [
    { literal: 'probe.user@acct.test', sentinel: '<ProbeEmail>' },  // 20 bytes -> 1 pad
    { literal: 'Probeuser', sentinel: '<ProbeHandle>' },            // 9 bytes  -> 0 pad
    { literal: 'Probe Userson', sentinel: '<ProbeName>' },          // 13 bytes -> 2 pad
    { literal: '??>>probe~~', sentinel: '<ProbeOdd>' },              // base64 carries + and /
    { literal: 'Prøbe Näme', sentinel: '<ProbeUtf8>' },
];
assert.ok(/[+/]/.test(b64('??>>probe~~')), 'precondition: one literal must carry + or / in base64');

test('1. every base64 spelling of a literal starts with one of its encoded forms', () => {
    for (const { literal } of LITERALS) {
        const forms = lits.encodedForms(literal);
        for (const [name, s] of Object.entries(spellings(literal))) {
            assert.ok(forms.some((f) => s.startsWith(f) && f !== literal),
                `${name} spelling of a ${literal.length}-char literal is not covered`);
        }
    }
});

test('1. the literal pass replaces each spelling in serialized JSON once, and the gate check then finds none', () => {
    for (const { literal, sentinel } of LITERALS) {
        for (const [name, s] of Object.entries(spellings(literal))) {
            const text = JSON.stringify({ email: s, other: 'x' });
            // ONE value, counted once: no needle is a prefix of another.
            assert.deepStrictEqual(lits.findLiteralHits(text, [{ literal, sentinel }]), [{ sentinel, count: 1 }],
                `${name}: the gate check does not count it exactly once`);
            const r = lits.applyLiteralPass(text, [{ literal, sentinel }]);
            const v = JSON.parse(r.text);
            assert.strictEqual(v.other, 'x');
            // After the sentinel: at most the one edge character the literal
            // only partly decides, then the padding.
            assert.match(v.email, new RegExp(`^${sentinel}(?:[A-Za-z0-9_-]|%2[BbFf])?(?:={0,2}|(?:%3[Dd]){0,2})$`),
                `${name}: not replaced`);
            assert.deepStrictEqual(lits.findLiteralHits(r.text, [{ literal, sentinel }]), []);
        }
    }
});

test('2. a base64 spelling shorter than the floor is not a form', () => {
    const literal = 'Abcd'; // 4 bytes -> 'QWJjZA==' (8) and 'QWJjZA' (6)
    const forms = lits.encodedForms(literal);
    assert.ok(!forms.includes('QWJjZA'), 'a 6-character base64 run would match random base64 by chance');
    assert.ok(lits.BASE64_MIN_LENGTH >= 8);
});

test('2. base64 that merely shares no whole spelling is left alone', () => {
    const literal = 'probe.user@acct.test';
    const other = b64('probe.user@acct.tesX');
    const r = lits.applyLiteralPass(JSON.stringify({ v: other }), [{ literal, sentinel: '<P>' }]);
    assert.strictEqual(JSON.parse(r.text).v, other);
});

// --- I1 (independent review). The literal INSIDE a longer encoded value --------
// A beacon that base64-encodes a JSON blob or `id=<literal>` carries the
// literal at any byte offset, followed by more bytes. Each offset 0, 1, 2 is
// generated with every amount of text after it, for each literal length mod 3.
const EMBED = ['Probeuser12', 'Probeuser123', 'Probeuser1234']; // 11, 12, 13 bytes
const embeddings = (lit) => {
    const out = [];
    for (const before of ['', 'a', 'ab', '{"id":"', 'x=1&id=']) {
        for (const after of ['', 'z', 'yz', '","n":1}', '&k=v']) out.push(`${before}${lit}${after}`);
    }
    return out;
};

test('I1. the gate finds the literal at any offset inside a longer base64 value', () => {
    for (const literal of EMBED) {
        for (const plain of embeddings(literal)) {
            for (const enc of [b64(plain), b64(plain).replace(/=+$/, ''),
                b64(plain).replace(/\+/g, '-').replace(/\//g, '_'), encodeURIComponent(b64(plain)),
                encodeURIComponent(b64(plain)).replace(/%[0-9A-F]{2}/g, (m) => m.toLowerCase())]) {
                const hits = lits.findLiteralHits(JSON.stringify({ v: enc }), [{ literal, sentinel: '<P>' }]);
                assert.deepStrictEqual(hits, [{ sentinel: '<P>', count: 1 }],
                    `a ${literal.length}-byte literal at offset ${plain.indexOf(literal)} with ${plain.length - literal.length - plain.indexOf(literal)} byte(s) after it`);
            }
        }
    }
});

test('I1. the scrub removes it there, leaving at most one character of the encoding at each edge', () => {
    for (const literal of EMBED) {
        for (const plain of embeddings(literal)) {
            const enc = b64(plain);
            const r = lits.applyLiteralPass(JSON.stringify({ v: enc }), [{ literal, sentinel: '<P>' }]);
            const v = JSON.parse(r.text).v;
            const at = v.indexOf('<P>');
            assert.ok(at !== -1, `not replaced: ${plain.length}-byte value`);
            // What is left of the encoding is the surrounding text's own
            // characters plus at most one partly-determined character per edge.
            const lead = Math.ceil(plain.indexOf(literal) * 8 / 6);
            assert.ok(at <= lead + 1, `more than one character of the literal's encoding left before the sentinel`);
            assert.deepStrictEqual(lits.findLiteralHits(r.text, [{ literal, sentinel: '<P>' }]), []);
        }
    }
});

test('S4. the file scan finds a base64 spelling that straddles a chunk boundary', () => {
    const literal = EMBED[0];
    const enc = b64(literal);
    const tmp = fs.mkdtempSync(path.join(require('os').tmpdir(), 'lit-b64-'));
    try {
        for (let cut = 1; cut < 8; cut++) {
            const file = path.join(tmp, `f${cut}.txt`);
            // A 64-byte chunk with the spelling beginning `cut` characters before its end.
            const text = `${'.'.repeat(64 - cut)}${enc}${'.'.repeat(40)}`;
            fs.writeFileSync(file, text);
            assert.deepStrictEqual(lits.findLiteralHitsInFile(file, [{ literal, sentinel: '<P>' }], 64),
                lits.findLiteralHits(text, [{ literal, sentinel: '<P>' }]), `cut ${cut}`);
            assert.deepStrictEqual(lits.findLiteralHits(text, [{ literal, sentinel: '<P>' }]), [{ sentinel: '<P>', count: 1 }]);
        }
    } finally {
        fs.rmSync(tmp, { recursive: true, force: true });
    }
});

// --- End to end: the scrub removes it, and the gate refuses it when it is not.
function entry(url, resText, postText) {
    return {
        startedDateTime: '2026-01-01T00:00:00.000Z', time: 1,
        request: { method: 'POST', url, httpVersion: 'HTTP/1.1', headers: [], queryString: [], cookies: [],
            headersSize: -1, bodySize: postText.length, postData: { mimeType: 'application/json', text: postText } },
        response: { status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: [], cookies: [],
            content: { size: resText.length, mimeType: 'application/json', text: resText }, redirectURL: '', headersSize: -1, bodySize: -1 },
        cache: {}, timings: { send: 0, wait: 1, receive: 0 },
    };
}

function withRepo(fn) {
    const tmp = makeTempRepo('literal-base64-');
    try {
        const dir = path.join(tmp, '.har-captures', 'c');
        fs.mkdirSync(dir, { recursive: true });
        const profile = path.join(tmp, '.har-profile.json');
        fs.writeFileSync(profile, JSON.stringify({ salt: 'literal-base64-salt',
            literals: Object.fromEntries(LITERALS.map((l) => [l.literal, l.sentinel])) }));
        return fn(dir, profile);
    } finally {
        fs.rmSync(tmp, { recursive: true, force: true });
    }
}
const har = (entries) => JSON.stringify({ log: { version: '1.2', creator: { name: 't', version: '1' }, entries } });

test('1. end to end: the scrub removes a base64 literal in an analytics body, and the gate passes', () => {
    withRepo((dir, profile) => {
        const { literal } = LITERALS[1];
        const raw = path.join(dir, 'raw.har');
        fs.writeFileSync(raw, har([entry('https://metrics.a.test/interact', '{"ok":true}',
            JSON.stringify({ events: [{ xdm: { email: b64(literal), email_domain: 'x' } }] }))]));
        const out = path.join(dir, 'scrubbed.har');
        const s = spawnSync(process.execPath, [SANITIZE, '--in', raw, '--out', out, '--subs', path.join(dir, 's.json'),
            '--pii-subs', path.join(dir, 'p.json'), '--profile', profile], { encoding: 'utf8' });
        assert.strictEqual(s.status, 0, s.stderr);
        const text = fs.readFileSync(out, 'utf8');
        assert.ok(!text.includes(b64(literal)), 'the base64 spelling survived the scrub');
        assert.match(s.stdout, /<ProbeHandle> x1/);
        const v = spawnSync(process.execPath, [VERIFY, '--in', out, '--profile', profile], { encoding: 'utf8' });
        assert.strictEqual(v.status, 0, v.stdout + v.stderr);
    });
});

test('1. end to end: the gate REFUSES a file that still carries a base64 literal, naming the sentinel only', () => {
    withRepo((dir, profile) => {
        const { literal } = LITERALS[0];
        const file = path.join(dir, 'scrubbed.har');
        fs.writeFileSync(file, har([entry('https://metrics.a.test/interact', '{"ok":true}',
            JSON.stringify({ email: b64(literal) }))]));
        const v = spawnSync(process.execPath, [VERIFY, '--in', file, '--profile', profile], { encoding: 'utf8' });
        assert.notStrictEqual(v.status, 0, 'the gate passed a file carrying a base64 literal');
        assert.match(v.stdout + v.stderr, /<ProbeEmail>/);
        assert.ok(!(v.stdout + v.stderr).includes(b64(literal)) && !(v.stdout + v.stderr).includes(literal),
            'the gate quoted the value');
    });
});

if (process.exitCode) process.exit(process.exitCode);
console.log(`All literal-base64 tests passed (${passed})`);
