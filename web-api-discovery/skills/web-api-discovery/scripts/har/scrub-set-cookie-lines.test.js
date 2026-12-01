#!/usr/bin/env node
// Behavior tests for issue #178 -- only the first cookie of a joined
// Set-Cookie header was scrubbed.
//
// Zero-dep, runs with `node scrub-set-cookie-lines.test.js`.
//
// THE DEFECT. A HAR keeps several Set-Cookie headers of one response as ONE
// header whose value joins them with a newline (some producers join with
// `, `). The scrub read that value as a single cookie: it scrubbed the pair
// before the first `;` and treated everything after it as attributes, so the
// second and later cookies kept their live values. They were replaced only
// when `response.cookies[]` also carried them, because the sweep then knew the
// value. The gate never read cookie pairs out of a header at all, so it passed.
//
// WHAT IS PINNED, as a property over generated values:
//
//   1. THE SCRUB. Every cookie of a joined Set-Cookie header is replaced at the
//      header, joined by `\n`, `\r\n` or `, `, quoted or not, whether or not
//      `cookies[]` carries it. No generated value survives anywhere in the
//      output, and the attributes and separators are byte-identical.
//   2. THE GATE. verify-scrub fails when a value under a secret cookie name
//      survives in any Set-Cookie line, or in any pair of a Cookie header, and
//      never prints the value.
//
// Adjacent shapes are seeded on purpose (SKILL.md, "Writing or changing a
// detector"): an `Expires` date, whose comma is NOT a join; a comma inside a
// cookie value with no space after it, which is NOT a join either; a single
// cookie with attributes (today's case); and a short value under a secret
// name, which only the name decides.
//
// Every value here is synthetic, generated from a fixed seed.

'use strict';

const assert = require('assert');
const fs = require('fs');
const path = require('path');
const { spawnSync } = require('child_process');
const { makeTempRepo } = require(path.join(__dirname, 'har-test-repo.test-support.js'));
const policyModule = require(path.join(__dirname, 'har-policy.js'));

const SANITIZE = path.join(__dirname, 'sanitize-har.js');
const VERIFY = path.join(__dirname, 'verify-scrub.js');
const SALT = 'scrub-set-cookie-lines-salt';
const FAKE = /^redacted-[0-9a-f]{24}$/;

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
const rand = mulberry32(178);
const ALPHA = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz';
const OCTET = `${ALPHA}0123456789-._~!*'()`;
const pick = (s) => s[Math.floor(rand() * s.length)];
const generated = new Set();
/** A token-ish cookie value: letters at both ends, nothing a shape pattern claims. */
function token(len) {
    for (;;) {
        let v = pick(ALPHA);
        while (v.length < len - 1) v += pick(OCTET);
        v += pick(ALPHA);
        if (/[0-9a-fA-F]{20}|\d{5}|eyJ/.test(v) || generated.has(v)) continue;
        generated.add(v);
        return v;
    }
}
const len = () => 16 + Math.floor(rand() * 25);

// --- Isolation guard ---------------------------------------------------------
const policy = policyModule.loadDefaultPolicy();
const secretNames = new Set(policy.secretFields.concat(policy.secretHeaders).map((n) => n.toLowerCase()));
assert.ok(secretNames.has('datr'), '0.a: datr is no longer a secret name; the short-value cases test nothing');
for (const n of ['pref', 'sc0', 'sc1', 'sc2', 'theme']) {
    assert.ok(!secretNames.has(n), `0.b: '${n}' became a secret name; the length decision is untested`);
}

// --- Fixture HAR -------------------------------------------------------------
function entry(url, { reqHeaders = [], reqCookies = [], resHeaders = [], resCookies = [] } = {}) {
    return {
        startedDateTime: '2026-01-01T00:00:00.000Z', time: 1,
        request: { method: 'GET', url, httpVersion: 'HTTP/1.1', headers: reqHeaders, queryString: [],
            cookies: reqCookies, headersSize: -1, bodySize: 0 },
        response: { status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: resHeaders,
            cookies: resCookies, content: { size: 2, mimeType: 'application/json', text: '{}' },
            redirectURL: '', headersSize: -1, bodySize: -1 },
        cache: {}, timings: { send: 0, wait: 1, receive: 0 },
    };
}
const har = (entries) => JSON.stringify({ log: { version: '1.2', creator: { name: 't', version: '1' }, entries } });

function inRepo(prefix, fn) {
    const tmp = makeTempRepo(prefix);
    try {
        const dir = path.join(tmp, '.har-captures', 'c');
        fs.mkdirSync(dir, { recursive: true });
        const profile = path.join(tmp, '.har-profile.json');
        fs.writeFileSync(profile, JSON.stringify({ salt: SALT, literals: {} }));
        return fn(dir, profile);
    } finally {
        fs.rmSync(tmp, { recursive: true, force: true });
    }
}

function verify(file, profile) {
    const v = spawnSync(process.execPath, [VERIFY, '--in', file, '--profile', profile], { encoding: 'utf8' });
    return { status: v.status, output: `${v.stdout}\n${v.stderr}` };
}

function scrub(entries) {
    return inRepo('scrub-set-cookie-lines-', (dir, profile) => {
        const raw = path.join(dir, 'raw.har');
        fs.writeFileSync(raw, har(entries));
        const out = path.join(dir, 'scrubbed.har');
        const r = spawnSync(process.execPath, [SANITIZE, '--in', raw, '--out', out,
            '--subs', path.join(dir, 'subs.json'), '--pii-subs', path.join(dir, 'pii-subs.json'),
            '--profile', profile, '--fixed-time', '2026-01-01T00:00:00.000Z'], { encoding: 'utf8' });
        assert.strictEqual(r.status, 0, `scrub failed:\n${r.stderr}`);
        const text = fs.readFileSync(out, 'utf8');
        return { text, entries: JSON.parse(text).log.entries, verify: verify(out, profile) };
    });
}

const setCookieOf = (e) => e.response.headers.find((h) => h.name.toLowerCase() === 'set-cookie').value;

// --- The property capture ----------------------------------------------------
// Each case: a Set-Cookie header of 1-3 cookies joined by one separator, each
// cookie quoted or not, with attributes or not. Only the FIRST cookie is in
// `response.cookies[]`, which is exactly the shape that leaked.
const SEPARATORS = ['\n', '\r\n', ', '];
const ATTRIBUTES = ['', '; Path=/', '; Path=/; Domain=a.test; HttpOnly',
    '; Expires=Wed, 21 Oct 2037 07:28:00 GMT; Path=/', '; Max-Age=3600; SameSite=Lax'];

const cases = [];
let n = 0;
for (const sep of SEPARATORS) {
    for (const count of [1, 2, 3]) {
        for (let rep = 0; rep < 4; rep++) {
            const cookies = [];
            for (let i = 0; i < count; i++) {
                // Every third cookie is a SHORT value under a secret name, which only
                // the name decides; the rest are long values under plain names.
                const secret = (n + i) % 3 === 2;
                const name = secret ? 'datr' : `sc${i}`;
                const inner = secret ? token(10) : token(len());
                const quoted = rand() < 0.5;
                const attrs = ATTRIBUTES[Math.floor(rand() * ATTRIBUTES.length)];
                cookies.push({ name, inner, quoted, attrs });
            }
            const wire = cookies.map((c) => `${c.name}=${c.quoted ? `"${c.inner}"` : c.inner}${c.attrs}`).join(sep);
            const first = cookies[0];
            cases.push({ sep, count, cookies, wire, index: cases.length,
                entry: entry(`https://a.test/set/${n++}`, {
                    resHeaders: [{ name: 'Set-Cookie', value: wire }],
                    resCookies: [{ name: first.name, value: first.quoted ? `"${first.inner}"` : first.inner }],
                }) });
        }
    }
}
// ADJACENT: a comma inside a value with no space after it is one cookie, and
// so is a value of a plain cookie that is too short to be a token.
const commaInner = `${token(12)},${token(12)}`;
const commaCase = { wire: `pref=${commaInner}; Path=/`, index: cases.length };
commaCase.entry = entry('https://a.test/comma', { resHeaders: [{ name: 'Set-Cookie', value: commaCase.wire }] });
cases.push(commaCase);
const shortCase = { wire: 'theme=dark; Path=/\ntheme=light', index: cases.length };
shortCase.entry = entry('https://a.test/short', { resHeaders: [{ name: 'Set-Cookie', value: shortCase.wire }] });
cases.push(shortCase);

const result = scrub(cases.map((c) => c.entry));

test('1. every cookie of a joined Set-Cookie header is replaced at the header', () => {
    for (const c of cases) {
        if (!c.cookies) continue;
        const written = setCookieOf(result.entries[c.index]);
        // Cut at each KNOWN join -- separator then the next cookie's name --
        // rather than at every separator: an `Expires` date holds `, ` too.
        const pieces = [];
        let rest = written;
        for (let i = 1; i < c.count; i++) {
            const at = rest.indexOf(`${c.sep}${c.cookies[i].name}=`);
            assert.ok(at >= 0, `case ${c.index} (${JSON.stringify(c.sep)} x${c.count}): join ${i} is gone`);
            pieces.push(rest.slice(0, at));
            rest = rest.slice(at + c.sep.length);
        }
        pieces.push(rest);
        c.cookies.forEach((cookie, i) => {
            const semi = pieces[i].indexOf(';');
            const pair = semi < 0 ? pieces[i] : pieces[i].slice(0, semi);
            const attrs = semi < 0 ? '' : pieces[i].slice(semi);
            assert.strictEqual(attrs, cookie.attrs, `case ${c.index} cookie ${i}: attributes changed`);
            const eq = pair.indexOf('=');
            assert.strictEqual(pair.slice(0, eq), cookie.name, `case ${c.index} cookie ${i}: name changed`);
            let value = pair.slice(eq + 1);
            if (cookie.quoted) {
                assert.ok(/^".*"$/.test(value), `case ${c.index} cookie ${i}: lost its quotes`);
                value = value.slice(1, -1);
            }
            assert.ok(FAKE.test(value), `case ${c.index} cookie ${i} of ${c.count} (${JSON.stringify(c.sep)}) `
                + 'was not replaced at the header');
        });
    }
});

test('1. no generated cookie value survives anywhere in the output', () => {
    for (const c of cases) {
        if (!c.cookies) continue;
        c.cookies.forEach((cookie, i) => {
            assert.ok(!result.text.includes(cookie.inner),
                `case ${c.index} cookie ${i} (${JSON.stringify(c.sep)} x${c.count}) survives in the output`);
        });
    }
});

test('1. adjacent: a comma with no space after it does not split a cookie', () => {
    const written = setCookieOf(result.entries[commaCase.index]);
    assert.ok(/^pref=redacted-[0-9a-f]{24}; Path=\/$/.test(written),
        `the comma-bearing value was not replaced as ONE cookie: ${written.replace(/=[^;]*/, '=<value>')}`);
});

test('1. adjacent: short values under plain names are left alone on every line', () => {
    assert.strictEqual(setCookieOf(result.entries[shortCase.index]), shortCase.wire);
});

test('2. the scrubbed output passes the gate', () => {
    assert.strictEqual(result.verify.status, 0, `verify-scrub failed on clean output:\n${result.verify.output}`);
});

// --- 2. The gate -------------------------------------------------------------
// A hand-made "scrubbed" file with ONE survivor under a secret cookie name, in
// a header and nowhere else: not in `cookies[]`, not in any table. The control
// file differs only in that value being a fake.
function gate(headers) {
    return inRepo('verify-set-cookie-lines-', (dir, profile) => {
        const file = path.join(dir, 'scrubbed.har');
        fs.writeFileSync(file, har([entry('https://a.test/gate', headers)]));
        return verify(file, profile);
    });
}

const fake = 'redacted-0123456789abcdef01234567';
const GATE_SHAPES = {
    'second Set-Cookie line (\\n)': (v) => ({ resHeaders: [{ name: 'Set-Cookie', value: `pref=${fake}; Path=/\ndatr=${v}; Path=/` }] }),
    'third Set-Cookie line (, )': (v) => ({ resHeaders: [{ name: 'Set-Cookie',
        value: `a=${fake}; Expires=Wed, 21 Oct 2037 07:28:00 GMT, b=${fake}, datr="${v}"; HttpOnly` }] }),
    'a single Set-Cookie': (v) => ({ resHeaders: [{ name: 'set-cookie', value: `datr=${v}; Path=/` }] }),
    'a Cookie header pair': (v) => ({ reqHeaders: [{ name: 'Cookie', value: `pref=1; datr=${v}; theme=dark` }] }),
};

for (const [shape, make] of Object.entries(GATE_SHAPES)) {
    test(`2. the gate fails on a secret cookie surviving in ${shape}, without printing it`, () => {
        const live = token(14);
        const r = gate(make(live));
        assert.notStrictEqual(r.status, 0, `verify-scrub passed with a live datr in ${shape}`);
        assert.ok(r.output.includes('datr'), `the failure does not name the cookie:\n${r.output}`);
        assert.ok(!r.output.includes(live), 'the failure printed the live value');
        const control = gate(make(fake));
        assert.strictEqual(control.status, 0, `verify-scrub failed on the redacted control:\n${control.output}`);
    });
}

console.log(`\n${passed} passed`);
