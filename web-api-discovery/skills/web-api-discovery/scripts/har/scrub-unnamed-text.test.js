#!/usr/bin/env node
// Behavior tests for issue #546 -- text that no field name describes.
//
// THE CONCEPT. A service that answers with plain lists gives a title, a place,
// a name or a transcript neither a shape nor a field name, so every other
// control passes it. Such text is private by default: the scrub replaces it
// and the gate blocks it, until the project's `publicLists` says that one
// site's lists under one path are public.
//
// WHAT IS PINNED:
//   1. Every place with no name of its own: a top-level list, a list in a list,
//      an all-digit key, a JSON document nested in a string, a guarded body,
//      a form or query value.
//   2. A named place is left to the other controls.
//   3. Codes stay, so the reference still documents the protocol.
//   4. The gate refuses the raw capture and passes the scrubbed one.
//   5. `publicLists` opens one host and path, and nothing beside it.
//   6. The policy refuses an entry that is too wide or gives no reason.
//   7. A lone word is read in linear time.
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

const SANITIZE = path.join(__dirname, 'sanitize-har.js');
const VERIFY = path.join(__dirname, 'verify-scrub.js');
const FAKE = /^hv-[a-p]{12}$/;
const HOST = 'https://notes.example.test/_/rpc/list';
const PUBLIC = { publicLists: [{ host: 'notes.example.test', pathPrefix: '/_/rpc/', reason: 'a synthetic public catalogue' }] };

let passed = 0;
function test(name, fn) {
    try { fn(); passed++; console.log(`ok - ${name}`); } catch (e) {
        console.error(`not ok - ${name}\n${e.stack}`);
        process.exitCode = 1;
    }
}

function entry(resText, opts = {}) {
    const request = { method: 'POST', url: opts.url || HOST, httpVersion: 'HTTP/1.1', headers: [], queryString: [],
        cookies: [], headersSize: -1, bodySize: 0 };
    if (opts.form !== undefined) request.postData = { mimeType: 'application/x-www-form-urlencoded', text: opts.form };
    return {
        startedDateTime: '2026-01-01T00:00:00.000Z', time: 1, request,
        response: { status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: [], cookies: [],
            content: { size: resText.length, mimeType: 'application/json', text: resText },
            redirectURL: '', headersSize: -1, bodySize: -1 },
        cache: {}, timings: { send: 0, wait: 1, receive: 0 },
    };
}

/** Scrub the entries, and verify both the raw capture and the result. */
function run(entries, projectPolicy) {
    const tmp = makeTempRepo('scrub-unnamed-');
    try {
        if (projectPolicy) fs.writeFileSync(path.join(tmp, '.har-policy.project.json'), JSON.stringify(projectPolicy));
        const dir = path.join(tmp, '.har-captures', 'c');
        fs.mkdirSync(dir, { recursive: true });
        const profile = path.join(tmp, '.har-profile.json');
        fs.writeFileSync(profile, JSON.stringify({ salt: 'scrub-unnamed-text-salt', literals: {} }));
        const raw = path.join(dir, 'raw.har');
        const out = path.join(dir, 'scrubbed.har');
        fs.writeFileSync(raw, JSON.stringify({ log: { version: '1.2', creator: { name: 't', version: '1' }, entries } }));
        const node = (...args) => spawnSync(process.execPath, args, { encoding: 'utf8' });
        const scrub = node(SANITIZE, '--in', raw, '--out', out, '--subs', path.join(dir, 'subs.json'),
            '--pii-subs', path.join(dir, 'pii-subs.json'), '--profile', profile, '--fixed-time', '2026-01-01T00:00:00.000Z');
        assert.strictEqual(scrub.status, 0, scrub.stderr);
        return {
            stderr: scrub.stderr,
            entries: JSON.parse(fs.readFileSync(out, 'utf8')).log.entries,
            rawGate: node(VERIFY, '--in', raw, '--profile', profile),
            gate: node(VERIFY, '--in', out, '--profile', profile),
        };
    } finally {
        fs.rmSync(tmp, { recursive: true, force: true });
    }
}
const text = (e) => e.response.content.text;
const body = (e) => JSON.parse(text(e));

// --- 1. Every place with no name of its own ---------------------------------
test('1. a title, a place, a name and speech in lists are replaced, and the shape stays', () => {
    const r = run([entry(JSON.stringify([['Quarterly planning', 'Zorbton', 41.5, true, null, ['Zorblat Quux', ['so we agreed to ship']]]]))]);
    const [[title, place, lat, flag, none, [name, [speech]]]] = body(r.entries[0]);
    for (const v of [title, place, name, speech]) assert.ok(FAKE.test(v), v);
    assert.deepStrictEqual([lat, flag, none], [41.5, true, null]);
});

test('1. an all-digit key is a position, not a name', () => {
    const r = run([entry(JSON.stringify({ 7: 'Zorblat Quux', 12: ['team offsite'] }))]);
    // A list held by a digit key is held by a position too.
    assert.ok(FAKE.test(body(r.entries[0])['7']));
    assert.ok(FAKE.test(body(r.entries[0])['12'][0]));
});

test('1. a guarded body and the JSON document nested in it are both read', () => {
    const frame = [['wrb.fr', 'MkEWBc', JSON.stringify([['Zorblat Quux', 'en']]), null, 'generic']];
    const r = run([entry(`)]}'\n\n${JSON.stringify(frame)}`)]);
    const out = JSON.parse(text(r.entries[0]).slice(5));
    assert.deepStrictEqual([out[0][0], out[0][1], out[0][4]], ['wrb.fr', 'MkEWBc', 'generic']);
    const [[name, lang]] = JSON.parse(out[0][2]);
    assert.ok(FAKE.test(name));
    assert.strictEqual(lang, 'en');
});

test('1. a streamed answer is read frame by frame, past the lengths between them', () => {
    const one = JSON.stringify([['wrb.fr', 'MkEWBc', JSON.stringify([['Zorblat Quux', { a: 1 }]]), null, 'generic']]);
    const two = JSON.stringify([['wrb.fr', 'wTFhgc', JSON.stringify(['team offsite']), null, 'generic']]);
    const r = run([entry(`)]}'\n\n${one.length}\n${one}\n${two.length}\n${two}\n`)]);
    const lines = text(r.entries[0]).split('\n');
    assert.deepStrictEqual([lines[0], lines[2], lines[4]], [")]}'", String(one.length), String(two.length)]);
    const [[name, held]] = JSON.parse(JSON.parse(lines[3])[0][2]);
    assert.ok(FAKE.test(name), name);
    assert.deepStrictEqual(held, { a: 1 });
    assert.ok(FAKE.test(JSON.parse(JSON.parse(lines[5])[0][2])[0]), lines[5]);
    assert.notStrictEqual(r.rawGate.status, 0);
    assert.strictEqual(r.gate.status, 0, r.gate.stderr);
});

test('1. JSON lists in a form field and in the query are replaced', () => {
    const list = JSON.stringify([[['di', JSON.stringify(['Zorblat Quux'])]]]);
    const r = run([entry('[]', { url: `${HOST}?q=${encodeURIComponent('["team offsite"]')}`, form: `f.req=${encodeURIComponent(list)}&page=1` })]);
    const { request } = r.entries[0];
    const form = new URLSearchParams(request.postData.text);
    const [[[code, inner]]] = JSON.parse(form.get('f.req'));
    assert.strictEqual(code, 'di');
    assert.ok(FAKE.test(JSON.parse(inner)[0]), inner);
    assert.strictEqual(form.get('page'), '1');
    assert.ok(FAKE.test(JSON.parse(new URL(request.url).searchParams.get('q'))[0]), request.url);
    assert.notStrictEqual(r.rawGate.status, 0);
    assert.strictEqual(r.gate.status, 0, r.gate.stderr);
});

test('1. an item left out does not end the walk', () => {
    const r = run([entry(')]}\'\n[["di",,["Zorblat Quux"]],["team offsite",]]')]);
    assert.ok(!/Zorblat|offsite/.test(text(r.entries[0])), text(r.entries[0]));
    assert.notStrictEqual(r.rawGate.status, 0);
    assert.strictEqual(r.gate.status, 0, r.gate.stderr);
});

// --- 2. A named place ---------------------------------------------------------
test('2. text under a field name, or in the list a name holds, is left to the other controls', () => {
    const named = { heading: 'team offsite', tags: ['two words'], rows: [{ note: 'more words' }] };
    const r = run([entry(JSON.stringify(named))]);
    assert.deepStrictEqual(body(r.entries[0]), named);
    assert.strictEqual(r.rawGate.status, 0, r.rawGate.stderr);
});

test('2. a list inside a named list has no name again', () => {
    const r = run([entry(JSON.stringify({ rows: [['Zorblat Quux']] }))]);
    assert.ok(FAKE.test(body(r.entries[0]).rows[0][0]));
});

test('2. words of a script are not enrolled, so they are not swept from the capture', () => {
    const script = 'var w = ["Prandlewidget", "two words here"];';
    const r = run([entry(script), entry(JSON.stringify({ label: 'Prandlewidget' }))]);
    assert.strictEqual(text(r.entries[0]), script);
    assert.deepStrictEqual(body(r.entries[1]), { label: 'Prandlewidget' });
});

// --- 3. Codes stay --------------------------------------------------------------
test('3. codes, ids, numbers and addresses stay', () => {
    const codes = ['USD', 'en', 'en-US', 'wrb.fr', 'di', 'af.httprm', 'generic', 'MkEWBc', 'getItems', 'snake_case',
        '2026-01-01T10:00:00Z', '10:45', '1234', 'https://www.example.test/a', 'POST', 'x', ''];
    const r = run([entry(JSON.stringify([codes]))]);
    assert.deepStrictEqual(body(r.entries[0])[0], codes);
    assert.strictEqual(r.rawGate.status, 0, r.rawGate.stderr);
});

test('3. a lone word in ordinary writing is text in any script', () => {
    for (const word of ['Zorbton', 'hello', 'world,', 'McZorb', "O'Zorb", "don't", 'Zorb-Quux', '\u6771\u4eac', 'MEETING', '(Work)',
        '\u660e\u65e5\u3001\u4f1a\u8b70\u3002']) {
        assert.ok(harShapes.isUnnamedText(word), word);
    }
});

// --- 4. The gate ---------------------------------------------------------------------
test('4. the gate refuses the raw capture by kind, never printing the text, and passes the scrubbed one', () => {
    const r = run([entry(JSON.stringify([['Quarterly planning']]))]);
    assert.notStrictEqual(r.rawGate.status, 0);
    const said = r.rawGate.stdout + r.rawGate.stderr;
    assert.ok(said.includes('unnamed-text'), said);
    assert.ok(!said.includes('Quarterly'), said);
    assert.strictEqual(r.gate.status, 0, r.gate.stderr);
});

test('4. a body the walk cannot finish is reported, never silent', () => {
    let deep = '"Zorblat Quux"';
    for (let i = 0; i < 70; i++) deep = `[1,${deep}]`;
    const r = run([entry(deep)]);
    assert.ok(/not structurally walked/.test(r.stderr), r.stderr);
    assert.strictEqual(r.gate.status, 4, r.gate.stderr);
});

test('4. text after a syntax error is reported by both engines, never silent', () => {
    for (const raw of ['[[NaN,"Zorblat Quux"]]', ")]}'\n\n9\n[[1,2]]\n7\nxx\n20\n[[\"Zorblat Quux\"]]"]) {
        const r = run([entry(raw)]);
        assert.ok(/not structurally walked/.test(r.stderr), r.stderr);
        assert.strictEqual(r.gate.status, 4, r.gate.stderr);
        assert.strictEqual(run([entry(raw.replace('Zorblat Quux', 'USD'))]).gate.status, 0, 'codes only');
    }
});

test('4. a very long string past the budget is read without overflowing', () => {
    assert.ok(harShapes.unnamedTextInRawText(`["${'ab '.repeat(3200000)}"]`));
    assert.ok(!harShapes.unnamedTextInRawText(`["${'ab'.repeat(3200000)}"]`));
});

test('4. one word in the document nested past a broken frame is reported', () => {
    const payload = (word) => `)]}'\n\n9\n[[1,2]]\n7\nxx\n${JSON.stringify([['wrb.fr', 'MkEWBc', JSON.stringify([[word, 'en']])]])}`;
    assert.strictEqual(run([entry(payload('Zorblat'))]).gate.status, 4);
    assert.strictEqual(run([entry(payload('USD'))]).gate.status, 0);
});

test('4. a broken list in a form value is reported', () => {
    const r = run([entry('{}', { form: `f.req=${encodeURIComponent('[[NaN,"Zorblat Quux"]]')}` })]);
    assert.ok(/not structurally walked/.test(r.stderr), r.stderr);
    assert.strictEqual(r.gate.status, 4, r.gate.stderr);
});

test('4. a whole transcript in a list is replaced, and never printed', () => {
    const r = run([entry(JSON.stringify([['wrb.fr', 'zorblat agreed planning '.repeat(5000)]]))]);
    assert.ok(FAKE.test(body(r.entries[0])[0][1]));
    assert.ok(!r.stderr.includes('zorblat'), 'the text was printed');
    assert.match(r.stderr, /NOTE -- 1 text\(s\) with no field name/);
});

test('4. a made-up city swept into a list is replaced again, so the body is not blunted', () => {
    const r = run([entry('{"city":"ZORB"}'), entry('[["ZORB",1,"wrb.fr"]]')]);
    const [[city, one, code]] = body(r.entries[1]);
    assert.ok(FAKE.test(city), city);
    assert.deepStrictEqual([one, code], [1, 'wrb.fr']);
    assert.strictEqual(r.gate.status, 0, r.gate.stderr);
});

test('4. an operator literal written into a list passes the gate', () => {
    assert.ok(!harShapes.isUnnamedText('<OperatorName>'));
});

test('4. past the sweep limit every text is still replaced where it stands, and the scrub says so', () => {
    const many = Array.from({ length: 5003 }, (_, i) => `Quarterly planning ${i}`);
    const r = run([entry(JSON.stringify([many]))]);
    assert.ok(body(r.entries[0])[0].every((v) => FAKE.test(v)));
    assert.match(r.stderr, /NOTE -- 3 text\(s\) with no field name/);
    assert.strictEqual(r.gate.status, 0, r.gate.stderr);
});

test('4. the class can be turned off by the project', () => {
    const r = run([entry(JSON.stringify([['Quarterly planning']]))], { classes: { identity: { 'unnamed-text': 'off' } } });
    assert.strictEqual(body(r.entries[0])[0][0], 'Quarterly planning');
    assert.strictEqual(r.rawGate.status, 0, r.rawGate.stderr);
});

test('4. thousands of long texts do not exhaust the sweep, in any script', () => {
    const cjk = Array.from({ length: 5000 }, (_, i) => (String.fromCharCode(0x4e00 + i) + '\u6f22\u5b57').repeat(66));
    const r = run([entry(JSON.stringify([cjk]))]);
    assert.ok(body(r.entries[0])[0].every((v) => FAKE.test(v)));
    assert.match(r.stderr, /too long or too many/);
});

// --- 5. publicLists --------------------------------------------------------------------
test('5. a public list keeps its text; another path or host of the same capture does not', () => {
    const open = JSON.stringify([['Zorbton International', 'Quux Airways']]);
    const lists = JSON.stringify([['Quarterly planning', 'Zorblat Quux']]);
    const r = run([entry(open), entry(lists, { url: 'https://notes.example.test/private/list' }),
        entry(lists, { url: 'https://evil-notes.example.test/_/rpc/list' })], PUBLIC);
    assert.strictEqual(text(r.entries[0]), open);
    assert.ok(body(r.entries[1])[0].every((v) => FAKE.test(v)));
    assert.ok(body(r.entries[2])[0].every((v) => FAKE.test(v)));
    assert.strictEqual(r.gate.status, 0, r.gate.stderr);
});

test('5. a path that climbs out of the prefix is not public', () => {
    const policy = { publicLists: PUBLIC.publicLists };
    assert.ok(harPolicy.isPublicList(policy, HOST));
    assert.ok(!harPolicy.isPublicList(policy, 'https://notes.example.test/_/rpc/../../private'));
    assert.ok(!harPolicy.isPublicList(policy, 'https://notes.example.test:8443/_/rpc/list'), 'another port is another site');
    assert.ok(!harPolicy.isPublicList(policy, 'not an address'));
    assert.ok(!harPolicy.isPublicList(policy, undefined));
});

test('5. text that is private in one list is swept from a public one', () => {
    const lists = JSON.stringify([['Quarterly planning']]);
    const r = run([entry(lists), entry(lists, { url: 'https://notes.example.test/private/list' })], PUBLIC);
    assert.ok(FAKE.test(body(r.entries[0])[0][0]), text(r.entries[0]));
});

// --- 6. The policy refuses a wide entry ---------------------------------------------------
test('6. an entry needs an exact host, a path and a reason', () => {
    const good = PUBLIC.publicLists[0];
    const bad = [{ host: '*.example.test' }, { host: '' }, { pathPrefix: '/' }, { pathPrefix: '_/rpc/' }, { pathPrefix: '/_/rpc' },
        { reason: ' ' }, { reason: undefined }, { extra: 1 }];
    const tmp = makeTempRepo('unnamed-policy-');
    try {
        const load = (list) => {
            fs.writeFileSync(path.join(tmp, '.har-policy.project.json'), JSON.stringify({ publicLists: list }));
            return harPolicy.loadPolicy({ policyPath: path.join(tmp, '.har-policy.project.json') });
        };
        assert.strictEqual(load([good]).publicLists.length, 1);
        for (const change of bad) {
            assert.throws(() => load([{ ...good, ...change }]), harPolicy.PolicyError, JSON.stringify(change));
        }
    } finally {
        fs.rmSync(tmp, { recursive: true, force: true });
    }
});

// --- 7. Linear -------------------------------------------------------------------------------
test('7. near-miss words and long text are read without backtracking', () => {
    const start = process.hrtime.bigint();
    for (const s of [`${'a'.repeat(63)}1`, `${'a-'.repeat(31)}1`, `${'Aa'.repeat(31)}1`, `${'Aaa'.repeat(21)}1`]) {
        for (let i = 0; i < 2000; i++) harShapes.isUnnamedText(s);
    }
    harShapes.isUnnamedText('a '.repeat(2000000));
    assert.ok(Number(process.hrtime.bigint() - start) / 1e6 < 3000);
});

console.log(`${passed} passed`);
