#!/usr/bin/env node
// Behavior tests for issue #165 -- a redacted JSON string value lost its
// quotes, so the body stopped parsing.
//
// Zero-dep, runs with `node scrub-quoted-cookie.test.js`.
//
// THE DEFECT. RFC 6265 lets a cookie value travel DQUOTE-wrapped
// (`cookie-value = DQUOTE *cookie-octet DQUOTE`). The scrub recorded the value
// WITH its quotes as the run's original, and the substitution sweep then found
// that quoted original inside a JSON response body -- where the same bytes are
// a JSON string literal -- and replaced the delimiters along with the value:
// `"key":redacted-<hex>`. The body no longer parsed, and the leak gate passed
// it, because the gate asks about leaks and never about parsing.
//
// WHAT IS PINNED, as properties over generated values rather than one case:
//
//   1. THE COOKIE. A DQUOTE-wrapped value is redacted INSIDE its quotes, so
//      the cookie keeps its wire form (`"redacted-<hex>"`) in the Cookie
//      header, `request.cookies[]`, Set-Cookie and `response.cookies[]` alike,
//      all four carrying one fake. The recorded original is the INNER value,
//      so the sweep replaces it wherever it travels -- including the places a
//      quoted needle could never reach (a form body, a URL, the middle of a
//      longer string).
//   2. THE SWEEP. An original that begins or ends with `"` is never swept as
//      written: it is trimmed to its inner value, mapped to the same fake. A
//      percent-encoded quote decodes to exactly such an original.
//   3. PARSE PARITY. A JSON body that parsed before the scrub and does not
//      after it refuses the run -- no output, no table -- and the refusal
//      names places and counts, never a value.
//
// Adjacent shapes are seeded on purpose (SKILL.md, "Writing or changing a
// detector"): an unquoted cookie, a quoted one echoed in a form body and a
// URL, the value at the start and end of a longer string and as a JSON key, a
// lone leading or trailing quote, and an empty `""`.
//
// Every value here is synthetic, generated from a fixed seed.

'use strict';

const assert = require('assert');
const fs = require('fs');
const path = require('path');
const { spawnSync } = require('child_process');
const { makeTempRepo } = require(path.join(__dirname, 'har-test-repo.test-support.js'));
const policyModule = require(path.join(__dirname, 'har-policy.js'));
const survivors = require(path.join(__dirname, 'subs-survivors.js'));

const SANITIZE = path.join(__dirname, 'sanitize-har.js');
const VERIFY = path.join(__dirname, 'verify-scrub.js');
const SALT = 'scrub-quoted-cookie-salt';
const COOKIE_FAKE = /^redacted-[0-9a-f]{24}$/;

let passed = 0;
function test(name, fn) {
    try { fn(); passed++; console.log(`ok - ${name}`); } catch (e) {
        console.error(`not ok - ${name}\n${e.stack}`);
        process.exitCode = 1;
    }
}

// --- Generated values -------------------------------------------------------
// A fixed-seed PRNG, so a failure reproduces.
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
const rand = mulberry32(165);
const UPPER = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ';
const LOWER = 'abcdefghijklmnopqrstuvwxyz';
const DIGIT = '0123456789';
// Cookie-octet punctuation a real value carries (#165's measured shape has
// commas, a tilde and a dot), minus `%`, which would add a decoded spelling
// this property is not about, and `@`, which would make an email shape.
const PUNCT = '-._~!*\'(),';
const pick = (s) => s[Math.floor(rand() * s.length)];
const generated = new Set();
/** A token-ish inner value: upper, lower, digits and punctuation, no whitespace. */
function token(len) {
    for (;;) {
        const chars = [pick(UPPER), pick(LOWER), pick(PUNCT), pick(DIGIT)];
        while (chars.length < len) chars.push(pick(UPPER + LOWER + DIGIT + PUNCT));
        for (let i = chars.length - 1; i > 0; i--) {
            const j = Math.floor(rand() * (i + 1));
            [chars[i], chars[j]] = [chars[j], chars[i]];
        }
        const v = chars.join('');
        // Nothing a SHAPE pattern or a PII detector could claim first, so the
        // only control that knows the value is the cookie it arrived in.
        if (/[0-9a-fA-F]{20}|\d{5}|eyJ/.test(v) || generated.has(v)) continue;
        // The ends are letters, so a quote is the only thing at a boundary.
        if (!/^[A-Za-z].*[A-Za-z]$/.test(v)) continue;
        generated.add(v);
        return v;
    }
}
const len = () => 16 + Math.floor(rand() * 25);

// --- Fixture HAR -------------------------------------------------------------
function entry(url, { method = 'GET', reqHeaders = [], reqCookies = [], resHeaders = [], resCookies = [],
    queryString = [], postData, resText = '{}', encoding } = {}) {
    return {
        startedDateTime: '2026-01-01T00:00:00.000Z', time: 1,
        request: { method, url, httpVersion: 'HTTP/1.1', headers: reqHeaders, queryString, cookies: reqCookies,
            headersSize: -1, bodySize: postData ? postData.text.length : 0, ...(postData ? { postData } : {}) },
        response: { status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: resHeaders, cookies: resCookies,
            content: { size: resText.length, mimeType: 'application/json', text: resText,
                ...(encoding ? { encoding } : {}) },
            redirectURL: '', headersSize: -1, bodySize: -1 },
        cache: {}, timings: { send: 0, wait: 1, receive: 0 },
    };
}

function scrub(entries, { literals = {} } = {}) {
    const tmp = makeTempRepo('scrub-quoted-cookie-');
    const dir = path.join(tmp, '.har-captures', 'c');
    fs.mkdirSync(dir, { recursive: true });
    const profile = path.join(tmp, '.har-profile.json');
    fs.writeFileSync(profile, JSON.stringify({ salt: SALT, literals }));
    const raw = path.join(dir, 'raw.har');
    fs.writeFileSync(raw, JSON.stringify({ log: { version: '1.2', creator: { name: 't', version: '1' }, entries } }));
    const out = path.join(dir, 'scrubbed.har');
    const subs = path.join(dir, 'subs.json');
    const piiSubs = path.join(dir, 'pii-subs.json');
    const r = spawnSync(process.execPath, [SANITIZE, '--in', raw, '--out', out, '--subs', subs,
        '--pii-subs', piiSubs, '--profile', profile, '--fixed-time', '2026-01-01T00:00:00.000Z'], { encoding: 'utf8' });
    const result = {
        status: r.status, stdout: r.stdout, stderr: r.stderr,
        written: fs.existsSync(out), tableWritten: fs.existsSync(subs),
        partials: fs.readdirSync(dir).filter((f) => f.includes('.partial-')),
    };
    if (result.written) {
        result.text = fs.readFileSync(out, 'utf8');
        result.entries = JSON.parse(result.text).log.entries;
        const v = spawnSync(process.execPath, [VERIFY, '--in', out, '--profile', profile], { encoding: 'utf8' });
        result.verify = { status: v.status, stdout: v.stdout, stderr: v.stderr };
    }
    fs.rmSync(tmp, { recursive: true, force: true });
    return result;
}

const header = (e, side, name) => e[side].headers.find((h) => h.name.toLowerCase() === name).value;
const unquote = (v) => (/^".*"$/.test(v) ? v.slice(1, -1) : v);

// --- 0. THE ISOLATION --------------------------------------------------------
// GUARD, not a falsifier: everything below claims the COOKIE control and the
// SWEEP did the work. That is only observable while no name the policy knows
// sits on the echo, and while the secret-name case really is a secret name.
const policy = policyModule.loadDefaultPolicy();
const secretNames = new Set(policy.secretFields.concat(policy.secretHeaders).map((n) => n.toLowerCase()));
for (const n of ['prefs_state', 'pv', 'sv', 'ck', 'uq', 'lq', 'tq', 'pe', 'jc', 'other', 'more', 'n', 'p', 'k']) {
    assert.ok(!secretNames.has(n), `0.a: '${n}' became a secret name; the sweep would be untested`);
}
assert.ok(secretNames.has('datr'), '0.b: datr is no longer a secret name; section 7 tests nothing');

// --- The property capture ----------------------------------------------------
// One capture, one scrub, many generated cases: each case is its own entry, so
// a failure names the shape and the position.
const POSITIONS = {
    whole: (v) => ({ text: `{"prefs_state":"${v}","n":1}`, read: (j) => j.prefs_state, fake: (f) => f }),
    start: (v) => ({ text: `{"prefs_state":"${v}/tail","n":1}`, read: (j) => j.prefs_state, fake: (f) => `${f}/tail` }),
    end: (v) => ({ text: `{"prefs_state":"head:${v}","n":1}`, read: (j) => j.prefs_state, fake: (f) => `head:${f}` }),
    key: (v) => ({ text: `{"${v}":1,"n":2}`, read: (j) => Object.keys(j)[0], fake: (f) => f }),
    array: (v) => ({ text: `["${v}",1,{"n":"${v}"}]`, read: (j) => j[0], fake: (f) => f }),
};
const PER_POSITION = 6;

const cases = [];
let n = 0;
for (const [position, shape] of Object.entries(POSITIONS)) {
    for (let i = 0; i < PER_POSITION; i++) {
        const inner = token(len());
        const name = `ck${n++}`;
        const body = shape(inner);
        cases.push({ kind: 'quoted', position, inner, name, body, index: cases.length,
            entry: entry(`https://a.test/quoted/${position}/${i}`, {
                reqHeaders: [{ name: 'Cookie', value: `other=1; ${name}="${inner}"; more=2` }],
                reqCookies: [{ name: 'other', value: '1' }, { name, value: `"${inner}"` }, { name: 'more', value: '2' }],
                resHeaders: [{ name: 'Set-Cookie', value: `${name}="${inner}"; Path=/; Domain=a.test` }],
                resCookies: [{ name, value: `"${inner}"`, path: '/', domain: 'a.test' }],
                resText: body.text,
            }) });
    }
}
// The unquoted spelling, echoed the same way: the control.
for (let i = 0; i < 4; i++) {
    const inner = token(len());
    const name = `uq${i}`;
    const body = POSITIONS.whole(inner);
    cases.push({ kind: 'unquoted', inner, name, body, index: cases.length,
        entry: entry(`https://a.test/unquoted/${i}`, {
            reqHeaders: [{ name: 'Cookie', value: `${name}=${inner}` }],
            reqCookies: [{ name, value: inner }], resText: body.text,
        }) });
}
// A quoted cookie echoed in a FORM BODY and a URL QUERY, where no JSON quote
// stands beside it. A needle that carried the quotes could never match here.
for (let i = 0; i < 4; i++) {
    const inner = token(len());
    const name = `ck${n++}`;
    cases.push({ kind: 'form-url', inner, name, index: cases.length,
        entry: entry(`https://a.test/collect?pv=${inner}&x=1`, {
            method: 'POST',
            reqHeaders: [{ name: 'Cookie', value: `${name}="${inner}"` }],
            reqCookies: [{ name, value: `"${inner}"` }],
            queryString: [{ name: 'pv', value: inner }, { name: 'x', value: '1' }],
            postData: { mimeType: 'application/x-www-form-urlencoded', text: `sv=${inner}&k=v`,
                params: [{ name: 'sv', value: inner }, { name: 'k', value: 'v' }] },
        }) });
}
// A LONE quote, leading or trailing: not the RFC's quoted form, so the value
// is opaque at its own site -- but it must still never be swept with its
// quote, or the needle eats the JSON delimiter beside the echo.
for (let i = 0; i < 4; i++) {
    const inner = token(len());
    const leading = i % 2 === 0;
    const name = `${leading ? 'lq' : 'tq'}${i}`;
    const wire = leading ? `"${inner}` : `${inner}"`;
    const body = POSITIONS.whole(inner);
    cases.push({ kind: 'lone-quote', inner, name, wire, body, index: cases.length,
        entry: entry(`https://a.test/lone/${i}`, {
            reqHeaders: [{ name: 'Cookie', value: `${name}=${wire}` }],
            reqCookies: [{ name, value: wire }], resText: body.text,
        }) });
}
// A PERCENT-ENCODED quote: its decoded spelling is a quoted original, which
// reaches the sweep without passing the cookie's own grammar at all.
for (let i = 0; i < 4; i++) {
    const inner = token(len());
    const name = `pe${i}`;
    const wire = `%22${inner}%22`;
    const body = POSITIONS.whole(inner);
    cases.push({ kind: 'pct-quote', inner, name, wire, body, index: cases.length,
        entry: entry(`https://a.test/pct/${i}`, {
            reqHeaders: [{ name: 'Cookie', value: `${name}=${wire}` }],
            reqCookies: [{ name, value: wire }], resText: body.text,
        }) });
}
// A quoted value under a SECRET name: the gate must read the quoted fake as a
// redaction, or the floor blunts the scrubber's own sentinel.
const secretInner = token(len());
cases.push({ kind: 'secret-quoted', inner: secretInner, name: 'datr', body: POSITIONS.whole(secretInner),
    index: cases.length,
    entry: entry('https://a.test/secret', {
        reqHeaders: [{ name: 'Cookie', value: `datr="${secretInner}"` }],
        reqCookies: [{ name: 'datr', value: `"${secretInner}"` }],
        resHeaders: [{ name: 'Set-Cookie', value: `datr="${secretInner}"; Path=/; HttpOnly` }],
        resCookies: [{ name: 'datr', value: `"${secretInner}"`, path: '/' }],
        resText: POSITIONS.whole(secretInner).text,
    }) });
// An EMPTY quoted value carries nothing to redact, under any name.
cases.push({ kind: 'empty-quoted', index: cases.length,
    entry: entry('https://a.test/empty', {
        reqHeaders: [{ name: 'Cookie', value: 'datr=""; ck_e=""' }],
        reqCookies: [{ name: 'datr', value: '""' }, { name: 'ck_e', value: '""' }],
    }) });
// A body that never parsed (cut short) is not held to parsing, whatever the
// sweep does to it -- the guard asks about bodies the SCRUB broke.
const truncInner = token(len());
cases.push({ kind: 'truncated', inner: truncInner, index: cases.length,
    entry: entry('https://a.test/truncated', {
        reqHeaders: [{ name: 'Cookie', value: `jc="${truncInner}"` }],
        reqCookies: [{ name: 'jc', value: `"${truncInner}"` }],
        resText: `{"prefs_state":"${truncInner}","n":[1,2`,
    }) });

const run = scrub(cases.map((c) => c.entry));
const out = (c) => {
    assert.ok(run.written, `the scrub wrote no output (exit ${run.status}), so entry ${c.index} cannot be read`);
    return run.entries[c.index];
};

test('the property capture scrubs, writes, and passes the leak gate', () => {
    assert.strictEqual(run.status, 0, run.stderr);
    assert.ok(run.written);
    assert.strictEqual(run.verify.status, 0, `verify-scrub: ${run.verify.stdout}${run.verify.stderr}`);
    assert.doesNotMatch(run.stdout, /blunted:/, 'the floor blunted something the scrub should have cleaned');
});

test('every JSON body that parsed before the scrub still parses after it', () => {
    for (const c of cases) {
        const was = c.entry.response.content.text;
        let parsedBefore = true;
        try { JSON.parse(was); } catch { parsedBefore = false; }
        if (!parsedBefore) continue;
        const now = out(c).response.content.text;
        assert.doesNotThrow(() => JSON.parse(now),
            `${c.kind}${c.position ? `/${c.position}` : ''} entry ${c.index}: the body no longer parses`);
    }
});

test('no generated value survives anywhere in the output', () => {
    assert.ok(run.written, `the scrub wrote no output (exit ${run.status})`);
    for (const c of cases) {
        if (!c.inner) continue;
        assert.ok(!run.text.includes(c.inner),
            `${c.kind}${c.position ? `/${c.position}` : ''} entry ${c.index}: the value survived the scrub`);
    }
});

test('1. a DQUOTE-wrapped cookie keeps its quotes, with one fake at all four sites', () => {
    for (const c of cases.filter((x) => x.kind === 'quoted')) {
        const e = out(c);
        const arrayValue = e.request.cookies.find((k) => k.name === c.name).value;
        assert.match(arrayValue, /^".*"$/, `entry ${c.index}: request.cookies[] lost the quotes`);
        const fake = unquote(arrayValue);
        assert.match(fake, COOKIE_FAKE, `entry ${c.index}: request.cookies[] holds no cookie fake`);
        assert.strictEqual(header(e, 'request', 'cookie'), `other=1; ${c.name}="${fake}"; more=2`,
            `entry ${c.index}: the Cookie header disagrees with cookies[]`);
        assert.strictEqual(header(e, 'response', 'set-cookie'), `${c.name}="${fake}"; Path=/; Domain=a.test`,
            `entry ${c.index}: Set-Cookie disagrees, or lost an attribute`);
        assert.strictEqual(e.response.cookies[0].value, `"${fake}"`, `entry ${c.index}: response.cookies[] disagrees`);
        assert.strictEqual(e.request.cookies[0].value, '1', 'an unrelated short cookie is untouched');
    }
});

test('1. the echo is replaced INSIDE its JSON string, by the cookie\'s own fake', () => {
    for (const c of cases.filter((x) => x.kind === 'quoted')) {
        const e = out(c);
        const fake = unquote(e.request.cookies.find((k) => k.name === c.name).value);
        const j = JSON.parse(e.response.content.text);
        assert.strictEqual(c.body.read(j), c.body.fake(fake), `${c.position} entry ${c.index}`);
    }
});

test('1. the unquoted spelling is unchanged: a bare fake at the cookie, the same fake in the body', () => {
    for (const c of cases.filter((x) => x.kind === 'unquoted')) {
        const e = out(c);
        const fake = e.request.cookies[0].value;
        assert.match(fake, COOKIE_FAKE);
        assert.strictEqual(header(e, 'request', 'cookie'), `${c.name}=${fake}`);
        assert.strictEqual(JSON.parse(e.response.content.text).prefs_state, fake);
    }
});

test('1. a quoted cookie echoed in a form body and a URL is replaced there too', () => {
    for (const c of cases.filter((x) => x.kind === 'form-url')) {
        const e = out(c);
        const fake = unquote(e.request.cookies[0].value);
        assert.match(fake, COOKIE_FAKE);
        assert.strictEqual(e.request.url, `https://a.test/collect?pv=${fake}&x=1`);
        assert.doesNotThrow(() => new URL(e.request.url));
        assert.strictEqual(e.request.queryString[0].value, fake);
        assert.strictEqual(e.request.postData.text, `sv=${fake}&k=v`);
        assert.strictEqual(e.request.postData.params[0].value, fake);
    }
});

test('2. a lone quote is opaque at the cookie, and never swept with the value', () => {
    for (const c of cases.filter((x) => x.kind === 'lone-quote')) {
        const e = out(c);
        const fake = e.request.cookies[0].value;
        assert.match(fake, COOKIE_FAKE, `entry ${c.index}: a lone quote is not the quoted form; the value is replaced whole`);
        assert.strictEqual(header(e, 'request', 'cookie'), `${c.name}=${fake}`);
        assert.strictEqual(JSON.parse(e.response.content.text).prefs_state, fake, `entry ${c.index}`);
    }
});

test('2. a percent-encoded quote decodes to a quoted original, which is swept without its quotes', () => {
    for (const c of cases.filter((x) => x.kind === 'pct-quote')) {
        const e = out(c);
        const fake = e.request.cookies[0].value;
        assert.match(fake, COOKIE_FAKE);
        assert.strictEqual(JSON.parse(e.response.content.text).prefs_state, fake, `entry ${c.index}`);
    }
});

test('a quoted fake under a secret name reads as a redaction, so nothing is blunted', () => {
    const c = cases.find((x) => x.kind === 'secret-quoted');
    const e = out(c);
    const fake = unquote(e.request.cookies[0].value);
    assert.match(fake, COOKIE_FAKE, 'the floor replaced the quoted fake with a blunt sentinel');
    assert.strictEqual(e.request.cookies[0].value, `"${fake}"`);
    assert.strictEqual(e.response.cookies[0].value, `"${fake}"`);
    assert.strictEqual(header(e, 'request', 'cookie'), `datr="${fake}"`);
    assert.strictEqual(header(e, 'response', 'set-cookie'), `datr="${fake}"; Path=/; HttpOnly`);
});

test('an empty quoted value is left as it is, under a secret name too', () => {
    const e = out(cases.find((x) => x.kind === 'empty-quoted'));
    assert.strictEqual(header(e, 'request', 'cookie'), 'datr=""; ck_e=""');
    assert.deepStrictEqual(e.request.cookies.map((k) => k.value), ['""', '""']);
});

// --- 2. The sweep, as a unit ---------------------------------------------------
test('2. an original that begins or ends with a quote is swept as its inner value, with the same fake', () => {
    for (let i = 0; i < 20; i++) {
        const inner = token(len());
        const fake = `redacted-${String(i).padStart(24, '0')}`;
        for (const wire of [`"${inner}"`, `"${inner}`, `${inner}"`, `""${inner}""`]) {
            const [e, ...rest] = survivors.sweepableEntries([{ key: `cookie:x:${wire}`, kind: 'cookie', name: 'x',
                original: wire, replacement: fake }]);
            assert.strictEqual(rest.length, 0);
            assert.strictEqual(e.original, inner, 'the needle still carries a quote');
            assert.strictEqual(e.replacement, fake, 'the trimmed needle maps to a different fake');
            const json = `{"a":"${inner}","b":["${inner}"],"${inner}":"x${inner}y"}`;
            const swept = survivors.replaceAll(json, survivors.compileMatcher([e]));
            assert.deepStrictEqual(JSON.parse(swept), { a: fake, b: [fake], [fake]: `x${fake}y` });
        }
    }
});

test('2. the floor applies to the trimmed needle, and the guard holds exactly what the sweep does', () => {
    const short = 'Ab3.Cd4~Ef5,Gh6'; // 15: a quoted wire value of 17 that is too short to sweep
    const fake = 'redacted-000000000000000000000001';
    const entries = [{ key: 'cookie:x:q', kind: 'cookie', name: 'x', original: `"${short}"`, replacement: fake },
        { key: 'cookie:y:e', kind: 'cookie', name: 'y', original: '""', replacement: fake }];
    assert.deepStrictEqual(survivors.sweepableEntries(entries), []);
    // The guard: a trimmed original surviving where no quote stands beside it
    // is still a survivor -- the sweep and the check never disagree.
    const inner = token(20);
    const har = { log: { entries: [{ request: { url: `https://a.test/?v=${inner}` } }] } };
    const found = survivors.findSurvivors(har, [{ key: 'cookie:z:q', kind: 'cookie', name: 'z',
        original: `"${inner}"`, replacement: fake }]);
    assert.deepStrictEqual(found.map((f) => [f.entryIndex, f.keyPath, f.length, f.count]),
        [[0, 'request.url', inner.length, 1]]);
});

// --- 3. Parse parity, the post-condition ----------------------------------------
// The residual shape this issue does NOT close: a cookie whose value is itself
// a JSON document, echoed as an OBJECT in a JSON body. Its original carries
// quotes in the middle, so the sweep still replaces structure -- and the guard
// is what stops that shipping. If a later change makes this shape safe, pick
// another way to break a body; the guard is what is under test.
test('3. a JSON body the scrub broke refuses the run: no output, no table, places and counts only', () => {
    const inner = token(24);
    const cookie = `{"k":"${inner}"}`;
    const r = scrub([
        entry('https://a.test/fine', { resText: '{"ok":true}' }),
        entry('https://a.test/prefs', {
            reqHeaders: [{ name: 'Cookie', value: `p=${cookie}` }],
            reqCookies: [{ name: 'p', value: cookie }],
            resText: `{"prefs":${cookie},"n":1}`,
        }),
    ]);
    assert.strictEqual(r.status, 6, `expected the parse-parity refusal (6), got ${r.status}\n${r.stderr}`);
    assert.ok(!r.written, 'a refused run wrote its output');
    assert.ok(!r.tableWritten, 'a refused run wrote its substitution table');
    assert.deepStrictEqual(r.partials, [], 'a refused run left its partial file behind');
    assert.match(r.stderr, /entry 1 response:body/);
    assert.match(r.stderr, /1 JSON body piece/);
    for (const leaked of [inner, cookie, 'redacted-']) {
        assert.ok(!r.stderr.includes(leaked) && !r.stdout.includes(leaked), 'the refusal quoted a value');
    }
});

test('3. a body the LITERAL pass broke is refused too -- the check reads the bytes written', () => {
    // A contrived literal, chosen because it spans a JSON delimiter: the only
    // point is that the literal pass runs over the serialized text AFTER the
    // entry object was checked, and the guard must still see what it did.
    const inner = token(20);
    const r = scrub([entry('https://a.test/lit', { resText: `{"a":"${inner}","n":1}` })],
        { literals: { [`${inner}","n`]: '<OperatorLiteral>' } });
    assert.strictEqual(r.status, 6, `expected the parse-parity refusal (6), got ${r.status}\n${r.stderr}`);
    assert.ok(!r.written);
    assert.match(r.stderr, /entry 0 response:body/);
    assert.ok(!r.stderr.includes(inner));
});

test('3. a literal pass that leaves the entry\'s own HAR text unreadable is refused, quoting nothing', () => {
    // A literal ending in a backslash matches the first half of a `\"` escape
    // in the serialized text, so the entry itself stops being JSON. Parsing it
    // back must not surface `JSON.parse`'s message, which quotes the text.
    const inner = token(20);
    const r = scrub([entry('https://a.test/lit2', {
        method: 'POST',
        postData: { mimeType: 'application/json', text: '{"ok":1}' },
        resText: `${inner}"tail`,
    })], { literals: { [`${inner}\\`]: '<OperatorLiteral>' } });
    assert.strictEqual(r.status, 6, `expected the parse-parity refusal (6), got ${r.status}\n${r.stderr}`);
    assert.ok(!r.written);
    assert.match(r.stderr, /entry 0 entry \(its written HAR text\)/);
    assert.ok(!r.stderr.includes(inner) && !r.stderr.includes('tail'), 'the refusal quoted the text');
});

test('3. a base64-encoded JSON body the scrub broke is refused -- the guard decodes it', () => {
    // The sweep reads base64 text as text, so a cookie whose value happens to
    // be a run of that text rewrites it, and the DECODED body stops parsing.
    // Undecoded, the body is not even JSON-looking, which is how a check that
    // skipped base64 would pass it.
    const resText = Buffer.from(`{"prefs_state":"${token(30)}","n":1}`).toString('base64');
    const run4 = resText.slice(8, 32);
    assert.ok(!/\s/.test(run4) && run4.length === 24);
    const r = scrub([
        entry('https://a.test/b64', {
            reqHeaders: [{ name: 'Cookie', value: `p=${run4}` }],
            reqCookies: [{ name: 'p', value: run4 }],
            resText, encoding: 'base64',
        }),
    ]);
    assert.strictEqual(r.status, 6, `expected the parse-parity refusal (6), got ${r.status}\n${r.stderr}`);
    assert.match(r.stderr, /entry 0 response:body/);
});

if (process.exitCode) process.exit(process.exitCode);
console.log(`All scrub-quoted-cookie tests passed (${passed})`);
