// A `name=value` pair whose name is a known secret, inside a JSON string, ends
// where the JSON string's own escaped quote begins (#468).
//
// THE DEFECT: the flat pass reads `name=value` with a value class that stops
// at `"` but admitted `\`. Inside JSON text an embedded quote is spelled `\"`,
// so the value ran one character long -- it took the escape's backslash -- and
// the replacement wrote the fake WITHOUT it. The `"` that was escaped now
// closed the JSON string, and the body no longer parsed: the scrub refused the
// whole capture (exit 6). A bot-sensor body carries exactly this text.
//
// WHAT IS PINNED:
//   1. The body still parses, the secret value is gone, and the quote that
//      follows it is still an escaped quote inside the string.
//   2. An escape INSIDE the value (`\/`, `\\`) is part of the value: the whole
//      value is replaced, so no tail of it survives after the cut.
//
// Every value here is synthetic.

'use strict';

const assert = require('assert');
const fs = require('fs');
const path = require('path');
const { spawnSync } = require('child_process');
const { makeTempRepo } = require(path.join(__dirname, 'har-test-repo.test-support.js'));

const SANITIZE = path.join(__dirname, 'sanitize-har.js');
const SALT = 'scrub-form-field-escaped-quote-salt';
const FIELD_FAKE = /^redacted-[0-9a-f]{16}$/;

let passed = 0;
function test(name, fn) {
    try { fn(); passed++; console.log(`ok - ${name}`); } catch (e) {
        console.error(`not ok - ${name}\n${e.stack}`);
        process.exitCode = 1;
    }
}

function entry(resText) {
    return {
        startedDateTime: '2026-01-01T00:00:00.000Z', time: 1,
        request: { method: 'GET', url: 'https://example.test/s', httpVersion: 'HTTP/1.1', headers: [],
            queryString: [], cookies: [], headersSize: -1, bodySize: 0 },
        response: { status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: [], cookies: [],
            content: { size: resText.length, mimeType: 'application/json', text: resText },
            redirectURL: '', headersSize: -1, bodySize: -1 },
        cache: {}, timings: { send: 0, wait: 1, receive: 0 },
    };
}

function scrub(texts) {
    const tmp = makeTempRepo('scrub-form-escaped-quote-');
    const dir = path.join(tmp, '.har-captures', 'c');
    fs.mkdirSync(dir, { recursive: true });
    const profile = path.join(tmp, '.har-profile.json');
    fs.writeFileSync(profile, JSON.stringify({ salt: SALT, literals: {} }));
    const raw = path.join(dir, 'raw.har');
    fs.writeFileSync(raw, JSON.stringify({ log: { version: '1.2', creator: { name: 't', version: '1' },
        entries: texts.map(entry) } }));
    const out = path.join(dir, 'scrubbed.har');
    const r = spawnSync(process.execPath, [SANITIZE, '--in', raw, '--out', out, '--subs', path.join(dir, 'subs.json'),
        '--pii-subs', path.join(dir, 'pii-subs.json'), '--profile', profile, '--fixed-time', '2026-01-01T00:00:00.000Z'],
    { encoding: 'utf8' });
    const result = { status: r.status, stderr: r.stderr, written: fs.existsSync(out) };
    if (result.written) result.entries = JSON.parse(fs.readFileSync(out, 'utf8')).log.entries;
    fs.rmSync(tmp, { recursive: true, force: true });
    return result;
}

// The decoded string the sensor body carries, and the secret inside it.
const CASES = [
    { label: 'plain value then an escaped quote', value: 'Qx7pLm2Rt9', tail: '"9,k:v' },
    { label: 'value holding an escaped slash', value: 'Ab3/Cd4/Ef5', tail: '"9,k:v' },
    { label: 'value holding an escaped backslash', value: 'Gh6\\Jk7Lm8', tail: '"z' },
];

function body(c) {
    return JSON.stringify({ sensor_data: `a;b<<c&access_token=${c.value}${c.tail}` });
}

test('the scrub writes the capture: no body break from an escaped quote after a secret value', () => {
    const r = scrub(CASES.map(body));
    assert.strictEqual(r.status, 0, `scrub exited ${r.status}: ${r.stderr}`);
    assert.ok(r.written, 'no scrubbed output');
});

for (const [i, c] of CASES.entries()) {
    test(`${c.label}: the body parses, the value is replaced whole, the quote stays inside the string`, () => {
        const r = scrub([body(c)]);
        assert.strictEqual(r.status, 0, `scrub exited ${r.status}: ${r.stderr}`);
        const text = r.entries[0].response.content.text;
        let parsed;
        assert.doesNotThrow(() => { parsed = JSON.parse(text); }, `case ${i}: the scrubbed body no longer parses`);
        const s = parsed.sensor_data;
        assert.ok(!s.includes(c.value), `case ${i}: the secret value survived`);
        for (const piece of c.value.split(/[/\\]/)) {
            assert.ok(!s.includes(piece), `case ${i}: a piece of the value survived after the cut`);
        }
        const m = /access_token=([^"]*)(".*)$/.exec(s);
        assert.ok(m, `case ${i}: the pair is gone from the string`);
        assert.match(m[1], FIELD_FAKE, `case ${i}: the value is not one field fake`);
        assert.strictEqual(m[2], c.tail, `case ${i}: the text after the value changed`);
    });
}

// Bodies written as raw JSON text, so escapes JSON.stringify never emits are
// pinned too (review of #468).
const RAW = [
    { label: 'a literal escaped slash inside the value', text: String.raw`{"s":"a&access_token=Np4\/Qr5\/St6\"9,k"}`,
      pieces: ['Np4', 'Qr5', 'St6'] },
    { label: 'a value opened by an escaped quote', text: String.raw`{"s":"a&access_token=\"Uv7Wx8Yz9\"&b=1"}`,
      pieces: ['Uv7Wx8Yz9'], whole: true },
    { label: 'a value that starts with an escaped slash', text: String.raw`{"s":"a&access_token=\/Uv4\/Wx5\"x"}`,
      pieces: ['Uv4', 'Wx5'], whole: true },
    { label: 'JSON nested in a JSON string', text: String.raw`{"wrap":"{\"q\":\"x&access_token=Hi4Jk5Lm6\\\"tail\"}"}`,
      pieces: ['Hi4Jk5Lm6'], nested: true },
];

// An empty secret value at the end of a JSON string: the `"` after `=` is the
// string's own closing quote, never an opening quote of the value.
const EMPTY = [
    String.raw`{"u":"https://e.test/cb?access_token=","next":"y","n":1}`,
    String.raw`["a?access_token=","b","c"]`,
];
for (const text of EMPTY) {
    test(`an empty value before the string's closing quote leaves the body as it was: ${text}`, () => {
        const r = scrub([text]);
        assert.strictEqual(r.status, 0, `scrub exited ${r.status}: ${r.stderr}`);
        assert.strictEqual(r.entries[0].response.content.text, text);
    });
}

for (const c of RAW) {
    test(`${c.label}: the body parses and the value is gone`, () => {
        const r = scrub([c.text]);
        assert.strictEqual(r.status, 0, `scrub exited ${r.status}: ${r.stderr}`);
        const text = r.entries[0].response.content.text;
        let parsed;
        assert.doesNotThrow(() => { parsed = JSON.parse(text); }, 'the scrubbed body no longer parses');
        for (const piece of c.pieces) assert.ok(!text.includes(piece), `a piece of the value survived: ${c.label}`);
        if (c.whole) {
            const m = /access_token=\\?"?([^"\\]*)/.exec(parsed.s);
            assert.ok(m && FIELD_FAKE.test(m[1]), `the value is not one field fake: ${c.label}`);
        }
        if (c.nested) assert.doesNotThrow(() => JSON.parse(parsed.wrap), 'the nested JSON no longer parses');
    });
}

console.log(`\n${passed} passed`);
