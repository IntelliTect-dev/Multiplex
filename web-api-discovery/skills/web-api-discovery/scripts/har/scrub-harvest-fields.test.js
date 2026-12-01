#!/usr/bin/env node
// Behavior tests for issue #197 -- personal data found by KEY alone.
//
// THE CONCEPT. A birth date split into day/month/year, a passport or ticket
// number, a card's last four, a voucher code, a loyalty number, a phone area
// code: none has a shape, and the typed-PII dictionaries do not name them, so
// they passed the scrub and the gate. The policy's `harvestFields` names the
// keys; a matching key harvests its WHOLE SUBTREE. The scrub replaces each leaf
// at its key path with a type-keeping fake, sweeps the DISTINCTIVE values (6+
// chars with a digit, or 12+) from the rest of the capture in every spelling,
// and the gate blocks any leaf under such a key that is not a fake.
//
// WHAT IS PINNED:
//
//   1. Subtree harvest: `birthDate.{day,month,year}` all replaced by `birthDate`
//      alone; siblings outside the subtree untouched.
//   2. A number leaf stays a JSON number of the same digit count; a digit
//      string stays a digit string.
//   3. A SHORT value is replaced at its key and NOT swept: the identical string
//      elsewhere stays.
//   4. A DISTINCTIVE value is swept elsewhere in every spelling: URL query and
//      path, another case, percent-encoded, JSON-escaped inside a nested
//      document, base64 at all three byte offsets.
//   5. A header named by a harvest field is harvested.
//   6. A provider pattern (`tlMaskInfo*`) arrives through the project policy,
//      and only through it; the committed project policy carries it.
//   7. The gate blocks a non-fake under a harvest key and passes the fakes;
//      a scrubbed capture verifies clean.
//   8. A key that merely CONTAINS a word (`dobby`, `passportOffice`,
//      `phoneNumberType`) is not harvested.
//   9. Harvest wins over typed PII: one value, one fake.
//  10. The survivor guard finds a value in every spelling, without its value.
//  11. Linear: doubling the input roughly doubles the time.
//  12. A seeded generator of ADJACENT shapes: key conventions, value types,
//      nesting, nested JSON strings, near-miss keys -- the scrub's output has
//      no harvest finding, every non-harvest leaf is untouched, and the raw
//      capture's harvest findings are exactly the generator's harvest leaves.
//
// Every value here is synthetic.

'use strict';

const assert = require('assert');
const fs = require('fs');
const path = require('path');
const { spawnSync } = require('child_process');
const { makeTempRepo } = require(path.join(__dirname, 'har-test-repo.test-support.js'));
const harPolicy = require(path.join(__dirname, 'har-policy.js'));
const harShapes = require(path.join(__dirname, 'har-shapes.js'));
const harvest = require(path.join(__dirname, 'har-harvest.js'));
const harLiterals = require(path.join(__dirname, 'har-literals.js'));

const SANITIZE = path.join(__dirname, 'sanitize-har.js');
const VERIFY = path.join(__dirname, 'verify-scrub.js');
const SALT = 'scrub-harvest-fields-salt';
const STRING_FAKE = /^hv-[a-p]{12}$/;
const REPO_ROOT = path.resolve(__dirname, '..', '..', '..', '..', '..');

let passed = 0;
function test(name, fn) {
    try { fn(); passed++; console.log(`ok - ${name}`); } catch (e) {
        console.error(`not ok - ${name}\n${e.stack}`);
        process.exitCode = 1;
    }
}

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
        response: { status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: opts.resHeaders || [],
            cookies: [], content: { size: resText.length, mimeType: 'application/json', text: resText },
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

function setup(prefix, projectPolicy) {
    const tmp = makeTempRepo(prefix);
    if (projectPolicy) fs.writeFileSync(path.join(tmp, '.har-policy.project.json'), JSON.stringify(projectPolicy));
    const dir = path.join(tmp, '.har-captures', 'c');
    fs.mkdirSync(dir, { recursive: true });
    const profile = path.join(tmp, '.har-profile.json');
    fs.writeFileSync(profile, JSON.stringify({ salt: SALT, literals: {} }));
    return { tmp, dir, profile };
}

function scrub(entries, projectPolicy, preload) {
    const { tmp, dir, profile } = setup('scrub-harvest-', projectPolicy);
    const raw = writeCapture(dir, entries);
    const out = path.join(dir, 'scrubbed.har');
    let pre = [];
    if (preload) {
        const file = path.join(tmp, 'preload.js');
        fs.writeFileSync(file, preload);
        pre = ['-r', file];
    }
    const r = spawnSync(process.execPath, [...pre, SANITIZE, '--in', raw, '--out', out, '--subs', path.join(dir, 'subs.json'),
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

function gate(entries, projectPolicy) {
    const { tmp, dir, profile } = setup('gate-harvest-', projectPolicy);
    const result = verify(writeCapture(dir, entries), profile);
    fs.rmSync(tmp, { recursive: true, force: true });
    return result;
}

const body = (e, side) => JSON.parse(side === 'req' ? e.request.postData.text : e.response.content.text);
const isNumericFake = (s) => /^-?\d+(\.\d+)?$/.test(s) && (s.replace(/[-.]/g, '') === '0' || s.replace(/[-.]/g, '').startsWith('99'));

// --- 1, 2. Subtree harvest; numbers keep their type and width ----------------
const PASSPORT = 'QZ7719046';           // distinctive: 9 chars, holds a digit
const TICKET = 61234567890123;          // a JSON number, 14 digits
const VOUCHER = 'VC+7781/22=Q';         // distinctive, needs percent-encoding
const SHORT_AREA = '307';               // short: structural only
const PHONE = '+12069871234';           // also typed PII (phone shape)
const BIRTH = '1983-07-19';             // dob field: also a typed-PII field

const main = scrub([
    entry('https://www.a.test/profile', {
        method: 'POST',
        reqText: JSON.stringify({ traveler: {
            firstName: 'Zorblat',
            birthDate: { day: 19, month: '07', year: 1983 },
            passport: { number: PASSPORT, expiry: { month: 4, year: 2031 }, issuingCountry: 'ZZ' },
            ticketNumber: TICKET,
            areaCode: SHORT_AREA,
            phoneNumber: PHONE,
            dob: BIRTH,
            voucherCode: VOUCHER,
            dobby: 'house-elf-4471',
            passportOffice: 'Downtown 12',
            phoneNumberType: 'MOBILE',
            seats: SHORT_AREA,
        } }),
        resText: JSON.stringify({ status: 'OK', count: SHORT_AREA }),
        headers: [{ name: 'X-Ticket-Number', value: '0061234567890' }, { name: 'Accept', value: '*/*' }],
    }),
    // Echoes of the distinctive values, every spelling.
    entry(`https://www.a.test/docs/${PASSPORT.toLowerCase()}/view?doc=${PASSPORT}&v=${encodeURIComponent(VOUCHER)}`, {
        method: 'POST',
        reqMime: 'application/x-www-form-urlencoded',
        reqText: `voucher=${encodeURIComponent(VOUCHER)}&n=1`,
        resText: JSON.stringify({
            msg: `Passport ${PASSPORT} on file; call ${PHONE}; born ${BIRTH}`,
            nested: JSON.stringify({ inner: `doc "${PASSPORT}"`, t: TICKET }),
            ticketEcho: TICKET,
            lower: VOUCHER.toLowerCase(),
            b64: [0, 1, 2].map((pad) => Buffer.from(`${'x'.repeat(pad)}id=${PASSPORT};`).toString('base64')),
        }),
    }),
]);

test('1. the scrub exits 0 and the scrubbed capture verifies clean', () => {
    assert.strictEqual(main.status, 0, main.stderr);
    assert.strictEqual(main.verify.status, 0, main.verify.stderr);
    assert.ok(/sanitize-har: harvested: \d+ leaf/.test(main.stdout), 'the run says what it harvested');
});

// Read once; a capture the scrub failed to write (or blunted whole) leaves the
// per-rule tests below to fail on their own assertions rather than crash here.
const t0 = (() => {
    try { return body(main.entries[0], 'req').traveler; } catch { return {}; }
})();

test('1. birthDate harvests its whole subtree; siblings outside it are untouched', () => {
    for (const k of ['day', 'month', 'year']) {
        assert.ok(isNumericFake(String(t0.birthDate[k])), `birthDate.${k} is not a fake`);
    }
    assert.ok(STRING_FAKE.test(t0.passport.number), 'passport.number');
    assert.ok(isNumericFake(String(t0.passport.expiry.month)) && isNumericFake(String(t0.passport.expiry.year)),
        'passport.expiry.* (two levels below the harvest key)');
    assert.ok(STRING_FAKE.test(t0.passport.issuingCountry), 'passport.issuingCountry');
    assert.strictEqual(t0.firstName === 'Zorblat', false, 'firstName is typed PII and replaced by its own pass');
    assert.strictEqual(body(main.entries[0], 'res').status, 'OK');
});

test('2. a number leaf stays a JSON number of the same digit count; a digit string stays a string', () => {
    assert.strictEqual(typeof t0.ticketNumber, 'number');
    assert.strictEqual(String(t0.ticketNumber).length, String(TICKET).length);
    assert.ok(String(t0.ticketNumber).startsWith('99'));
    assert.strictEqual(typeof t0.birthDate.day, 'number');
    assert.strictEqual(typeof t0.birthDate.month, 'string');
    assert.strictEqual(t0.birthDate.month.length, 2);
    assert.strictEqual(typeof t0.birthDate.year, 'number');
    assert.strictEqual(String(t0.birthDate.year).length, 4);
    assert.strictEqual(typeof t0.areaCode, 'string');
    assert.strictEqual(t0.areaCode.length, SHORT_AREA.length);
});

test('3. a short value is replaced at its key and NOT swept: the same string elsewhere stays', () => {
    assert.notStrictEqual(t0.areaCode, SHORT_AREA);
    assert.strictEqual(t0.seats, SHORT_AREA, 'an identical short string under another key is left alone');
    assert.strictEqual(body(main.entries[0], 'res').count, SHORT_AREA);
});

test('4. a distinctive value is swept everywhere, in every spelling', () => {
    const e1 = main.entries[1];
    const text = main.text;
    const lower = text.toLowerCase();
    for (const v of [PASSPORT, VOUCHER, String(TICKET), PHONE, BIRTH]) {
        for (const form of harLiterals.encodedForms(v)) {
            const isBase64 = harLiterals.base64Forms(v).includes(form);
            assert.ok(isBase64 ? !text.includes(form) : !lower.includes(form.toLowerCase()),
                `a spelling of a harvested value survived (${v.length} chars, form of ${form.length})`);
        }
    }
    const res = body(e1, 'res');
    const fakeOfPassport = t0.passport.number;
    assert.ok(e1.request.url.includes(`/docs/${fakeOfPassport}/view`), 'URL path, other case');
    assert.ok(e1.request.url.includes(`doc=${fakeOfPassport}`), 'URL query');
    assert.ok(res.msg.includes(fakeOfPassport), 'prose');
    assert.ok(JSON.parse(res.nested).inner.includes(fakeOfPassport), 'JSON-escaped inside a nested document');
    assert.strictEqual(res.ticketEcho, t0.ticketNumber, 'a bare-number echo gets the same numeric fake');
    assert.strictEqual(JSON.parse(res.nested).t, t0.ticketNumber);
    assert.strictEqual(res.lower, t0.voucherCode, 'another letter case maps to the same fake');
    assert.ok(e1.request.postData.text.startsWith(`voucher=${t0.voucherCode}&`), 'percent-encoded form value');
});

test('5. a header named by a harvest field is harvested; other headers are not', () => {
    const h = main.entries[0].request.headers;
    assert.ok(isNumericFake(h[0].value) && h[0].value.length === 13, 'X-Ticket-Number');
    assert.strictEqual(h[1].value, '*/*');
});

test('8. a key that merely contains a word is not harvested', () => {
    assert.strictEqual(t0.dobby, 'house-elf-4471');
    assert.strictEqual(t0.passportOffice, 'Downtown 12');
    assert.strictEqual(t0.phoneNumberType, 'MOBILE');
});

test('9. harvest wins over typed PII: one value, one fake, at the key and at every echo', () => {
    assert.ok(STRING_FAKE.test(t0.phoneNumber), 'phoneNumber holds the harvest fake, not a typed-PII phone fake');
    assert.ok(STRING_FAKE.test(t0.dob), 'dob holds the harvest fake, not a typed-PII date');
    const msg = body(main.entries[1], 'res').msg;
    assert.ok(msg.includes(t0.phoneNumber), 'the phone echo carries the same fake');
    assert.ok(msg.includes(t0.dob), 'the birth-date echo carries the same fake');
});

test('9. the PII plan takes the harvest fake for a harvested value and drops a harvest fake', () => {
    const pii = require(path.join(__dirname, 'pii.js'));
    const policy = harPolicy.loadDefaultPolicy();
    const e = { request: { url: 'https://a.test/', headers: [], queryString: [], cookies: [] },
        response: { headers: [], cookies: [], content: { text: JSON.stringify({ msg: `call ${PHONE}` }) } } };
    const detections = [];
    pii.detectPiiInEntry(e, 0, policy, detections);
    assert.ok(detections.length > 0, 'the fixture phone is typed PII');
    const over = pii.planPiiReplacements(detections, policy, { replacementFor: (v) => (v === PHONE ? 'hv-abcdefghijkl' : undefined) });
    assert.deepStrictEqual(over.replacements.map((r) => r.replacement), ['hv-abcdefghijkl']);
    assert.deepStrictEqual(over.substitutions.map((r) => r.replacement), ['hv-abcdefghijkl']);
    const skipped = pii.planPiiReplacements(detections, policy, { skip: (v) => v === PHONE });
    assert.strictEqual(skipped.replacements.length, 0);
});

// --- 6. The provider pattern, through the project policy -----------------------
test('6. a provider pattern arrives through the project policy, and only through it', () => {
    const entries = [entry('https://www.a.test/masked', {
        resText: JSON.stringify({ passport: { tlMaskInfo_number: '****1234' },
            tlMaskInfo_day: 7, tlMaskInfo_gender: 'X', tlMaskInfoLabel: 'keep?' }),
    })];
    const withPolicy = scrub(entries, { harvestFields: ['tlMaskInfo*'] });
    assert.strictEqual(withPolicy.status, 0, withPolicy.stderr);
    const r = body(withPolicy.entries[0], 'res');
    assert.ok(isNumericFake(String(r.tlMaskInfo_day)), 'tlMaskInfo_day');
    assert.ok(STRING_FAKE.test(r.tlMaskInfo_gender), 'tlMaskInfo_gender');
    assert.ok(STRING_FAKE.test(r.passport.tlMaskInfo_number), 'under passport too');
    const without = scrub(entries);
    const w = body(without.entries[0], 'res');
    assert.strictEqual(w.tlMaskInfo_day, 7, 'without the project entry the provider key is not harvested');
    assert.strictEqual(w.tlMaskInfo_gender, 'X');
});

test('6. the committed project policy carries the provider names and loads', () => {
    const policy = harPolicy.loadPolicy({ policyPath: path.join(REPO_ROOT, '.har-policy.project.json') });
    for (const k of ['tlMaskInfo_number', 'tlMaskInfo_phoneNumber', 'crprtAgrmntId', 'crprtName', 'smNumber',
        'voucherRedemptionKeyText', 'accountNumber', 'caseId', 'caseNumber', 'cityLocalityName']) {
        assert.ok(harPolicy.isHarvestField(policy, k), `${k} is harvested by the project policy`);
    }
    const generic = harPolicy.loadDefaultPolicy();
    for (const k of ['tlMaskInfo_number', 'crprtAgrmntId', 'smNumber', 'accountNumber']) {
        assert.ok(!harPolicy.isHarvestField(generic, k), `${k} must not be in the generic default`);
    }
});

test('6. a harvest pattern that is not a segment pattern fails the load', () => {
    const { tmp } = setup('policy-harvest-', { harvestFields: ['(a+)+b'] });
    assert.throws(() => harPolicy.loadPolicy({ startDir: tmp, stopAt: tmp }), /harvestFields\[0\]/);
    fs.rmSync(tmp, { recursive: true, force: true });
});

// --- The default list, category by category ------------------------------------
test('the default list covers every category and refuses near-miss keys', () => {
    const policy = harPolicy.loadDefaultPolicy();
    const yes = ['birthDate', 'birth_date', 'dateOfBirth', 'DATE_OF_BIRTH', 'dob', 'passengerDob', 'birthday',
        'passport', 'passportNumber', 'passport_no', 'knownTravelerNumber', 'redressNumber',
        'ticketNumber', 'ticketNum', 'eTicketNumber', 'last4', 'last4Digits', 'cardLast4', 'lastFourDigits',
        'cardExpiry', 'cardExpirationDate', 'voucherRedemptionCode', 'redemptionBarCode', 'voucherCode',
        'loyaltyNumber', 'frequentFlyerNumber', 'ffNumber', 'areaCode', 'phoneNumber', 'phoneNum', 'phone_num', 'twitterHandle'];
    const no = ['dobby', 'passportOffice', 'passportRequired', 'ticketNumberLabel', 'phoneNumberType', 'phoneNumType',
        'areaCodeDescription', 'last4Label', 'voucherCodeType', 'staffNumber', 'expirationDate', 'birth',
        'number', 'code', 'handle'];
    for (const k of yes) assert.ok(harPolicy.isHarvestField(policy, k), `${k} should be harvested`);
    for (const k of no) assert.ok(!harPolicy.isHarvestField(policy, k), `${k} should not be harvested`);
});

// --- 7. The gate ------------------------------------------------------------
test('7. the gate blocks a non-fake under a harvest key, and passes the fakes', () => {
    const live = gate([entry('https://www.a.test/x', { resText: JSON.stringify({ birthDate: { day: 3 } }) })]);
    assert.strictEqual(live.status, 3, live.stderr);
    assert.ok(/harvest-field \[identity\] at entry 0 response\.content\.text\.birthDate\.day/.test(live.stderr),
        live.stderr);
    assert.ok(!live.stderr.includes('"day":3'), 'no value in the report');
    const fakes = gate([entry('https://www.a.test/x', { resText: JSON.stringify({
        birthDate: { day: 0, month: '99', year: 9912, note: 'hv-abcdefghijkl', ok: true, none: null, blank: '' },
    }), headers: [{ name: 'ticketNumber', value: 'hv-ponmlkjihgfe' }] })]);
    assert.strictEqual(fakes.status, 0, fakes.stderr);
    const header = gate([entry('https://www.a.test/x', { headers: [{ name: 'X-Passport-Number', value: 'QZ123' }] })]);
    assert.strictEqual(header.status, 3, 'a live header under a harvest name blocks');
    // A fake must be the WHOLE value: a fake prefix on live data is not a fake.
    const prefixed = gate([entry('https://www.a.test/x', { resText: JSON.stringify({ voucherCode: 'hv-abcdefghijklX' }) })]);
    assert.strictEqual(prefixed.status, 3);
});

test('7. a class set to off is neither replaced nor blocking, and is still reported', () => {
    const policy = { classes: { identity: { 'harvest-field': 'off' } } };
    const e = [entry('https://www.a.test/x', { resText: JSON.stringify({ ticketNumber: 'TK-88123' }) })];
    const r = scrub(e, policy);
    assert.strictEqual(body(r.entries[0], 'res').ticketNumber, 'TK-88123');
    assert.strictEqual(r.verify.status, 0, r.verify.stderr);
    assert.ok(/reported, not blocking: harvest-field \[identity class disabled\]/.test(r.verify.stderr), r.verify.stderr);
});

// --- 10. The survivor guard --------------------------------------------------
test('10. the survivor guard finds a harvested value in every spelling, and never prints it', () => {
    const values = new Map([[PASSPORT, harvest.fakeFor(PASSPORT, SALT)], [SHORT_AREA, harvest.fakeFor(SHORT_AREA, SALT)]]);
    const sweeper = harvest.compileSweeper(values, new Set());
    assert.ok(sweeper, 'a distinctive value compiles a sweeper');
    assert.strictEqual(sweeper.counts.values, 1, 'only the distinctive value is swept');
    const spellings = harLiterals.encodedForms(PASSPORT).concat([PASSPORT.toLowerCase()]);
    for (const form of spellings) {
        const e = entry('https://www.a.test/x', { resText: `{"k":"..${form}.."}` });
        const findings = [];
        sweeper.survivorsInEntry(e, 4, findings);
        assert.strictEqual(findings.length, 1, `a spelling of ${form.length} chars was not found`);
        assert.strictEqual(findings[0].entryIndex, 4);
        assert.ok(!JSON.stringify(findings).includes(PASSPORT) && !JSON.stringify(findings).includes(form),
            'a finding carries no value');
    }
    const clean = [];
    sweeper.survivorsInEntry(entry('https://www.a.test/x', { resText: `{"k":"${SHORT_AREA}"}` }), 0, clean);
    assert.strictEqual(clean.length, 0, 'a short value is not swept, so it is not a survivor');
});

test('10. the scrub refuses the run (exit 5) when a harvested value survives', () => {
    // The sweep leaves nothing for the guard on any real input -- that is the
    // point of a guard -- so the sweep is switched off by a preload, as
    // sanitize-har-stream.test.js does for the substitution sweep. The guard
    // must then find the echo and refuse: nothing written, no value printed.
    const harvestPath = JSON.stringify(path.join(__dirname, 'har-harvest.js'));
    const preload = `const h = require(${harvestPath}); const real = h.compileSweeper;
        h.compileSweeper = (v, x) => { const s = real(v, x); return s && Object.assign({}, s, { sweepEntry: () => {} }); };`;
    const r = scrub([entry(`https://www.a.test/doc/${PASSPORT}`, { resText: JSON.stringify({ passportNumber: PASSPORT }) })],
        null, preload);
    assert.strictEqual(r.status, 5, r.stderr);
    assert.strictEqual(r.written, false, 'nothing is written');
    assert.ok(/harvest-field \(9 chars\) x1 at entry 0 request\.url/.test(r.stderr), r.stderr);
    assert.ok(!r.stderr.includes(PASSPORT), 'the refusal never prints the value');
});

// --- 11. Linear --------------------------------------------------------------
function timeIt(fn) {
    let best = Infinity;
    for (let i = 0; i < 3; i++) {
        const t = process.hrtime.bigint();
        fn();
        best = Math.min(best, Number(process.hrtime.bigint() - t) / 1e6);
    }
    return best;
}

test('11. the structural harvest, the sweep and the gate scale linearly', () => {
    const policy = harPolicy.loadDefaultPolicy();
    const makeBody = (n) => JSON.stringify({ travelers: Array.from({ length: n }, (_, i) => ({
        id: i, name: `n${i}`, birthDate: { day: (i % 28) + 1, month: (i % 12) + 1, year: 1950 + (i % 50) },
        passportNumber: `P${String(100000 + i)}`, notes: `seat ${i % 30}A, meal V`,
    })) });
    const small = makeBody(4000);
    const large = makeBody(8000);
    const run = (text) => () => {
        const h = harvest.createHarvest(policy, SALT);
        const e = entry('https://www.a.test/x', { resText: text });
        h.harvestEntry(e);
        const sweeper = harvest.compileSweeper(new Map([...h.values].slice(0, 200)), h.produced);
        if (sweeper) sweeper.sweepEntry(e, 0);
        harShapes.findLeaksInHar({ log: { entries: [entry('https://www.a.test/x', { resText: text })] } }, policy);
    };
    run(small)();
    const a = timeIt(run(small));
    const b = timeIt(run(large));
    assert.ok(b / a < 3.2, `doubling the input took ${(b / a).toFixed(2)}x the time (${a.toFixed(0)} -> ${b.toFixed(0)} ms)`);
});

// --- 12. The adjacent-shape generator --------------------------------------------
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

test('12. generated adjacent shapes: every harvest leaf replaced, nothing else touched', () => {
    const rand = mulberry32(197);
    const pick = (xs) => xs[Math.floor(rand() * xs.length)];
    const policy = harPolicy.loadDefaultPolicy();
    const words = [['birth', 'date'], ['date', 'of', 'birth'], ['dob'], ['ticket', 'number'], ['passport'],
        ['passport', 'number'], ['known', 'traveler', 'number'], ['last4'], ['last4', 'digits'], ['area', 'code'],
        ['voucher', 'code'], ['redemption', 'bar', 'code'], ['loyalty', 'number'], ['twitter', 'handle']];
    const spell = (segs, style) => {
        if (style === 'camel') return segs[0] + segs.slice(1).map((s) => s[0].toUpperCase() + s.slice(1)).join('');
        if (style === 'pascal') return segs.map((s) => s[0].toUpperCase() + s.slice(1)).join('');
        if (style === 'snake') return segs.join('_');
        if (style === 'kebab') return segs.join('-');
        return segs.join('_').toUpperCase();
    };
    const styles = ['camel', 'pascal', 'snake', 'kebab', 'upper'];
    // Near misses: a word appended, a word glued on, a word split.
    const nearMiss = (segs) => pick([
        () => spell([...segs, 'label'], pick(styles)),
        () => spell([...segs, 'type'], pick(styles)),
        () => segs.join('') + 'x',
        () => spell([segs[0] + 'y', ...segs.slice(1)], pick(styles)),
    ])();
    let counter = 0;
    const scalar = () => pick([
        () => `V${++counter}Q${Math.floor(rand() * 1e6)}`,
        () => Math.floor(rand() * 1e9) + counter++,
        () => -(Math.floor(rand() * 1e4) + 1),
        () => Number((rand() * 1000).toFixed(2)) + 0.01,
        () => `${++counter}`,
        () => true,
        () => null,
        () => '',
        () => `word ${++counter}`,
    ])();
    const expected = { harvest: 0 };
    const build = (depth, under) => {
        const obj = {};
        const n = 1 + Math.floor(rand() * 4);
        for (let i = 0; i < n; i++) {
            const segs = pick(words);
            const kind = rand();
            let key;
            let isHarvest;
            if (kind < 0.4) { key = spell(segs, pick(styles)); isHarvest = true; }
            else if (kind < 0.7) { key = nearMiss(segs); isHarvest = false; }
            else { key = `plain${i}_${depth}`; isHarvest = false; }
            if (obj[key] !== undefined) continue;
            const childUnder = under || isHarvest;
            const shape = rand();
            if (depth < 3 && shape < 0.25) obj[key] = build(depth + 1, childUnder);
            else if (depth < 3 && shape < 0.35) obj[key] = [scalar(), build(depth + 1, childUnder)];
            else if (depth < 2 && shape < 0.45) obj[key] = JSON.stringify(build(depth + 1, childUnder));
            else obj[key] = scalar();
        }
        return obj;
    };
    const docs = Array.from({ length: 60 }, () => build(0, false));
    const harvestKey = harPolicy.harvestKeyTest(policy);
    const h = harvest.createHarvest(policy, SALT);
    for (const doc of docs) {
        const text = JSON.stringify(doc);
        // The raw capture: the gate's harvest findings are exactly the leaves
        // the walk marks, counted by an independent reading of the document.
        const raw = [];
        harShapes.walkJsonBody(text, 'b', (p, v, under, isString) => {
            if (under && harShapes.harvestLeafLeaks(v, isString)) raw.push(p);
        }, { harvestKey });
        const independent = [];
        const visit = (node, at, under) => {
            if (typeof node === 'string' && /^\s*[[{]/.test(node)) {
                try { return visit(JSON.parse(node), at, under); } catch { /* a string */ }
            }
            if (Array.isArray(node)) return node.forEach((v, i) => visit(v, `${at}[${i}]`, under));
            if (node !== null && typeof node === 'object') {
                return Object.keys(node).forEach((k) => visit(node[k], `${at}.${k}`, under || harPolicy.isHarvestField(policy, k)));
            }
            if (!under || node === '' || node === null || typeof node === 'boolean') return undefined;
            independent.push(at);
            return undefined;
        };
        visit(doc, 'b', false);
        assert.deepStrictEqual(raw, independent, 'the gate marks exactly the leaves under harvest keys');
        expected.harvest += independent.length;

        const e = entry('https://www.a.test/g', { resText: text });
        h.harvestEntry(e);
        const out = e.response.content.text;
        assert.doesNotThrow(() => JSON.parse(out), 'the rewritten body parses');
        const after = harShapes.findLeaksInHar({ log: { entries: [e] } }, policy)
            .filter((l) => l.kind === harShapes.HARVEST_KIND);
        assert.strictEqual(after.length, 0, 'no harvest leaf is left that the gate would block');
        // Every leaf NOT under a harvest key is byte-for-byte what it was.
        const leavesOutside = (t) => {
            const kept = [];
            harShapes.walkJsonBody(t, 'b', (p, v, under) => { if (!under) kept.push(`${p}=${v}`); }, { harvestKey });
            return kept;
        };
        assert.deepStrictEqual(leavesOutside(out), leavesOutside(text), 'a leaf outside the harvest changed');
        // Types kept: a number leaf is still a number, a string still a string.
        const types = (t) => {
            const seen = [];
            harShapes.walkJsonBody(t, 'b', (p, v, under, isString) => { seen.push(`${p}:${isString}`); }, { harvestKey });
            return seen;
        };
        assert.deepStrictEqual(types(out), types(text), 'a leaf changed its JSON type');
    }
    assert.ok(expected.harvest > 100, `the generator produced too few harvest leaves (${expected.harvest})`);
    assert.strictEqual(h.leaves, expected.harvest, 'the scrub replaced exactly the gate\'s harvest leaves');
});

test('fakes: deterministic per value, recognised by the gate, never shaped like anything else', () => {
    for (const v of ['15', '3', '1983', '-42', '12.50', '0061234567890', 'QZ7719046', 'M', '1983-07-19', '']) {
        const f = harvest.fakeFor(v, SALT);
        assert.strictEqual(f, harvest.fakeFor(v, SALT), 'deterministic');
        if (v !== '') assert.ok(harShapes.isHarvestFake(f), `the gate does not recognise the fake for a ${v.length}-char value`);
        assert.strictEqual(harShapes.findLeaks(f, harPolicy.loadDefaultPolicy()).length, 0, 'a fake matches no shape');
    }
    assert.notStrictEqual(harvest.fakeFor('QZ7719046', SALT), harvest.fakeFor('QZ7719046', 'other-salt'), 'salted');
    assert.strictEqual(harvest.fakeFor('12.50', SALT).length, 5);
    assert.ok(/^-\d\d$/.test(harvest.fakeFor('-42', SALT)));
    assert.ok(STRING_FAKE.test(harvest.fakeFor('1'.repeat(32), SALT)), '32 digits would be hex32-shaped: string fake');
});

// =========================================================================
// Review round 1 (Sonnet 5.5): I1-I4, M1, and the project additions.
// =========================================================================

// --- I1. Name/value pairs outside JSON ------------------------------------------
const PAIR_TICKET = 'TK9988776655';
// `at(place)` is the value written at each place: one value everywhere for the
// scrub, a different one per place for the gate (which groups by value).
function pairEntry(value) {
    const at = typeof value === 'function' ? value : () => value;
    const e = entry(`https://www.a.test/trip?ticketNumber=${at('url')}&lang=en#top`, {
        method: 'POST',
        reqMime: 'application/x-www-form-urlencoded',
        reqText: `ticketNumber=${at('form')}&x=1`,
        queryString: [{ name: 'ticketNumber', value: at('query') }, { name: 'lang', value: 'en' }],
        headers: [{ name: 'Cookie', value: `sid=abc; ticketNumber=${at('cookieHeader')}; z=1` }],
        resHeaders: [{ name: 'Set-Cookie', value: `ticketNumber="${at('setCookie')}"; Path=/; Domain=a.test` }],
    });
    e.request.postData.params = [{ name: 'ticketNumber', value: at('params') }, { name: 'x', value: '1' }];
    e.request.cookies = [{ name: 'ticketNumber', value: at('reqCookie') }];
    e.response.cookies = [{ name: 'ticketNumber', value: at('resCookie') }];
    return e;
}

test('I1. a harvest NAME outside JSON is harvested everywhere HAR keeps a pair, with one fake', () => {
    const r = scrub([pairEntry(PAIR_TICKET)]);
    assert.strictEqual(r.status, 0, r.stderr);
    assert.ok(!r.text.includes(PAIR_TICKET), 'the value survived somewhere');
    const e = r.entries[0];
    const fake = e.request.queryString[0].value;
    assert.ok(STRING_FAKE.test(fake), 'queryString[]');
    assert.ok(e.request.url.startsWith(`https://www.a.test/trip?ticketNumber=${fake}&lang=en#top`),
        'the URL and its queryString[] twin carry the same fake');
    assert.strictEqual(e.request.postData.text, `ticketNumber=${fake}&x=1`, 'form body');
    assert.strictEqual(e.request.postData.params[0].value, fake, 'params[]');
    assert.strictEqual(e.request.cookies[0].value, fake, 'request cookies[]');
    assert.strictEqual(e.response.cookies[0].value, fake, 'response cookies[]');
    assert.strictEqual(e.request.headers[0].value, `sid=abc; ticketNumber=${fake}; z=1`, 'Cookie header');
    assert.strictEqual(e.response.headers[0].value, `ticketNumber="${fake}"; Path=/; Domain=a.test`,
        'Set-Cookie keeps its quotes and attributes');
    assert.strictEqual(r.verify.status, 0, r.verify.stderr);
});

test('#178. a harvest cookie AFTER the first of a joined Set-Cookie is harvested, and gated', () => {
    // A HAR joins several Set-Cookie headers into one value; the pair reader
    // took every cookie after the first for an attribute of it.
    for (const sep of ['\n', ', ']) {
        const joined = (v) => `sid=abc; Path=/${sep}ticketNumber="${v}"; Path=/; Domain=a.test`;
        const r = scrub([entry('https://www.a.test/x', { resHeaders: [{ name: 'Set-Cookie', value: joined(PAIR_TICKET) }] })]);
        assert.strictEqual(r.status, 0, r.stderr);
        const written = r.entries[0].response.headers[0].value;
        const fake = /ticketNumber="([^"]*)"/.exec(written)[1];
        assert.ok(STRING_FAKE.test(fake), `${JSON.stringify(sep)}: the second cookie was not harvested`);
        assert.strictEqual(written, joined(fake), `${JSON.stringify(sep)}: the join or attributes changed`);
        const g = gate([entry('https://www.a.test/x', { resHeaders: [{ name: 'Set-Cookie', value: joined(PAIR_TICKET) }] })]);
        assert.strictEqual(g.status, 3, `${JSON.stringify(sep)}: the gate passed a live second cookie\n${g.stderr}`);
        assert.ok(!g.stderr.includes(PAIR_TICKET), 'no value in the report');
    }
});

test('I1. a SHORT pair value is replaced at its pair, never swept', () => {
    const e = entry('https://www.a.test/x?areaCode=307&n=307', { queryString: [{ name: 'areaCode', value: '307' }] });
    const r = scrub([e]);
    assert.strictEqual(r.status, 0, r.stderr);
    const out = r.entries[0].request;
    assert.ok(/^\?areaCode=99\d&n=307$/.test(out.url.slice(out.url.indexOf('?'))), out.url);
    assert.strictEqual(out.queryString[0].value, out.url.match(/areaCode=(\d+)/)[1]);
});

test('I1. the gate blocks a live pair value in every place, by location', () => {
    const places = ['url', 'form', 'query', 'cookieHeader', 'setCookie', 'params', 'reqCookie', 'resCookie'];
    const g = gate([pairEntry((place) => `${PAIR_TICKET}${places.indexOf(place)}`)]);
    assert.strictEqual(g.status, 3, g.stderr);
    for (const at of ['request.url', 'request.queryString[0].value', 'request.postData.text',
        'request.postData.params[0].value', 'request.cookies[0].value', 'response.cookies[0].value',
        'request.headers[0].value', 'response.headers[0].value']) {
        assert.ok(g.stderr.includes(`harvest-field [identity] at entry 0 ${at} `)
            || g.stderr.includes(`at entry 0 ${at} (`), `no finding at ${at}\n${g.stderr}`);
    }
    assert.ok(!g.stderr.includes(PAIR_TICKET), 'no value in the report');
    const live = gate([entry('https://www.a.test/x?other=1', { queryString: [{ name: 'ticketNumber', value: 'hv-abcdefghijkl' }] })]);
    assert.strictEqual(live.status, 0, `a fake in a pair passes
${live.stderr}`);
});

// --- I2. Several documents in one body; bodies the walk cannot finish ------------
test('I2a. every document of an NDJSON / concatenated body is harvested and checked', () => {
    const ndjson = '{"a":1}\n{"dob":"1980-02-03"}\n[{"x":{"birthDate":{"day":4}}}]{"dob":7}';
    const r = scrub([entry('https://www.a.test/x', { resText: ndjson })]);
    assert.strictEqual(r.status, 0, r.stderr);
    const lines = r.entries[0].response.content.text;
    assert.ok(!lines.includes('1980-02-03') && !lines.includes('"day":4') && !lines.includes('"dob":7'), lines);
    assert.ok(lines.startsWith('{"a":1}\n{"dob":"hv-'), lines);
    assert.strictEqual(r.verify.status, 0, r.verify.stderr);
    const g = gate([entry('https://www.a.test/x', { resText: '{"a":1}\n{"dob":"1980-02-03"}' })]);
    assert.strictEqual(g.status, 3, 'the gate reads past the first document');
});

test('I2b. a body the walk cannot finish is never a silent miss: NOTE from the scrub, ADVISORY from the gate', () => {
    let deep = '0';
    for (let i = 0; i < 70; i++) deep = `[${deep}]`;
    const text = `{"deep":${deep},"birthDate":"1980"}`;
    const r = scrub([entry('https://www.a.test/x', { resText: text })]);
    assert.strictEqual(r.status, 0, r.stderr);
    assert.ok(/1 body\/bodies not structurally walked that contain a harvest key/.test(r.stderr), r.stderr);
    assert.strictEqual(r.verify.status, 4, `advisory, not blocking\n${r.verify.stderr}`);
    assert.ok(/harvest-field \[identity body not walked\]/.test(r.verify.stderr), r.verify.stderr);
    // A deep body with NO harvest key says nothing.
    const quiet = scrub([entry('https://www.a.test/x', { resText: `{"deep":${deep},"note":"1980"}` })]);
    assert.ok(!/not structurally walked/.test(quiet.stderr), quiet.stderr);
    assert.strictEqual(quiet.verify.status, 0, quiet.verify.stderr);
});

test('I2b. a body past the size budget is reported as not walked', () => {
    const status = { unwalked: false };
    const big = `{"pad":"${'x'.repeat(harShapes.STRUCTURAL_LIMITS.maxChars)}","dob":"1"}`;
    harShapes.walkJsonBody(big, 'b', () => {}, { harvestKey: harPolicy.harvestKeyTest(harPolicy.loadDefaultPolicy()), status });
    assert.strictEqual(status.unwalked, true);
    assert.strictEqual(harShapes.harvestKeyInRawText(big, harPolicy.harvestKeyTest(harPolicy.loadDefaultPolicy())), 'dob');
});

// --- I3. The sweep never corrupts unrelated text ---------------------------------
test('I3. a harvested value that is also a KEY NAME is not swept: no key is renamed', () => {
    const r = scrub([
        entry('https://www.a.test/x', { resText: JSON.stringify({ voucherCode: 'departureCity' }) }),
        entry('https://www.a.test/y', { resText: JSON.stringify({ departureCity: 'Zorbton', note: 'departureCity' }) }),
    ]);
    assert.strictEqual(r.status, 0, r.stderr);
    assert.ok(STRING_FAKE.test(body(r.entries[0], 'res').voucherCode), 'still replaced at its own key');
    const y = body(r.entries[1], 'res');
    assert.ok(Object.prototype.hasOwnProperty.call(y, 'departureCity'), 'a JSON key was renamed');
    assert.strictEqual(y.note, 'departureCity', 'structural only: the value is not swept');
});

test('I3. the sweep matches only at token edges', () => {
    const r = scrub([
        entry('https://www.a.test/x', { resText: JSON.stringify({ passportNumber: '123456' }) }),
        entry('https://www.a.test/p/123456/x', { resText: JSON.stringify({
            ts: 1712345678, id: 'a123456b', tail: '1234567', head: '0123456',
            q: 'x%3D123456&y', esc: 'a\n123456', u: 'k"123456"',
        }) }),
    ]);
    assert.strictEqual(r.status, 0, r.stderr);
    const fake = body(r.entries[0], 'res').passportNumber;
    const y = body(r.entries[1], 'res');
    assert.strictEqual(y.ts, 1712345678, 'inside a number token');
    assert.strictEqual(y.id, 'a123456b', 'inside an identifier');
    assert.strictEqual(y.tail, '1234567');
    assert.strictEqual(y.head, '0123456');
    assert.strictEqual(y.q, `x%3D${fake}&y`, 'after a percent escape: an edge');
    assert.strictEqual(y.esc, `a\n${fake}`, 'after a JSON escape: an edge');
    assert.strictEqual(y.u, `k"${fake}"`);
    assert.ok(r.entries[1].request.url.includes(`/p/${fake}/x`), 'a whole path segment is an echo, by design');
});

// --- M1. Values differing only in case keep their own fakes ----------------------
test('M1. two values differing only in case each sweep to their own fake', () => {
    const values = new Map([['AbC123x', 'hv-aaaaaaaaaaaa'], ['abc123x', 'hv-bbbbbbbbbbbb']]);
    const sweeper = harvest.compileSweeper(values, new Set());
    const e = entry('https://www.a.test/x', { resText: '{"a":"AbC123x","b":"abc123x","c":"ABC123X"}' });
    sweeper.sweepEntry(e, 0);
    assert.strictEqual(e.response.content.text, '{"a":"hv-aaaaaaaaaaaa","b":"hv-bbbbbbbbbbbb","c":"hv-aaaaaaaaaaaa"}');
});

// --- I4. The form spelling, in the one place every engine reads ------------------
test('I4. a value with a space and an apostrophe is found in its FORM spelling, by the sweep and the literal pass', () => {
    const value = "O'Brien Co 42";
    const r = scrub([
        entry('https://www.a.test/x', { resText: JSON.stringify({ voucherCode: value }) }),
        entry('https://www.a.test/y', { method: 'POST', reqMime: 'application/x-www-form-urlencoded',
            reqText: 'company=O%27Brien+Co+42&n=1' }),
    ]);
    assert.strictEqual(r.status, 0, r.stderr);
    assert.ok(r.entries[1].request.postData.text.startsWith('company=hv-'), r.entries[1].request.postData.text);
    const lit = harLiterals.applyLiteralPass('company=O%27Brien+Co&x=o%27brien+co', [{ literal: "O'Brien Co", sentinel: '<Co>' }]);
    assert.strictEqual(lit.text, 'company=<Co>&x=o%27brien+co', 'the literal pass gets the form spelling (exact case)');
    assert.deepStrictEqual(harLiterals.findLiteralHits('a=O%27Brien+Co', [{ literal: "O'Brien Co", sentinel: '<Co>' }]),
        [{ sentinel: '<Co>', count: 1 }], 'and the gate finds it');
});

// =========================================================================
// Review round 2 (Sonnet 5.5): N1-N3.
// =========================================================================

test('N1. a mixed letter-and-digit value of 8+ characters is swept even glued to a token', () => {
    const r = scrub([
        entry('https://www.a.test/x', { resText: JSON.stringify({ passportNumber: 'ABC123456', other: '123456' }) }),
        entry('https://www.a.test/y?ref=ABC123456x', { resText: JSON.stringify({
            a: 'xABC123456', b: '1ABC123456', c: 'see abc123456z', ts: 1712345678 }) }),
    ]);
    assert.strictEqual(r.status, 0, r.stderr);
    assert.ok(!r.text.toLowerCase().includes('abc123456'), 'a glued echo of a mixed value survived');
    const fake = body(r.entries[0], 'res').passportNumber;
    const y = body(r.entries[1], 'res');
    assert.strictEqual(y.a, `x${fake}`);
    assert.strictEqual(y.b, `1${fake}`);
    assert.ok(r.entries[1].request.url.endsWith(`ref=${fake}x`), r.entries[1].request.url);
    assert.strictEqual(y.ts, 1712345678, 'an all-digit value keeps the edge rule');
    assert.strictEqual(r.verify.status, 0, r.verify.stderr);
});

test('N1. a match the edge rule refuses is counted in a NOTE, never silently', () => {
    const r = scrub([
        entry('https://www.a.test/x', { resText: JSON.stringify({ passportNumber: '123456' }) }),
        entry('https://www.a.test/y', { resText: JSON.stringify({ ts: 1712345678, id: 'a123456b' }) }),
    ]);
    assert.strictEqual(r.status, 0, r.stderr);
    const m = /the harvest sweep declined (\d+) match\(es\) not standing at a token edge/.exec(r.stderr);
    assert.ok(m && Number(m[1]) >= 2, r.stderr);
    assert.ok(!/declined .*123456/.test(r.stderr), 'counts only, never the value');
    const clean = scrub([entry('https://www.a.test/x', { resText: JSON.stringify({ passportNumber: '123456' }) })]);
    assert.ok(!/declined/.test(clean.stderr), 'no NOTE when nothing was refused');
});

const MULTIPART_BOUNDARY = '----hvBoundary7MA4YWxk';
function multipart(parts) {
    return parts.map(([name, value]) => `--${MULTIPART_BOUNDARY}\r\nContent-Disposition: form-data; name="${name}"\r\n\r\n${value}\r\n`)
        .join('') + `--${MULTIPART_BOUNDARY}--\r\n`;
}

test('N2. a multipart part named by a harvest field is harvested, and the gate checks it', () => {
    const text = multipart([['ticketNumber', 'TK5544332211'], ['areaCode', '307'], ['note', 'hello 307']]);
    const mime = `multipart/form-data; boundary=${MULTIPART_BOUNDARY}`;
    const r = scrub([entry('https://www.a.test/upload', { method: 'POST', reqMime: mime, reqText: text })]);
    assert.strictEqual(r.status, 0, r.stderr);
    const out = r.entries[0].request.postData.text;
    assert.ok(!out.includes('TK5544332211'), 'the part value survived');
    assert.ok(/name="ticketNumber"\r\n\r\nhv-[a-p]{12}\r\n/.test(out), out);
    assert.ok(/name="areaCode"\r\n\r\n99\d\r\n/.test(out), 'a short part value is replaced at its part');
    assert.ok(out.includes('name="note"\r\n\r\nhello 307\r\n'), 'another part is untouched');
    assert.strictEqual(r.verify.status, 0, r.verify.stderr);
    const g = gate([entry('https://www.a.test/upload', { method: 'POST', reqMime: mime, reqText: text })]);
    assert.strictEqual(g.status, 3, g.stderr);
    assert.ok(/harvest-field \[identity\] at entry 0 request\.postData\.text/.test(g.stderr), g.stderr);
});

test('N3. a value excluded from the sweep because it is a key name is counted in a NOTE', () => {
    const r = scrub([
        entry('https://www.a.test/x', { resText: JSON.stringify({ voucherCode: 'departureCity' }) }),
        entry('https://www.a.test/y', { resText: JSON.stringify({ departureCity: 'Zorbton' }) }),
    ]);
    assert.ok(/NOTE -- 1 harvested value\(s\) equal a key or parameter name/.test(r.stderr), r.stderr);
    assert.ok(!/departureCity/.test(r.stderr), 'counts only');
});

console.log(`\n${passed} passed${process.exitCode ? ', FAILURES above' : ''}`);
