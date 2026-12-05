#!/usr/bin/env node
// Behavior tests for issue #249 -- the parse-parity guard (#165) refused a real
// Google Maps capture over 9 response bodies, each reported as
// `response:line 2 (no longer present)`.
//
// The bodies were Google's guarded JSON: `)]}'`, a newline, then one large JSON
// array. Such a body does not parse whole (the guard is not JSON), carried a few
// `%XX` escapes inside its strings, and no `=` or `&` anywhere. The nested walk's
// third branch read that as "one wholly percent-encoded payload", decoded the
// whole body, rewrote a value in it, and wrote ALL of it back through
// `encodeURIComponent`: the newline became `%0A`, every `[` `%5B`, every `"`
// `%22`. Line 2 was gone, and the body was no longer the response the server sent.
//
// WHAT IS PINNED:
//
//   1. Text holding characters a percent-encoder would have escaped -- a raw
//      quote, bracket, brace, space or newline -- is not a wholly
//      percent-encoded payload, whatever `%XX` it also carries. The walk leaves
//      it to the flat passes, byte for byte.
//   2. A payload that IS wholly percent-encoded is still decoded, rewritten and
//      re-encoded, so the walk loses no reach.
//   3. End to end: a guarded body of the capture's shape is scrubbed, keeps its
//      guard line and its JSON line, the JSON still parses, and the synthetic
//      address in it is gone.
//
// Every value here is synthetic.

'use strict';

const assert = require('assert');
const fs = require('fs');
const path = require('path');
const { spawnSync } = require('child_process');
const { makeTempRepo } = require(path.join(__dirname, 'har-test-repo.test-support.js'));
const nested = require(path.join(__dirname, 'har-nested.js'));

const SANITIZE = path.join(__dirname, 'sanitize-har.js');
const VERIFY = path.join(__dirname, 'verify-scrub.js');
const SALT = 'scrub-guarded-body-salt';
const MARK = 'MARKER-VALUE-249';
const ADDRESS = 'ada.lovelace@analytical.test';

let passed = 0;
function test(name, fn) {
    try { fn(); passed++; console.log(`ok - ${name}`); } catch (e) {
        console.error(`not ok - ${name}\n${e.stack}`);
        process.exitCode = 1;
    }
}

const parses = (t) => { try { JSON.parse(t); return true; } catch { return false; } };
const replaceMark = ({ value }) => (typeof value === 'string' ? value.split(MARK).join('FAKE') : value);

// The capture's shape: guard, newline, one JSON array whose strings carry a
// percent escape (a URL fragment) and the value to replace. No `=` or `&`.
const guarded = (inner) => `)]}'\n[["*",[["x%2Cy","https://a.test/p%20q",${JSON.stringify(inner)}]]]]`;

// --- 1. Literal text with a stray escape is not one encoded payload ----------
test('a guarded JSON body with a %XX inside is returned byte for byte', () => {
    const body = guarded(`near ${MARK}`);
    const out = nested.transformNested(body, replaceMark);
    assert.strictEqual(out, body, 'the walk re-encoded a body that was never percent-encoded');
});

test('every character an encoder escapes marks text as literal', () => {
    for (const ch of ['\n', '"', '[', ']', '{', '}', ' ', '<', '\\', '|', 'é']) {
        const body = `a%2Cb${ch}${MARK}`;
        const out = nested.transformNested(body, replaceMark);
        assert.strictEqual(out, body, `a raw ${JSON.stringify(ch)} did not stop the whole-payload decode`);
    }
});

test('an encoded run inside literal text is rewritten alone, the text around it untouched', () => {
    const body = `)]}'\n["see ${encodeURIComponent(`x ${MARK}@y`)} and \\"q\\"", [1, 2]]`;
    const out = nested.transformNested(body, replaceMark);
    assert.strictEqual(out, body.replace(encodeURIComponent(`x ${MARK}@y`), encodeURIComponent('x FAKE@y')));
});

// Review of #249: Google spells `=` as `=` inside its JSON strings, so a
// run widened left over letters and digits began INSIDE the escape, and a
// fake written over it left `\us...` -- not a JSON escape, and the body broke.
test('an encoded run never begins inside a JSON escape', () => {
    // A visitor that replaces the WHOLE decoded value it is handed, as a shape
    // match taking the escape's letters would.
    const replaceWhole = ({ value }) => (typeof value === 'string' && value.includes(MARK) ? 'FAKE' : value);
    for (const esc of ['\\u003d', '\\u003D', '\\n', '\\t', '\\/']) {
        const body = `)]}'\n[["Email${esc}${encodeURIComponent(`${MARK}@y`)}","ok"]]`;
        const out = nested.transformNested(body, replaceWhole);
        assert.ok(out.includes(`Email${esc}`), `the escape ${esc} was rewritten`);
        assert.ok(parses(out.split('\n')[1]), `line 2 no longer parses after ${esc}`);
        assert.ok(!out.includes(MARK), `the value after ${esc} was not reached`);
    }
    // An escaped backslash ends its escape: the run starts right after it.
    const body = `["a\\\\u003d${encodeURIComponent(MARK)}"]`;
    const out = nested.transformNested(body, replaceWhole);
    assert.ok(parses(out) && !out.includes(MARK), 'a run after an escaped backslash was mishandled');
});

test('a guarded body with an address behind a \\u003d escape is scrubbed and still parses', () => {
    const r = scrub([entry(`)]}'\n[["Email\\u003d${encodeURIComponent(ADDRESS)}","ok"]]`)]);
    assert.strictEqual(r.status, 0, `sanitize-har exited ${r.status}`);
    const text = r.entries[0].response.content.text;
    assert.ok(text.includes('Email\\u003d'), 'the escape was rewritten');
    assert.ok(parses(text.split('\n')[1]), 'the JSON line no longer parses');
    assert.ok(!text.includes(encodeURIComponent(ADDRESS)), 'the encoded address survived');
});

// --- 2. A genuinely encoded payload keeps its reach --------------------------
test('a wholly percent-encoded payload is still decoded, rewritten and re-encoded', () => {
    const inner = `prefix ${MARK} suffix`;
    const body = encodeURIComponent(inner);
    const out = nested.transformNested(body, replaceMark);
    assert.notStrictEqual(out, body, 'the encoded payload was not descended into');
    assert.strictEqual(decodeURIComponent(out), 'prefix FAKE suffix');
    assert.ok(!/[ \n"]/.test(out), 'the rewritten payload left its encoding');
});

test('a + for a space still counts as encoded', () => {
    const body = `prefix+${encodeURIComponent(MARK)}+suffix%21`;
    const out = nested.transformNested(body, replaceMark);
    assert.notStrictEqual(out, body);
    assert.strictEqual(decodeURIComponent(out), 'prefix FAKE suffix!');
});

// --- 3. End to end through sanitize-har --------------------------------------
function entry(resText) {
    return {
        startedDateTime: '2026-01-01T00:00:00.000Z', time: 1,
        request: { method: 'GET', url: 'https://maps.example.test/data', httpVersion: 'HTTP/1.1', headers: [],
            queryString: [], cookies: [], headersSize: -1, bodySize: 0 },
        response: { status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: [], cookies: [],
            content: { size: resText.length, mimeType: 'application/json; charset=UTF-8', text: resText },
            redirectURL: '', headersSize: -1, bodySize: -1 },
        cache: {}, timings: { send: 0, wait: 1, receive: 0 },
    };
}

function scrub(entries) {
    const tmp = makeTempRepo('scrub-guarded-');
    const dir = path.join(tmp, '.har-captures', 'c');
    fs.mkdirSync(dir, { recursive: true });
    const profile = path.join(tmp, '.har-profile.json');
    fs.writeFileSync(profile, JSON.stringify({ salt: SALT, literals: {} }));
    const raw = path.join(dir, 'raw.har');
    fs.writeFileSync(raw, JSON.stringify({ log: { version: '1.2', creator: { name: 't', version: '1' }, entries } }));
    const out = path.join(dir, 'scrubbed.har');
    const r = spawnSync(process.execPath, [SANITIZE, '--in', raw, '--out', out, '--subs', path.join(dir, 'subs.json'),
        '--pii-subs', path.join(dir, 'pii-subs.json'), '--profile', profile, '--fixed-time', '2026-01-01T00:00:00.000Z'],
    { encoding: 'utf8' });
    const result = { status: r.status, stderr: r.stderr, written: fs.existsSync(out) };
    if (result.written) {
        result.entries = JSON.parse(fs.readFileSync(out, 'utf8')).log.entries;
        const v = spawnSync(process.execPath, [VERIFY, '--in', out, '--profile', profile], { encoding: 'utf8' });
        result.verify = { status: v.status, stdout: v.stdout, stderr: v.stderr };
    }
    fs.rmSync(tmp, { recursive: true, force: true });
    return result;
}

test('a wholly encoded payload keeps the whitespace around it as it stood', () => {
    const body = `  ${encodeURIComponent(`prefix ${MARK}`)}\r\n`;
    const out = nested.transformNested(body, replaceMark);
    assert.strictEqual(out, `  ${encodeURIComponent('prefix FAKE')}\r\n`);
});

// The address is percent-encoded inside the JSON string, so only a walk that
// decodes the WHOLE body sees it -- before #249 that decode rewrote it and
// re-encoded every line, and the scrub refused the capture (exit 6).
test('a guarded body with an encoded address is scrubbed and keeps both lines', () => {
    const r = scrub([entry(guarded(`write to ${encodeURIComponent(ADDRESS)} or ${ADDRESS} today`))]);
    assert.strictEqual(r.status, 0, `sanitize-har exited ${r.status}: ${r.stderr.split('\n').filter((l) => /REFUS|parity/.test(l)).join(' | ')}`);
    const text = r.entries[0].response.content.text;
    const lines = text.split('\n');
    assert.strictEqual(lines.length, 2, 'the body lost its line structure');
    assert.strictEqual(lines[0], ")]}'", 'the guard line changed');
    assert.ok(parses(lines[1]), 'the JSON line no longer parses');
    assert.ok(!text.includes(ADDRESS), 'the address survived the scrub');
    assert.ok(text.includes('x%2Cy') && text.includes('p%20q'), 'the literal %XX escapes were rewritten');
    assert.strictEqual(r.verify.status, 0, `the leak gate refused the output: ${r.verify.stderr}`);
});

console.log(`scrub-guarded-body-not-reencoded.test.js: ${passed} passed${process.exitCode ? ', some FAILED' : ''}`);
