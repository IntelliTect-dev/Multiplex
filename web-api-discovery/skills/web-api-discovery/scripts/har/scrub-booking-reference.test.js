#!/usr/bin/env node
// Behavior tests for issue #195 -- airline booking references (record locators,
// PNRs) passed the scrub untouched and the leak gate never reported them.
//
// THE CONCEPT. A booking reference identifies one reservation, and together
// with a surname it lets anyone view or change the booking. Its evidence is the
// FIELD NAME (`recordLocatorId`, `pnrNbr`, `confirmationCode`, ...); its value
// check is 5-8 characters of uppercase letters and digits with at least one
// letter. The kind drives a REPLACE, so a value that fails the check is never
// enrolled, and a code under an unrelated name with no evidence anywhere is
// never touched.
//
// WHAT IS PINNED, over generated values from a fixed seed:
//
//   1. A value enrolled at a booking-reference field is replaced there AND at
//      every echo in the same capture: JSON strings under other names in both
//      directions, a longer string, a URL inside a JSON string, a form body, a
//      URL query value, a URL path segment of which the code is only a part
//      (an S3 object key `<code>-receipt.pdf`), and a request header value.
//   2. The fake is recognisably a fake: the gate does not report it, a second
//      scrub leaves it alone, the JSON still parses and the URL still parses.
//   3. The gate BLOCKS a booking reference left under a booking-reference field
//      in an unscrubbed file -- including `recordLocatorId`, which also matches
//      the policy's `*id` identifier pattern.
//   4. Adjacent shapes are left alone: the same kind of code under an unrelated
//      name, a short value, a lowercase word, an all-digit value, an empty one.
//   5. Parse parity, bare JSON numbers included.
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
const SALT = 'scrub-booking-reference-salt';
const FAKE = /^PNR-[0-9a-f]{6}$/;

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
const rand = mulberry32(195);
const UPPER = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ';
const DIGITS = '0123456789';
const pick = (s) => s[Math.floor(rand() * s.length)];
const seen = new Set();
/**
 * A synthetic booking reference of `length`, unique in this file. `style`
 * seeds the adjacent spellings: all letters (word-bounded needles), letters
 * then digits, and a digit first.
 */
function code(length, style) {
    for (;;) {
        let s = '';
        for (let i = 0; i < length; i++) {
            if (style === 'letters') s += pick(UPPER);
            else if (style === 'digitFirst') s += i === 0 ? pick(DIGITS) : pick(UPPER + DIGITS);
            else s += i < 3 ? pick(UPPER) : pick(DIGITS);
        }
        if (!/[A-Z]/.test(s) || seen.has(s)) continue;
        seen.add(s);
        return s;
    }
}

// The names the issue and the peer measurement found, in several conventions.
const BOOKING_FIELDS = [
    'recordLocatorId', 'recordLocator', 'record_locator', 'confirmationNumber', 'confirmationCode',
    'pnr', 'PNR', 'pnrCode', 'pnrNbr', 'bookingReference', 'booking-reference', 'bookingRef',
    'reservationCode', 'deepLinkRecordLocator',
];
const STYLES = ['mixed', 'letters', 'digitFirst'];
const LENGTHS = [6, 5, 8, 6, 7, 6];
const cases = BOOKING_FIELDS.map((field, i) => ({
    field, value: code(LENGTHS[i % LENGTHS.length], STYLES[i % STYLES.length]),
}));

// --- Fixture HAR -------------------------------------------------------------
function entry(url, opts = {}) {
    const resText = opts.resText === undefined ? '{}' : opts.resText;
    const request = { method: opts.method || 'GET', url, httpVersion: 'HTTP/1.1',
        headers: opts.headers || [], queryString: opts.queryString || [], cookies: [],
        headersSize: -1, bodySize: 0 };
    if (opts.reqText !== undefined) {
        request.postData = { mimeType: opts.reqMime || 'application/json', text: opts.reqText };
    }
    return {
        startedDateTime: '2026-01-01T00:00:00.000Z', time: 1,
        request,
        response: { status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: [], cookies: [],
            content: { size: resText.length, mimeType: opts.resMime || 'application/json', text: resText },
            redirectURL: '', headersSize: -1, bodySize: -1 },
        cache: {}, timings: { send: 0, wait: 1, receive: 0 },
    };
}

function writeCapture(dir, entries) {
    const raw = path.join(dir, 'raw.har');
    fs.writeFileSync(raw, JSON.stringify({ log: { version: '1.2', creator: { name: 't', version: '1' }, entries } }));
    return raw;
}

function verify(file, profile) {
    const v = spawnSync(process.execPath, [VERIFY, '--in', file, '--profile', profile], { encoding: 'utf8' });
    return { status: v.status, stdout: v.stdout, stderr: v.stderr };
}

function writeProjectPolicy(tmp, projectPolicy) {
    if (projectPolicy) fs.writeFileSync(path.join(tmp, '.har-policy.project.json'), JSON.stringify(projectPolicy));
}

function scrub(entries, projectPolicy) {
    const tmp = makeTempRepo('scrub-booking-ref-');
    writeProjectPolicy(tmp, projectPolicy);
    const dir = path.join(tmp, '.har-captures', 'c');
    fs.mkdirSync(dir, { recursive: true });
    const profile = path.join(tmp, '.har-profile.json');
    fs.writeFileSync(profile, JSON.stringify({ salt: SALT, literals: {} }));
    const raw = writeCapture(dir, entries);
    const out = path.join(dir, 'scrubbed.har');
    const r = spawnSync(process.execPath, [SANITIZE, '--in', raw, '--out', out, '--subs', path.join(dir, 'subs.json'),
        '--pii-subs', path.join(dir, 'pii-subs.json'), '--profile', profile, '--fixed-time', '2026-01-01T00:00:00.000Z'],
    { encoding: 'utf8' });
    const result = { status: r.status, stdout: r.stdout, stderr: r.stderr, written: fs.existsSync(out) };
    if (result.written) {
        result.text = fs.readFileSync(out, 'utf8');
        result.entries = JSON.parse(result.text).log.entries;
        result.verify = verify(out, profile);
    }
    fs.rmSync(tmp, { recursive: true, force: true });
    return result;
}

/** verify-scrub over an UNSCRUBBED capture. */
function gate(entries, projectPolicy) {
    const tmp = makeTempRepo('gate-booking-ref-');
    writeProjectPolicy(tmp, projectPolicy);
    const dir = path.join(tmp, '.har-captures', 'c');
    fs.mkdirSync(dir, { recursive: true });
    const profile = path.join(tmp, '.har-profile.json');
    fs.writeFileSync(profile, JSON.stringify({ salt: SALT, literals: {} }));
    const result = verify(writeCapture(dir, entries), profile);
    fs.rmSync(tmp, { recursive: true, force: true });
    return result;
}

const parses = (t) => { try { JSON.parse(t); return true; } catch { return false; } };

// --- 1 & 2. Enrolment, every echo, and the fake -------------------------------
// Entry 0 enrols every case at its booking field, one level down in a list, the
// way a trip response carries them. Every other entry is an ECHO: the code
// under no booking name at all.
// An ALL-LETTER code that is also a whole JSON string under another name is
// counter-evidence (section 6), so for those the whole-value echo carries a
// prefix; a code with a digit in it is echoed whole.
const whole = (v) => (/\d/.test(v) ? v : `trip:${v}`);
function echoEntries(c, i) {
    const v = c.value;
    return [
        // JSON string under another name, request and response.
        entry(`https://www.a.test/echo/${i}/json`, { method: 'POST', reqText: JSON.stringify({ ref: whole(v) }),
            resText: JSON.stringify({ note: whole(v) }) }),
        // Inside a longer string value.
        entry(`https://www.a.test/echo/${i}/prose`, { resText: JSON.stringify({ msg: `Your trip ${v} is confirmed.` }) }),
        // A URL inside a JSON string, in its path and in its query.
        entry(`https://www.a.test/echo/${i}/links`, { resText: JSON.stringify({
            checkinLink: `https://www.a.test/checkin/${v}?lang=en`,
            detailsLink: `https://www.a.test/trip/details?code=${v}&x=1`,
        }) }),
        // A form body.
        entry(`https://www.a.test/echo/${i}/form`, { method: 'POST', reqMime: 'application/x-www-form-urlencoded',
            reqText: `ref=${v}&lang=en` }),
        // A URL query value.
        entry(`https://www.a.test/echo/${i}/query?id=${v}&lang=en`, { queryString: [{ name: 'id', value: v },
            { name: 'lang', value: 'en' }] }),
        // A URL PATH segment of which the code is only a part: an S3 object key.
        entry(`https://bucket.s3.a.test/uploads/${v}-receipt.pdf`, { method: 'PUT' }),
        // A request HEADER value carrying the same file name.
        entry(`https://www.a.test/echo/${i}/presign`, { method: 'POST',
            headers: [{ name: 'object_keys', value: `["uploads/${v}-receipt.pdf"]` }] }),
        // A file name that glues the code between UNDERSCORES -- a word
        // character, so a word-bounded needle never matches an all-letter code
        // here -- in a URL path, as the real capture carried it.
        entry(`https://bucket.s3.a.test/uploads/Pat_Doe_Receipt_${v}_-shot-1.png`, { method: 'PUT' }),
        // The same file name with its underscores spelled `_5F`, an escape the
        // real capture also carried: the code is glued to a hex digit.
        entry(`https://www.a.test/echo/${i}/escaped`, { resText: JSON.stringify({ key: `Pat_5FDoe_5F${v}_5F-shot.png` }) }),
    ];
}
const ENROL = entry('https://www.a.test/trips', {
    resText: JSON.stringify({ trips: cases.map((c) => ({ [c.field]: c.value, status: 'ok' })) }),
});
// A booking field one array deep in a REQUEST body, the reimbursement form's shape.
const nestedCase = { field: 'recordLocatorId', value: code(6, 'mixed') };
const NESTED = entry('https://www.a.test/reimbursementform', { method: 'POST',
    reqText: JSON.stringify({ flights: [{ recordLocatorId: nestedCase.value, seq: 1 }] }) });
const allCases = [...cases, nestedCase];
const echoes = allCases.map((c, i) => echoEntries(c, i));
const run = scrub([ENROL, NESTED, ...echoes.flat()]);
const ECHOES = 9;
const echoAt = (i, k) => run.entries[2 + i * ECHOES + k];

test('1. the capture scrubs, writes, and passes the leak gate', () => {
    assert.strictEqual(run.status, 0, run.stderr);
    assert.ok(run.written, 'no output written');
    assert.strictEqual(run.verify.status, 0, `verify-scrub: ${run.verify.stdout}${run.verify.stderr}`);
});

test('1. no booking reference survives anywhere in the scrubbed capture', () => {
    for (const c of allCases) {
        assert.ok(!run.text.includes(c.value), `${c.field} (${c.value.length} chars): the value survived`);
    }
});

test('1. each value at its booking field is replaced by a recognisable fake', () => {
    const trips = JSON.parse(run.entries[0].response.content.text).trips;
    cases.forEach((c, i) => assert.match(trips[i][c.field], FAKE, `${c.field}: not a booking-reference fake`));
    const flights = JSON.parse(run.entries[1].request.postData.text).flights;
    assert.match(flights[0].recordLocatorId, FAKE, 'flights[0].recordLocatorId');
});

function fakeOf(i) {
    if (i < cases.length) {
        return JSON.parse(run.entries[0].response.content.text).trips[i][cases[i].field];
    }
    return JSON.parse(run.entries[1].request.postData.text).flights[0].recordLocatorId;
}

test('1. every echo carries the SAME fake, in place, and every body still parses', () => {
    allCases.forEach((c, i) => {
        const f = fakeOf(i);
        assert.match(f, FAKE, `${c.field}: the enrolled value is not a fake`);
        const json = echoAt(i, 0);
        const echoed = /\d/.test(c.value) ? f : `trip:${f}`;
        assert.deepStrictEqual(JSON.parse(json.request.postData.text), { ref: echoed }, `${c.field}: request JSON echo`);
        assert.deepStrictEqual(JSON.parse(json.response.content.text), { note: echoed }, `${c.field}: response JSON echo`);
        assert.strictEqual(JSON.parse(echoAt(i, 1).response.content.text).msg, `Your trip ${f} is confirmed.`,
            `${c.field}: inside a longer string`);
        const links = JSON.parse(echoAt(i, 2).response.content.text);
        assert.strictEqual(links.checkinLink, `https://www.a.test/checkin/${f}?lang=en`, `${c.field}: URL path in JSON`);
        assert.strictEqual(links.detailsLink, `https://www.a.test/trip/details?code=${f}&x=1`, `${c.field}: URL query in JSON`);
        assert.strictEqual(echoAt(i, 3).request.postData.text, `ref=${f}&lang=en`, `${c.field}: form body`);
        const q = echoAt(i, 4).request;
        assert.strictEqual(q.url, `https://www.a.test/echo/${i}/query?id=${f}&lang=en`, `${c.field}: query in the URL`);
        assert.strictEqual(q.queryString[0].value, f, `${c.field}: queryString[]`);
        const s3 = echoAt(i, 5).request.url;
        assert.strictEqual(s3, `https://bucket.s3.a.test/uploads/${f}-receipt.pdf`, `${c.field}: S3 object key`);
        assert.strictEqual(new URL(s3).pathname, `/uploads/${f}-receipt.pdf`, `${c.field}: the URL no longer parses`);
        assert.strictEqual(echoAt(i, 6).request.headers[0].value, `["uploads/${f}-receipt.pdf"]`,
            `${c.field}: header value`);
        assert.strictEqual(echoAt(i, 7).request.url, `https://bucket.s3.a.test/uploads/Pat_Doe_Receipt_${f}_-shot-1.png`,
            `${c.field}: between underscores in a URL path`);
        assert.strictEqual(JSON.parse(echoAt(i, 8).response.content.text).key, `Pat_5FDoe_5F${f}_5F-shot.png`,
            `${c.field}: between _5F escapes`);
    });
});

test('2. a second scrub of the output leaves every fake exactly where it was', () => {
    allCases.forEach((c, i) => assert.match(fakeOf(i), FAKE, `${c.field}: nothing was replaced to re-scrub`));
    const again = scrub(run.entries);
    assert.strictEqual(again.status, 0, again.stderr);
    assert.strictEqual(again.verify.status, 0, `${again.verify.stdout}${again.verify.stderr}`);
    run.entries.forEach((e, i) => {
        assert.deepStrictEqual(again.entries[i].request, e.request, `entry ${i}: the request changed`);
        assert.strictEqual(again.entries[i].response.content.text, e.response.content.text,
            `entry ${i}: the response changed`);
    });
});

// --- 3. The gate blocks a surviving booking reference --------------------------
test('3. the gate BLOCKS a booking reference under each booking field, unscrubbed', () => {
    for (const c of allCases) {
        const r = gate([entry('https://www.a.test/t', { resText: JSON.stringify({ trip: { [c.field]: c.value } }) })]);
        assert.strictEqual(r.status, 3, `${c.field}: exit ${r.status}\n${r.stdout}${r.stderr}`);
        assert.match(r.stderr, /booking-reference/, `${c.field}: the finding is not named`);
        assert.ok(!`${r.stdout}${r.stderr}`.includes(c.value), `${c.field}: the gate printed the value`);
    }
});

test('3. the gate blocks one array deep in a request body, and in a nested JSON document', () => {
    const v = nestedCase.value;
    const r = gate([NESTED]);
    assert.strictEqual(r.status, 3, `${r.stdout}${r.stderr}`);
    const nested = gate([entry('https://www.a.test/t', { resText: JSON.stringify({ payload: JSON.stringify({ pnrNbr: v }) }) })]);
    assert.strictEqual(nested.status, 3, `${nested.stdout}${nested.stderr}`);
});

// --- 4. Adjacent shapes are left alone ------------------------------------------
const unrelated = code(6, 'mixed');
const ADJ = [
    // A code-shaped value under an unrelated name, with no evidence anywhere.
    { body: { seatCode: unrelated, fareBasis: unrelated }, echo: `/files/${unrelated}-receipt.pdf` },
    { body: { pnr: 'AB' }, echo: '/files/AB-receipt.pdf' },
    { body: { pnr: 'abcdef' }, echo: '/files/abcdef-receipt.pdf' },
    { body: { recordLocator: 'Abc123' }, echo: '/files/Abc123-receipt.pdf' },
    { body: { confirmationNumber: '123456' }, echo: '/files/123456-receipt.pdf' },
    { body: { pnrNbr: 'ABCDEFGHI' }, echo: '/files/ABCDEFGHI-receipt.pdf' },
    { body: { bookingRef: 'AB-123' }, echo: '/files/AB-123-receipt.pdf' },
    { body: { pnr: '' }, echo: '/files/-receipt.pdf' },
    // Shaped like a number (review S1): `6E1234` is 6x10^1234 in a JS body.
    { body: { pnr: '6E1234' }, echo: '/files/6E1234-receipt.pdf' },
];

test('4. adjacent shapes are not enrolled: the body and its echo come back byte for byte', () => {
    const entries = ADJ.flatMap((a, i) => [
        entry(`https://www.a.test/adj/${i}`, { resText: JSON.stringify(a.body) }),
        entry(`https://bucket.s3.a.test${a.echo}`, { method: 'PUT' }),
    ]);
    const r = scrub(entries);
    assert.strictEqual(r.status, 0, r.stderr);
    ADJ.forEach((a, i) => {
        assert.strictEqual(r.entries[2 * i].response.content.text, JSON.stringify(a.body), `case ${i}: body changed`);
        assert.strictEqual(r.entries[2 * i + 1].request.url, `https://bucket.s3.a.test${a.echo}`, `case ${i}: echo changed`);
    });
    assert.strictEqual(r.verify.status, 0, `${r.verify.stdout}${r.verify.stderr}`);
});

test('4. the gate does not report an adjacent shape', () => {
    for (const a of ADJ) {
        const r = gate([entry('https://www.a.test/t', { resText: JSON.stringify(a.body) })]);
        assert.strictEqual(r.status, 0, `${JSON.stringify(Object.keys(a.body))}: exit ${r.status}\n${r.stdout}${r.stderr}`);
    }
});

// --- 5. Parse parity, bare numbers included -------------------------------------
test('5. a bare JSON number under a booking field is never enrolled, and every body still parses', () => {
    const v = code(6, 'mixed');
    const bodies = [
        '{"pnr":123456,"recordLocatorId":654321}',
        '123456',
        `{"pnr":"${v}","n":123456,"list":[1,2,123456]}`,
        `for (;;);{"pnrNbr":"${v}","position":1}`,
        `<p>\n{"pnr":"${v}","position":123456}\n</p>`,
    ];
    const r = scrub(bodies.map((t, i) => entry(`https://www.a.test/num/${i}`, { resText: t,
        resMime: i === 4 ? 'text/html' : 'application/json' })));
    assert.strictEqual(r.status, 0, r.stderr);
    assert.ok(!r.text.includes(v), 'the string value survived');
    assert.strictEqual(r.entries[0].response.content.text, bodies[0], 'bare numbers under booking fields changed');
    assert.strictEqual(r.entries[1].response.content.text, bodies[1], 'a bare-number body changed');
    const third = JSON.parse(r.entries[2].response.content.text);
    assert.match(third.pnr, FAKE);
    assert.deepStrictEqual([third.n, third.list], [123456, [1, 2, 123456]]);
    assert.ok(parses(r.entries[3].response.content.text.slice('for (;;);'.length)), 'prefixed body');
    assert.ok(parses(r.entries[4].response.content.text.split('\n')[1]), 'JSON line in HTML');
});

// --- 6. Evidence AGAINST beats evidence for (review I1) -------------------------
// An uppercase WORD at a booking field -- a status, a cabin -- that is also a
// whole JSON string under a non-booking field anywhere in the capture is not a
// locator. Enrolling it rewrote every `PENDING` in the capture, inside
// `PENDING_REVIEW` and `NOTPENDINGX` too, and both engines exited 0.
const WORDS = ['PENDING', 'SUCCESS', 'ECONOMY'];
const wordEntries = WORDS.flatMap((w) => [
    entry(`https://www.a.test/w/${w}`, { resText: JSON.stringify({ confirmationNumber: w }) }),
    entry(`https://www.a.test/s/${w}`, { resText: JSON.stringify({ status: w, kind: `${w}_REVIEW` }) }),
    entry(`https://www.a.test/q?status=${w}`, { queryString: [{ name: 'status', value: w }] }),
    entry(`https://www.a.test/l/${w}`, { resText: JSON.stringify({ states: [`STATUS_${w}`, `NOT${w}X`] }) }),
]);

// The SCRUB declines such a value -- no echo is rewritten, so a word is never
// corrupted -- and the GATE still BLOCKS it at its booking field: the same
// spelling may be a real locator that the API also echoes whole as an id. The
// operator settles it: a fingerprint waiver for a word, a fix for a locator.
// Blunting skips it, so the capture is refused loudly rather than papered over.
const shapesModule = require(path.join(__dirname, 'har-shapes.js'));
const WAIVE_WORDS = { waivers: WORDS.map((w) => ({ kind: 'booking-reference',
    fingerprint: shapesModule.fingerprint(w), reason: 'a status word at a booking field, not a locator' })) };
const EXPLAINED = /also appears under a non-booking field.*waive it by fingerprint.*it is leaking/;

function assertUntouched(r, entries) {
    assert.ok(r.written, `no output written (exit ${r.status})\n${r.stderr}`);
    entries.forEach((e, i) => {
        assert.strictEqual(r.entries[i].request.url, e.request.url, `entry ${i}: the URL changed`);
        assert.strictEqual(r.entries[i].response.content.text, e.response.content.text, `entry ${i}: the body changed`);
    });
    assert.ok(!/PNR-[0-9a-f]{6}|BLUNTED:booking-reference/.test(r.text), 'a booking-reference fake or sentinel was written');
}

test('6. a word at a booking field that is also a status elsewhere: kept byte for byte, and the gate BLOCKS', () => {
    const r = scrub(wordEntries);
    assert.strictEqual(r.status, 0, r.stderr);
    assertUntouched(r, wordEntries);
    assert.match(r.stderr, EXPLAINED, 'the scrub does not say why the value was kept');
    assert.strictEqual(r.verify.status, 3, `${r.verify.stdout}${r.verify.stderr}`);
    assert.match(r.verify.stderr, EXPLAINED, 'the gate does not say why it blocks');
});

test('6. a fingerprint waiver lets the word pass, still byte for byte', () => {
    const r = scrub(wordEntries, WAIVE_WORDS);
    assert.strictEqual(r.status, 0, r.stderr);
    assertUntouched(r, wordEntries);
    assert.strictEqual(r.verify.status, 0, `${r.verify.stdout}${r.verify.stderr}`);
    assert.strictEqual(gate(wordEntries, WAIVE_WORDS).status, 0, 'the unscrubbed capture with the waiver');
    assert.strictEqual(gate(wordEntries).status, 3, 'the unscrubbed capture without the waiver');
});

test('6. a real all-letter locator echoed WHOLE as an id or a ref is refused by the gate, never silently shipped', () => {
    for (const [name, echo] of [['id', (v) => ({ trip: { id: v } })], ['ref', (v) => ({ ref: v })]]) {
        const v = code(6, 'letters');
        const entries = [
            entry('https://www.a.test/enrol', { resText: JSON.stringify({ recordLocatorId: v }) }),
            entry('https://www.a.test/echo', { resText: JSON.stringify(echo(v)) }),
        ];
        const r = scrub(entries);
        assert.strictEqual(r.status, 0, `${name}: ${r.stderr}`);
        assertUntouched(r, entries);
        assert.strictEqual(r.verify.status, 3, `${name}: ${r.verify.stdout}${r.verify.stderr}`);
        const said = `${r.verify.stdout}${r.verify.stderr}${r.stdout}${r.stderr}`;
        assert.match(r.verify.stderr, /- booking-reference .*fingerprint [0-9a-f]{12}/, `${name}: no kind and fingerprint`);
        assert.ok(!said.includes(v), `${name}: the value was printed`);
        const raw = gate(entries);
        assert.strictEqual(raw.status, 3, `${name}: unscrubbed`);
    }
});

test('6. an all-letter code is bounded by letters and digits, with the 5F escape allowed', () => {
    const g = code(6, 'letters');
    const m = code(6, 'mixed');
    const echo = { a: `x_${g}_y`, b: `Pat_5F${g}_5F-shot.png`, c: `Pat%5F${g}%5F-shot.png`,
        h: `${g}-receipt.pdf`, d: `NOT${g}X`, e: `${g}1`, f: `9${g}`, k: `Z${m}Z` };
    const r = scrub([
        entry('https://www.a.test/enrol', { resText: JSON.stringify({ pnr: g, pnrNbr: m }) }),
        entry('https://www.a.test/echo', { resText: JSON.stringify(echo) }),
        entry(`https://bucket.s3.a.test/uploads/${g}-receipt.pdf`, { method: 'PUT' }),
    ]);
    assert.strictEqual(r.status, 0, r.stderr);
    const enrolled = JSON.parse(r.entries[0].response.content.text);
    const fg = enrolled.pnr;
    const fm = enrolled.pnrNbr;
    assert.match(fg, FAKE);
    assert.match(fm, FAKE);
    const got = JSON.parse(r.entries[1].response.content.text);
    assert.strictEqual(got.a, `x_${fg}_y`, 'between underscores');
    assert.strictEqual(got.b, `Pat_5F${fg}_5F-shot.png`, 'between _5F escapes');
    assert.strictEqual(got.c, `Pat%5F${fg}%5F-shot.png`, 'between %5F escapes');
    assert.strictEqual(got.h, `${fg}-receipt.pdf`, 'before a hyphen');
    assert.strictEqual(got.d, echo.d, 'glued to letters on both sides');
    assert.strictEqual(got.e, echo.e, 'glued to a digit after');
    assert.strictEqual(got.f, echo.f, 'glued to a digit before');
    assert.strictEqual(got.k, `Z${fm}Z`, 'a code with a digit still matches anywhere');
    assert.strictEqual(r.entries[2].request.url, `https://bucket.s3.a.test/uploads/${fg}-receipt.pdf`);
});

// --- 7. The gate stays linear (review I2) ----------------------------------------
// The field rule resolved a field name for EVERY scalar leaf, before any cheap
// check, and resolving a name is quadratic in its word count. Measured by
// scaling, as scrub-json-escape-and-lines.test.js measures: ten times the
// input must cost far less than a hundred times.
test('7. the gate scales linearly in key length, for leaves that fail the value check and ones that pass', () => {
    const shapes = require(path.join(__dirname, 'har-shapes.js'));
    const policy = require(path.join(__dirname, 'har-policy.js')).loadDefaultPolicy();
    const har = (text) => ({ log: { entries: [{ request: { url: 'https://a.test/' },
        response: { content: { mimeType: 'application/json', text } } }] } });
    const time = (text) => {
        const doc = har(text);
        const t0 = process.hrtime.bigint();
        shapes.findLeaksInHar(doc, policy);
        return Number(process.hrtime.bigint() - t0) / 1e6;
    };
    // Many leaves, each under a key of w words, values that FAIL the check.
    const many = (w) => '{' + Array.from({ length: 200 }, (_, k) =>
        `"${'wordPart'.repeat(w)}${k}":"lower case value"`).join(',') + '}';
    // One leaf under a key of w words, whose value PASSES the check.
    const one = (w) => `{"${'wordPart'.repeat(w)}Pnr":"ABC123"}`;
    // Many leaves under long keys whose values PASS: every one resolves its name.
    const manyPass = (w) => '{' + Array.from({ length: 200 }, (_, k) =>
        `"${'wordPart'.repeat(w)}${k}":"ABC123"`).join(',') + '}';
    for (const [name, body] of [['many leaves', many], ['many passing leaves', manyPass], ['one long key', one]]) {
        time(body(20)); // warm
        const small = Math.max(time(body(200)), 1);
        const large = time(body(2000));
        assert.ok(large < 2000, `${name}: 2000-word keys took ${large.toFixed(0)} ms`);
        assert.ok(large / small < 40, `${name}: 10x the key cost ${(large / small).toFixed(0)}x the time: not linear`);
    }
});

// --- Unit: the predicate, as a property over adjacent shapes ---------------------
test('unit: the field names and the value check, over generated adjacent shapes', () => {
    const pii = require(path.join(__dirname, 'pii.js'));
    const shapes = require(path.join(__dirname, 'har-shapes.js'));
    const rule = shapes.FIELD_LEAK_RULES.find((r) => r.name === 'booking-reference');
    assert.ok(rule, 'har-shapes.js defines no booking-reference rule');
    for (const f of [...BOOKING_FIELDS, 'pnr_nbr', 'RECORD_LOCATOR', 'tripPnr', 'originalRecordLocator']) {
        assert.strictEqual(pii.fieldTypeFor(f), 'booking-reference', `${f}: not a booking-reference field`);
    }
    for (const f of ['seatCode', 'code', 'reference', 'confirmation', 'pnrStatus', 'bookingId', 'locator', 'ref']) {
        assert.notStrictEqual(pii.fieldTypeFor(f), 'booking-reference', `${f}: matched with no evidence`);
    }
    const r = mulberry32(1950);
    const ALPHABETS = [UPPER, DIGITS, UPPER + DIGITS, 'abcdefghij', UPPER + '-_ .', UPPER + 'abc', DIGITS + 'E', DIGITS + 'EEEE'];
    for (let n = 0; n < 2000; n++) {
        const alphabet = ALPHABETS[Math.floor(r() * ALPHABETS.length)];
        const length = Math.floor(r() * 11);
        let s = '';
        for (let k = 0; k < length; k++) s += alphabet[Math.floor(r() * alphabet.length)];
        const expected = /^[A-Z0-9]{5,8}$/.test(s) && /[A-Z]/.test(s) && !/^\d+E\d+$/.test(s);
        assert.strictEqual(rule.valueOk(s), expected, `"${s}"`);
        if (expected) {
            const fake = pii.fakeFor('booking-reference', s);
            assert.match(fake, FAKE);
            assert.strictEqual(rule.valueOk(fake), false, `the fake of "${s}" passes the value check`);
        }
    }
    for (const v of [123456, null, undefined, {}]) assert.strictEqual(rule.valueOk(v), false, String(v));
});

if (process.exitCode) process.exit(process.exitCode);
console.log(`All scrub-booking-reference tests passed (${passed})`);
