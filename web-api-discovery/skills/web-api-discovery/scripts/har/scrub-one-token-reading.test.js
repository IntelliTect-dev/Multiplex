#!/usr/bin/env node
// Behavior tests for issue #209 -- the two scrub walks read different token
// values, so the table held fakes the output never carried.
//
// Zero-dep, runs with `node scrub-one-token-reading.test.js`.
//
// THE DEFECT. sanitize-har.js reads the capture twice. Walk 1 runs the
// key-name and shape scrub and records each original with its fake; walk 2
// repeats it and writes the output. But walk 2 ran the harvest SWEEP first --
// every profile literal, remembered value and harvested value, in every
// spelling, base64 included -- and a token that carried one of those (an
// id_token whose payload holds the operator's own id, base64-encoded) was
// already changed when the secret scrub reached it. Walk 2 then read a
// different value and wrote a different fake. On a real capture 8 of 16
// token entries in the table held fakes that were not in the output.
//
// WHAT IS PINNED: one reading. For a token under a secret name (JSON body,
// form body, URL fragment) and a bare JWT, whose payload carries a literal:
//
//   1. every fake the substitution table records is in the output, and
//   2. no token survives, and the literal survives nowhere either.
//
// The control: the same capture with no literal in any token keeps passing
// (1) and (2), so the test is about the overlap and nothing else.
//
// Every value here is synthetic.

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

const b64url = (s) => Buffer.from(s).toString('base64').replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
function jwt(claims, n) {
    const header = b64url(JSON.stringify({ alg: 'RS256', typ: 'JWT', kid: `k${n}` }));
    const sig = b64url(`signature-bytes-for-token-number-${n}-of-this-synthetic-capture`);
    return `${header}.${b64url(JSON.stringify(claims))}.${sig}`;
}

// The operator's own identifier, as a profile literal.
const OWNER = 'owner.synthetic.7741@example.test';

function capture(withLiteral) {
    const claims = (n) => ({ iss: 'https://id.a.test', sub: `subject-${n}-qwerty`, aud: 'client-zx81',
        ...(withLiteral ? { email: OWNER } : { email: `nobody${n}@example.invalid` }), iat: 1700000000 + n });
    const t = Array.from({ length: 5 }, (_, n) => jwt(claims(n), n));
    const entry = (url, extra) => ({
        startedDateTime: '2026-01-01T00:00:00.000Z', time: 1, cache: {}, timings: { send: 0, wait: 1, receive: 0 },
        request: { method: 'GET', url, httpVersion: 'HTTP/1.1', headers: [], queryString: [], cookies: [], headersSize: -1, bodySize: 0 },
        response: { status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: [], cookies: [],
            content: { size: 2, mimeType: 'application/json', text: '{}' }, redirectURL: '', headersSize: -1, bodySize: -1 },
        ...extra,
    });
    const e0 = entry('https://id.a.test/token');
    e0.response.content.text = JSON.stringify({ access_token: t[0], id_token: t[1], token_type: 'Bearer' });
    const e1 = entry('https://id.a.test/token');
    e1.request.method = 'POST';
    e1.request.postData = { mimeType: 'application/x-www-form-urlencoded', text: `grant_type=x&id_token=${t[2]}`,
        params: [{ name: 'grant_type', value: 'x' }, { name: 'id_token', value: t[2] }] };
    const e2 = entry(`https://app.a.test/cb#access_token=${t[3]}&state=s1`);
    const e3 = entry('https://app.a.test/me');
    e3.response.content.text = JSON.stringify({ note: `session ${t[4]} ok` });
    return { tokens: t, entries: [e0, e1, e2, e3] };
}

function scrub(entries) {
    const tmp = makeTempRepo('scrub-one-token-');
    try {
        const dir = path.join(tmp, '.har-captures', 'c');
        fs.mkdirSync(dir, { recursive: true });
        const profile = path.join(tmp, '.har-profile.json');
        fs.writeFileSync(profile, JSON.stringify({ salt: 'one-token-salt', literals: { [OWNER]: '<OwnerEmail>' } }));
        const raw = path.join(dir, 'raw.har');
        fs.writeFileSync(raw, JSON.stringify({ log: { version: '1.2', creator: { name: 't', version: '1' }, entries } }));
        const out = path.join(dir, 'scrubbed.har');
        const subs = path.join(dir, 'subs.json');
        const r = spawnSync(process.execPath, [SANITIZE, '--in', raw, '--out', out, '--subs', subs,
            '--pii-subs', path.join(dir, 'pii-subs.json'), '--profile', profile,
            '--fixed-time', '2026-01-01T00:00:00.000Z'], { encoding: 'utf8' });
        assert.strictEqual(r.status, 0, `scrub failed:\n${r.stderr}`);
        return { text: fs.readFileSync(out, 'utf8'), table: JSON.parse(fs.readFileSync(subs, 'utf8')) };
    } finally {
        fs.rmSync(tmp, { recursive: true, force: true });
    }
}

/** Every fake the table records, wherever the table keeps them. */
function tableFakes(table) {
    const fakes = [];
    const visit = (node) => {
        if (typeof node === 'string') fakes.push(node.replace(/^Bearer\s+/i, ''));
        else if (Array.isArray(node)) node.forEach(visit);
        else if (node && typeof node === 'object') Object.values(node).forEach(visit);
    };
    visit(table.substitutions || table);
    return fakes;
}

for (const withLiteral of [false, true]) {
    const label = withLiteral ? 'a literal inside each token' : 'control, no literal in any token';
    const { tokens, entries } = capture(withLiteral);
    const r = scrub(entries);

    test(`1. every fake in the substitution table is in the output (${label})`, () => {
        const fakes = tableFakes(r.table).filter((f) => f.length >= 16);
        assert.ok(fakes.length >= tokens.length, `fixture: the table holds ${fakes.length} fakes`);
        const missing = fakes.filter((f) => !r.text.includes(f));
        assert.deepStrictEqual(missing.length, 0, `${missing.length} of ${fakes.length} table fakes never reach the output`);
    });

    test(`2. no token, and no literal, survives (${label})`, () => {
        tokens.forEach((t, i) => assert.ok(!r.text.includes(t), `token ${i} survived`));
        assert.ok(!r.text.includes(OWNER), 'the literal survived');
    });
}

console.log(`\n${passed} passed`);
