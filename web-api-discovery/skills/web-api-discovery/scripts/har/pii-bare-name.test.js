#!/usr/bin/env node
// Behavior test for issue #78, item 1 -- a bare `name` field enrolled
// everything as a person's name.
//
// Zero-dep, runs with `node pii-bare-name.test.js`.
//
// THE DEFECT. `name` was an exact person-name field. On one signed-out
// capture it made 11,361 of 11,745 person-name detections: ad slots, tags,
// HAR-style `{name, value}` pairs, ten single letters. Each value was then
// replaced as a word everywhere in the capture -- headers, scripts, styles.
//
// THE DECISION (owner, 2026-12-01): drop bare `name`, keep the qualified
// forms. A real name sent only as `{"user": {"name": ...}}` is no longer
// found by its field; the operator's own name is still caught as a literal.
//
// PINNED, end to end: a value under bare `name` (any letter case, any
// nesting, in a `{name, value}` pair) is not enrolled, so its echoes in a
// header, a script and a style come back byte-identical; the same kind of
// value under a qualified name field is still replaced wherever it travels.

'use strict';

const assert = require('assert');
const fs = require('fs');
const path = require('path');
const { spawnSync } = require('child_process');
const { makeTempRepo } = require(path.join(__dirname, 'har-test-repo.test-support.js'));

const SANITIZE = path.join(__dirname, 'sanitize-har.js');

let passed = 0;
function test(name, fn) {
    try { fn(); passed++; console.log(`ok - ${name}`); } catch (e) {
        console.error(`not ok - ${name}\n${e.stack}`);
        process.exitCode = 1;
    }
}

// Words a slot or tag carries, made up so no other detector knows them.
const BARE = ['Zorvexslot', 'Quimbletag', 'Prandlewidget', 'Tobbinrail'];
// Names under qualified fields: still a person's name.
const QUALIFIED = { firstName: 'Vellamira', last_name: 'Orrinwick', displayName: 'Tessaly', 'given-name': 'Brannoch' };

function entry(url, { reqHeaders = [], resText = '{}', mimeType = 'application/json' } = {}) {
    return {
        startedDateTime: '2026-01-01T00:00:00.000Z', time: 1, cache: {}, timings: { send: 0, wait: 1, receive: 0 },
        request: { method: 'GET', url, httpVersion: 'HTTP/1.1', headers: reqHeaders, queryString: [], cookies: [], headersSize: -1, bodySize: 0 },
        response: { status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: [], cookies: [],
            content: { size: resText.length, mimeType, text: resText }, redirectURL: '', headersSize: -1, bodySize: -1 },
    };
}

const enrol = entry('https://a.test/config', { resText: JSON.stringify({
    slots: [{ name: BARE[0] }, { Name: BARE[1] }],
    nested: { deep: { NAME: BARE[2] } },
    pairs: [{ name: BARE[3], value: '1' }],
    user: QUALIFIED,
}) });
const all = [...BARE, ...Object.values(QUALIFIED)];
const echoes = [
    entry('https://a.test/page', { reqHeaders: [{ name: 'X-Echo', value: all.join(' ') }] }),
    entry('https://a.test/app.js', { mimeType: 'application/javascript', resText: `var w = [${all.map((w) => `"${w}"`).join(', ')}];` }),
    entry('https://a.test/app.css', { mimeType: 'text/css', resText: all.map((w) => `.c-${w} { content: "${w}"; }`).join('\n') }),
];

const tmp = makeTempRepo('pii-bare-name-');
let text;
try {
    const dir = path.join(tmp, '.har-captures', 'c');
    fs.mkdirSync(dir, { recursive: true });
    const profile = path.join(tmp, '.har-profile.json');
    fs.writeFileSync(profile, JSON.stringify({ salt: 'bare-name-salt', literals: {} }));
    const raw = path.join(dir, 'raw.har');
    fs.writeFileSync(raw, JSON.stringify({ log: { version: '1.2', creator: { name: 't', version: '1' }, entries: [enrol, ...echoes] } }));
    const out = path.join(dir, 'scrubbed.har');
    const r = spawnSync(process.execPath, [SANITIZE, '--in', raw, '--out', out, '--subs', path.join(dir, 's.json'),
        '--pii-subs', path.join(dir, 'p.json'), '--profile', profile, '--fixed-time', '2026-01-01T00:00:00.000Z'], { encoding: 'utf8' });
    assert.strictEqual(r.status, 0, `scrub failed:\n${r.stderr}`);
    text = fs.readFileSync(out, 'utf8');
} finally {
    fs.rmSync(tmp, { recursive: true, force: true });
}
const count = (s, w) => s.split(w).length - 1;
const rawText = JSON.stringify({ entries: [enrol, ...echoes] });

test('a value under bare name, in any case or nesting, is not enrolled: every echo stays', () => {
    for (const w of BARE) {
        assert.ok(count(text, w) >= 4, `${w} was replaced somewhere: ${count(text, w)} left of ${count(rawText, w)}`);
    }
});

test('a value under a qualified name field is still replaced everywhere', () => {
    for (const [field, w] of Object.entries(QUALIFIED)) {
        assert.strictEqual(count(text, w), 0, `${field}: ${count(text, w)} occurrence(s) survived`);
    }
});

console.log(`\n${passed} passed`);
