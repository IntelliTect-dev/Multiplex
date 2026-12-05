#!/usr/bin/env node
// Behavior tests for issue #280: a CSRF / XSRF token carried as a FORM FIELD
// survived the scrub and the leak gates.
//
// Google's WIZ `batchexecute` endpoint posts its XSRF token as the urlencoded
// field `at` (`f.req=...&at=<token>%3A<ms>&`). No name list carried `at`, and
// the token is not JWT-, hex- or bearer-shaped, so sanitize-har.js left it in
// `postData.text` and `postData.params[]` and both gates (verify-scrub.js and
// verify-har-reference.js) passed the file.
//
// Zero-dep, runs with `node scrub-csrf-form-fields.test.js`. Every value is
// synthetic, and no assertion message prints a detected value.

'use strict';

const assert = require('assert');
const fs = require('fs');
const path = require('path');
const { execFileSync } = require('child_process');

const secrets = require(path.join(__dirname, 'har-secrets.js'));
const { makeTempRepo } = require(path.join(__dirname, 'har-test-repo.test-support.js'));

const sanitize = path.join(__dirname, 'sanitize-har.js');
const verify = path.join(__dirname, 'verify-scrub.js');
const verifyRef = path.join(__dirname, 'verify-har-reference.js');

const tmp = makeTempRepo('scrub-csrf-form-fields-');
const FORM = 'application/x-www-form-urlencoded;charset=UTF-8';

// Shaped like the real token: <token>:<13-digit ms>, colon percent-encoded on the wire.
const XSRF = 'AFakeXsrfTokenSynthetic0123456789abcd:1700000000000';
const XSRF_WIRE = encodeURIComponent(XSRF);
const FREQ = '%5B%5B%5B%22abc123%22%2C%22%5B%5D%22%2Cnull%2C%22generic%22%5D%5D%5D';
const BATCH_BODY = `f.req=${FREQ}&at=${XSRF_WIRE}&`;
const BATCH_URL = 'https://example.test/_/Svc/data/batchexecute?rpcids=abc123&rt=c';

function runNode(script, args, cwd) {
    try {
        const out = execFileSync(process.execPath, [script, ...args], {
            encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'], cwd: cwd || tmp,
        });
        return { code: 0, stdout: out, stderr: '' };
    } catch (e) {
        return { code: e.status ?? 1, stdout: e.stdout?.toString() ?? '', stderr: e.stderr?.toString() ?? '' };
    }
}

function makeHar(text, params) {
    const postData = { mimeType: FORM, text };
    if (params) postData.params = params;
    return {
        log: {
            version: '1.2',
            creator: { name: 'test', version: '1' },
            entries: [{
                startedDateTime: '2026-01-01T00:00:00.000Z',
                time: 1,
                request: {
                    method: 'POST', url: BATCH_URL, httpVersion: 'HTTP/1.1',
                    headers: [{ name: 'Content-Type', value: FORM }], queryString: [], cookies: [],
                    headersSize: -1, bodySize: text.length, postData,
                },
                response: {
                    status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: [], cookies: [],
                    content: { size: 2, mimeType: 'application/json', text: '[]' },
                    redirectURL: '', headersSize: -1, bodySize: 2,
                },
                cache: {}, timings: { send: 0, wait: 1, receive: 0 },
            }],
        },
    };
}

function writeHar(dir, name, content) {
    fs.mkdirSync(dir, { recursive: true });
    const p = path.join(dir, `${name}.har`);
    fs.writeFileSync(p, JSON.stringify(content, null, 2));
    return p;
}

function writeProfile() {
    const p = path.join(tmp, '.har-profile.json');
    fs.writeFileSync(p, JSON.stringify({ salt: 'test-salt', literals: {} }, null, 2));
    return p;
}

function scrub(name, har) {
    const harIn = writeHar(path.join(tmp, 'raw', name), name, har);
    const outDir = path.join(tmp, 'scrubbed', name);
    fs.mkdirSync(outDir, { recursive: true });
    const harOut = path.join(outDir, `${name}.har`);
    const s = runNode(sanitize, ['--in', harIn, '--out', harOut, '--subs', path.join(tmp, `${name}.subs.json`),
        '--profile', writeProfile(), '--fixed-time', '2026-01-01T00:00:00.000Z']);
    assert.strictEqual(s.code, 0, `${name}: sanitize-har failed: ${s.stderr || s.stdout}`);
    return { text: fs.readFileSync(harOut, 'utf8'), rawPath: harIn, output: harOut, outDir };
}

let failures = 0;
function test(name, fn) {
    try { fn(); console.log(`ok - ${name}`); } catch (e) {
        failures++;
        console.log(`not ok - ${name}\n  ${e.message.split('\n').join('\n  ')}`);
    }
}

// Written out longhand: reading the list back from the module under test
// would compare it to itself.
const CSRF_FIELDS = ['at', 'authenticity_token', 'csrfmiddlewaretoken', '_csrf', 'csrf_token'];

test('every form-body CSRF field name is a known secret field, matched whole', () => {
    for (const name of CSRF_FIELDS) {
        assert.strictEqual(secrets.isKnownSecretField(name), true, `'${name}' is not a known secret field`);
        assert.strictEqual(secrets.isKnownSecretField(name.toUpperCase()), true, `'${name}' is not case-insensitive`);
    }
    for (const benign of ['attr', 'format', 'cat', 'data', 'at_home', 'my_csrf_token_hint']) {
        assert.strictEqual(secrets.isKnownSecretField(benign), false, `'${benign}' matched as a substring`);
    }
});

test('the batchexecute at= token is replaced in postData.text and postData.params', () => {
    const { text } = scrub('batchexecute', makeHar(BATCH_BODY,
        [{ name: 'f.req', value: decodeURIComponent(FREQ) }, { name: 'at', value: XSRF }]));
    assert.ok(!text.includes(XSRF), 'the XSRF token survived the scrub in its decoded spelling');
    assert.ok(!text.includes(XSRF_WIRE), 'the XSRF token survived the scrub in its wire spelling');
    assert.ok(!text.includes('AFakeXsrfTokenSynthetic'), 'part of the XSRF token survived the scrub');
    assert.ok(text.includes(`f.req=${FREQ}`), 'the f.req payload was damaged by the redaction');
    assert.ok(/&at=[^&"]+&/.test(text), 'the at= field itself was dropped instead of its value replaced');
});

for (const field of CSRF_FIELDS.filter((f) => f !== 'at')) {
    test(`the ${field} form field is replaced`, () => {
        const token = `SyntheticCsrfFixture-${field}-0123456789`;
        const { text } = scrub(`form-${field}`, makeHar(`name=x&${field}=${encodeURIComponent(token)}`,
            [{ name: 'name', value: 'x' }, { name: field, value: token }]));
        assert.ok(!text.includes(token), `the ${field} value survived the scrub`);
    });
}

test('fields that merely contain "at" are left alone', () => {
    const body = 'attr=keepme-attr-value-123&format=keepme-format-value-123&cat=keepme-cat-value-123';
    const { text } = scrub('benign', makeHar(body));
    for (const v of ['keepme-attr-value-123', 'keepme-format-value-123', 'keepme-cat-value-123']) {
        assert.ok(text.includes(v), 'a field that only contains "at" was redacted');
    }
});

test('verify-scrub fails on an unscrubbed at= token, names the field, and passes the scrubbed file', () => {
    const { rawPath, output } = scrub('gate-scrub', makeHar(BATCH_BODY,
        [{ name: 'at', value: XSRF }]));
    const bad = runNode(verify, ['--in', rawPath]);
    assert.notStrictEqual(bad.code, 0, 'verify-scrub passed a capture carrying a live XSRF form field');
    const report = `${bad.stdout}${bad.stderr}`;
    assert.ok(/\bat\b/.test(report), 'the gate failed without naming the at field');
    assert.ok(!report.includes(XSRF) && !report.includes(XSRF_WIRE), 'the gate printed the token');
    const good = runNode(verify, ['--in', output]);
    assert.strictEqual(good.code, 0, `verify-scrub flagged the scrubber's own fake: ${good.stderr || good.stdout}`);
});

test('verify-har-reference fails on an unscrubbed at= token and passes the scrubbed reference', () => {
    const { rawPath, outDir } = scrub('gate-ref', makeHar(BATCH_BODY));
    const bad = runNode(verifyRef, ['--dir', path.dirname(rawPath)], path.dirname(rawPath));
    assert.strictEqual(bad.code, 3, `verify-har-reference did not fail on the raw at= token: ${bad.stderr || bad.stdout}`);
    const report = `${bad.stdout}${bad.stderr}`;
    assert.ok(!report.includes(XSRF) && !report.includes(XSRF_WIRE), 'the gate printed the token');
    const good = runNode(verifyRef, ['--dir', outDir], outDir);
    assert.strictEqual(good.code, 0, `verify-har-reference flagged the scrubber's fake: ${good.stderr || good.stdout}`);
});

if (failures > 0) {
    console.log(`\n${failures} test(s) failed`);
    process.exit(1);
}
console.log('\nall tests passed');
