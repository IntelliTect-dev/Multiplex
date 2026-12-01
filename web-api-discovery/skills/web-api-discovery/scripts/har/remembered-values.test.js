#!/usr/bin/env node
// Behavior tests for issue #207 -- the remembered-values store.
//
// THE CONCEPT. Each capture used to start from the operator's hand-written
// literals alone. The harvest (#197) replaced personal values found under
// known keys, but remembered nothing, so the NEXT capture leaked the same
// value wherever it travelled under a key the list does not name, in free
// text, in a URL, or in another letter case (#194). The store is a git-ignored
// `.har-remembered.json` beside `.har-profile.json`: every scrub of a capture
// under `.har-captures/` appends what it replaced -- harvested values, the
// credentials the key-name scrub replaced, and the profile and sign-in
// literals -- and every later scrub and gate loads it.
//
// WHAT IS PINNED:
//
//   1. Round trip: one entry per value, letter-case spellings join it, and an
//      entry the operator merged by hand maps every spelling to ONE replacement.
//   2. A malformed store is an error naming its shape, never a value.
//   3. A value harvested in capture A is replaced in capture B under a key the
//      list does not name, in free text, in a URL and in another letter case,
//      with A's replacement. So is a remembered credential and a literal.
//   4. The replacement survives a salt change.
//   5. The gate blocks a remembered value left in a later capture.
//   6. A short value is never remembered, so never swept as text.
//   7. The store is written only where git confirms it is ignored, and only
//      from a capture under `.har-captures/`.
//   8. A refused run remembers nothing.
//   9. No value is ever printed.
//
// Every value here is synthetic.

'use strict';

const assert = require('assert');
const fs = require('fs');
const path = require('path');
const { spawnSync } = require('child_process');
const { makeTempRepo } = require(path.join(__dirname, 'har-test-repo.test-support.js'));
const remembered = require(path.join(__dirname, 'har-remembered.js'));
const harProfile = require(path.join(__dirname, 'har-profile.js'));

const SANITIZE = path.join(__dirname, 'sanitize-har.js');
const VERIFY = path.join(__dirname, 'verify-scrub.js');

const TICKET = 'TKT0167788123';
const PASSWORD = 'Sup3rS3cretPass';
const SHORT = 'AB12';
const HANDLE = 'AdaLovelace77';
// A credential too plain to sweep as text (no digit, under 12): only the
// key-name scrub's own reuse of the remembered fake keeps it stable.
const PLAIN_PASSWORD = 'opensesame';
const VALUES = [TICKET, PASSWORD, HANDLE, PLAIN_PASSWORD];

let passed = 0;
function test(name, fn) {
    try { fn(); passed++; console.log(`ok - ${name}`); } catch (e) {
        console.error(`not ok - ${name}\n${e.stack}`);
        process.exitCode = 1;
    }
}

function entry(url, opts = {}) {
    const resText = opts.resText === undefined ? '{}' : opts.resText;
    const request = { method: opts.reqText ? 'POST' : 'GET', url, httpVersion: 'HTTP/1.1',
        headers: [], queryString: [], cookies: [], headersSize: -1, bodySize: 0 };
    if (opts.reqText !== undefined) request.postData = { mimeType: 'application/json', text: opts.reqText };
    return {
        startedDateTime: '2026-01-01T00:00:00.000Z', time: 1, request,
        response: { status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: [], cookies: [],
            content: { size: resText.length, mimeType: 'application/json', text: resText },
            redirectURL: '', headersSize: -1, bodySize: -1 },
        cache: {}, timings: { send: 0, wait: 1, receive: 0 },
    };
}

// A consumer project: a protected repo, its profile at the root, captures
// under `.har-captures/<host>/<session>/`.
function project({ ignoreStore = true, salt = 'remembered-salt' } = {}) {
    const root = makeTempRepo('har-remembered-');
    if (ignoreStore) fs.appendFileSync(path.join(root, '.gitignore'), '.har-remembered.json\n');
    writeProfile(root, salt);
    return root;
}

function writeProfile(root, salt) {
    fs.writeFileSync(path.join(root, '.har-profile.json'),
        JSON.stringify({ salt, literals: { [HANDLE]: '<UserHandle>' } }, null, 2));
}

function capture(root, session, entries, { underStore = true } = {}) {
    const dir = underStore ? path.join(root, '.har-captures', 'www.a.test', session) : path.join(root, 'samples', session);
    fs.mkdirSync(dir, { recursive: true });
    const raw = path.join(dir, 'raw.har');
    fs.writeFileSync(raw, JSON.stringify({ log: { version: '1.2', creator: { name: 't', version: '1' }, entries } }));
    return raw;
}

function scrub(root, raw, preload) {
    const out = path.join(path.dirname(raw), 'scrubbed.har');
    const pre = [];
    if (preload) {
        const file = path.join(path.dirname(raw), 'preload.js');
        fs.writeFileSync(file, preload);
        pre.push('-r', file);
    }
    const r = spawnSync(process.execPath, [...pre, SANITIZE, '--in', raw, '--out', out,
        '--profile', path.join(root, '.har-profile.json'), '--fixed-time', '2026-01-01T00:00:00.000Z'],
    { cwd: root, encoding: 'utf8' });
    const result = { status: r.status, stdout: r.stdout, stderr: r.stderr, written: fs.existsSync(out) };
    if (result.written) {
        result.text = fs.readFileSync(out, 'utf8');
        result.entries = JSON.parse(result.text).log.entries;
    }
    return result;
}

const storeOf = (root) => path.join(root, '.har-remembered.json');
const readStore = (root) => JSON.parse(fs.readFileSync(storeOf(root), 'utf8'));
const body = (e, side) => JSON.parse(side === 'req' ? e.request.postData.text : e.response.content.text);

function assertSilent(r) {
    const said = `${r.stdout}\n${r.stderr}`;
    for (const v of [...VALUES, SHORT]) {
        assert.ok(!said.toLowerCase().includes(v.toLowerCase()), 'a value was printed');
    }
}

// Capture A: a ticket under a harvest key, a password, a short ticket.
const CAPTURE_A = () => [
    entry('https://www.a.test/api/trip', { resText: JSON.stringify({ trip: { ticketNumber: TICKET, seat: '12C' } }) }),
    entry('https://www.a.test/api/login', { reqText: JSON.stringify({ username: 'someone', password: PASSWORD }) }),
    entry('https://www.a.test/api/other', { resText: JSON.stringify({ ticketNumber: SHORT }) }),
    entry('https://www.a.test/api/pin', { reqText: JSON.stringify({ password: PLAIN_PASSWORD }) }),
    entry('https://www.a.test/api/me', { resText: JSON.stringify({ who: HANDLE.toUpperCase() }) }),
];

// --- 1. Round trip -----------------------------------------------------------
test('1. one entry per value: case spellings join it, a hand merge maps all spellings to one replacement', () => {
    const root = project();
    const store = storeOf(root);
    let entries = [];
    let r = remembered.remember(entries, [
        { category: 'identity', value: TICKET, field: 'ticketNumber', replacement: 'hv-aaaaaaaaaaaa' },
        { category: 'identity', value: TICKET.toLowerCase(), field: 'ref', replacement: 'hv-bbbbbbbbbbbb' },
    ], 'www.a.test/one');
    entries = r.entries;
    assert.strictEqual(entries.length, 1, 'a case spelling makes a second entry');
    assert.deepStrictEqual(entries[0].spellings.sort(), [TICKET, TICKET.toLowerCase()].sort());
    assert.deepStrictEqual(entries[0].fields.sort(), ['ref', 'ticketNumber']);
    assert.strictEqual(entries[0].replacement, 'hv-aaaaaaaaaaaa', 'the first replacement stays');
    assert.strictEqual(entries[0].firstCapture, 'www.a.test/one');
    assert.strictEqual(r.added.identity, 1);

    // The operator merges a second entry into the first by hand.
    entries[0].spellings.push('Ticket-0167788123');
    remembered.writeStore(store, entries);
    const loaded = remembered.loadStore(store);
    assert.deepStrictEqual(loaded, entries, 'the store does not round-trip');
    const map = remembered.replacementMap(loaded);
    for (const s of entries[0].spellings) assert.strictEqual(map.get(s), 'hv-aaaaaaaaaaaa');
    fs.rmSync(root, { recursive: true, force: true });
});

// --- 2. Malformed store --------------------------------------------------------
test('2. a malformed store is an error naming its shape, never a value', () => {
    const root = project();
    fs.writeFileSync(storeOf(root), JSON.stringify({ schemaVersion: 1,
        entries: [{ category: 'identity', spellings: [TICKET], fields: [], firstCapture: 'x' }] }));
    assert.throws(() => harProfile.loadProfile({ profilePath: path.join(root, '.har-profile.json') }),
        (e) => e instanceof harProfile.ProfileError && /replacement/.test(e.message) && !e.message.includes(TICKET));
    fs.writeFileSync(storeOf(root), `{"entries": ["${TICKET}"`);
    assert.throws(() => harProfile.loadProfile({ profilePath: path.join(root, '.har-profile.json') }),
        (e) => e instanceof harProfile.ProfileError && !e.message.includes(TICKET));
    fs.rmSync(root, { recursive: true, force: true });
});

// --- 3. A to B -------------------------------------------------------------------
test('3. what capture A replaced is replaced in capture B, wherever and however it is spelled', () => {
    const root = project();
    const a = scrub(root, capture(root, 'a', CAPTURE_A()));
    assert.strictEqual(a.status, 0, a.stderr);
    assertSilent(a);
    assert.match(a.stdout, /^sanitize-har: remembered: \d+ new value\(s\) \(identity 1, credential 2, literal 1\); store holds 4$/m,
        a.stdout);
    const store = readStore(root);
    assert.strictEqual(store.schemaVersion, 1);
    const ticket = store.entries.find((e) => e.spellings.includes(TICKET));
    assert.ok(ticket && ticket.category === 'identity' && ticket.fields.includes('ticketNumber'), 'the ticket is not remembered');
    assert.strictEqual(ticket.firstCapture, 'www.a.test/a');
    assert.ok(store.entries.some((e) => e.category === 'credential' && e.spellings.includes(PASSWORD)), 'the password is not remembered');
    assert.ok(!store.entries.some((e) => e.spellings.includes(SHORT)), 'a short value was remembered');
    assert.strictEqual(body(a.entries[4], 'res').who, '<UserHandle>', 'a profile literal in another letter case survived (#194)');
    const aFake = body(a.entries[0], 'res').trip.ticketNumber;
    assert.strictEqual(ticket.replacement, aFake, 'the store holds another replacement than the one A wrote');

    const b = scrub(root, capture(root, 'b', [
        entry(`https://www.a.test/api/find?t=${TICKET.toLowerCase()}`, { resText: JSON.stringify({
            ref: TICKET, note: `your ticket ${TICKET} is booked`, echo: PASSWORD, handle: HANDLE.toUpperCase(), code: SHORT,
        }) }),
    ]));
    assert.strictEqual(b.status, 0, b.stderr);
    assertSilent(b);
    for (const v of VALUES) assert.ok(!b.text.toLowerCase().includes(v.toLowerCase()), 'a remembered value survived in B');
    const res = body(b.entries[0], 'res');
    assert.strictEqual(res.ref, aFake, 'B replaced the ticket with another fake than A');
    assert.strictEqual(res.note, `your ticket ${aFake} is booked`);
    assert.strictEqual(res.echo, store.entries.find((e) => e.spellings.includes(PASSWORD)).replacement);
    assert.strictEqual(res.handle, '<UserHandle>', 'a literal in another letter case survived (#194)');
    assert.strictEqual(res.code, SHORT, 'a short value was swept as text');
    // B found nothing new under a harvest key: the store is unchanged.
    assert.match(b.stdout, /^sanitize-har: remembered: 0 new value\(s\) .*; store holds 4$/m, b.stdout);
    fs.rmSync(root, { recursive: true, force: true });
});

// --- 4. Salt change ----------------------------------------------------------------
test('4. a remembered value keeps its replacement after the salt changes', () => {
    const root = project({ salt: 'first-salt' });
    const a = scrub(root, capture(root, 'a', CAPTURE_A()));
    assert.strictEqual(a.status, 0, a.stderr);
    writeProfile(root, 'second-salt');
    const b = scrub(root, capture(root, 'b', CAPTURE_A()));
    assert.strictEqual(b.status, 0, b.stderr);
    assert.strictEqual(body(b.entries[0], 'res').trip.ticketNumber, body(a.entries[0], 'res').trip.ticketNumber);
    const pw = (r) => body(r.entries[1], 'req').password;
    assert.strictEqual(pw(b), pw(a), 'the password took a new fake under the new salt');
    const plain = (r) => body(r.entries[3], 'req').password;
    assert.notStrictEqual(plain(a), PLAIN_PASSWORD);
    assert.strictEqual(plain(b), plain(a), 'a credential too plain to sweep took a new fake under the new salt');
    fs.rmSync(root, { recursive: true, force: true });
});

// --- 5. Gate -------------------------------------------------------------------------
test('5. the gate blocks a remembered value left in a later capture, and names no value', () => {
    const root = project();
    assert.strictEqual(scrub(root, capture(root, 'a', CAPTURE_A())).status, 0);
    const raw = capture(root, 'b', [entry('https://www.a.test/x', { resText: JSON.stringify({ ref: TICKET }) })]);
    const gate = () => spawnSync(process.execPath, [VERIFY, '--in', raw, '--profile', path.join(root, '.har-profile.json')],
        { cwd: root, encoding: 'utf8' });
    const g = gate();
    assert.strictEqual(g.status, 3, `${g.stdout}${g.stderr}`);
    assert.ok(!`${g.stdout}${g.stderr}`.includes(TICKET), 'the gate printed the value');
    fs.rmSync(storeOf(root));
    assert.strictEqual(gate().status, 0, 'without the store the gate has no reason to block: the test proves nothing');
    fs.rmSync(root, { recursive: true, force: true });
});

// --- 7. Where it is written -------------------------------------------------------------
test('7a. the store is not written where git does not confirm it is ignored', () => {
    const root = project({ ignoreStore: false });
    const a = scrub(root, capture(root, 'a', CAPTURE_A()));
    assert.strictEqual(a.status, 0, a.stderr);
    assert.ok(!fs.existsSync(storeOf(root)), 'the store was written where git does not ignore it');
    assert.match(a.stderr, /not remembered.*not ignored/i, a.stderr);
    assertSilent(a);
    fs.rmSync(root, { recursive: true, force: true });
});

test('7b. a scrub of a file outside .har-captures/ remembers nothing', () => {
    const root = project();
    const a = scrub(root, capture(root, 'a', CAPTURE_A(), { underStore: false }));
    assert.strictEqual(a.status, 0, a.stderr);
    assert.ok(!fs.existsSync(storeOf(root)), 'a fixture scrub wrote the store');
    assert.ok(!/remembered:/.test(a.stdout), a.stdout);
    fs.rmSync(root, { recursive: true, force: true });
});

// --- 8. Refusal -------------------------------------------------------------------------
test('8. a refused run remembers nothing', () => {
    const root = project();
    const harvestPath = JSON.stringify(path.join(__dirname, 'har-harvest.js'));
    const preload = `const h = require(${harvestPath}); const real = h.compileSweeper;
        h.compileSweeper = (...a) => { const s = real(...a); return s && Object.assign({}, s, { sweepEntry: () => {} }); };`;
    const r = scrub(root, capture(root, 'a', [entry(`https://www.a.test/doc/${TICKET}`,
        { resText: JSON.stringify({ ticketNumber: TICKET }) })]), preload);
    assert.strictEqual(r.status, 5, r.stderr);
    assert.ok(!fs.existsSync(storeOf(root)), 'a refused run wrote the store');
    fs.rmSync(root, { recursive: true, force: true });
});

// --- 9. Which cookies are credentials ---------------------------------------------
test('9. a cookie the policy names secret is remembered; one scrubbed on length alone is not', () => {
    const SESSION = 'SessTok3nValue99';
    const VISITOR = 'v1.4417736650.Analytics-Visitor-Id-1764460000';
    const root = project();
    const e = entry('https://www.a.test/api/home');
    e.request.cookies = [{ name: 'xs', value: SESSION }, { name: '_vendor_vid', value: VISITOR }];
    e.request.headers = [{ name: 'Cookie', value: `xs=${SESSION}; _vendor_vid=${VISITOR}` }];
    const a = scrub(root, capture(root, 'a', [e]));
    assert.strictEqual(a.status, 0, a.stderr);
    assert.ok(!a.text.includes(SESSION) && !a.text.includes(VISITOR), 'the premise: both cookies are scrubbed');
    const spellings = readStore(root).entries.flatMap((x) => x.spellings);
    assert.ok(spellings.includes(SESSION), 'the secret-named cookie was not remembered');
    assert.ok(!spellings.includes(VISITOR), 'a cookie scrubbed on length alone was remembered');
    fs.rmSync(root, { recursive: true, force: true });
});

// --- 11. The capture an entry came from -------------------------------------------
test('11. firstCapture names the capture, not the extractor\'s staging folder inside it', () => {
    const at = (...p) => path.join(path.sep, 'repo', '.har-captures', ...p);
    assert.strictEqual(remembered.captureLabel(at('www.a.test', 's1', 'raw.har'), '.har-captures'), 'www.a.test/s1');
    assert.strictEqual(remembered.captureLabel(at('www.a.test', 's1', '.har-reference-Ab12Cd', 'selected.har'),
        '.har-captures'), 'www.a.test/s1');
    assert.strictEqual(remembered.captureLabel(path.join(path.sep, 'repo', 'samples', 'raw.har'), '.har-captures'), null);
});

// --- 10. The file literal scan stays bounded with a store's worth of literals ---
test('10. the gate\'s file scan holds one chunk, not one chunk per needle', () => {
    // A store hands the gate hundreds of literals. Each needle used to keep
    // its own copy of the chunk alive through its carry, so memory grew with
    // needles x chunk size and the gate ran out of heap on a real capture.
    const root = project();
    const file = path.join(root, 'big.txt');
    const fill = 'abcdefghij0123456789'.repeat(52429);           // ~1 MB
    fs.writeFileSync(file, `${fill}${TICKET}${fill}${fill}${TICKET.slice(0, 7)}`);
    fs.appendFileSync(file, `${TICKET.slice(7)}${fill}`);       // a hit across a chunk edge
    const script = path.join(root, 'scan.js');
    fs.writeFileSync(script, `
        const L = require(${JSON.stringify(path.join(__dirname, 'har-literals.js'))});
        const lits = [{ literal: ${JSON.stringify(TICKET)}, sentinel: '<T>' }];
        for (let i = 0; i < 600; i++) lits.push({ literal: 'zq' + i + 'xx-never-present', sentinel: '<N' + i + '>' });
        const hits = L.findLiteralHitsInFile(process.argv[2], lits, 1024 * 1024);
        process.stdout.write(JSON.stringify(hits));`);
    const r = spawnSync(process.execPath, ['--max-old-space-size=96', script, file], { encoding: 'utf8' });
    assert.strictEqual(r.status, 0, `the scan did not finish within a bounded heap: ${r.stderr.slice(0, 300)}`);
    assert.deepStrictEqual(JSON.parse(r.stdout), [{ sentinel: '<T>', count: 2 }], 'a hit was lost or double-counted');
    fs.rmSync(root, { recursive: true, force: true });
});

// --- 12. Every spelling of an entry takes its ONE replacement (review #1) ---------
test('12. a case variant under a harvest key or a secret field takes the stored replacement', () => {
    const root = project();
    const a = scrub(root, capture(root, 'a', CAPTURE_A()));
    assert.strictEqual(a.status, 0, a.stderr);
    const b = scrub(root, capture(root, 'b', [
        entry('https://www.a.test/api/trip', { resText: JSON.stringify({ trip: { ticketNumber: TICKET.toLowerCase() } }) }),
        entry('https://www.a.test/api/login', { reqText: JSON.stringify({ password: PASSWORD.toUpperCase() }) }),
    ]));
    assert.strictEqual(b.status, 0, b.stderr);
    const store = readStore(root).entries;
    const ticket = store.find((e) => e.spellings.includes(TICKET));
    const pw = store.find((e) => e.spellings.includes(PASSWORD));
    assert.strictEqual(body(b.entries[0], 'res').trip.ticketNumber, ticket.replacement,
        'the lower-case ticket took a fresh fake: output and store disagree');
    assert.strictEqual(body(b.entries[1], 'req').password, pw.replacement,
        'the upper-case password took a fresh fake: output and store disagree');
    assert.ok(ticket.spellings.includes(TICKET.toLowerCase()), 'the case spelling did not join the entry');
    fs.rmSync(root, { recursive: true, force: true });
});

// --- 13. The store records the replacement actually used (review #6) ---------------
test('13. a remembered credential later found under a harvest key: the store follows the harvest fake', () => {
    const root = project({ salt: 'first-salt' });
    const a = scrub(root, capture(root, 'a', [
        entry('https://www.a.test/api/login', { reqText: JSON.stringify({ password: TICKET }) })]));
    assert.strictEqual(a.status, 0, a.stderr);
    const b = scrub(root, capture(root, 'b', [
        entry('https://www.a.test/api/trip', { resText: JSON.stringify({ ticketNumber: TICKET }) })]));
    assert.strictEqual(b.status, 0, b.stderr);
    const used = body(b.entries[0], 'res').ticketNumber;
    assert.match(used, /^hv-[a-p]{12}$/, 'the harvest site must carry a harvest fake, or the gate blocks it');
    const e = readStore(root).entries.find((x) => x.spellings.includes(TICKET));
    assert.strictEqual(e.replacement, used, 'the store kept a replacement the output does not use');
    writeProfile(root, 'second-salt');
    const c = scrub(root, capture(root, 'c', [
        entry('https://www.a.test/api/trip', { resText: JSON.stringify({ ticketNumber: TICKET }) })]));
    assert.strictEqual(body(c.entries[0], 'res').ticketNumber, used);
    fs.rmSync(root, { recursive: true, force: true });
});

// --- 14. Re-scrubbing scrubbed output remembers no fake (review #2) -----------------
test('14. scrubbing an already-scrubbed capture remembers none of its fakes as values', () => {
    const root = project();
    // A number too: its fake (`99...`) has no shape only a fake has, so only
    // its equality to a stored replacement tells the re-scrub it is one.
    const a = scrub(root, capture(root, 'a', [...CAPTURE_A(),
        entry('https://www.a.test/api/n', { resText: '{"ticketNumber":1234567890123}' })]));
    assert.strictEqual(a.status, 0, a.stderr);
    const before = readStore(root).entries;
    const again = path.join(root, '.har-captures', 'www.a.test', 'again');
    fs.mkdirSync(again, { recursive: true });
    fs.copyFileSync(path.join(root, '.har-captures', 'www.a.test', 'a', 'scrubbed.har'), path.join(again, 'raw.har'));
    const r = scrub(root, path.join(again, 'raw.har'));
    assert.strictEqual(r.status, 0, r.stderr);
    assert.match(r.stdout, /remembered: 0 new value\(s\)/, r.stdout);
    const after = readStore(root).entries;
    assert.deepStrictEqual(after.map((e) => e.spellings), before.map((e) => e.spellings),
        'a fake was remembered as a live value');
    // Even with no store to compare against, a fake's SHAPE is never a value.
    const fresh = remembered.remember([], [
        { category: 'identity', value: 'hv-abcdefghijkl', replacement: 'hv-pppppppppppp' },
        { category: 'credential', value: 'redacted-0123456789abcdef', replacement: 'redacted-fedcba9876543210' },
        { category: 'literal', value: '<UserHandle>', replacement: '<Other>' },
    ], 'x');
    assert.strictEqual(fresh.entries.length, 0, 'a fake-shaped value was remembered');
    fs.rmSync(root, { recursive: true, force: true });
});

test('14b. a bearer fake is not remembered when its token was first stored with a cookie fake', () => {
    // One token, two sites: a secret cookie (first) and a bearer header. The
    // entry keeps the cookie's fake, so the bearer's fake -- 40 hex, the shape
    // the gate itself reads as a fake -- is no stored replacement; a re-scrub
    // met it as a live token (found on a real capture).
    const TOKEN = 'Tok3nSharedBySites0123456789';
    const root = project();
    const e = entry('https://www.a.test/api/me');
    e.request.headers = [{ name: 'Cookie', value: `xs=${TOKEN}` }, { name: 'Authorization', value: `Bearer ${TOKEN}` }];
    const a = scrub(root, capture(root, 'a', [e]));
    assert.strictEqual(a.status, 0, a.stderr);
    assert.ok(!a.text.includes(TOKEN), 'the premise: the token is scrubbed at both sites');
    const again = path.join(root, '.har-captures', 'www.a.test', 'again');
    fs.mkdirSync(again, { recursive: true });
    fs.copyFileSync(path.join(root, '.har-captures', 'www.a.test', 'a', 'scrubbed.har'), path.join(again, 'raw.har'));
    const r = scrub(root, path.join(again, 'raw.har'));
    assert.strictEqual(r.status, 0, r.stderr);
    assert.match(r.stdout, /remembered: 0 new value\(s\)/, r.stdout);
    fs.rmSync(root, { recursive: true, force: true });
});

// --- 15. Numeric fakes ---------------------------------------------------------------
test('15. a numeric harvested value keeps its numeric fake, as a JSON number, across a salt change', () => {
    const NUMBER = 1234567890123;
    const root = project({ salt: 'first-salt' });
    const raw = () => [entry('https://www.a.test/api/trip', { resText: `{"ticketNumber":${NUMBER}}` })];
    const a = scrub(root, capture(root, 'a', raw()));
    assert.strictEqual(a.status, 0, a.stderr);
    const fakeA = body(a.entries[0], 'res').ticketNumber;
    assert.strictEqual(typeof fakeA, 'number');
    assert.notStrictEqual(fakeA, NUMBER);
    writeProfile(root, 'second-salt');
    const b = scrub(root, capture(root, 'b', raw()));
    assert.strictEqual(b.status, 0, b.stderr);
    assert.strictEqual(body(b.entries[0], 'res').ticketNumber, fakeA, 'the number took a new fake under the new salt');
    fs.rmSync(root, { recursive: true, force: true });
});

// --- 16. The gate's threshold ------------------------------------------------------------
test('16. the gate checks a remembered spelling of 12+, or 8+ with a letter and a digit -- nothing shorter', () => {
    const cases = { abcdefg1: true, abcdefgh: false, abcdefghijk: false, abcdefghijkl: true,
        '1234567890': false, abc1234: false, '12345678901x': true };
    for (const [s, want] of Object.entries(cases)) {
        assert.strictEqual(remembered.isGateworthy(s), want, `isGateworthy wrong for a ${s.length}-char spelling`);
    }
    const root = project();
    remembered.writeStore(storeOf(root), Object.keys(cases).map((s, i) => ({
        category: 'identity', spellings: [s], fields: [], firstCapture: 'x', replacement: `hv-${'abcdefghijklmnop'[i].repeat(12)}` })));
    const lits = harProfile.loadProfile({ profilePath: path.join(root, '.har-profile.json') }).literals
        .filter((l) => l.remembered).map((l) => l.literal).sort();
    assert.deepStrictEqual(lits, Object.keys(cases).filter((s) => cases[s]).sort());
    fs.rmSync(root, { recursive: true, force: true });
});

// --- 17. An edited store that would leave a value standing (review #3) ---------------
test('17. a store whose replacement is a spelling -- its own or another entry\'s -- is refused, naming no value', () => {
    const root = project();
    const load = () => harProfile.loadProfile({ profilePath: path.join(root, '.har-profile.json') });
    const doc = (entries) => fs.writeFileSync(storeOf(root), JSON.stringify({ schemaVersion: 1, entries }));
    const e = (spellings, replacement) => ({ category: 'identity', spellings, fields: [], firstCapture: 'x', replacement });
    doc([e([TICKET], TICKET)]);
    assert.throws(load, (err) => err instanceof harProfile.ProfileError && /entry 0/.test(err.message)
        && /replacement/.test(err.message) && !err.message.includes(TICKET));
    doc([e([PASSWORD], 'hv-aaaaaaaaaaaa'), e([TICKET], PASSWORD.toLowerCase())]);
    assert.throws(load, (err) => err instanceof harProfile.ProfileError && /entry 1/.test(err.message)
        && !err.message.toLowerCase().includes(PASSWORD.toLowerCase()));
    fs.rmSync(root, { recursive: true, force: true });
});

// --- 18. A failed write leaves no temp file (review #4) --------------------------------
test('18. a write that fails removes its temp file', () => {
    const root = project();
    fs.mkdirSync(storeOf(root));                         // the rename onto it fails
    fs.writeFileSync(path.join(storeOf(root), 'keep'), 'x');
    assert.throws(() => remembered.writeStore(storeOf(root), [
        { category: 'identity', spellings: [TICKET], fields: [], firstCapture: 'x', replacement: 'hv-aaaaaaaaaaaa' }]));
    const left = fs.readdirSync(root).filter((n) => n.startsWith('.har-remembered.json.'));
    assert.deepStrictEqual(left, [], 'a temp file holding live values was left behind');
    fs.rmSync(root, { recursive: true, force: true });
});

console.log(`\n${passed} passed`);
