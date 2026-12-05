#!/usr/bin/env node
// Behavior tests for the HAR reference catalogue tooling (issue #255, Part A).
//
// A capture is the only thing in a repo that is ground truth about someone
// else's API. Keeping one is worth doing properly: the extractor produces a
// reference that can be diffed against a fresh capture, and the verifier is
// the CI gate that says the committed reference is still safe and still
// complete.
//
// Both scripts exist because the manual version of each shipped a defect:
// a reference whose request bodies had been truncated to nothing (and so
// proved nothing), and a commit message claiming "all keys preserved" that
// was false for that same file. Hence: request bodies are NEVER truncated,
// and the reference is verified by PARSING it, not by trusting the report of
// the step that produced it.
//
// Zero-dep, runs with `node har-reference.test.js`.

'use strict';

const assert = require('assert');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { execFileSync } = require('child_process');

const scriptsDir = __dirname;
const extract = path.join(scriptsDir, 'extract-har-reference.js');
const verifyRef = path.join(scriptsDir, 'verify-har-reference.js');

const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'har-reference-'));

const ACCOUNT_ID = '100000123456789';

function runNode(script, args, cwd) {
    try {
        const out = execFileSync(process.execPath, [script, ...args], {
            encoding: 'utf8', cwd, stdio: ['ignore', 'pipe', 'pipe'],
        });
        return { code: 0, stdout: out, stderr: '' };
    } catch (e) {
        return { code: e.status ?? 1, stdout: e.stdout?.toString() ?? '', stderr: e.stderr?.toString() ?? '' };
    }
}

function makeProject(name) {
    const dir = path.join(tmp, name);
    fs.mkdirSync(dir, { recursive: true });
    fs.writeFileSync(path.join(dir, '.har-profile.json'), JSON.stringify({
        salt: 'reference-test-salt',
        literals: { [ACCOUNT_ID]: '<AccountId>' },
    }, null, 2));
    return dir;
}

function entry(overrides) {
    const req = Object.assign({
        method: 'POST', url: 'https://example.invalid/api', httpVersion: 'HTTP/1.1',
        headers: [], queryString: [], cookies: [], headersSize: -1, bodySize: 0,
    }, overrides.request);
    const res = Object.assign({
        status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: [], cookies: [],
        content: { size: 2, mimeType: 'application/json', text: '{}' },
        redirectURL: '', headersSize: -1, bodySize: 2,
    }, overrides.response);
    return {
        startedDateTime: '2026-08-26T00:00:00.000Z', time: 1,
        request: req, response: res, cache: {}, timings: { send: 0, wait: 1, receive: 0 },
    };
}

function writeRaw(dir, entries) {
    const p = path.join(dir, 'raw.har');
    fs.writeFileSync(p, JSON.stringify({
        log: { version: '1.2', creator: { name: 'test', version: '1' }, entries },
    }, null, 2));
    return p;
}

// A request body long enough that any cap would visibly bite.
const LONG_FIELD_VALUE = 'x'.repeat(200000);
const LONG_BODY = 'doc_id=9&variables=' + encodeURIComponent(JSON.stringify({
    payload: LONG_FIELD_VALUE, actor_id: '1',
}));
const LONG_RESPONSE = JSON.stringify({ blob: 'y'.repeat(200000) });

// --- 1. No selector is needed: API calls are the default (#410). ---
// This used to assert the opposite -- that a missing `--match` was a usage
// error -- on the reasoning that only a human can say which entries matter.
// Asked for a regex, the operator could not supply one and named the
// distinction instead ("the API calls, not the fonts, images"), which is
// mechanical. So a run with no selector must SUCCEED.
{
    const dir = makeProject('no-selector');
    const raw = writeRaw(dir, [entry({})]);
    const r = runNode(extract, ['--in', raw, '--provider', 'acme', '--action', 'ping'], dir);
    assert.strictEqual(r.code, 0, '1.a: extracting without a selector must succeed now: ' + r.stderr);
    const files = fs.readdirSync(path.join(dir, 'acme')).filter((f) => f.endsWith('.har'));
    assert.strictEqual(files.length, 1, '1.b: no reference was written without a selector');
}

// --- 2. Zero matches fails loudly instead of writing an empty reference. ---
{
    const dir = makeProject('no-match');
    const raw = writeRaw(dir, [entry({})]);
    const out = path.join(dir, 'ref.har');
    const r = runNode(extract, ['--in', raw, '--match', 'never-appears-anywhere', '--out', out], dir);
    assert.strictEqual(r.code, 3, '2.a: zero matches should exit 3');
    assert.ok(!fs.existsSync(out), '2.b: an empty reference was written -- it would look authoritative and prove nothing');
}

// --- 3. The selector matches on URL or on body. ---
{
    const dir = makeProject('selects');
    const raw = writeRaw(dir, [
        entry({ request: { url: 'https://example.invalid/keep/me' } }),
        entry({ request: { url: 'https://example.invalid/other' } }),
        entry({
            request: {
                url: 'https://example.invalid/other',
                postData: { mimeType: 'application/x-www-form-urlencoded', text: 'op=keepme' },
            },
        }),
    ]);
    const out = path.join(dir, 'ref.har');
    const r = runNode(extract, ['--in', raw, '--match', 'keep.?me', '--out', out], dir);
    assert.strictEqual(r.code, 0, '3.a: extraction failed: ' + r.stderr);

    const ref = JSON.parse(fs.readFileSync(out, 'utf8'));
    assert.strictEqual(ref.log.entries.length, 2, '3.b: expected the URL match and the body match, got ' + ref.log.entries.length);
}

// --- 4. Request bodies are NEVER truncated; response bodies are capped. ---
{
    const dir = makeProject('truncation');
    const raw = writeRaw(dir, [entry({
        request: {
            url: 'https://example.invalid/graphql',
            bodySize: LONG_BODY.length,
            postData: { mimeType: 'application/x-www-form-urlencoded', text: LONG_BODY },
        },
        response: {
            content: { size: LONG_RESPONSE.length, mimeType: 'application/json', text: LONG_RESPONSE },
            bodySize: LONG_RESPONSE.length,
        },
    })]);
    const out = path.join(dir, 'ref.har');
    const r = runNode(extract, ['--in', raw, '--match', 'graphql', '--out', out, '--max-response-bytes', '1024'], dir);
    assert.strictEqual(r.code, 0, '4.a: extraction failed: ' + r.stderr);

    const ref = JSON.parse(fs.readFileSync(out, 'utf8'));
    const e = ref.log.entries[0];
    assert.ok(e.request.postData.text.includes(LONG_FIELD_VALUE.slice(0, 1000)),
        '4.b: the request body was truncated -- a reference that cannot be replayed proves nothing');
    assert.ok(!('truncated' in e.request.postData),
        '4.c: a request body carries a truncation marker; requests are never capped');
    assert.ok(e.response.content.text.length <= 1024,
        '4.d: the response body was not capped, got ' + e.response.content.text.length);
    assert.ok(e.response.content.truncated && e.response.content.truncated.originalBytes === LONG_RESPONSE.length,
        '4.e: the capped response does not record what was dropped');
}

// --- 5. Decoded postData.params[] make an encoded body greppable by field name. ---
{
    const dir = makeProject('decoded-params');
    const body = 'doc_id=9&variables=' + encodeURIComponent(JSON.stringify({ actor_role: 'owner' }));
    const raw = writeRaw(dir, [entry({
        request: {
            url: 'https://example.invalid/graphql',
            bodySize: body.length,
            postData: { mimeType: 'application/x-www-form-urlencoded', text: body },
        },
    })]);
    const out = path.join(dir, 'ref.har');
    const r = runNode(extract, ['--in', raw, '--match', 'graphql', '--out', out], dir);
    assert.strictEqual(r.code, 0, '5.a: extraction failed: ' + r.stderr);

    const text = fs.readFileSync(out, 'utf8');
    assert.ok(text.includes('actor_role'),
        '5.b: the reference is not greppable for a nested field name -- decoded params were not emitted');

    const params = JSON.parse(text).log.entries[0].request.postData.params;
    assert.ok(Array.isArray(params), '5.c: postData.params[] missing');
    assert.deepStrictEqual(params.map((p) => p.name), ['doc_id', 'variables'], '5.d: params do not mirror the body');
    assert.ok(params[1].value.includes('"actor_role"'), '5.e: the params value was not decoded');
}

// --- 6. The default output path carries provider AND action AND date. ---
// The directory is invisible the moment the file is opened in an editor tab,
// attached to an issue, or pasted into a diff -- so the filename repeats it.
{
    const dir = makeProject('default-path');
    const raw = writeRaw(dir, [entry({ request: { url: 'https://example.invalid/login' } })]);
    const r = runNode(extract, ['--in', raw, '--match', 'login', '--provider', 'acme', '--action', 'login-flow-2fa'], dir);
    assert.strictEqual(r.code, 0, '6.a: extraction failed: ' + r.stderr);

    const refDir = path.join(dir, 'acme');
    const files = fs.readdirSync(refDir).filter((f) => f.endsWith('.har'));
    assert.strictEqual(files.length, 1, '6.b: expected exactly one reference file, got ' + files.length);
    assert.ok(/^acme-login-flow-2fa-\d{4}-\d{2}-\d{2}\.har$/.test(files[0]),
        '6.c: filename does not follow <provider>-<action>-<yyyy-MM-dd>.har: ' + files[0]);
    assert.ok(r.stdout.includes('catalogue'),
        '6.d: the extractor does not remind the operator to add the catalogue row naming what they did');
}

// --- 7. The verifier passes a reference the extractor just produced. ---
{
    const dir = path.join(tmp, 'default-path');
    const r = runNode(verifyRef, [], dir);
    assert.strictEqual(r.code, 0, '7.a: the verifier rejected a freshly extracted reference:\n' + r.stderr);
    assert.ok(r.stdout.includes(dir), '7.b: the verifier did not default to the current directory');
}

// --- 7b. The walk skips the raw captures and the dependency tree. ---
{
    // The verifier walks the current directory by default, and .har-captures/
    // sits right there holding the UNSCRUBBED capture. Walking into it reports
    // the raw's secrets as violations of the reference -- gating the one file
    // that is deliberately never committed, and burying the real findings.
    // node_modules is excluded for size rather than secrecy.
    const dir = path.join(tmp, 'default-path');
    const raw = { log: { entries: [entry({
        request: {
            url: 'https://example.invalid/login',
            headers: [{ name: 'authorization', value: 'Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2lnbmF0dXJlLXZhbHVl' }]
        }
    })] } };
    for (const sub of [path.join('.har-captures', 'example.invalid', '2026-01-01-120000'),
                       path.join('node_modules', 'something')]) {
        const d = path.join(dir, sub);
        fs.mkdirSync(d, { recursive: true });
        fs.writeFileSync(path.join(d, 'raw.har'), JSON.stringify(raw));
    }

    const r = runNode(verifyRef, [], dir);
    assert.strictEqual(r.code, 0,
        '7b.a: the verifier walked into .har-captures/ or node_modules:\n' + r.stderr);
    assert.ok(!/har-captures|node_modules/.test(r.stderr + r.stdout),
        '7b.b: the excluded directories must not appear in the report at all');
}

// --- 8. Gate: a truncated request body. ---
{
    const dir = makeProject('gate-truncated');
    const refDir = path.join(dir, 'acme');
    fs.mkdirSync(refDir, { recursive: true });
    fs.writeFileSync(path.join(refDir, 'acme-x-2026-08-26.har'), JSON.stringify({
        log: {
            entries: [entry({
                request: {
                    bodySize: 5000,
                    postData: {
                        mimeType: 'application/json', text: '{"a":',
                        truncated: { originalBytes: 5000 },
                    },
                },
            })],
        },
    }));
    const r = runNode(verifyRef, [], dir);
    assert.strictEqual(r.code, 3, '8.a: a truncated request body was accepted');
    assert.ok(/truncat/i.test(r.stderr), '8.b: the failure does not name truncation:\n' + r.stderr);
}

// --- 9. Gate: an unredacted credential header. ---
{
    const dir = makeProject('gate-credential');
    const refDir = path.join(dir, 'acme');
    fs.mkdirSync(refDir, { recursive: true });
    fs.writeFileSync(path.join(refDir, 'acme-x-2026-08-26.har'), JSON.stringify({
        log: { entries: [entry({ request: { headers: [{ name: 'x-fb-lsd', value: 'AVliveToken' }] } })] },
    }));
    const r = runNode(verifyRef, [], dir);
    assert.strictEqual(r.code, 3, '9.a: an unredacted credential header was accepted');
    assert.ok(r.stderr.includes('x-fb-lsd'), '9.b: the failure does not name the offending header');
    assert.ok(!r.stderr.includes('AVliveToken'), '9.c: the failure echoed the credential value');
}

// --- 10. Gate: a secret nested inside a JSON-valued parameter. ---
{
    const dir = makeProject('gate-nested');
    const refDir = path.join(dir, 'acme');
    fs.mkdirSync(refDir, { recursive: true });
    const nested = encodeURIComponent(JSON.stringify({ lsd: 'AVnestedLive' }));
    fs.writeFileSync(path.join(refDir, 'acme-x-2026-08-26.har'), JSON.stringify({
        log: {
            entries: [entry({
                request: {
                    postData: {
                        mimeType: 'application/x-www-form-urlencoded',
                        text: 'variables=' + nested,
                        params: [{ name: 'variables', value: nested }],
                    },
                },
            })],
        },
    }));
    const r = runNode(verifyRef, [], dir);
    assert.strictEqual(r.code, 3, '10.a: a secret nested in a JSON-valued parameter was accepted');
    assert.ok(!r.stderr.includes('AVnestedLive'), '10.b: the failure echoed the nested secret');
}

// --- 11. Gate: a forbidden literal, named by sentinel and never echoed. ---
{
    const dir = makeProject('gate-literal');
    const refDir = path.join(dir, 'acme');
    fs.mkdirSync(refDir, { recursive: true });
    fs.writeFileSync(path.join(refDir, 'acme-x-2026-08-26.har'), JSON.stringify({
        log: { entries: [entry({ request: { url: 'https://example.invalid/u/' + ACCOUNT_ID } })] },
    }));
    const r = runNode(verifyRef, [], dir);
    assert.strictEqual(r.code, 3, '11.a: a forbidden literal was accepted');
    assert.ok(r.stderr.includes('<AccountId>'), '11.b: the failure does not name the violated sentinel');
    assert.ok(!r.stderr.includes(ACCOUNT_ID), '11.c: the failure echoed the literal into the CI log');
}

// --- 12. An empty reference directory is reported, not silently passed. ---
{
    const dir = makeProject('gate-empty');
    const r = runNode(verifyRef, [], dir);
    assert.notStrictEqual(r.code, 0, '12: a missing reference directory should not report success');
}

// --- 13. Gate: a shape-detected secret with no known name and no literal. ---
// The four name/literal gates only catch what somebody named or declared. A
// per-session bearer token or a third party's email in a response body is
// neither, and a committed reference is exactly where such a value would sit
// unnoticed. The reference gate must be at least as strong as the gate on the
// scrubbed HAR it came from.
{
    const dir = makeProject('gate-shapes');
    const refDir = path.join(dir, 'acme');
    fs.mkdirSync(refDir, { recursive: true });
    const JWT = 'eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJsaXZlLXVzZXIifQ.s1gnatureV4lueHere_x';
    fs.writeFileSync(path.join(refDir, 'acme-x-2026-08-26.har'), JSON.stringify({
        log: { entries: [entry({ response: { content: { size: 1, mimeType: 'application/json',
            text: JSON.stringify({ token: JWT, notify: 'someone@thirdparty.example' }) } } })] },
    }));
    const r = runNode(verifyRef, [], dir);
    assert.strictEqual(r.code, 3, '13.a: a raw JWT in a committed reference was accepted');
    assert.ok(!r.stderr.includes(JWT), '13.b: the failure echoed the token');
    assert.ok(/jwt/i.test(r.stderr), '13.c: the failure does not name what kind of leak it found');
}

// --- 14. The extractor refuses to write a reference it knows still leaks. ---
// Its own post-processing can REVEAL a literal: decoding a parameter to emit
// `postData.params[]` peels one layer of encoding off, so a value the scrub
// could not see becomes visible in the file being written. Reporting that on
// stdout and exiting 0 is not a gate -- an automated caller reads the exit
// code, sees success, and commits the reference.
{
    const dir = makeProject('extract-leaks');
    const NAME = 'Ada Lovelace';
    fs.writeFileSync(path.join(dir, '.har-profile.json'), JSON.stringify({
        salt: 'reference-test-salt',
        literals: { [NAME]: '<DisplayName>' },
    }, null, 2));

    // Encoded three times: deeper than the spellings the scrub pass covers, so
    // it survives sanitize-har untouched. Decoding it once to emit
    // postData.params[] brings it back within reach of the check.
    const buried = encodeURIComponent(encodeURIComponent(encodeURIComponent(NAME)));
    const body = 'doc_id=9&payload=' + buried;
    const raw = writeRaw(dir, [entry({
        request: {
            url: 'https://example.invalid/graphql',
            bodySize: body.length,
            postData: { mimeType: 'application/x-www-form-urlencoded', text: body },
        },
    })]);
    const out = path.join(dir, 'ref.har');

    const r = runNode(extract, ['--in', raw, '--match', 'graphql', '--out', out], dir);
    assert.strictEqual(r.code, 3, '14.a: an unscrubbed literal should fail the extraction, got ' + r.code);
    assert.ok(!fs.existsSync(out), '14.b: a reference known to carry a literal was written anyway');
    assert.ok(r.stderr.includes('<DisplayName>'), '14.c: the failure does not name the violated sentinel');
    assert.ok(!r.stderr.includes(NAME), '14.d: the failure echoed the literal');
}

// --- 15. A literal containing JSON-escapable characters is still scrubbed. ---
// The literal pass runs over the SERIALIZED document, where a quote is `\"`
// and a non-ASCII character may be `\uXXXX`. Matching only the raw spelling
// silently misses every literal that contains one -- and names, the most
// common literal after an id, routinely do.
{
    const dir = makeProject('escaped-literal');
    const NAME = 'Ada "Countess" Lovelace';
    fs.writeFileSync(path.join(dir, '.har-profile.json'), JSON.stringify({
        salt: 'reference-test-salt',
        literals: { [NAME]: '<DisplayName>' },
    }, null, 2));

    const raw = writeRaw(dir, [entry({
        request: { url: 'https://example.invalid/graphql' },
        response: {
            content: { size: 60, mimeType: 'application/json', text: JSON.stringify({ owner: NAME }) },
        },
    })]);
    const out = path.join(dir, 'ref.har');
    const r = runNode(extract, ['--in', raw, '--match', 'graphql', '--out', out], dir);
    assert.strictEqual(r.code, 0, '15.a: extraction failed: ' + r.stderr);

    const written = fs.readFileSync(out, 'utf8');
    assert.ok(!written.includes('Countess'),
        '15.b: a literal containing a quote survived the serialized-document pass:\n' + written);
}

// --- 16. Gate: a shape secret hidden inside a percent-encoded parameter. ---
// The scrubbed-HAR gate scans a percent-decoded view of the file. The
// reference gate must too, or the file that actually ships is checked more
// weakly than the intermediate it came from.
{
    const dir = makeProject('gate-encoded-shape');
    const refDir = path.join(dir, 'acme');
    fs.mkdirSync(refDir, { recursive: true });
    const nested = encodeURIComponent(JSON.stringify({ notify: 'someone@thirdparty.example' }));
    fs.writeFileSync(path.join(refDir, 'acme-x-2026-08-26.har'), JSON.stringify({
        log: {
            entries: [entry({
                request: {
                    postData: { mimeType: 'application/x-www-form-urlencoded', text: 'variables=' + nested },
                },
            })],
        },
    }));
    const r = runNode(verifyRef, [], dir);
    assert.strictEqual(r.code, 3, '16.a: a percent-encoded email in a reference was accepted');
    assert.ok(!r.stderr.includes('thirdparty'), '16.b: the failure echoed the address');
}

// --- 17. No exit path strands the unscrubbed staging directory. ---
// The temp working directory holds the SELECTED, UNSCRUBBED entries, written
// before the scrub runs. The failure paths after that point are exactly the
// ones most likely to leave real credentials in the OS temp directory -- and
// they are hard to provoke from outside, so the invariant is checked two
// ways: a real run leaves nothing behind, and no exit between creating the
// directory and discarding it skips the cleanup.
{
    const dir = makeProject('cleanup');
    // Beside the input since #205; the OS temp directory is still counted, so
    // a move back there is caught as well.
    const countStaging = () => fs.readdirSync(os.tmpdir()).filter((n) => n.startsWith('har-reference-')).length
        + fs.readdirSync(dir).filter((n) => n.startsWith('.har-reference-')).length;
    const before = countStaging();

    const raw = writeRaw(dir, [entry({ request: { url: 'https://example.invalid/graphql' } })]);
    const r = runNode(extract, ['--in', raw, '--match', 'graphql', '--out', path.join(dir, 'ref.har')], dir);
    assert.strictEqual(r.code, 0, '17.a: extraction failed: ' + r.stderr);
    assert.strictEqual(countStaging(), before, '17.b: a successful run left its staging directory behind');

    // The window runs from creating the staging directory to the point it is
    // discarded on the success path. `failAndDiscard`'s own definition sits
    // inside it, so exclude the one bare `fail(` it legitimately contains.
    const source = fs.readFileSync(extract, 'utf8');
    // From the line after the directory exists: a failure to CREATE it (#205,
    // a read-only input folder) fails bare, as nothing has been staged.
    const from = source.indexOf('const discardWork = ');
    const to = source.indexOf('const serialized = JSON.stringify');
    // Without this, a rename on either side would leave indexOf returning -1,
    // the slice would degenerate, and the assertion below would pass while
    // checking nothing -- the exact failure mode a static test invites.
    assert.ok(from >= 0 && to > from,
        '17.c: the staging window anchors no longer match the source; this check has stopped checking anything');
    const guarded = source.slice(from, to);
    assert.ok(/uncaughtException/.test(guarded),
        '17.d: nothing catches a throw between creating and discarding the staging directory');
    const definitionBody = guarded.slice(
        guarded.indexOf('const failAndDiscard'), guarded.indexOf('};', guarded.indexOf('const failAndDiscard')));
    const bareFails = (guarded.replace(definitionBody, '').match(/(?<!AndDiscard)\bfail\(/g) || []);
    assert.deepStrictEqual(bareFails, [],
        '17.c: an exit path between creating and discarding the staging directory calls bare fail(), '
        + 'which strands the unscrubbed entries in the temp directory');
}

// --- 18. Gate: a substitution table inside the reference directory. ---
{
    // Issue #294. Both tables are keyed by the plaintext values the scrub
    // replaced, so either one sitting in the directory the operator commits
    // is a credential leak waiting for the next `git add -A`. Newer scrubs
    // never write them there, but the gate has to catch what the convention
    // missed -- including a copy left behind by an older run.
    const clean = { log: { entries: [entry({})] } };
    for (const [i, name] of ['.substitutions.json', '.har-substitutions.json'].entries()) {
        const dir = makeProject('gate-subs-' + i);
        const refDir = path.join(dir, 'acme');
        fs.mkdirSync(refDir, { recursive: true });
        fs.writeFileSync(path.join(refDir, 'ref.har'), JSON.stringify(clean));
        // Contents are irrelevant to the gate and deliberately harmless here:
        // the finding is about the file existing, never about what is in it.
        fs.writeFileSync(path.join(refDir, name), JSON.stringify({ version: 1, substitutions: [] }));

        const r = runNode(verifyRef, [], dir);
        assert.strictEqual(r.code, 3,
            `18.${i}.a: the verifier passed a reference directory containing ${name}:\n` + r.stderr);
        assert.ok(r.stderr.includes(name),
            `18.${i}.b: the failure does not name ${name}:\n` + r.stderr);
    }
}

// --- 18b. The gate fires even when there is no reference to verify. ---
{
    // "No .har found" exits 1 (outside a capture session directory, which this
    // fixture is not -- #150) and says nothing about the table. A directory
    // holding only the credential-bearing file is the worst case, not an
    // exempt one.
    const dir = makeProject('gate-subs-only');
    fs.writeFileSync(path.join(dir, '.substitutions.json'),
        JSON.stringify({ version: 1, substitutions: [] }));

    const r = runNode(verifyRef, [], dir);
    assert.strictEqual(r.code, 3,
        '18b.a: a directory holding only a substitution table did not fail the gate:\n' + r.stderr);
}

// --- 18b2. The gate is not defeated by the case of the filename. ---
{
    // readdirSync reports the name as stored, and Windows -- this project's
    // primary platform -- is case-preserving but case-insensitive. An exact
    // Set lookup would let `.Substitutions.json` through while git, on the
    // same filesystem, still treats it as the ignored file's sibling.
    const dir = makeProject('gate-subs-case');
    const refDir = path.join(dir, 'acme');
    fs.mkdirSync(refDir, { recursive: true });
    fs.writeFileSync(path.join(refDir, 'ref.har'), JSON.stringify({ log: { entries: [entry({})] } }));
    fs.writeFileSync(path.join(refDir, '.Substitutions.JSON'),
        JSON.stringify({ version: 1, substitutions: [] }));

    const r = runNode(verifyRef, [], dir);
    assert.strictEqual(r.code, 3,
        '18b2.a: a substitution table named in a different case evaded the gate:\n' + r.stderr);
}

// --- 18c. A table inside .har-captures/ is where it belongs. ---
{
    const dir = makeProject('gate-subs-captures');
    const refDir = path.join(dir, 'acme');
    fs.mkdirSync(refDir, { recursive: true });
    fs.writeFileSync(path.join(refDir, 'ref.har'), JSON.stringify({ log: { entries: [entry({})] } }));
    const sessionDir = path.join(dir, '.har-captures', 'example.invalid', '2026-01-01-120000');
    fs.mkdirSync(sessionDir, { recursive: true });
    fs.writeFileSync(path.join(sessionDir, '.substitutions.json'),
        JSON.stringify({ version: 1, substitutions: [] }));
    fs.writeFileSync(path.join(sessionDir, '.har-substitutions.json'), '{}');

    const r = runNode(verifyRef, [], dir);
    assert.strictEqual(r.code, 0,
        '18c.a: the verifier flagged a substitution table in the gitignored capture tree:\n' + r.stderr);
}

// --- 19. Reference discovery is case-insensitive, both ways. ---
// Windows is case-preserving but case-insensitive, so the two walks in this
// verifier must agree with git about what a name means. The two failure
// directions are not equal: descending into `.Har-Captures` gates raw captures
// as though they were references (noisy), while skipping `capture.HAR`
// verifies NOTHING and leaves a reference in the committed tree looking
// checked. The second is the one that ships a leak.
{
    const dir = makeProject('case-insensitive');
    const leaky = {
        log: {
            version: '1.2', creator: { name: 't', version: '1' }, entries: [entry({
                response: {
                    content: {
                        size: 40, mimeType: 'application/json',
                        text: JSON.stringify({ token: 'a1b2c3d4e5f60718293a4b5c6d7e8f90' }),
                    },
                },
            })],
        },
    };

    // A reference whose extension is upper-cased must still be verified.
    //
    // Asserting merely "non-zero" would pass for the wrong reason: a skipped
    // file leaves NO references at all, and the verifier exits 1 complaining it
    // found none (outside a capture session directory, as here -- #150). The point is that the leak inside it is REPORTED, so assert
    // the violation exit code and the finding itself.
    fs.writeFileSync(path.join(dir, 'capture.HAR'), JSON.stringify(leaky));
    let r = runNode(verifyRef, ['--dir', dir], dir);
    const output19a = r.stdout + r.stderr;
    assert.strictEqual(r.code, 3,
        '19.a: a reference named capture.HAR was not verified -- it sits in the committed ' +
        'tree looking checked: ' + output19a);
    assert.ok(/hex32/.test(output19a),
        '19.a2: capture.HAR was counted but its leaked token was never reported: ' + output19a);
    fs.rmSync(path.join(dir, 'capture.HAR'));

    // A miscased captures directory is still the gitignored capture tree.
    const captures = path.join(dir, '.Har-Captures');
    fs.mkdirSync(captures, { recursive: true });
    fs.writeFileSync(path.join(captures, 'raw.har'), JSON.stringify(leaky));
    fs.writeFileSync(path.join(dir, 'clean.har'), JSON.stringify({
        log: { version: '1.2', creator: { name: 't', version: '1' }, entries: [entry({})] },
    }));
    r = runNode(verifyRef, ['--dir', dir], dir);
    assert.strictEqual(r.code, 0,
        '19.b: the verifier descended into a miscased .Har-Captures and gated the raw capture ' +
        'inside it: ' + r.stdout + r.stderr);
}

// --- 20. Gates 2-5 see INSIDE a base64 request body (#166, review I1). ---
//
// Widen after you narrow. #166 taught gate 7 that base64 text is a body, so a
// reference carrying one no longer fails for "no grammar" -- and until this,
// that failure was the only thing keeping such a body out of a committed
// reference, because neither the scrub nor gates 2-5 decode base64. Measured
// by an independent review with a synthetic probe: a JSON body with a
// password, a bearer token and an email fails the gate as plain JSON and
// passed it CLEAN as base64 text, forwards or backwards.
//
// So the gates now run over the DECODED text of every request body the
// shared grammar reads as base64, and report the entry, the decoding and the
// finding -- never the value. A body that decodes to binary is opaque either
// way and adds nothing. Everything here is synthetic.
{
    const { spawnSync } = require('child_process');
    const b64 = (s) => Buffer.from(s, 'utf8').toString('base64');
    const backwards = (s) => s.split('').reverse().join('');
    const PASSWORD = 'synthetic-pass-phrase-000';
    const EMAIL = 'synthetic.person@example.org';
    const BEARER = 'Bearer ' + 'ab12'.repeat(12);
    const SECRET_DOC = JSON.stringify({
        user: { userID: 'synthetic-user-0001', email: EMAIL, custom: { note: ACCOUNT_ID } },
        password: PASSWORD,
        authorization: BEARER,
        sdk: { type: 'js-client', version: '1.2.3' },
    });
    const CLEAN_DOC = JSON.stringify({
        user: { tier: 'free', locale: 'en-US' },
        events: [{ name: 'page_view', seq: 1 }, { name: 'click', seq: 2 }, { name: 'exposure', seq: 3 }],
        sdk: { type: 'js-client', version: '1.2.3' },
    });
    // Padded so the encoder writes `==`, and so its reversal OPENS with it.
    const padTo = (s, rem) => { while (Buffer.byteLength(s) % 3 !== rem) s += ' '; return s; };
    let seed = 20;
    const binary = Buffer.from(Array.from({ length: 300 },
        () => ((seed = (Math.imul(seed, 1103515245) + 12345) & 0x7fffffff) >>> 16) & 0xff)).toString('base64');

    const run = (name, text) => {
        const dir = makeProject(`base64-gates-${name}`);
        fs.mkdirSync(path.join(dir, 'example'), { recursive: true });
        fs.writeFileSync(path.join(dir, 'example', 'example-flags-2026-11-28.har'), JSON.stringify({
            log: {
                version: '1.2', creator: { name: 't', version: '1' }, entries: [
                    entry({}),
                    entry({ request: { postData: { mimeType: 'text/plain;charset=UTF-8', text } } }),
                ],
            },
        }));
        const r = runNode(verifyRef, ['--dir', dir], dir);
        return { code: r.code, out: r.stdout + r.stderr };
    };

    // The control: the same document as plain JSON is caught by gates 2, 4
    // and 5, so each base64 case below differs from it in its encoding alone.
    const plain = run('plain', SECRET_DOC);
    assert.strictEqual(plain.code, 3, '20.0: the plain-JSON control did not fail the gate: ' + plain.out);

    // `backwards-unpadded` is the measured majority: an UNPADDED reversal is
    // also valid base64 read forwards, where it decodes to binary -- so a
    // decoder that took the first reading and stopped would skip 10 of the 12
    // real bodies of the SDK that prompted #166. Measured, not imagined.
    for (const [label, text, reading] of [
        ['forwards', b64(SECRET_DOC), 'forwards'],
        ['backwards', backwards(b64(padTo(SECRET_DOC, 1))), 'backwards'],
        ['backwards-unpadded', backwards(b64(padTo(SECRET_DOC, 0))), 'backwards'],
    ]) {
        const r = run(label, text);
        const inside = r.out.split('\n').filter((l) => /entry 1\b.*inside a base64 request body/.test(l));
        assert.strictEqual(r.code, 3,
            `20.a (${label}): a reference whose base64 request body carries a password, a bearer token, ` +
            `an email and a forbidden literal passed the gate: ${r.out}`);
        for (const [what, re] of [
            ['the credential name', /credential 'password' is readable in the clear/],
            ['the bearer shape', /bearer \[secret/],
            ['the email shape', /email \[identity/],
            ['the forbidden literal', /forbidden literal <AccountId>/],
        ]) {
            assert.ok(inside.some((l) => re.test(l)),
                `20.b (${label}): no finding for ${what} inside the decoded base64 body: ${r.out}`);
        }
        assert.ok(inside.every((l) => l.includes(`decoded ${reading}`)),
            `20.c (${label}): a finding does not say how the body was decoded: ${inside.join('\n')}`);
        for (const value of [PASSWORD, EMAIL, ACCOUNT_ID, BEARER, 'ab12ab12ab12']) {
            assert.ok(!r.out.includes(value), `20.d (${label}): the gate echoed a decoded value`);
        }
    }

    const clean = run('clean', b64(CLEAN_DOC));
    assert.strictEqual(clean.code, 0,
        '20.e: a base64 request body with nothing secret in it failed the gate: ' + clean.out);
    // Binary is opaque to every text gate, so since review round 3 it is not
    // a recognised body at all: gate 7 reports it, exactly as on main, and no
    // decoded-body finding is invented for it.
    const opaque = run('binary', binary);
    assert.strictEqual(opaque.code, 3, '20.f: a base64 body that decodes to binary passed the gate: ' + opaque.out);
    assert.ok(/entry 1: request body is present but carries NO payload structure/.test(opaque.out),
        '20.f2: gate 7 did not report the binary base64 body: ' + opaque.out);
    assert.ok(!/inside a base64 request body/.test(opaque.out),
        '20.f3: a finding was reported inside a body that decodes to binary: ' + opaque.out);

    // M3 (review round 3): the floor and the mask guard decide what gate 7
    // RECOGNISES, never what the secret gates READ. A short login body padded
    // with `=` is cleared by the form grammar and is under the floor; it is
    // decoded and scanned all the same.
    const login = padTo(JSON.stringify({ username: 'someone@example.invalid', password: PASSWORD }), 1);
    const short = run('short-padded', b64(login));
    assert.ok(b64(login).length < 128, '20.j0: the short fixture is not under the floor');
    assert.strictEqual(short.code, 3, '20.j: a short padded base64 login body passed the gate: ' + short.out);
    assert.ok(/inside a base64 request body, decoded forwards\): credential 'password'/.test(short.out),
        '20.j2: the password inside a short padded base64 body was not reported: ' + short.out);
    assert.ok(!short.out.includes(PASSWORD), '20.j3: the gate echoed a decoded value');

    // ... nor the mask guard: a repeated `id=<literal>&` is a mask to gate 7
    // (one 76-character unit, three copies) and is reported there, and the
    // secret gates still read it. Pinned through the literal scan, a flat text
    // scan: the name walk reads a form body's fields from `params[]`, never
    // from its text, for a decoded body exactly as for a plain one.
    const masked = run('mask-with-secret', b64(`id=${ACCOUNT_ID}&`.repeat(9)));
    assert.strictEqual(masked.code, 3, '20.m: a masked base64 body carrying a literal passed: ' + masked.out);
    assert.ok(/entry 1: request body is present but carries NO payload structure/.test(masked.out),
        '20.m1: gate 7 did not report the mask: ' + masked.out);
    assert.ok(/inside a base64 request body, decoded forwards\): forbidden literal <AccountId>/.test(masked.out),
        '20.m2: the secret gates did not read a body gate 7 called a mask: ' + masked.out);

    // Review round 4: base64 of PADDED base64 of the secret document. The outer
    // decoding is a padded encoding, which the form grammar reads as one field
    // valued `=`; it was cleared and read by no engine. It is reported by gate
    // 7 now, as on main.
    const nestedPadded = run('nested-padded', b64(padTo(b64(padTo(SECRET_DOC, 1)), 0)));
    assert.strictEqual(nestedPadded.code, 3, '20.n: base64 of padded base64 passed the gate: ' + nestedPadded.out);
    assert.ok(/entry 1: request body is present but carries NO payload structure/.test(nestedPadded.out),
        '20.n2: gate 7 did not report base64 of padded base64: ' + nestedPadded.out);
    for (const value of [PASSWORD, EMAIL, ACCOUNT_ID]) {
        assert.ok(!nestedPadded.out.includes(value), '20.n3: the gate echoed a value');
    }

    // M4: the body is TRIMMED before it is decoded -- an exporter that wraps a
    // body in whitespace must not hide it from the scan.
    const wrapped = run('whitespace-wrapped', `  \n${b64(SECRET_DOC)}\n  `);
    assert.strictEqual(wrapped.code, 3, '20.k: a whitespace-wrapped base64 body passed the gate: ' + wrapped.out);
    assert.ok(/inside a base64 request body, decoded forwards\): credential 'password'/.test(wrapped.out),
        '20.k2: nothing was found inside a whitespace-wrapped base64 body: ' + wrapped.out);

    // M4: the credential walk over a decoded body takes the PROJECT's policy.
    // A name the project removed with `notSecretFields` is not a finding in a
    // plain body, so it is not one in a decoded body either.
    const dirL = makeProject('base64-gates-not-secret');
    fs.writeFileSync(path.join(dirL, '.har-policy.project.json'), JSON.stringify({ notSecretFields: ['password'] }));
    fs.mkdirSync(path.join(dirL, 'example'), { recursive: true });
    fs.writeFileSync(path.join(dirL, 'example', 'example-flags-2026-11-28.har'), JSON.stringify({
        log: { version: '1.2', creator: { name: 't', version: '1' }, entries: [entry({ request: { postData: {
            mimeType: 'text/plain', text: b64(padTo(JSON.stringify({ password: PASSWORD, pad: CLEAN_DOC }), 0)),
        } } })] },
    }));
    const l = spawnSync(process.execPath, [verifyRef, '--dir', dirL], { cwd: dirL, encoding: 'utf8' });
    assert.strictEqual(l.status, 0,
        '20.l: a name the project removed with notSecretFields was reported inside a base64 body: ' + l.stdout + l.stderr);

    // A class the project turned OFF stays non-blocking inside a decoded body,
    // exactly as on a plain one, and is still printed as an advisory -- the
    // decoded view must not quietly harden, or soften, the project's posture.
    // spawnSync, because an advisory is printed on stderr alongside exit 0.
    const dirG = makeProject('base64-gates-policy-off');
    fs.writeFileSync(path.join(dirG, '.har-policy.project.json'),
        JSON.stringify({ classes: { identity: { email: 'off' } } }));
    fs.mkdirSync(path.join(dirG, 'example'), { recursive: true });
    fs.writeFileSync(path.join(dirG, 'example', 'example-flags-2026-11-28.har'), JSON.stringify({
        log: { version: '1.2', creator: { name: 't', version: '1' }, entries: [entry({ request: { postData: {
            mimeType: 'text/plain', text: b64(JSON.stringify({ contact: { email: EMAIL }, pad: CLEAN_DOC })),
        } } })] },
    }));
    const g = spawnSync(process.execPath, [verifyRef, '--dir', dirG], { cwd: dirG, encoding: 'utf8' });
    assert.strictEqual(g.status, 0,
        '20.g: an email class the project turned off failed the gate inside a base64 body: ' + g.stdout + g.stderr);
    assert.ok(/not blocking email .*inside a base64 request body, decoded forwards/.test(g.stderr),
        '20.h: the off-class finding inside the decoded body was not printed as an advisory: ' + g.stderr);
    assert.ok(!(g.stdout + g.stderr).includes(EMAIL), '20.i: the advisory echoed the decoded value');
}

// --- 21. The reference is scrubbed under the PROJECT's policy (#205). ---
// The gate finds `.har-policy.project.json` by walking up from the reference;
// the scrub found it by walking up from its staged input, which sat in the OS
// temp directory where no project file is. So a field the project names was
// left in the reference and the gate, reading the project file, blocked it.
{
    const dir = makeProject('project-policy');
    fs.writeFileSync(path.join(dir, '.har-policy.project.json'),
        JSON.stringify({ harvestFields: ['acmeMemberRef'] }));
    const MEMBER_REF = 'QX7731904';
    const raw = writeRaw(dir, [entry({
        request: { url: 'https://example.invalid/api/member' },
        response: { content: { size: 0, mimeType: 'application/json',
            text: JSON.stringify({ member: { acmeMemberRef: MEMBER_REF, tier: 'gold' } }) } },
    })]);
    const out = path.join(dir, 'acme', 'acme-member-2026-11-30.har');
    const r = runNode(extract, ['--in', raw, '--match', 'member', '--out', out], dir);
    assert.strictEqual(r.code, 0, '21.a: extraction failed: ' + r.stderr);
    const written = fs.readFileSync(out, 'utf8');
    assert.ok(!written.includes(MEMBER_REF),
        '21.b: a field the project policy harvests survived into the reference');
    assert.ok(written.includes('gold'), '21.c: the rest of the body was not kept');
    // The reference folder only: the raw capture beside it is not one. The
    // gate still finds the project file by walking up from it.
    const g = runNode(verifyRef, ['--dir', path.dirname(out)], dir);
    assert.strictEqual(g.code, 0, '21.d: the gate refused the reference the extractor wrote: ' + g.stdout + g.stderr);
}

// --- 22. A stranded staging folder is never committable (#205 review). ---
// Staging now sits beside the input. A run killed mid-scrub (a signal skips
// every cleanup path) leaves the UNSCRUBBED selection there, so git must
// ignore it wherever the input is -- not only under the capture store.
{
    const probe = path.join(scriptsDir, '.har-reference-AbC123', 'selected.har');
    let ignored;
    try {
        execFileSync('git', ['check-ignore', '-q', '--no-index', probe], { cwd: scriptsDir, stdio: 'ignore' });
        ignored = true;
    } catch {
        ignored = false;
    }
    assert.ok(ignored, '22.a: a staging folder left beside an input in the repository is not ignored by git');
}

// --- 23. A WebSocket's frames are searchable and survive into the reference (#262). ---
//
// A socket's handshake URL rarely names what it carries; the frames do. So
// `--match` reads frame data as it reads a body, and the entry it selects keeps
// its `_webSocketMessages`.
{
    const dir = makeProject('websocket');
    const socket = entry({
        request: { method: 'GET', url: 'wss://example.invalid/freews' },
        response: { status: 101, statusText: 'Switching Protocols', content: { size: 0, mimeType: 'x-unknown' } },
    });
    socket._resourceType = 'websocket';
    socket._webSocketMessages = [
        { type: 'send', time: 1767225600, opcode: 1, data: '{"action":"submit_ot","text":"Their is"}' },
        { type: 'receive', time: 1767225601, opcode: 1, data: '{"action":"alert","replacements":["There"]}' },
    ];
    const raw = writeRaw(dir, [entry({ request: { url: 'https://example.invalid/other' } }), socket]);
    const out = path.join(dir, 'ref.har');
    const r = runNode(extract, ['--in', raw, '--match', 'submit_ot', '--out', out], dir);
    assert.strictEqual(r.code, 0, '23.a: a match found only in a frame must select its socket: ' + r.stderr);
    const ref = JSON.parse(fs.readFileSync(out, 'utf8'));
    assert.strictEqual(ref.log.entries.length, 1, '23.b: only the socket matched');
    assert.deepStrictEqual(ref.log.entries[0]._webSocketMessages.map((m) => m.type), ['send', 'receive'],
        '23.c: the reference lost the frames');
}

fs.rmSync(tmp, { recursive: true, force: true });
console.log('All har-reference tests passed');
