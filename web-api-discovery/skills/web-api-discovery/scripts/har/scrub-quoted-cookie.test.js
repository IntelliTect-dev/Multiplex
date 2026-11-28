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

function scrub(entries, { literals = {}, projectPolicy } = {}) {
    const tmp = makeTempRepo('scrub-quoted-cookie-');
    const dir = path.join(tmp, '.har-captures', 'c');
    fs.mkdirSync(dir, { recursive: true });
    const profile = path.join(tmp, '.har-profile.json');
    fs.writeFileSync(profile, JSON.stringify({ salt: SALT, literals }));
    if (projectPolicy) {
        fs.writeFileSync(path.join(tmp, policyModule.POLICY_FILENAME), JSON.stringify(projectPolicy));
    }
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
for (const n of ['access_token', 'refresh_token']) {
    assert.ok(secretNames.has(n), `0.c: ${n} is no longer a secret name; the whole-field cases test nothing`);
}
for (const n of ['prefs', 'cfg', 'a', 'tok', 'blob_7f3a9c1e5d']) {
    assert.ok(!secretNames.has(n), `0.d: '${n}' became a secret name`);
}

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
// A SHORT quoted value: 14 or 15 characters inside, 16 or 17 on the wire. The
// cookie is redacted by its wire length, so its echo must be swept by the
// same measure -- it was on main (with the quotes, breaking the body), and an
// inner needle held to the floor alone would leave it standing (review I2).
for (const innerLen of [14, 15, 14, 15]) {
    const inner = token(innerLen);
    const name = `ck${n++}`;
    const body = POSITIONS.whole(inner);
    cases.push({ kind: 'short-quoted', inner, name, body, index: cases.length,
        entry: entry(`https://a.test/short?pv=${inner}&x=1`, {
            method: 'POST',
            reqHeaders: [{ name: 'Cookie', value: `${name}="${inner}"` }],
            reqCookies: [{ name, value: `"${inner}"` }],
            queryString: [{ name: 'pv', value: inner }, { name: 'x', value: '1' }],
            postData: { mimeType: 'application/x-www-form-urlencoded', text: `sv=${inner}&k=v`,
                params: [{ name: 'sv', value: inner }, { name: 'k', value: 'v' }] },
            resText: body.text,
        }) });
}
// A lone quote on a 15-character value: 16 on the wire, so it is redacted at
// its own site, and its one quote counts toward the floor as main counted it.
{
    const inner = token(15);
    const body = POSITIONS.whole(inner);
    cases.push({ kind: 'lone-quote', inner, name: 'lq9', wire: `"${inner}`, body, index: cases.length,
        entry: entry('https://a.test/lone/short', {
            reqHeaders: [{ name: 'Cookie', value: `lq9="${inner}` }],
            reqCookies: [{ name: 'lq9', value: `"${inner}` }], resText: body.text,
        }) });
}
// DELIBERATE WHOLE-VALUE REPLACEMENT (review I1). A JSON document that the
// scrub replaces WHOLE with a fake is not a body it broke: the field, the
// parameter or the body is now an opaque token, which is the redaction. The
// parse-parity guard must let these through, or it refuses a correct scrub.
const jsonDoc = () => `{"theme":"${token(len())}","n":12}`;
{
    // (a) a cookie whose value is percent-encoded JSON, echoed as a form field.
    const enc = encodeURIComponent(jsonDoc());
    cases.push({ kind: 'whole-form-field', name: 'prefs', wholeReplaced: 'request', index: cases.length,
        entry: entry('https://a.test/whole/a', {
            method: 'POST',
            reqHeaders: [{ name: 'Cookie', value: `prefs=${enc}` }], reqCookies: [{ name: 'prefs', value: enc }],
            postData: { mimeType: 'application/x-www-form-urlencoded', text: `a=1&prefs=${enc}`,
                params: [{ name: 'a', value: '1' }, { name: 'prefs', value: enc }] },
        }) });
}
{
    // (b) a secret-named form field carrying JSON, and (c) a secret-named
    // params[] value carrying raw JSON.
    const enc = encodeURIComponent(jsonDoc());
    cases.push({ kind: 'whole-secret-field', wholeReplaced: 'request', index: cases.length,
        entry: entry('https://a.test/whole/b', {
            method: 'POST',
            postData: { mimeType: 'application/x-www-form-urlencoded', text: `a=1&access_token=${enc}`,
                params: [{ name: 'a', value: '1' }, { name: 'refresh_token', value: jsonDoc() }] },
        }) });
}
{
    // (d) a whole JSON body equal to a cookie's DECODED spelling.
    const doc = jsonDoc();
    const enc = encodeURIComponent(doc);
    cases.push({ kind: 'whole-body', name: 'cfg', wholeReplaced: 'response', index: cases.length,
        entry: entry('https://a.test/whole/d', {
            reqHeaders: [{ name: 'Cookie', value: `cfg=${enc}` }], reqCookies: [{ name: 'cfg', value: enc }],
            resText: doc,
        }) });
}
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
        if (c.wholeReplaced === 'response') continue;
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

test('I2. a quoted cookie with a 14- or 15-character inner value is swept by its wire length', () => {
    for (const c of cases.filter((x) => x.kind === 'short-quoted')) {
        const e = out(c);
        const fake = unquote(e.request.cookies[0].value);
        assert.match(fake, COOKIE_FAKE, `entry ${c.index}`);
        assert.strictEqual(JSON.parse(e.response.content.text).prefs_state, fake,
            `entry ${c.index} (inner ${c.inner.length}): the JSON echo was not replaced`);
        assert.strictEqual(e.request.url, `https://a.test/short?pv=${fake}&x=1`, `entry ${c.index}: the URL echo`);
        assert.strictEqual(e.request.queryString[0].value, fake);
        assert.strictEqual(e.request.postData.text, `sv=${fake}&k=v`, `entry ${c.index}: the form echo`);
        assert.strictEqual(e.request.postData.params[0].value, fake);
    }
});

test('I1. a JSON field, parameter or body replaced WHOLE by a fake is a redaction, not a break', () => {
    // The run was not refused (the first test), and each piece is now exactly a fake.
    const a = out(cases.find((x) => x.kind === 'whole-form-field'));
    const fake = a.request.cookies[0].value;
    assert.match(fake, COOKIE_FAKE);
    assert.strictEqual(a.request.postData.text, `a=1&prefs=${fake}`);
    assert.strictEqual(a.request.postData.params[1].value, fake);
    const b = out(cases.find((x) => x.kind === 'whole-secret-field'));
    assert.match(b.request.postData.text, /^a=1&access_token=redacted-[0-9a-f]{16}$/);
    assert.match(b.request.postData.params[1].value, /^redacted-[0-9a-f]{16}$/);
    const d = out(cases.find((x) => x.kind === 'whole-body'));
    assert.strictEqual(d.response.content.text, d.request.cookies[0].value, 'the body is the cookie\'s own fake');
});

test('(f) a gated shape standing as a bare JSON NUMBER is blunted to a QUOTED sentinel', () => {
    // The floor wrote `{"amount":<BLUNTED:...>}` -- unquoted, so the body no
    // longer parsed and shipped that way (main). The #23/#68 rule applies to
    // the floor's replacement exactly as it applies to the sweep's.
    const CARD = '4111111111111111'; // a published test card number
    const r = scrub([
        entry('https://a.test/pay', { resText: `{"amount":${CARD},"n":2}` }),
        entry('https://a.test/pay2', { resText: `{"cards":[${CARD},7],"m":"x"}` }),
    ], { projectPolicy: { schemaVersion: 1, classes: { identity: { 'credit-card': 'gate' } } } });
    assert.strictEqual(r.status, 0, r.stderr);
    // One value, at two places: both are recorded, so the record still counts
    // every byte the floor took.
    assert.match(r.stdout, /^sanitize-har: blunted: 1 value\(s\), 32 byte\(s\)$/m, 'the floor\'s record of the card');
    const one = JSON.parse(r.entries[0].response.content.text);
    const two = JSON.parse(r.entries[1].response.content.text);
    assert.match(one.amount, /^<BLUNTED:credit-card:[a-p]{8}>$/);
    assert.match(two.cards[0], /^<BLUNTED:credit-card:[a-p]{8}>$/);
    assert.strictEqual(two.cards[1], 7);
    assert.ok(!r.text.includes(CARD));
    assert.strictEqual(r.verify.status, 0, r.verify.stdout + r.verify.stderr);
});

// --- I-A. The number guard protects exactly what the parity guard holds --------
// The parity guard holds each line of a body that parses on its own, behind a
// `for (;;);` prefix too. The bare-number guard used to protect a line only
// when EVERY line parsed and there was no prefix, so in the gap the literal
// pass, the sweep and the shape pass still wrote an unquoted replacement over
// a bare number -- and the guard then refused the whole capture (re-review).
const LIT = '100012345678901'; // a synthetic numeric operator id
const lines = (t) => t.split('\n').map((l) => { try { JSON.parse(l); return 'ok'; } catch { return 'x'; } }).join(',');
test('I-A. a literal as a bare number on a line of a body that does not parse whole is quoted', () => {
    const r = scrub([
        // (R1) line-delimited, last line truncated
        entry('https://a.test/r1', { resText: `{"actor":${LIT},"n":1}\n{"b":2}\n{"c":"trunc` }),
        // (R2) HTML carrying a JSON line
        entry('https://a.test/r2', { resText: `<html><script type="application/json">\n{"userID":${LIT},"x":1}\n</script></html>` }),
        // (R3) behind a prefix, several lines
        entry('https://a.test/r3', { resText: `for (;;);{"userID":${LIT}}\n{"b":2}` }),
    ], { literals: { [LIT]: '<ProbeUserId>' } });
    assert.strictEqual(r.status, 0, r.stderr);
    assert.ok(!r.text.includes(LIT), 'the literal survived');
    const [r1, r2, r3] = r.entries.map((e) => e.response.content.text);
    assert.strictEqual(lines(r1), 'ok,ok,x', 'the truncated line stays as it was, the others parse');
    assert.strictEqual(JSON.parse(r1.split('\n')[0]).actor, '<ProbeUserId>');
    assert.strictEqual(JSON.parse(r2.split('\n')[1]).userID, '<ProbeUserId>');
    assert.ok(r3.startsWith('for (;;);'), 'the prefix is kept');
    assert.strictEqual(JSON.parse(r3.slice('for (;;);'.length).split('\n')[0]).userID, '<ProbeUserId>');
    assert.strictEqual(lines(r3.slice('for (;;);'.length)), 'ok,ok');
});

test('I-A. a swept cookie echoed as a bare number on a JSON line inside HTML is quoted (R4)', () => {
    const uid = '1234567890123456789';
    const r = scrub([entry('https://a.test/r4', {
        reqCookies: [{ name: 'uid', value: uid }], resText: `<html>\n{"uid":${uid},"k":1}\n</html>` })]);
    assert.strictEqual(r.status, 0, r.stderr);
    assert.ok(!r.text.includes(uid));
    const line = JSON.parse(r.entries[0].response.content.text.split('\n')[1]);
    assert.strictEqual(line.uid, r.entries[0].request.cookies[0].value, 'the line carries the cookie\'s own fake, quoted');
});

test('I-A. a hex shape that is a bare JSON number is written as a QUOTED fake (S3)', () => {
    const D32 = '12345678901234567890123456789012';
    const D64 = `${D32}${D32.split('').reverse().join('')}`;
    const r = scrub([
        entry('https://a.test/s3', { resText: `{"big":${D32},"f":0.5}` }),
        entry('https://a.test/s3d', { resText: `{"dec":${D32}.5,"huge":${D64}}` }),
        entry('https://a.test/s3l', { resText: `<p>\n{"big":${D32}}\n</p>` }),
        // Controls: inside a JSON string, and in prose -- the blind
        // replacement they always had, no quotes added.
        entry('https://a.test/s3s', { resText: `{"s":"id ${D32} end"}` }),
        entry('https://a.test/s3p', { resText: `total ${D32} units` }),
    ]);
    assert.strictEqual(r.status, 0, r.stderr);
    assert.ok(!r.text.includes(D32), 'the shape survived');
    const [one, two, three, str, prose] = r.entries.map((e) => e.response.content.text);
    const HEX32_FAKE = /^deaf00[0-9a-f]{26}$/;
    assert.match(JSON.parse(one).big, HEX32_FAKE);
    assert.strictEqual(JSON.parse(one).f, 0.5);
    assert.match(JSON.parse(two).dec, /^deaf00[0-9a-f]{26}\.5$/);
    assert.match(JSON.parse(two).huge, /^f00ded[0-9a-f]{58}$/);
    assert.match(JSON.parse(three.split('\n')[1]).big, HEX32_FAKE);
    assert.match(JSON.parse(str).s, /^id deaf00[0-9a-f]{26} end$/);
    assert.match(prose, /^total deaf00[0-9a-f]{26} units$/);
    // The quoted number and the in-string match carry the SAME fake -- like
    // with like: both are whole JSON bodies, which the nested traversal
    // re-reads, writing a second fake over the first (as main does for any
    // hex value in a JSON string). The JSON line inside HTML and the prose are
    // not re-read, so they carry the first fake instead; they are not compared.
    assert.strictEqual(JSON.parse(one).big, JSON.parse(str).s.slice(3, 35));
    assert.strictEqual(r.verify.status, 0, r.verify.stdout + r.verify.stderr);
});

test('I-A. the number guard rewrites exactly the lines the parity guard holds', () => {
    const numbers = require(path.join(__dirname, 'json-number-tokens.js'));
    const needles = [{ needle: LIT, replacement: '<L>' }];
    const t = (s) => numbers.rewriteJsonText(s, needles);
    assert.strictEqual(t(`{"a":${LIT}}\n{"b":"x`), `{"a":"<L>"}\n{"b":"x`, 'a line that parses, beside one that does not');
    assert.strictEqual(t(`for (;;);{"a":${LIT}}\n[${LIT}]`), 'for (;;);{"a":"<L>"}\n["<L>"]');
    assert.strictEqual(t(`<b>\n {"a":${LIT}}\n</b>`), '<b>\n {"a":"<L>"}\n</b>');
    // A line that does not parse is never tokenized: its number keeps the
    // blind replacement it always had.
    assert.strictEqual(t(`{"a":${LIT},\n"b":1`), `{"a":${LIT},\n"b":1`);
    assert.strictEqual(t(`id ${LIT}`), `id ${LIT}`);
});

test('m1. the floor\'s record counts a bare-number blunt wherever it was written, encoded too', () => {
    const CARD = '4111111111111111'; // a published test card number
    const v = encodeURIComponent(`{"amount":${CARD}}`);
    const r = scrub([entry(`https://a.test/q2?v=${v}`, {
        method: 'POST', queryString: [{ name: 'v', value: v }],
        postData: { mimeType: 'application/x-www-form-urlencoded', text: `a=1&variables=${v}`,
            params: [{ name: 'variables', value: `{"amount":${CARD}}` }] },
    })], { projectPolicy: { schemaVersion: 1, classes: { identity: { 'credit-card': 'gate' } } } });
    assert.strictEqual(r.status, 0, r.stderr);
    assert.ok(!r.text.includes(CARD));
    assert.match(r.stdout, /^sanitize-har: blunted: 1 value\(s\), 64 byte\(s\)$/m,
        'four places carried the card -- url, queryString[], postData.text, params[] -- so 64 bytes');
});

test('m3. a pretty-printed body broken by the sweep is named as the body, with an offset', () => {
    const cookie = `{"id":"${token(20)}","z":1}`;
    const r = scrub([entry('https://a.test/r5', {
        reqCookies: [{ name: 'cfg', value: cookie }], resText: `{\n "cfg":${cookie},\n "m":2\n}` })]);
    assert.strictEqual(r.status, 6, r.stderr);
    assert.match(r.stderr, /entry 0 response:body \(first change at offset 9\)/);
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

test('2. the floor is measured on the spelling the scrub decided on, at most two quotes over the needle', () => {
    const fake = 'redacted-000000000000000000000001';
    const rec = (original, extra) => Object.assign({ key: `cookie:x:${original}`, kind: 'cookie', name: 'x',
        original, replacement: fake }, extra || {});
    const needles = (entries) => survivors.sweepableEntries(entries).map((e) => e.original);
    const s15 = 'Ab3.Cd4~Ef5,Gh6';
    const s14 = 'Ab3.Cd4~Ef5,Gh';
    const s13 = 'Ab3.Cd4~Ef5,G';
    // A quoted original of 16 or 17 is swept by its inner value; 15 is not.
    assert.deepStrictEqual(needles([rec(`"${s15}"`)]), [s15]);
    assert.deepStrictEqual(needles([rec(`"${s14}"`)]), [s14]);
    assert.deepStrictEqual(needles([rec(`"${s13}"`)]), []);
    // A lone quote counts once.
    assert.deepStrictEqual(needles([rec(`"${s15}`)]), [s15]);
    assert.deepStrictEqual(needles([rec(`"${s14}`)]), []);
    // The cookie site records the inner value and says its wire form was
    // quoted: the same measure, the same needle.
    assert.deepStrictEqual(needles([rec(s14, { wireQuotes: 2 })]), [s14]);
    assert.deepStrictEqual(needles([rec(s13, { wireQuotes: 2 })]), []);
    // Never more than two: a run of quotes is not length.
    assert.deepStrictEqual(needles([rec(`${'"'.repeat(15)}a`), rec('""'), rec('"'.repeat(16))]), []);
    const entries = [rec(`"${s13}"`), rec('""')];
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

test('3. the refusal names a piece by side, kind and index -- never by a field or parameter name (M1)', () => {
    // A name can be data (`items[1000123456789]`, a hex key), and this report
    // reaches stderr and the session record.
    const inner = token(24);
    const cookie = `{"k":"${inner}"}`;
    const NAME = 'blob_7f3a9c1e5d';
    const r = scrub([entry('https://a.test/param', {
        method: 'POST',
        reqHeaders: [{ name: 'Cookie', value: `p=${cookie}` }], reqCookies: [{ name: 'p', value: cookie }],
        postData: { mimeType: 'application/x-www-form-urlencoded', text: 'a=1',
            params: [{ name: NAME, value: `{"prefs":${cookie}}` }] },
    })]);
    assert.strictEqual(r.status, 6, r.stderr);
    assert.match(r.stderr, /entry 0 request:param #0/);
    assert.ok(!r.stderr.includes(NAME) && !r.stdout.includes(NAME), 'the refusal printed a parameter name');
    // The counts, on a stable stdout line a runner can read (M3).
    assert.match(r.stdout, /^sanitize-har: parse-parity: 1 of \d+ piece\(s\) broken in 1 entr/m);
    assert.match(r.stdout, /^sanitize-har: parse-parity-at: entry 0 request:param #0$/m);
});

test('(e) a field or parameter the floor blunted WHOLE is exempt, by its own value', () => {
    const parity = require(path.join(__dirname, 'json-parity.js'));
    const blunt = require(path.join(__dirname, 'har-blunt.js'));
    const json = '{"t":"abc","u":1}';
    const before = entry('https://a.test/e', { method: 'POST',
        postData: { mimeType: 'application/x-www-form-urlencoded', text: `a=1&tok=${encodeURIComponent(json)}`,
            params: [{ name: 'tok', value: json }] } });
    const sentinel = blunt.sentinelFor('known-secret', json, 'salt');
    const after = JSON.parse(JSON.stringify(before));
    after.request.postData.text = `a=1&tok=${encodeURIComponent(sentinel)}`;
    after.request.postData.params[0].value = sentinel;
    assert.deepStrictEqual(parity.brokenPieces(parity.snapshot(before), after), []);
    // The same pieces broken PARTIALLY are still breaks.
    after.request.postData.text = `a=1&tok=${encodeURIComponent(`{"t":${sentinel},"u":1}`)}`;
    after.request.postData.params[0].value = `{"t":${sentinel},"u":1}`;
    assert.deepStrictEqual(parity.brokenPieces(parity.snapshot(before), after).map((b) => b.where),
        ['request:field tok#1', 'request:param tok#0']);
    // A line-delimited body replaced whole leaves no line to look at: the
    // string the lines were cut from is what says so.
    const ndjson = entry('https://a.test/nd', { resText: '{"a":1}\n{"b":2}' });
    const ndAfter = JSON.parse(JSON.stringify(ndjson));
    ndAfter.response.content.text = blunt.sentinelFor('jwt', 'x', 'salt');
    assert.deepStrictEqual(parity.brokenPieces(parity.snapshot(ndjson), ndAfter), []);
    // And a run's own fake is exempt only when the caller says it is one.
    after.request.postData.params[0].value = 'redacted-0123456789abcdef';
    after.request.postData.text = 'a=1&tok=redacted-0123456789abcdef';
    assert.strictEqual(parity.brokenPieces(parity.snapshot(before), after).length, 2);
    assert.deepStrictEqual(parity.brokenPieces(parity.snapshot(before), after,
        { isReplacement: (t) => t === 'redacted-0123456789abcdef' }), []);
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
