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

// `at` is the exception: a common word and JSON key, so it is secret only as a
// field of a urlencoded REQUEST body, never as a name anywhere else.
const GENERAL_CSRF_FIELDS = CSRF_FIELDS.filter((f) => f !== 'at');

test('the general CSRF field names are known secret fields, matched whole', () => {
    for (const name of GENERAL_CSRF_FIELDS) {
        assert.strictEqual(secrets.isKnownSecretField(name), true, `'${name}' is not a known secret field`);
        assert.strictEqual(secrets.isKnownSecretField(name.toUpperCase()), true, `'${name}' is not case-insensitive`);
    }
    for (const benign of ['attr', 'format', 'cat', 'data', 'at_home', 'my_csrf_token_hint']) {
        assert.strictEqual(secrets.isKnownSecretField(benign), false, `'${benign}' matched as a substring`);
    }
});

test('at is NOT a secret name outside a form body', () => {
    assert.strictEqual(secrets.isKnownSecretField('at'), false,
        '`at` is a general secret name, so every JSON "at" key and ?at= query is replaced');
});

test('detect-auth reads the same one list as the scrubber', () => {
    const shared = require(path.join(__dirname, 'csrf-form-fields.js')).CSRF_FORM_FIELD_NAMES;
    const detect = require(path.join(__dirname, 'detect-auth.js')).CSRF_FORM_FIELD_NAMES;
    assert.deepStrictEqual([...detect].sort(), [...shared].sort(), 'detect-auth and the scrub disagree');
    assert.deepStrictEqual([...shared].sort(), [...CSRF_FIELDS].sort(), 'the shared list changed');
    const src = fs.readFileSync(path.join(__dirname, 'detect-auth.js'), 'utf8');
    assert.ok(/require\([^)]*csrf-form-fields\.js/.test(src),
        'detect-auth.js keeps its own copy of the list instead of importing csrf-form-fields.js');
});

test('a project vetoing AT in notSecretFields is reported as a loosening', () => {
    const policyModule = require(path.join(__dirname, 'har-policy.js'));
    const dir = path.join(tmp, 'veto');
    fs.mkdirSync(dir, { recursive: true });
    const p = path.join(dir, '.har-policy.project.json');
    fs.writeFileSync(p, JSON.stringify({ schemaVersion: 1, notSecretFields: ['AT'] }));
    const policy = policyModule.loadPolicy({ policyPath: p });
    assert.deepStrictEqual([...policy.loosenedSecretNames], ['AT']);
    assert.ok(!policy.formSecretFields.map((n) => n.toLowerCase()).includes('at'), 'the veto did not remove at');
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

test('at outside a urlencoded request body is left alone', () => {
    const STAMP = '2026-12-05T10:00:00.000Z';
    const QUERY_AT = 'SyntheticQueryAtValue0123456789';
    const JS = 'function t(){this.at=Date.now();return this.at}';
    const har = makeHar('f.req=%5B%5D&hl=en');
    const entry = har.log.entries[0];
    entry.request.url = `${BATCH_URL}&at=${QUERY_AT}`;
    entry.request.queryString = [{ name: 'at', value: QUERY_AT }];
    entry.response.content = { size: 1, mimeType: 'application/json', text: JSON.stringify({ at: STAMP, n: 1 }) };
    har.log.entries.push(JSON.parse(JSON.stringify(entry)));
    har.log.entries[1].request.method = 'GET';
    delete har.log.entries[1].request.postData;
    har.log.entries[1].response.content = { size: 1, mimeType: 'text/javascript', text: JS };
    const { text } = scrub('at-elsewhere', har);
    assert.ok(text.includes(`\\"at\\":\\"${STAMP}\\"`), 'a JSON "at" timestamp in a response was replaced');
    assert.ok(text.includes(QUERY_AT), 'a ?at= query value was replaced');
    assert.ok(text.includes(JS), 'script text `this.at=Date.now()` was rewritten');
});

test('a JSON body "at" key is not read as a form field', () => {
    const har = makeHar(JSON.stringify({ at: 'SyntheticJsonBodyAt0123456789' }));
    har.log.entries[0].request.postData.mimeType = 'application/json';
    const { text, output } = scrub('json-body-at', har);
    assert.ok(text.includes('SyntheticJsonBodyAt0123456789'), 'a JSON request body "at" was replaced');
    assert.strictEqual(runNode(verify, ['--in', output]).code, 0, 'the gate reported a JSON body "at"');
});

test('a secret JSON field holding an escaped quote is replaced whole', () => {
    const har = makeHar('x=1');
    har.log.entries[0].response.content = { size: 1, mimeType: 'application/json',
        text: '{"csrf_token":"he said \\"hi\\" SyntheticEscapedCsrf0123","n":1}' };
    const { text } = scrub('escaped-quote', har);
    assert.ok(!text.includes('SyntheticEscapedCsrf0123'), 'the tail of an escaped-quote secret survived');
});

// #184: a value class of [^"]* stops at the backslash of \" and closes the string
// early, so the body no longer parses and the tail survives. Every JSON string
// escape (\" \\ \uXXXX) must stay inside the replaced value.
test('a secret JSON field with \\" \\\\ and \\u escapes still parses after the scrub, and none of it survives', () => {
    const har = makeHar('x=1');
    const body = '{"lsd":"SynthHeadLsd0123 \\"q\\" SynthMidLsd4567 \\\\ \\u0041 SynthTailLsd89ab","n":1}';
    assert.doesNotThrow(() => JSON.parse(body), 'fixture is not valid JSON');
    har.log.entries[0].response.content = { size: body.length, mimeType: 'application/json', text: body };
    const { text } = scrub('escaped-all', har);
    const content = JSON.parse(text).log.entries[0].response.content.text;
    let parsed;
    assert.doesNotThrow(() => { parsed = JSON.parse(content); }, 'the scrubbed body no longer parses');
    assert.strictEqual(parsed.n, 1, 'a neighbouring field changed');
    for (const part of ['SynthHeadLsd0123', 'SynthMidLsd4567', 'SynthTailLsd89ab']) {
        assert.ok(!text.includes(part), 'part of the escaped secret value survived');
    }
});

for (const field of GENERAL_CSRF_FIELDS) {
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
    assert.ok(/^\s*- known-secret: at\s*$/m.test(report), 'the gate failed without a known-secret finding for at');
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
