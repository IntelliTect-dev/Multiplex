#!/usr/bin/env node
// Behavior tests for issue #223 -- the FIRST scrub of a capture was rejected by
// its own leak gate, and an identical second run passed.
//
// A credential the key-name scrub replaces at its own site (a secret field, a
// secret cookie) is remembered at the end of the run (#207), and the gate checks
// every remembered spelling of 12+ characters, or 8+ with a letter and a digit,
// as a literal. But the run's own sweep of that credential acts only on
// originals of 16+ characters (`MIN_SWEEPABLE_LENGTH`), so a copy of an 8-15
// character credential elsewhere in the capture -- echoed in a body, carried in
// a URL -- stood. The gate then found it. A second run loaded the store and swept
// it as a remembered value, which is why it passed.
//
// WHAT IS PINNED: one run is enough. A credential this run replaces is swept
// everywhere in this run's output, as the next run would sweep it, so the leak
// gate passes the first time and the value is nowhere in the output.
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

// Under the sweep's 16-character floor, over the gate's literal floor.
const PASSWORD = 'Pw12345678x';
const COOKIE = 'Ck9876543210zz';
const VALUES = [PASSWORD, COOKIE];

let passed = 0;
function test(name, fn) {
    try { fn(); passed++; console.log(`ok - ${name}`); } catch (e) {
        console.error(`not ok - ${name}\n${e.stack}`);
        process.exitCode = 1;
    }
}

function entry(url, { reqText, resText = '{}', cookie } = {}) {
    const request = { method: reqText ? 'POST' : 'GET', url, httpVersion: 'HTTP/1.1',
        headers: cookie ? [{ name: 'Cookie', value: cookie }] : [], queryString: [],
        cookies: cookie ? cookie.split('; ').map((p) => ({ name: p.split('=')[0], value: p.split('=')[1] })) : [],
        headersSize: -1, bodySize: 0 };
    if (reqText !== undefined) request.postData = { mimeType: 'application/json', text: reqText };
    return {
        startedDateTime: '2026-01-01T00:00:00.000Z', time: 1, request,
        response: { status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: [], cookies: [],
            content: { size: resText.length, mimeType: 'application/json', text: resText },
            redirectURL: '', headersSize: -1, bodySize: -1 },
        cache: {}, timings: { send: 0, wait: 1, receive: 0 },
    };
}

function project() {
    const root = makeTempRepo('first-scrub-');
    fs.appendFileSync(path.join(root, '.gitignore'), '.har-remembered.json\n');
    fs.writeFileSync(path.join(root, '.har-profile.json'), JSON.stringify({ salt: 'first-scrub-salt', literals: {} }));
    return root;
}

function scrubAndGate(root, entries) {
    const dir = path.join(root, '.har-captures', 'www.a.test', 's1');
    fs.mkdirSync(dir, { recursive: true });
    const raw = path.join(dir, 'raw.har');
    fs.writeFileSync(raw, JSON.stringify({ log: { version: '1.2', creator: { name: 't', version: '1' }, entries } }));
    const out = path.join(dir, 'scrubbed.har');
    const profile = path.join(root, '.har-profile.json');
    const s = spawnSync(process.execPath, [SANITIZE, '--in', raw, '--out', out, '--profile', profile,
        '--fixed-time', '2026-01-01T00:00:00.000Z'], { cwd: root, encoding: 'utf8' });
    const r = { scrub: s.status, scrubErr: s.stderr, said: `${s.stdout}\n${s.stderr}` };
    if (fs.existsSync(out)) {
        r.text = fs.readFileSync(out, 'utf8');
        const v = spawnSync(process.execPath, [VERIFY, '--in', out, '--profile', profile], { cwd: root, encoding: 'utf8' });
        r.gate = v.status;
        r.gateSaid = `${v.stdout}\n${v.stderr}`;
    }
    return r;
}

const CAPTURE = () => [
    entry('https://www.a.test/api/login', { reqText: JSON.stringify({ username: 'someone', password: PASSWORD }) }),
    entry('https://www.a.test/api/echo', { resText: JSON.stringify({ note: `last value ${PASSWORD}` }) }),
    entry('https://www.a.test/api/me', { cookie: `sessionid=${COOKIE}; theme=dark` }),
    entry(`https://www.a.test/api/link?ref=${COOKIE}`),
];

test('the first scrub sweeps the credentials it replaces, and its gate passes', () => {
    const root = project();
    try {
        const r = scrubAndGate(root, CAPTURE());
        assert.strictEqual(r.scrub, 0, `sanitize-har exited ${r.scrub}`);
        for (const v of VALUES) {
            assert.ok(!r.text.includes(v), 'a credential the run replaced survived elsewhere in its output');
        }
        assert.strictEqual(r.gate, 0, `the leak gate refused the first scrub: ${r.gateSaid.split('\n').filter((l) => /leak|forbidden/.test(l)).join(' | ')}`);
        for (const v of VALUES) assert.ok(!r.said.includes(v) && !r.gateSaid.includes(v), 'a value was printed');
    } finally {
        fs.rmSync(root, { recursive: true, force: true });
    }
});

test('the swept copies take the fake the credential got at its own site', () => {
    const root = project();
    try {
        const r = scrubAndGate(root, CAPTURE());
        const entries = JSON.parse(r.text).log.entries;
        const atSite = JSON.parse(entries[0].request.postData.text).password;
        assert.ok(atSite !== PASSWORD, 'the password was not replaced at its own site');
        assert.ok(entries[1].response.content.text.includes(atSite), 'the echo did not take the same fake');
    } finally {
        fs.rmSync(root, { recursive: true, force: true });
    }
});

// Review of #223: the edge-bounded sweep declines a value glued inside a longer
// token unless it holds a letter AND a digit, while the gate checks any 12+
// spelling as a substring. The first run must carry these the way the next
// run's literal pass does.
const LETTERS = 'Opensesamekeyword';
const DIGITS = '4815162342108';

test('a 12+ all-letter or all-digit credential glued inside a longer token is gone after one run', () => {
    const root = project();
    try {
        const r = scrubAndGate(root, [
            entry('https://www.a.test/api/login', { reqText: JSON.stringify({ password: LETTERS }) }),
            entry('https://www.a.test/api/me', { cookie: `sessionid=${DIGITS}` }),
            entry('https://www.a.test/api/page', { resText: JSON.stringify({ html: `<p>${LETTERS}s</p>`, v: `v${DIGITS}x` }) }),
        ]);
        assert.strictEqual(r.scrub, 0, `sanitize-har exited ${r.scrub}`);
        assert.ok(!r.text.includes(LETTERS) && !r.text.includes(DIGITS), 'a glued credential survived the first run');
        assert.strictEqual(r.gate, 0, 'the leak gate refused the first scrub');
    } finally {
        fs.rmSync(root, { recursive: true, force: true });
    }
});

test('prose under a secret name is replaced at its site but not swept or gated elsewhere', () => {
    const root = project();
    try {
        const PROSE = 'Confirm your password';
        const r = scrubAndGate(root, [
            entry('https://www.a.test/i18n', { resText: JSON.stringify({ confirm_password: PROSE }) }),
            entry('https://www.a.test/page', { resText: JSON.stringify({ label: PROSE }) }),
        ]);
        assert.strictEqual(r.scrub, 0, `sanitize-har exited ${r.scrub}`);
        const entries = JSON.parse(r.text).log.entries;
        assert.notStrictEqual(JSON.parse(entries[0].response.content.text).confirm_password, PROSE);
        assert.strictEqual(JSON.parse(entries[1].response.content.text).label, PROSE, 'the sentence was swept elsewhere');
        assert.strictEqual(r.gate, 0, 'the gate refused prose it should not hold as a credential');
    } finally {
        fs.rmSync(root, { recursive: true, force: true });
    }
});

console.log(`first-scrub-sweeps-credentials.test.js: ${passed} passed${process.exitCode ? ', some FAILED' : ''}`);
