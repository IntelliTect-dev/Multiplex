#!/usr/bin/env node
// Behavior tests for issue #183 -- the parse-parity guard (#165) refused a
// real capture over 6 JSON pieces the scrub broke, in two shapes:
//
//   A. A JSON body whose string carried an address right after a JSON escape
//      (`<name@host.test>`). The email SHAPE pattern's local part
//      took the escape's own letters and digits as part of the address, so the
//      fake replaced `u003cname@host.test` and left `\user-...`: an invalid
//      escape. The body no longer parsed, and the nested walk then read it as
//      one wholly percent-encoded payload and re-encoded ALL of it -- which is
//      why the refusal said "first change at offset 0".
//   B. A JSON line inside an HTML body (JSON-LD), where a typed-PII value that
//      is all digits (`"1"`, enrolled as a `country` from a `countryCode`
//      field elsewhere) was replaced as PLAIN TEXT over a bare JSON number:
//      `"position":1` became `"position":ZZ`.
//
// WHAT IS PINNED, as properties over generated values:
//
//   A. A shape match never begins inside a JSON escape sequence, whichever
//      escape it is -- the single-character ones, `\uXXXX`, and an escaped
//      backslash, which ends the escape and must NOT shorten the address. The
//      body still parses, the address is gone, and the escape is kept.
//   B. In a JSON region of a body that does not parse whole -- a line of
//      HTML or NDJSON, a body behind `for (;;);` -- a typed-PII replacement
//      never lands on a bare number, which is how the JSON branch of the same
//      pass already treats numbers. Strings in the same line are still
//      rewritten, and text outside the JSON regions keeps its replacement.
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
const SALT = 'scrub-json-escape-salt';
const EMAIL_FAKE = /^user-[0-9a-f]{8}@example\.invalid$/;

let passed = 0;
function test(name, fn) {
    try { fn(); passed++; console.log(`ok - ${name}`); } catch (e) {
        console.error(`not ok - ${name}\n${e.stack}`);
        process.exitCode = 1;
    }
}

// --- Generated values -------------------------------------------------------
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
const rand = mulberry32(183);
const LOWER = 'abcdefghijklmnopqrstuvwxyz';
const pick = (s) => s[Math.floor(rand() * s.length)];
const word = (n) => Array.from({ length: n }, () => pick(LOWER)).join('');
/** A synthetic address on a reserved test domain. */
const address = () => `${word(4 + Math.floor(rand() * 6))}.${word(3)}@${word(5)}.test`;

// --- Fixture HAR -------------------------------------------------------------
function entry(url, { resText = '{}', mimeType = 'application/json' } = {}) {
    return {
        startedDateTime: '2026-01-01T00:00:00.000Z', time: 1,
        request: { method: 'GET', url, httpVersion: 'HTTP/1.1', headers: [], queryString: [], cookies: [],
            headersSize: -1, bodySize: 0 },
        response: { status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: [], cookies: [],
            content: { size: resText.length, mimeType, text: resText }, redirectURL: '', headersSize: -1, bodySize: -1 },
        cache: {}, timings: { send: 0, wait: 1, receive: 0 },
    };
}

function scrub(entries) {
    const tmp = makeTempRepo('scrub-json-escape-');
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
    const result = { status: r.status, stdout: r.stdout, stderr: r.stderr, written: fs.existsSync(out) };
    if (result.written) {
        result.text = fs.readFileSync(out, 'utf8');
        result.entries = JSON.parse(result.text).log.entries;
        const v = spawnSync(process.execPath, [VERIFY, '--in', out, '--profile', profile], { encoding: 'utf8' });
        result.verify = { status: v.status, stdout: v.stdout, stderr: v.stderr };
    }
    fs.rmSync(tmp, { recursive: true, force: true });
    return result;
}

const parses = (t) => { try { JSON.parse(t); return true; } catch { return false; } };

// --- A. A shape match never begins inside a JSON escape ----------------------
// Each escape as it sits in JSON text, and the character it decodes to. The
// adjacent shapes are seeded on purpose (SKILL.md, "Writing or changing a
// detector"): every single-character escape whose letter the local part's
// class admits (`n t r b f`), the ones it does not (`" / \`), `\u` with hex
// digits AND hex letters, and an escaped backslash, after which the address
// starts at once and must be taken whole.
const ESCAPES = [
    ['\\n', '\n'], ['\\t', '\t'], ['\\r', '\r'], ['\\b', '\b'], ['\\f', '\f'],
    ['\\"', '"'], ['\\/', '/'], ['\\\\', '\\'],
    ['\\u003c', '<'], ['\\u003C', '<'], ['\\u0020', ' '], ['\\u00e9', 'é'], ['\\u2028', ' '],
];
// The capture's own amplifier: a `%XX` escape and no `=` or `&` anywhere, so a
// body the flat pass broke is read as one wholly percent-encoded payload.
const PCT = '"u":"/p%20q"';
const escapeCases = [];
for (const [esc, decoded] of ESCAPES) {
    for (const where of ['lead', 'wrapped']) {
        const addr = address();
        const value = where === 'lead' ? `${esc}${addr} tail` : `${esc}${addr}${esc}`;
        escapeCases.push({ esc, decoded, where, addr,
            entry: entry(`https://a.test/esc/${escapeCases.length}`, { resText: `{"m":"${value}",${PCT}}` }) });
    }
}
const escRun = scrub(escapeCases.map((c) => c.entry));

test('A. the escape capture scrubs, writes, and passes the leak gate', () => {
    assert.strictEqual(escRun.status, 0, escRun.stderr);
    assert.strictEqual(escRun.verify.status, 0, `verify-scrub: ${escRun.verify.stdout}${escRun.verify.stderr}`);
});

test('A. a body whose address follows a JSON escape still parses after the scrub', () => {
    escapeCases.forEach((c, i) => {
        assert.ok(escRun.written, `the scrub wrote no output (exit ${escRun.status})`);
        const now = escRun.entries[i].response.content.text;
        assert.ok(parses(now), `escape ${c.esc} (${c.where}), entry ${i}: the body no longer parses`);
        assert.ok(now.startsWith('{"m":'), `escape ${c.esc} (${c.where}), entry ${i}: the body was re-spelled whole`);
    });
});

test('A. the address is replaced WHOLE by one email fake, and the escape is kept', () => {
    escapeCases.forEach((c, i) => {
        const m = JSON.parse(escRun.entries[i].response.content.text).m;
        assert.ok(!m.includes(c.addr), `escape ${c.esc} (${c.where}), entry ${i}: the address survived`);
        assert.ok(m.startsWith(c.decoded), `escape ${c.esc} (${c.where}), entry ${i}: the escape was eaten`);
        const fake = m.slice(c.decoded.length, c.decoded.length + 'user-00000000@example.invalid'.length);
        assert.match(fake, EMAIL_FAKE, `escape ${c.esc} (${c.where}), entry ${i}: no whole fake after the escape`);
        const rest = m.slice(c.decoded.length + fake.length);
        assert.strictEqual(rest, c.where === 'lead' ? ' tail' : c.decoded, `escape ${c.esc} (${c.where}), entry ${i}`);
    });
});

test('A. the same escape with no address after it is left byte for byte', () => {
    const texts = ESCAPES.map(([esc]) => `{"m":"${esc}plain words${esc}",${PCT}}`);
    const r = scrub(texts.map((t, i) => entry(`https://a.test/plain/${i}`, { resText: t })));
    assert.strictEqual(r.status, 0, r.stderr);
    texts.forEach((t, i) => assert.strictEqual(r.entries[i].response.content.text, t, `escape ${ESCAPES[i][0]}`));
});

test('A. the shape patterns, as a unit: no email match begins inside an escape', () => {
    const { PATTERNS } = require(SANITIZE);
    const email = PATTERNS.find((p) => p.kind === 'email').re;
    for (const [esc] of ESCAPES) {
        const addr = address();
        const text = `"${esc}${addr}"`;
        const found = text.match(new RegExp(email.source, email.flags)) || [];
        assert.deepStrictEqual(found, [addr], `escape ${esc}: the match is not the address alone`);
    }
    // An address glued to text that is NOT an escape is matched as before.
    assert.deepStrictEqual('xab.c@d.test'.match(new RegExp(email.source, email.flags)), ['xab.c@d.test']);
    // A backslash that is itself escaped ends the escape: `\\\\n` is a
    // backslash, then the letter n, then the address -- all of it the address.
    assert.deepStrictEqual('"\\\\nab@d.test"'.match(new RegExp(email.source, email.flags)), ['nab@d.test']);
});

test('A. the escape guard stays linear over a long run of backslashes (review I1)', () => {
    // A lookbehind asked at every position inside a run of k backslashes scans
    // the run back each time: k^2. Measured by scaling, not by a wall-clock
    // bound alone: ten times the input must cost far less than a hundred times.
    const { PATTERNS } = require(SANITIZE);
    const email = PATTERNS.find((p) => p.kind === 'email').re;
    const time = (k) => {
        const text = `${'\\'.repeat(k)}a ${'\\\\'.repeat(k / 2)}${'ab'.repeat(k / 2)}`;
        const t0 = process.hrtime.bigint();
        text.match(new RegExp(email.source, email.flags));
        return Number(process.hrtime.bigint() - t0) / 1e6;
    };
    time(2e3); // warm the regex
    const small = Math.max(time(2e4), 1);
    const large = time(2e5);
    assert.ok(large < 2000, `200k backslashes took ${large.toFixed(0)} ms`);
    assert.ok(large / small < 40, `10x the input cost ${(large / small).toFixed(0)}x the time: not linear`);
});

// --- B. A typed-PII replacement never lands on a bare JSON number -------------
// `"44"` under a `countryCode` field enrols the digits as a `country`, which is
// field-only and replaced by text wherever it stands at a clean edge. Elsewhere
// in the capture the same digits are a JSON NUMBER on a line of a body that
// does not parse whole -- the shape the capture carried in JSON-LD, plus the
// adjacent ones. (The capture's value was ONE digit; since #203 a one-character
// field-only value is replaced at its own field only, so it no longer reaches
// these lines at all. Two digits keep the number guard exercised.)
const ENROL = entry('https://a.test/profile', { resText: '{"countryCode":"44","n":"x"}' });
const LINE = '{"@type":"BreadcrumbList","itemListElement":[{"position":44,"name":"Home"},'
    + '{"position":21,"name":"Trips"},{"position":1.5e1,"country":"44"}]}';
const SHAPES = {
    html: `<html><head>\n<script type="application/ld+json">\n${LINE}\n</script>\n</head><body>page 44</body></html>`,
    ndjson: `${LINE}\n{"position":44}\n{"cut":[44,`,
    prefixed: `for (;;);${LINE}`,
    prefixedLines: `for (;;);${LINE}\n{"position":44}`,
};
const lineRun = scrub([ENROL, ...Object.values(SHAPES).map((t, i) => entry(`https://a.test/lines/${i}`,
    { resText: t, mimeType: i === 0 ? 'text/html' : 'application/json' }))]);
const shapeText = (name) => lineRun.entries[1 + Object.keys(SHAPES).indexOf(name)].response.content.text;
const jsonOf = (name) => {
    const t = shapeText(name);
    if (name === 'html') return JSON.parse(t.split('\n')[2]);
    if (name === 'ndjson') return JSON.parse(t.split('\n')[0]);
    return JSON.parse(t.slice('for (;;);'.length).split('\n')[0]);
};

test('B. the line capture scrubs and writes', () => {
    assert.strictEqual(lineRun.status, 0, lineRun.stderr);
    assert.ok(lineRun.written);
    assert.match(JSON.parse(lineRun.entries[0].response.content.text).countryCode, /^ZZ$/,
        'the enrolling field is no longer replaced: B tests nothing');
});

test('B. every JSON line and prefixed body that parsed before still parses after', () => {
    for (const name of Object.keys(SHAPES)) {
        assert.doesNotThrow(() => jsonOf(name), `${name}: the JSON no longer parses`);
    }
    assert.ok(parses(shapeText('ndjson').split('\n')[1]), 'ndjson: the second line no longer parses');
    assert.ok(parses(shapeText('prefixedLines').split('\n')[1]), 'prefixedLines: the second line no longer parses');
});

test('B. a bare number carrying the value keeps its number, whatever its spelling', () => {
    for (const name of Object.keys(SHAPES)) {
        const items = jsonOf(name).itemListElement;
        assert.deepStrictEqual(items.map((x) => x.position), [44, 21, 15], `${name}: a number was rewritten`);
    }
});

test('B. a string carrying the value in the same line is still rewritten', () => {
    for (const name of Object.keys(SHAPES)) {
        assert.strictEqual(jsonOf(name).itemListElement[2].country, 'ZZ', `${name}: the string kept the value`);
    }
});

test('B. text outside the JSON regions keeps the replacement it always had', () => {
    assert.match(shapeText('html'), /<body>page ZZ<\/body>/, 'the HTML text around the JSON line');
    assert.strictEqual(shapeText('ndjson').split('\n')[2], '{"cut":[ZZ,', 'a line that never parsed is plain text');
});

test('B. a match dropped over a number leaves its neighbours in the same line replaced (review S3)', () => {
    // Unit-level, so each neighbour's position is exact: the string before the
    // number, the number, and the string after it, on one JSON line in HTML.
    const pii = require(path.join(__dirname, 'pii.js'));
    const policy = require(path.join(__dirname, 'har-policy.js')).loadDefaultPolicy();
    const replacements = [{ type: 'country', value: '44', replacement: 'ZZ' }];
    const text = '<p>\n{"a":"44","position":44,"b":"x 44 y"}\n</p> 44';
    const e = { request: { url: 'https://a.test/', headers: [], queryString: [], cookies: [] },
        response: { headers: [], cookies: [], content: { mimeType: 'text/html', text } } };
    pii.applyReplacementsToEntry(e, replacements, policy);
    assert.strictEqual(e.response.content.text, '<p>\n{"a":"ZZ","position":44,"b":"x ZZ y"}\n</p> ZZ');
});

if (process.exitCode) process.exit(process.exitCode);
console.log(`All scrub-json-escape-and-lines tests passed (${passed})`);
