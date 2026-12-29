#!/usr/bin/env node
// Behavior tests for capture-har.js -- the record/scrub/catalogue pipeline
// (issue #281).
//
// Zero-dep, runs with `node capture-har.test.js`. Exits non-zero on first
// failure. Nothing here launches a browser: the Playwright wiring is a thin
// adapter over pure functions, and it is those functions that are pinned.
//
// The controlling rules, each tied to a defect the issue names:
//
//  - The incremental recorder is a REAL fallback, not a degraded stub. A
//    window close must yield a genuine HAR 1.2 document, so failed requests,
//    binary bodies and real timings all have to survive it.
//  - Raw captures are confined to `.har-captures/` BY CONSTRUCTION. The
//    output path receives only scrubbed artifacts, so no flag can aim a
//    credential-bearing capture at a committable directory.
//  - Cataloguing is never silently dropped. Whoever runs it -- the calling
//    agent, the `claude` CLI, or nobody -- is recorded.

'use strict';

const assert = require('assert');
const fs = require('fs');
const os = require('os');
const path = require('path');

const capture = require(path.join(__dirname, 'capture-har.js'));
const { initProtectedRepo } = require(path.join(__dirname, '..', 'har', 'har-test-repo.test-support.js'));
const gates = require(path.join(__dirname, 'capture-start-gates.test-support.js'));

const tmpRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'capture-har-test-'));

// Tests are queued and awaited in order rather than run on the spot: several
// of them are async, and a runner that called fn() without awaiting would
// report a rejected assertion as a pass -- the exact failure mode a test
// harness must not have.
const queued = [];
function test(name, fn) {
    queued.push({ name, fn });
}

async function run() {
    let passed = 0;
    for (const { name, fn } of queued) {
        try {
            await fn();
            passed++;
        } catch (e) {
            process.stderr.write(`FAIL: ${name}\n  ${e.message}\n`);
            if (e.stack) process.stderr.write(e.stack.split('\n').slice(1, 4).join('\n') + '\n');
            process.exit(1);
        }
    }
    return passed;
}

function tmpDir(name) {
    const dir = path.join(tmpRoot, name);
    fs.mkdirSync(dir, { recursive: true });
    return dir;
}

// ---------------------------------------------------------------------------
// Stage 1 -- the incremental recorder is full-fidelity
// ---------------------------------------------------------------------------

// A minimal stand-in for Playwright's Request/Response. Only the surface
// buildEntry actually consumes is modelled; a fake that mirrored the whole API
// would pin the fake, not the code.
function fakeRequest(overrides) {
    return Object.assign({
        method: 'GET',
        url: 'https://example.com/api/thing?id=7&q=a%20b',
        headers: { 'user-agent': 'test', cookie: 'sid=abc; theme=dark' },
        httpVersion: 'HTTP/2.0',
        postDataBuffer: null,
        postMimeType: ''
    }, overrides);
}

function fakeResponse(overrides) {
    return Object.assign({
        status: 200,
        statusText: 'OK',
        headers: { 'content-type': 'application/json', 'content-length': '13' },
        httpVersion: 'HTTP/2.0'
    }, overrides);
}

test('buildEntry emits a HAR entry for a finished request', () => {
    const entry = capture.buildEntry({
        request: fakeRequest(),
        response: fakeResponse(),
        timing: { send: 1.5, wait: 20.25, receive: 3 },
        body: Buffer.from('{"ok":true}', 'utf8')
    });
    assert.strictEqual(entry.request.method, 'GET');
    assert.strictEqual(entry.response.status, 200);
    assert.ok(entry.startedDateTime, 'startedDateTime is required by HAR 1.2');
});

test('buildEntry records a failed request instead of dropping it', () => {
    // SKILL.md: failure paths are "frequently the highest-value entries".
    // Listening on `response` drops them entirely -- there is no response.
    const entry = capture.buildEntry({
        request: fakeRequest({ method: 'POST', url: 'https://example.com/api/publish' }),
        response: null,
        failure: { errorText: 'net::ERR_CONNECTION_REFUSED' },
        timing: null,
        body: null
    });
    assert.strictEqual(entry.request.url, 'https://example.com/api/publish');
    // HAR has no "no response" shape; status 0 is the established convention.
    assert.strictEqual(entry.response.status, 0);
    assert.match(JSON.stringify(entry), /ERR_CONNECTION_REFUSED/,
        'the failure reason is the whole value of a failed entry');
});

test('buildEntry base64-encodes a body that is not valid UTF-8', () => {
    // `body.toString('utf8')` silently mangles any non-UTF8 body -- the
    // replacement character is lossy and irreversible, so a captured image or
    // protobuf payload becomes unusable without a word of warning.
    const binary = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0xff, 0xfe]);
    const entry = capture.buildEntry({
        request: fakeRequest(),
        response: fakeResponse({ headers: { 'content-type': 'image/png' } }),
        timing: null,
        body: binary
    });
    assert.strictEqual(entry.response.content.encoding, 'base64');
    assert.deepStrictEqual(
        Buffer.from(entry.response.content.text, 'base64'), binary,
        'a binary body must round-trip byte-for-byte');
});

test('buildEntry leaves a UTF-8 body as text, with no encoding field', () => {
    // base64-encoding everything would make the reference ungreppable, which
    // is most of what a committed reference is for.
    const entry = capture.buildEntry({
        request: fakeRequest(),
        response: fakeResponse(),
        timing: null,
        body: Buffer.from('{"ok":true}', 'utf8')
    });
    assert.strictEqual(entry.response.content.text, '{"ok":true}');
    assert.strictEqual(entry.response.content.encoding, undefined);
});

test('buildEntry does not cap a large body', () => {
    // The old 256 KB cap silently truncated exactly the payloads worth having.
    const big = Buffer.alloc(300 * 1024, 0x61);
    const entry = capture.buildEntry({
        request: fakeRequest(),
        response: fakeResponse(),
        timing: null,
        body: big
    });
    assert.strictEqual(entry.response.content.size, big.length);
    assert.strictEqual(entry.response.content.text.length, big.length);
});

test('buildEntry carries real timings rather than -1 placeholders', () => {
    const entry = capture.buildEntry({
        request: fakeRequest(),
        response: fakeResponse(),
        timing: { send: 1.5, wait: 20.25, receive: 3 },
        body: null
    });
    assert.strictEqual(entry.timings.send, 1.5);
    assert.strictEqual(entry.timings.wait, 20.25);
    assert.strictEqual(entry.timings.receive, 3);
    assert.strictEqual(entry.time, 24.75, 'time is the sum of the phases');
});

test('buildEntry decodes queryString and cookies', () => {
    // A percent-encoded query is not greppable; the decoded copy is what makes
    // a reference searchable for a field name.
    const entry = capture.buildEntry({
        request: fakeRequest(),
        response: fakeResponse(),
        timing: null,
        body: null
    });
    const q = entry.request.queryString;
    assert.deepStrictEqual(q.find((p) => p.name === 'id'), { name: 'id', value: '7' });
    assert.deepStrictEqual(q.find((p) => p.name === 'q'), { name: 'q', value: 'a b' });
    assert.ok(entry.request.cookies.some((c) => c.name === 'sid' && c.value === 'abc'));
});

test('buildEntry captures a binary request body via postDataBuffer', () => {
    const payload = Buffer.from([0x00, 0x01, 0xfe, 0xff]);
    const entry = capture.buildEntry({
        request: fakeRequest({
            method: 'POST',
            postDataBuffer: payload,
            postMimeType: 'application/octet-stream'
        }),
        response: fakeResponse(),
        timing: null,
        body: null
    });
    assert.strictEqual(entry.request.postData.encoding, 'base64');
    assert.deepStrictEqual(Buffer.from(entry.request.postData.text, 'base64'), payload);
});

test('buildEntry distinguishes an empty body from one it could not read', () => {
    // A redirect, a streamed response, or one already discarded yields no
    // body. Reporting bodySize 0 there is a claim -- "the server sent nothing"
    // -- that the recorder cannot support; -1 is HAR's "not available".
    const unread = capture.buildEntry({
        request: fakeRequest(),
        response: fakeResponse(),
        timing: null,
        body: null,
        bodyAvailable: false
    });
    assert.strictEqual(unread.response.bodySize, -1);

    const empty = capture.buildEntry({
        request: fakeRequest(),
        response: fakeResponse({ headers: {} }),
        timing: null,
        body: Buffer.alloc(0),
        bodyAvailable: true
    });
    assert.strictEqual(empty.response.bodySize, 0);
});

test('buildEntry reports honest sizes rather than -1', () => {
    const entry = capture.buildEntry({
        request: fakeRequest(),
        response: fakeResponse(),
        timing: null,
        body: Buffer.from('{"ok":true}', 'utf8')
    });
    assert.ok(entry.request.headersSize > 0);
    assert.strictEqual(entry.response.bodySize, 11);
});

// ---------------------------------------------------------------------------
// Stage 2 -- one artifact: raw.har always
// ---------------------------------------------------------------------------

function writeLog(dir, entries) {
    const p = path.join(dir, 'raw.ndjson');
    fs.writeFileSync(p, entries.map((e) => JSON.stringify(e)).join('\n') + '\n', 'utf8');
    return p;
}

test('assembleFromLog writes a genuine HAR 1.2 document', () => {
    const dir = tmpDir('assemble');
    const log = writeLog(dir, [
        capture.buildEntry({ request: fakeRequest(), response: fakeResponse(), timing: null, body: null }),
        capture.buildEntry({ request: fakeRequest(), response: fakeResponse(), timing: null, body: null })
    ]);
    const out = path.join(dir, 'raw.har');
    const result = capture.assembleFromLog(log, out);

    assert.strictEqual(result.entries, 2);
    const har = JSON.parse(fs.readFileSync(out, 'utf8'));
    assert.strictEqual(har.log.version, '1.2');
    assert.strictEqual(har.log.entries.length, 2);
});

test('the assembled HAR is not labelled a degraded recovery artifact', () => {
    // Both recorders now run and exactly one survives; the assembled document
    // is a first-class capture, so a banner telling the reader to distrust it
    // is simply false.
    const dir = tmpDir('no-banner');
    const log = writeLog(dir, [
        capture.buildEntry({ request: fakeRequest(), response: fakeResponse(), timing: null, body: null })
    ]);
    const out = path.join(dir, 'raw.har');
    capture.assembleFromLog(log, out);
    const text = fs.readFileSync(out, 'utf8');

    assert.doesNotMatch(text, /RECOVERY ARTIFACT/);
    assert.doesNotMatch(text, /best-effort/i);
    assert.doesNotMatch(text, /Prefer a clean re-capture/i);
});

test('assembleFromLog salvages the rest when the final line was truncated', () => {
    // An abrupt ending mid-write leaves a partial line. Losing the whole
    // capture to one bad line would defeat the fallback's purpose.
    const dir = tmpDir('truncated');
    const log = writeLog(dir, [
        capture.buildEntry({ request: fakeRequest(), response: fakeResponse(), timing: null, body: null })
    ]);
    fs.appendFileSync(log, '{"startedDateTime":"2026-01-01T12:00:09Z","req', 'utf8');
    const out = path.join(dir, 'raw.har');
    const result = capture.assembleFromLog(log, out);

    assert.strictEqual(result.entries, 1);
    assert.strictEqual(result.dropped, 1);
    assert.match(JSON.parse(fs.readFileSync(out, 'utf8')).log.comment, /truncated/);
});

// ---------------------------------------------------------------------------
// Stage 3 -- raw captures are confined to .har-captures/, and both roots are
// keyed on the captured URI (issue #290)
// ---------------------------------------------------------------------------

test('the raw capture path ignores the output path entirely', () => {
    // The leak this closes: .gitignore documented that pointing the capture
    // directory elsewhere put an unignored, credential-bearing capture one
    // `git add -A` away from a commit. No flag can do that any more.
    const resolved = capture.resolveSessionPaths({
        uri: 'https://app.example.com/login',
        outputPath: path.join(tmpRoot, 'out'),
        capturesRoot: path.join(tmpRoot, '.har-captures'),
        stamp: '2026-01-01-120000'
    });
    assert.ok(resolved.harPath.startsWith(path.join(tmpRoot, '.har-captures')),
        'raw.har must live under the fixed captures root');
    assert.ok(!resolved.harPath.startsWith(resolved.outputPath),
        'the raw capture must never be written under the output path');
});

test('both roots are keyed on the captured host', () => {
    // Two captures against different sites used to collide: scrubbed.har,
    // digest.json and catalogue.json are fixed filenames under one output
    // directory, so the second silently overwrote the first.
    const resolved = capture.resolveSessionPaths({
        uri: 'https://app.example.com/login',
        outputPath: path.join(tmpRoot, 'out'),
        capturesRoot: path.join(tmpRoot, '.har-captures'),
        stamp: '2026-01-01-120000'
    });
    assert.strictEqual(resolved.sessionDir,
        path.join(tmpRoot, '.har-captures', 'app.example.com', '2026-01-01-120000'));
    assert.strictEqual(resolved.outputPath,
        path.join(tmpRoot, 'out', 'app.example.com'));
});

test("the default output path is the run's own session directory (#377)", () => {
    // #300 anchored the default to the repo root and its own comment conceded
    // the gap: a worktree has its own root, so output still landed wherever the
    // operator was standing -- which in the reported incident was a checkout
    // root, where it appeared as an untracked host directory. The session
    // directory is gitignored AND stamped, so neither defect survives.
    const resolved = capture.resolveSessionPaths({
        uri: 'https://app.example.com/',
        cwd: tmpRoot,
        capturesRoot: path.join(tmpRoot, '.har-captures'),
        stamp: '2026-01-01-120000'
    });
    assert.strictEqual(resolved.outputPath, resolved.sessionDir);
    assert.strictEqual(resolved.outputExplicit, false);
});

test('the default output path is the session directory inside a repo too (#377)', () => {
    // Same answer wherever the recorder is run from: this test file lives deep
    // inside a real repository, which is the "run from a checkout" cwd that
    // used to decide where output went.
    const resolved = capture.resolveSessionPaths({
        uri: 'https://app.example.com/',
        cwd: __dirname,
        capturesRoot: path.join(tmpRoot, '.har-captures'),
        stamp: '2026-01-01-120000'
    });
    assert.strictEqual(resolved.outputPath, resolved.sessionDir);
});

test('an explicit relative output path still resolves against the cwd (#300)', () => {
    // Anchoring is scoped to the DEFAULT. A relative path the operator typed
    // has to mean what they typed, or the option becomes a riddle.
    const nested = path.join(tmpRoot, 'nested');
    fs.mkdirSync(nested, { recursive: true });
    const resolved = capture.resolveSessionPaths({
        uri: 'https://app.example.com/',
        outputPath: 'refs',
        cwd: nested,
        capturesRoot: path.join(tmpRoot, '.har-captures'),
        stamp: '2026-01-01-120000'
    });
    assert.strictEqual(resolved.outputPath,
        path.join(nested, 'refs', 'app.example.com'));
});

test('uriFolder keeps the host and discards path and query', () => {
    // The operator types this URL. A magic-link, password-reset or signed
    // start URL carries its token in the path or the query, and this name
    // becomes a directory next to committable artifacts -- so only the host
    // may survive. Same rationale as the digest's originOf().
    const folder = capture.uriFolder('https://app.example.com/reset/TOKENPATH?t=TOKENQUERY');
    assert.strictEqual(folder, 'app.example.com');
    assert.ok(!folder.includes('TOKENPATH') && !folder.includes('TOKENQUERY'),
        'no URL path or query component may reach the folder name');
});

test('uriFolder preserves periods and renders a port with an underscore', () => {
    // Dashes are legal in hostnames, so a dash is a bad separator: it would be
    // ambiguous with the host's own characters.
    assert.strictEqual(capture.uriFolder('https://my-app.example.com/'), 'my-app.example.com');
    assert.strictEqual(capture.uriFolder('https://localhost:5001/'), 'localhost_5001');
});

test('uriFolder lowercases the host and yields a path-legal name', () => {
    assert.strictEqual(capture.uriFolder('HTTPS://APP.Example.COM/'), 'app.example.com');
    // An IPv6 literal arrives bracketed; brackets and colons are illegal in a
    // Windows path, so nothing outside [a-z0-9._-] may survive.
    assert.match(capture.uriFolder('http://[::1]:8080/'), /^[a-z0-9._-]+$/);
});

test('uriFolder refuses a URI it cannot parse', () => {
    // Falling back to a shared folder would silently re-introduce the
    // collision this change exists to remove.
    assert.throws(() => capture.uriFolder('not-a-url'), /uri/i);
});

test('uriFolder refuses a host that would escape the directory it names', () => {
    // `new URL('http://../evil')` PARSES, and its hostname is '..'. Left
    // alone that walks the session out of .har-captures/ and the output out
    // of its parent entirely -- the raw capture, which carries live session
    // cookies, lands in the working tree. Parsing successfully is not the
    // same as naming a directory safely.
    assert.throws(() => capture.uriFolder('http://../evil'), /host/i);
    assert.throws(() => capture.uriFolder('http://./x'), /host/i);
});

test('uriFolder refuses a URI with no host at all', () => {
    // These parse, and their hostname is ''. An empty folder name collapses
    // every hostless capture into one directory -- the exact collision this
    // keying exists to remove -- and `file:///...` is a plausible paste, not
    // an exotic input.
    for (const uri of ['file:///etc/passwd', 'data:text/plain,x', 'about:blank']) {
        assert.throws(() => capture.uriFolder(uri), /host/i, `${uri} must be refused`);
    }
});

test('uriFolder sidesteps reserved Windows device names', () => {
    // `con`, `nul`, `lpt1` and friends cannot be directories on Windows, and
    // a capture of http://con/ would fail at mkdir with an error naming
    // nothing the operator could act on.
    assert.notStrictEqual(capture.uriFolder('http://con/'), 'con');
    assert.match(capture.uriFolder('http://con/'), /^con/);
    assert.notStrictEqual(capture.uriFolder('http://lpt1:8080/'), 'lpt1_8080');
});

test('uriFolder keeps distinct IPv6 hosts distinct', () => {
    // Folding every one of `[`, `:` and `]` to `_` made addresses that differ
    // only in their zero-groups converge. A colon maps to `-`, which is in
    // the safe set, so the address stays readable and stays unique.
    const a = capture.uriFolder('http://[::1]:8080/');
    const b = capture.uriFolder('http://[fe80::1]:8080/');
    assert.notStrictEqual(a, b);
    assert.match(a, /^[a-z0-9._-]+$/);
    assert.match(b, /^[a-z0-9._-]+$/);
});

// Build a captures root holding `<host>/<stamp>/session.json` for each entry.
function seedSessions(root, entries) {
    for (const [host, sessionStamp] of entries) {
        const dir = path.join(root, host, sessionStamp);
        fs.mkdirSync(dir, { recursive: true });
        fs.writeFileSync(path.join(dir, 'session.json'),
            JSON.stringify({ sessionDir: dir, endedUtc: '2026-01-01T00:00:00Z' }), 'utf8');
    }
}

test('the newest session is the newest in time, not the last host alphabetically', () => {
    // Sessions used to be direct children of the captures root, so sorting the
    // joined paths sorted by stamp. Now the host comes first in the path, and a
    // path sort would answer "zeta.example.com" for a capture made days before
    // the one under "alpha.example.com" -- silently stopping or cataloguing the
    // wrong session.
    const root = path.join(tmpRoot, 'newest-across-hosts', '.har-captures');
    seedSessions(root, [
        ['zeta.example.com', '2026-01-01-090000'],
        ['alpha.example.com', '2026-06-01-090000']
    ]);
    assert.strictEqual(capture.resolveSession({ dir: root }),
        path.join(root, 'alpha.example.com', '2026-06-01-090000'));
});

test('a session nested under its host is still found', () => {
    const root = path.join(tmpRoot, 'nested-single', '.har-captures');
    seedSessions(root, [['app.example.com', '2026-01-01-120000']]);
    assert.strictEqual(capture.resolveSession({ dir: root }),
        path.join(root, 'app.example.com', '2026-01-01-120000'));
});

test('resolveSession reports nothing when the captures root holds no session', () => {
    const root = path.join(tmpRoot, 'empty-root', '.har-captures');
    fs.mkdirSync(path.join(root, 'app.example.com'), { recursive: true });
    assert.strictEqual(capture.resolveSession({ dir: root }), null);
});

test('a live capture under its host directory is still detected as a conflict', async () => {
    // The single-instance profile guard scans the captures root. Left flat, it
    // would find nothing at the new depth and stop guarding -- silently, which
    // is the worst way for a guard to fail.
    const root = path.join(tmpRoot, 'conflict', '.har-captures');
    const dir = path.join(root, 'app.example.com', '2026-01-01-120000');
    fs.mkdirSync(dir, { recursive: true });
    fs.writeFileSync(path.join(dir, 'session.json'), JSON.stringify({
        sessionDir: dir,
        profileDir: '/profiles/capture',
        pid: process.pid          // this process is certainly alive
    }), 'utf8');

    const conflict = await capture.findProfileConflict('/profiles/capture', root);
    assert.ok(conflict, 'a live session nested under its host must be detected');
    assert.strictEqual(conflict.sessionDir, dir);

    assert.strictEqual(await capture.findProfileConflict('/profiles/other', root), null,
        'a different profile is not a conflict');
});

test('start rejects an attempt to redirect the raw capture directory', () => {
    // --dir was the redirect. `start` must not silently accept and ignore it
    // either: an operator who passes it believes the raw moved.
    assert.ok(!capture.START_OPTIONS.includes('dir'),
        'start must not accept --dir; the raw location is fixed');
    assert.ok(capture.START_OPTIONS.includes('output-path'));
    assert.ok(!capture.START_OPTIONS.includes('storage-state'),
        'storage state is auto-discovered, not an option');
});

// ---------------------------------------------------------------------------
// Stage 4 -- port auto-fallback
// ---------------------------------------------------------------------------

test('findFreePort returns the requested port when it is free', async () => {
    const port = await capture.findFreePort(45871);
    assert.strictEqual(port, 45871);
});

test('findFreePort falls forward past a busy port', async () => {
    const net = require('net');
    const server = net.createServer();
    await new Promise((resolve) => server.listen(45872, '127.0.0.1', resolve));
    try {
        const port = await capture.findFreePort(45872);
        assert.notStrictEqual(port, 45872, 'a busy port must not be a hard error any more');
        assert.ok(port > 45872);
    } finally {
        await new Promise((resolve) => server.close(resolve));
    }
});

// Windows reserves TCP ranges for Hyper-V/WinNAT; binding there fails with
// EACCES, not EADDRINUSE (#263). The stub makes chosen ports behave that way
// without needing a machine whose exclusion table happens to cover them.
async function withExcludedPorts(isExcluded, fn) {
    const net = require('net');
    const realListen = net.Server.prototype.listen;
    net.Server.prototype.listen = function (port, ...rest) {
        if (typeof port === 'number' && isExcluded(port)) {
            const err = Object.assign(new Error(`listen EACCES: permission denied 127.0.0.1:${port}`),
                { code: 'EACCES', errno: -4092, syscall: 'listen', port });
            process.nextTick(() => this.emit('error', err));
            return this;
        }
        return realListen.call(this, port, ...rest);
    };
    try {
        return await fn();
    } finally {
        net.Server.prototype.listen = realListen;
    }
}

test('findFreePort names port exclusion, not occupancy, when the whole window is excluded (#263)', async () => {
    await withExcludedPorts((port) => port >= 45900 && port < 45904, async () => {
        await assert.rejects(capture.findFreePort(45900, 4), (err) => {
            assert.match(err.message, /45900\.\.45903/);
            assert.match(err.message, /exclu/i, 'the message must name port exclusion');
            assert.match(err.message, /netsh interface ipv4 show excludedportrange protocol=tcp/);
            assert.doesNotMatch(err.message, /in use|busy/i, 'nothing is listening; do not imply occupancy');
            return true;
        });
    });
});

test('findFreePort skips an excluded port and returns the next free one (#263)', async () => {
    await withExcludedPorts((port) => port === 45910, async () => {
        const port = await capture.findFreePort(45910);
        assert.strictEqual(port, 45911);
    });
});

// ---------------------------------------------------------------------------
// Stage 5 -- storage state auto-discovery
// ---------------------------------------------------------------------------

test('a storage state above the working directory is discovered', () => {
    const root = tmpDir('discover');
    const nested = path.join(root, 'a', 'b');
    fs.mkdirSync(nested, { recursive: true });
    const state = path.join(root, '.har-storage-state.json');
    fs.writeFileSync(state, '{"cookies":[]}', 'utf8');

    assert.strictEqual(capture.discoverStorageState(nested), state);
});

test('an absent storage state is not an error', () => {
    const root = tmpDir('no-state');
    assert.strictEqual(capture.discoverStorageState(root, root), null);
});

// ---------------------------------------------------------------------------
// Stage 7 -- digest
// ---------------------------------------------------------------------------

function har(entries) {
    return { log: { version: '1.2', creator: {}, entries } };
}

test('the digest groups entries by host, method, path template and status', () => {
    // The digest exists so an AI can segment a multi-hundred-MB capture
    // without re-parsing it. Ids in a path are what make two calls to the same
    // operation look like two operations, so they have to be templated away.
    const digest = capture.buildDigest(har([
        { startedDateTime: '2026-01-01T12:00:00Z', time: 10, request: { method: 'GET', url: 'https://api.example.com/v1/posts/1234' }, response: { status: 200, content: { mimeType: 'application/json' } } },
        { startedDateTime: '2026-01-01T12:00:01Z', time: 10, request: { method: 'GET', url: 'https://api.example.com/v1/posts/9876' }, response: { status: 200, content: { mimeType: 'application/json' } } }
    ]));
    const group = digest.groups.find((g) => g.method === 'GET');
    assert.strictEqual(group.count, 2, 'two calls to one operation are one group');
    assert.match(group.pathTemplate, /\{id\}|\{\w+\}/);
    assert.strictEqual(group.host, 'api.example.com');
    assert.strictEqual(group.status, 200);
});

// Issue #269: path shapes that carry a request's PARAMETERS in the path itself
// (protobuf-in-path, an address list, a bundle's module list, an opaque image
// token) made every call its own group -- hundreds of catalogue rows for a
// handful of operations. All URLs below are made up.
function digestOfPaths(urls) {
    return capture.buildDigest(har(urls.map((url, i) => ({
        startedDateTime: `2026-01-01T12:00:0${i}Z`, time: 1,
        request: { method: 'GET', url },
        response: { status: 200, content: { mimeType: 'application/octet-stream' } }
    }))));
}

function assertOneGroup(urls, expectedTemplate) {
    const digest = digestOfPaths(urls);
    assert.deepStrictEqual(
        digest.groups.map((g) => g.pathTemplate),
        [expectedTemplate],
        `${urls.length} calls to one operation must be one group`);
    assert.strictEqual(digest.groups[0].count, urls.length);
}

test('two tile URLs with a different protobuf-in-path segment land in one group', () => {
    assertOneGroup([
        'https://maps.example.invalid/maps/vt/pb=!1m5!1m4!1i14!2i1111!3i2222!4i256!2m3!1e0!2sm!3i700',
        'https://maps.example.invalid/maps/vt/pb=!1m5!1m4!1i15!2i3333!3i4444!4i256!2m3!1e0!2sm!3i701'
    ], '/maps/vt/{pb}');
    assertOneGroup([
        'https://maps.example.invalid/maps/vt/stream/pb=!1m7!8m6!1m3!1i15!2i1!3i2',
        'https://maps.example.invalid/maps/vt/stream/pb=!1m7!8m6!1m3!1i16!2i9!3i8'
    ], '/maps/vt/stream/{pb}');
});

test('two directions paths with different address sets land in one group', () => {
    assertOneGroup([
        'https://maps.example.invalid/maps/dir/1+Main+St,+Springfield/2+Elm+St,+Shelbyville/@47.61,-122.33,14z/data=!4m2!4m1!3e0',
        'https://maps.example.invalid/maps/dir//10+Oak+Ave/20+Pine+Rd/30+Birch+Ln/@40.71,-74.01,12z/data=!3m1!4b1!4m2!4m1!3e2'
    ], '/maps/dir/{addresses}/{coordinates}/{data}');
    assertOneGroup([
        'https://maps.example.invalid/maps/dir/1+Main+St/2+Elm+St',
        'https://maps.example.invalid/maps/dir/3+Oak+Ave/4+Pine+Rd/5+Birch+Ln'
    ], '/maps/dir/{addresses}');
});

test('two script bundle paths with different module lists land in one group', () => {
    assertOneGroup([
        'https://www.example.invalid/maps/_/js/k=app.client.en_US.AbC123/m=sy1,sy2,main/am=AAAg/d=1/rs=ACT90oF1',
        'https://www.example.invalid/maps/_/js/k=app.client.en_US.XyZ789/ck=app.x/m=sy9/excm=a,b/d=0/ed=1/rs=ACT90oG2'
    ], '/maps/_/js/{bundle}');
});

test('two long opaque image tokens land in one group', () => {
    assertOneGroup([
        'https://images.example.invalid/grass-cs/AFk9xQ2bR7mZtL0pWc3VnY8sHdEgJ1aKqU5oIeTrB6fN4=w387-h279-k-no',
        'https://images.example.invalid/grass-cs/BxQ7mR2kLp9ZtW0cV3nY8sHdEgJ1aKqU5oIeTrB6fN4Fz=w200-h100-k-no'
    ], '/grass-cs/{token}');
});

test('mixed-case operation names and titles with a digit are not opaque tokens', () => {
    // Review finding on #269: two RPC operations must never merge into one
    // group because their names are long, mixed case and contain a digit.
    const t = capture.pathTemplate;
    for (const p of [
        '/rpc/GetOAuth2AuthorizationServerMetadata',
        '/rpc/RevokeOAuth2AuthorizationGrant',
        '/api/ListUserS3BucketPermissions',
        '/News/My-Article-About-The-2026-Election',
        '/rpc/GetOAuth2AuthorizationServerMetadataForTenantV2Beta3',
    ]) assert.strictEqual(t(p), p);
});

test('opaque tokens without options, with padding or a dotted option still collapse', () => {
    const t = capture.pathTemplate;
    assert.strictEqual(t('/f/AFk9xQ2bR7mZtL0pWc3VnY8sHdEgJ1aKqU5oIeTrB6fN4zQ7w'), '/f/{token}');
    assert.strictEqual(t('/f/AFk9xQ2bR7mZtL0pWc3VnY8sHdEg==w100-v0.5'), '/f/{token}');
    assert.strictEqual(t('/maps/@47.62,-122.34,3a,75y,-10.5h,90t'), '/maps/{coordinates}');
});

test('ordinary words, slugs and key=value-free paths are still left alone', () => {
    // The new rules must not eat segments the old rules deliberately kept.
    const t = capture.pathTemplate;
    assert.strictEqual(t('/api/graphql/'), '/api/graphql/');
    assert.strictEqual(t('/v1/posts/1234'), '/v1/posts/{id}');
    assert.strictEqual(t('/blog/my-long-article-title-about-things'), '/blog/my-long-article-title-about-things');
    assert.strictEqual(t('/dir/1+Main+St'), '/dir/1+Main+St', 'only a maps directions path collapses addresses');
    assert.strictEqual(t('/search;lang=en'), '/search;lang=en', 'a plain key=value segment is not protobuf');
    assert.strictEqual(t('/js/k=v'), '/js/k=v', 'a k= segment outside a _/<kind>/ bundle prefix is kept');
});

test('the digest reports timing gaps that suggest action boundaries', () => {
    // A human pausing between actions is the only signal in the traffic that
    // says "a new action started here".
    const digest = capture.buildDigest(har([
        { startedDateTime: '2026-01-01T12:00:00Z', time: 5, request: { method: 'GET', url: 'https://api.example.com/a' }, response: { status: 200, content: {} } },
        { startedDateTime: '2026-01-01T12:00:01Z', time: 5, request: { method: 'GET', url: 'https://api.example.com/b' }, response: { status: 200, content: {} } },
        { startedDateTime: '2026-01-01T12:00:31Z', time: 5, request: { method: 'POST', url: 'https://api.example.com/c' }, response: { status: 201, content: {} } }
    ]));
    assert.ok(digest.gaps.length >= 1, 'a 30s pause is an action boundary');
    const gap = digest.gaps[0];
    assert.ok(gap.seconds >= 29);
    assert.strictEqual(gap.beforeIndex, 1);
});

test('the digest counts the frames of a socket and records their shapes, not their data (#262)', () => {
    // A socket is one handshake and many frames; the frames are what it is
    // for. Without counts and shapes the catalogue sees one GET and nothing of
    // what was sent over it.
    const socket = { startedDateTime: '2026-01-01T12:00:00Z', time: 900, _resourceType: 'websocket',
        request: { method: 'GET', url: 'wss://capi.example.com/freews' },
        response: { status: 101, content: {} },
        _webSocketMessages: [
            { type: 'send', time: 1, opcode: 1, data: '{"action":"submit_ot","rev":0,"doc_len":16}' },
            { type: 'receive', time: 2, opcode: 1, data: '{"action":"alert","point":"Spelling","replacements":["There"]}' },
            { type: 'receive', time: 3, opcode: 1, data: 'not json' },
            { type: 'receive', time: 4, opcode: 2, data: 'AAE=' }
        ] };
    const digest = capture.buildDigest(har([socket]));
    const group = digest.groups[0];
    assert.deepStrictEqual(group.frames, { sent: 1, received: 3 });
    assert.deepStrictEqual(group.requestShape, ['action', 'rev', 'doc_len']);
    assert.deepStrictEqual(group.responseShape, ['action', 'point', 'replacements']);
    assert.ok(!JSON.stringify(digest).includes('There'), 'a frame value leaked into the digest');
    const plain = capture.buildDigest(har([{ startedDateTime: '2026-01-01T12:00:00Z', time: 1,
        request: { method: 'GET', url: 'https://api.example.com/a' }, response: { status: 200, content: {} } }]));
    assert.ok(!('frames' in plain.groups[0]), 'an HTTP group carries no frame counts');
});

test('a socket written when it closed does not hide a pause between requests (#262)', () => {
    // A socket's entry is written when it closes, carrying the time it OPENED
    // and spanning everything after: measured as the previous entry, it ate
    // the real pause between the requests either side of it.
    const digest = capture.buildDigest(har([
        { startedDateTime: '2026-01-01T12:00:00Z', time: 5, request: { method: 'GET', url: 'https://api.example.com/a' }, response: { status: 200, content: {} } },
        { startedDateTime: '2026-01-01T12:00:01Z', time: 120000, _resourceType: 'websocket', _webSocketMessages: [],
            request: { method: 'GET', url: 'wss://api.example.com/ws' }, response: { status: 101, content: {} } },
        { startedDateTime: '2026-01-01T12:01:00Z', time: 5, request: { method: 'POST', url: 'https://api.example.com/c' }, response: { status: 201, content: {} } }
    ]));
    assert.deepStrictEqual(digest.gaps.map((g) => [g.beforeIndex, g.afterIndex]), [[0, 2]]);
});

test('the shapes of a socket are capped, so id-keyed frames cannot grow them without end (#262)', () => {
    const messages = [];
    for (let i = 0; i < 500; i++) messages.push({ type: 'receive', time: i, opcode: 1, data: JSON.stringify({ [`doc${i}`]: 1 }) });
    const digest = capture.buildDigest(har([{ startedDateTime: '2026-01-01T12:00:00Z', time: 1, _resourceType: 'websocket',
        _webSocketMessages: messages, request: { method: 'GET', url: 'wss://api.example.com/ws' }, response: { status: 101, content: {} } }]));
    assert.ok(digest.groups[0].responseShape.length <= 50, `${digest.groups[0].responseShape.length} keys`);
    assert.strictEqual(digest.groups[0].frames.received, 500);
});

test('the digest records content types and payload shapes, not payloads', () => {
    // A digest that embedded bodies would be as big as the capture, and would
    // carry the credentials the confinement rule exists to contain.
    const digest = capture.buildDigest(har([
        {
            startedDateTime: '2026-01-01T12:00:00Z', time: 5,
            request: { method: 'POST', url: 'https://api.example.com/v1/posts', postData: { mimeType: 'application/json', text: '{"title":"x","secret":"sk-live-abcdefghijklmnop"}' } },
            response: { status: 201, content: { mimeType: 'application/json', text: '{"id":1,"title":"x"}' } }
        }
    ]));
    const group = digest.groups[0];
    assert.deepStrictEqual(group.requestShape.sort(), ['secret', 'title']);
    assert.deepStrictEqual(group.responseShape.sort(), ['id', 'title']);
    assert.doesNotMatch(JSON.stringify(digest), /sk-live-abcdefghijklmnop/,
        'the digest must carry shapes, never values');
});

// ---------------------------------------------------------------------------
// Stage 7 -- the catalogue scaffold
// ---------------------------------------------------------------------------

test('the catalogue scaffold has one Observed row per group', () => {
    const digest = capture.buildDigest(har([
        { startedDateTime: '2026-01-01T12:00:00Z', time: 5, request: { method: 'GET', url: 'https://api.example.com/a' }, response: { status: 200, content: {} } },
        { startedDateTime: '2026-01-01T12:00:01Z', time: 5, request: { method: 'POST', url: 'https://api.example.com/b' }, response: { status: 201, content: {} } }
    ]));
    const rows = capture.buildCatalogueScaffold(digest, { capturedUtc: '2026-01-01T12:00:00Z' });

    assert.strictEqual(rows.length, 2);
    for (const row of rows) {
        assert.strictEqual(row.Status, 'Observed',
            'nothing is Exercised until an AI has actually extracted a reference for it');
        assert.strictEqual(row.HarFile, null);
        assert.ok(Array.isArray(row.Methods) && Array.isArray(row.Endpoints));
        assert.ok(Object.prototype.hasOwnProperty.call(row, 'Action'));
        assert.ok(Object.prototype.hasOwnProperty.call(row, 'Description'));
        assert.strictEqual(row.CapturedUtc, '2026-01-01T12:00:00Z');
    }
});

test('the scaffold leaves the reference facts NULL, never zero', () => {
    // A scaffold row describes a digest GROUP: no reference has been extracted
    // yet, so there is nothing to have measured. Writing `0` would state a fact
    // nobody checked, in the exact shape of the defect the structured catalogue
    // exists to prevent -- a row asserting something about a file that does not
    // support it (issue #379). verify-har-catalogue.js recomputes these once the
    // row names a reference, so a null that was never filled in is reported
    // rather than mistaken for a measurement.
    const digest = capture.buildDigest(har([
        { startedDateTime: '2026-01-01T12:00:00Z', time: 5, request: { method: 'POST', url: 'https://api.example.com/b' }, response: { status: 201, content: {} } }
    ]));
    const row = capture.buildCatalogueScaffold(digest)[0];

    for (const field of ['RequestBodies', 'RequestBytes', 'ResponseBytes']) {
        assert.ok(Object.prototype.hasOwnProperty.call(row, field),
            `${field} must be present so the cataloguer knows to fill it in`);
        assert.strictEqual(row[field], null, `${field} must not claim a measurement`);
    }
    assert.deepStrictEqual(row.Related, []);
});

// ---------------------------------------------------------------------------
// Stage 7a -- Provider, derived PER ROW from the row's own endpoint host
// (issue #428)
// ---------------------------------------------------------------------------

test('Provider is derived from the ROW\'s own endpoint host, not the capture start URI', () => {
    // THE FALSIFIER. A capture of one site routinely spans several hosts --
    // the site's own API, a CDN, a third party. Deriving every row's
    // Provider from the capture's single start URI would stamp one
    // provider onto rows that are not that provider: a row asserting
    // something nobody checked (issue #379's defect). Two groups on two
    // different hosts MUST end up with two different Provider values. An
    // implementation that instead reads `digest.uri` (the start URI) would
    // give both rows the same value here and fail this assertion.
    const digest = capture.buildDigest(har([
        { startedDateTime: '2026-01-01T12:00:00Z', time: 5, request: { method: 'GET', url: 'https://api.example.com/a' }, response: { status: 200, content: {} } },
        { startedDateTime: '2026-01-01T12:00:01Z', time: 5, request: { method: 'GET', url: 'https://cdn.otherhost.net/b' }, response: { status: 200, content: {} } }
    ]), { uri: 'https://api.example.com/start' });

    const rows = capture.buildCatalogueScaffold(digest);
    const byHost = new Map(rows.map((row) => [row.Endpoints[0].split('/')[0], row.Provider]));

    assert.strictEqual(byHost.get('api.example.com'), 'example');
    assert.strictEqual(byHost.get('cdn.otherhost.net'), 'otherhost');
    assert.notStrictEqual(byHost.get('api.example.com'), byHost.get('cdn.otherhost.net'),
        'rows for different hosts must carry different Provider values');
});

test('Provider stays null when the row\'s host yields no slug', () => {
    // A GUARD, not the falsifier above: `providerSlug` itself decides
    // derivability, and this pins that the scaffold does not paper over a
    // host it cannot name with an invented value. Constructed directly
    // against buildCatalogueScaffold (rather than through buildDigest+a HAR)
    // because a real URL parsed by `new URL()` always yields a non-empty
    // host, and the case under test is precisely a group whose host does not.
    const digest = {
        capturedUtc: '2026-01-01T12:00:00Z',
        groups: [{ host: '', method: 'GET', pathTemplate: '/x', count: 1 }]
    };

    const row = capture.buildCatalogueScaffold(digest)[0];

    assert.strictEqual(row.Provider, null,
        'null means "a human still has to say" -- inventing a value here would repeat the #379 defect');
});

test('Provider agrees with the <provider>/ directory the reference is nested in', () => {
    // The catalogue (Provider) and the filesystem (the directory
    // referenceRelativePath nests the extract under) must not be able to
    // disagree, because both are read to place the same file. Both are
    // driven by the same providerSlug: this row's host for Provider, the
    // capture's own start URI for the nesting directory (issue #377). They
    // agree here because the row's host and the capture's start host are the
    // same registrable provider -- the ordinary case a scaffolded capture is
    // extracted from.
    const digest = capture.buildDigest(har([
        { startedDateTime: '2026-01-01T12:00:00Z', time: 5, request: { method: 'GET', url: 'https://api.example.com/a' }, response: { status: 200, content: {} } }
    ]), { uri: 'https://api.example.com/start' });

    const row = capture.buildCatalogueScaffold(digest)[0];
    const relativePath = capture.referenceRelativePath({ uri: 'https://api.example.com/start', describe: 'test' }, { action: 'test', now: new Date('2026-01-01') });
    const nestingDirectory = relativePath.split('/')[0];

    assert.strictEqual(row.Provider, nestingDirectory);
});

test('Provider agrees with the directory for a PORT-bearing host too', () => {
    // `group.host` comes from `URL#host` (host PLUS port, e.g.
    // `localhost:3000`); `referenceRelativePath` slugs `URL#hostname` (host
    // only) to pick the nesting directory. A local dev server is a routine
    // capture target, and slugging `group.host` unstripped would turn
    // `localhost:3000` into `Provider: 'localhost-3000'` while the reference
    // still lands under `localhost/` -- the exact disagreement the previous
    // test cannot see because its host carries no port.
    const digest = capture.buildDigest(har([
        { startedDateTime: '2026-01-01T12:00:00Z', time: 5, request: { method: 'GET', url: 'http://localhost:3000/a' }, response: { status: 200, content: {} } }
    ]), { uri: 'http://localhost:3000/start' });

    const row = capture.buildCatalogueScaffold(digest)[0];
    const relativePath = capture.referenceRelativePath({ uri: 'http://localhost:3000/start', describe: 'test' }, { action: 'test', now: new Date('2026-01-01') });
    const nestingDirectory = relativePath.split('/')[0];

    assert.strictEqual(row.Provider, 'localhost');
    assert.strictEqual(row.Provider, nestingDirectory);
});

test('the scaffold templates endpoints with the shared function, not a private copy', () => {
    // buildCatalogueScaffold writes `Endpoints` from the digest; the guard
    // recomputes them from the reference. Two implementations that agree today
    // would drift, and the drift surfaces as every scaffolded row failing the
    // guard the moment it is committed -- which looks like a broken gate, so
    // the fix people reach for is to weaken the gate.
    const harCatalogue = require(path.join(__dirname, '..', 'har', 'har-catalogue.js'));
    assert.strictEqual(capture.pathTemplate, harCatalogue.pathTemplate);

    const digest = capture.buildDigest(har([
        { startedDateTime: '2026-01-01T12:00:00Z', time: 5, request: { method: 'GET', url: 'https://api.example.com/v1/posts/1234567890' }, response: { status: 200, content: {} } }
    ]));
    assert.deepStrictEqual(capture.buildCatalogueScaffold(digest)[0].Endpoints,
        ['api.example.com/v1/posts/{id}']);
});

test('the digest and the guard name the same endpoints for the same traffic', () => {
    // THE CRIES-WOLF FAILURE THIS PREVENTS. buildCatalogueScaffold writes a
    // row's `Endpoints` from the digest; verify-har-catalogue.js recomputes
    // them from the reference and fails the row on any disagreement. If the two
    // derived an endpoint by even slightly different rules, correct output
    // would fail its own check -- and the repair everyone reaches for is to
    // weaken the gate, not to fix the derivation.
    //
    // Sharing `pathTemplate` is necessary but not sufficient: the host half is
    // composed separately on each side. This asserts the composed result.
    const harCatalogue = require(path.join(__dirname, '..', 'har', 'har-catalogue.js'));
    const entries = [
        { startedDateTime: '2026-01-01T12:00:00Z', time: 5, request: { method: 'GET', url: 'https://api.example.com/v1/posts/1234567890' }, response: { status: 200, content: {} } },
        { startedDateTime: '2026-01-01T12:00:01Z', time: 5, request: { method: 'POST', url: 'https://api.example.com:8443/v1/posts' }, response: { status: 201, content: {} } },
        { startedDateTime: '2026-01-01T12:00:02Z', time: 5, request: { method: 'GET', url: 'https://cdn.example.com/a/550e8400-e29b-41d4-a716-446655440000' }, response: { status: 200, content: {} } },
    ];

    const fromDigest = capture.buildDigest(har(entries)).groups
        .map((g) => `${g.host}${g.pathTemplate}`);

    // Methods travel the same two paths and must normalise the same way. The
    // digest used to store the verb exactly as the capture recorded it while
    // the guard uppercased, so a scaffold row reading ["get"] failed the guard
    // on casing alone -- correct data reported as wrong, which is the cries-wolf
    // failure the endpoint parity above exists to prevent, one field over.
    const lower = [
        { startedDateTime: '2026-01-01T12:00:00Z', time: 5, request: { method: 'get', url: 'https://api.example.com/v1/a' }, response: { status: 200, content: {} } },
        { startedDateTime: '2026-01-01T12:00:01Z', time: 5, request: { method: 'GET', url: 'https://api.example.com/v1/a' }, response: { status: 200, content: {} } },
    ];
    const lowerDigest = capture.buildDigest(har(lower));
    assert.deepStrictEqual(lowerDigest.groups.map((g) => g.method), ['GET'],
        'a lowercase verb must normalise, and must not split one endpoint into two groups');
    assert.deepStrictEqual(capture.buildCatalogueScaffold(lowerDigest)[0].Methods, ['GET']);

    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'endpoint-parity-'));
    const file = path.join(dir, 'ref.har');
    fs.writeFileSync(file, JSON.stringify(har(entries)));
    const fromGuard = harCatalogue.measureReference(file).Endpoints;

    assert.deepStrictEqual([...new Set(fromDigest)].sort(), fromGuard,
        'the digest and the guard disagree about what endpoint this traffic hit');
});

test('the catalogue is dated to the recording, not to the processing run', () => {
    // Defaulting capturedUtc to "now" dates every row to the scrub instead of
    // the capture, which answers "how old is this evidence of their API" with
    // the wrong number -- and that question is most of why the date is in the
    // filename convention at all.
    const digest = capture.buildDigest(
        har([{ startedDateTime: '2026-01-01T12:00:00Z', time: 5, request: { method: 'GET', url: 'https://api.example.com/a' }, response: { status: 200, content: {} } }]),
        { capturedUtc: '2026-01-01T12:00:00Z' });
    assert.strictEqual(digest.capturedUtc, '2026-01-01T12:00:00Z');
    // The scaffold inherits it rather than stamping its own clock.
    assert.strictEqual(capture.buildCatalogueScaffold(digest)[0].CapturedUtc, '2026-01-01T12:00:00Z');
});

test('the digest reduces the start URL to an origin, dropping any credential in it', () => {
    // The operator types the URL, and a magic-link / password-reset / signed
    // start URL carries its token in the query or the path. digest.json is
    // written to the COMMITTABLE output path, so echoing that URL back
    // verbatim would put a live credential exactly where the whole design
    // promises only scrubbed artifacts land.
    const digest = capture.buildDigest(
        har([{ startedDateTime: '2026-01-01T12:00:00Z', time: 5, request: { method: 'GET', url: 'https://api.example.com/a' }, response: { status: 200, content: {} } }]),
        { uri: 'https://app.example.com/reset?token=eyJhbGciOiJIUzI1NiJ9.secret' });
    assert.strictEqual(digest.uri, 'https://app.example.com');
    assert.doesNotMatch(JSON.stringify(digest), /eyJhbGciOiJIUzI1NiJ9|secret/);
});

// ---------------------------------------------------------------------------
// postProcess -- the containment property, end to end
// ---------------------------------------------------------------------------

// postProcess shells to the real sanitize-har.js and verify-scrub.js, which
// discover the operator profile by walking up from the working directory. So
// these run inside a sandbox with a real profile: a stubbed scrub would prove
// only that the stub works, and the property under test is precisely that the
// real one ran.
function withSandbox(name, entries, fn) {
    // A real repository with the tables gitignored: postProcess shells out to
    // the actual scrub, which since #318 refuses a destination git will not
    // confirm is ignored.
    const dir = initProtectedRepo(tmpDir(name));
    const sessionDir = path.join(dir, '.har-captures', '2026-01-01-120000');
    const outputPath = path.join(dir, 'docs', 'har-reference');
    fs.mkdirSync(sessionDir, { recursive: true });
    fs.writeFileSync(path.join(dir, '.har-profile.json'), JSON.stringify({
        salt: 'test-salt',
        literals: { 'operator@example.com': '<UserEmail>' }
    }), 'utf8');
    const harPath = path.join(sessionDir, 'raw.har');
    fs.writeFileSync(harPath, JSON.stringify(har(entries)), 'utf8');
    const session = {
        uri: 'https://app.example.com/start',
        describe: null,
        sessionDir,
        harPath,
        outputPath,
        startedUtc: '2026-01-01T12:00:00Z'
    };
    const cwd = process.cwd();
    process.chdir(dir);
    try { return fn(session, { dir, outputPath, harPath }); } finally { process.chdir(cwd); }
}

const okEntry = {
    startedDateTime: '2026-01-01T12:00:00Z', time: 5,
    request: { method: 'GET', url: 'https://api.example.com/v1/thing', headers: [], queryString: [], cookies: [], headersSize: 10, bodySize: 0 },
    response: { status: 200, statusText: 'OK', headers: [], cookies: [], redirectURL: '', headersSize: 10, bodySize: 2, content: { size: 2, mimeType: 'application/json', text: '{}' } },
    cache: {}, timings: { send: 1, wait: 3, receive: 1 }
};

test('postProcess builds the digest from the SCRUBBED capture, not the raw one', () => {
    // The raw carries the operator's own identifier. If the digest is computed
    // from it, that identifier reaches the host-named output folder -- the
    // directory the design promises receives only scrubbed, verified artifacts.
    const leaky = JSON.parse(JSON.stringify(okEntry));
    leaky.request.url = 'https://api.example.com/v1/users/operator@example.com/posts';

    withSandbox('pp-scrubbed', [leaky], (session, paths) => {
        const state = capture.postProcess(session);
        assert.deepStrictEqual(state.errors, [], 'the scrub itself must succeed');
        const digestText = fs.readFileSync(state.digest.path, 'utf8');
        assert.doesNotMatch(digestText, /operator@example\.com/,
            'the operator literal must not survive into the digest');
        const catalogueText = fs.readFileSync(state.catalogue.path, 'utf8');
        assert.doesNotMatch(catalogueText, /operator@example\.com/,
            'nor into the catalogue, whose Endpoints come from the same groups');
    });
});

test('postProcess writes nothing to the output path when the scrub fails', () => {
    // Reporting a digest built from an unscrubbed capture would be worse than
    // reporting no digest: it looks like a safe artifact.
    withSandbox('pp-noscrub', [okEntry], (session, paths) => {
        fs.unlinkSync(path.join(paths.dir, '.har-profile.json'));   // scrub cannot run
        const state = capture.postProcess(session);
        assert.ok(state.errors.length, 'a failed scrub must be reported');
        assert.ok(!fs.existsSync(path.join(paths.outputPath, 'digest.json')),
            'no digest may be derived from an unscrubbed capture');
        assert.ok(!fs.existsSync(path.join(paths.outputPath, 'catalogue.json')));
        assert.ok(fs.existsSync(paths.harPath), 'the raw capture is always kept');
    });
});

test('postProcess writes nothing to the output path when the scrub does not VERIFY', () => {
    // The dangerous middle case: sanitize-har.js runs and writes a file, but
    // verify-scrub.js then finds a leak in it. Gating on "a scrubbed file
    // exists" instead of "the scrub verified clean" lets that file, plus a
    // digest and catalogue derived from it, land in the committable output
    // path -- and exit 6 arrives only AFTER they are already on disk, so
    // `git add -A` beats the warning.
    //
    // The verdict is injected rather than provoked. The two stages apply
    // deliberately different detectors, so a value they disagree about exists
    // -- but pinning THIS behavior to whichever value currently splits them
    // would test sanitize-har.js's pattern list, not the decision under test,
    // and would silently stop covering it the day that list grows.
    //
    // sanitize still runs for real, so scrubbed.har is genuinely written and
    // the assertion "nothing was left behind" has something to be wrong about.
    withSandbox('pp-unverified', [okEntry], (session, paths) => {
        const state = capture.postProcess(session, {
            run: (script, argv) => script.endsWith('verify-scrub.js')
                ? { ok: false, status: 3, stdout: '', stderr: 'leak detected' }
                : capture.runNode(script, argv)
        });

        assert.strictEqual(state.scrubbed.verified, false);
        assert.ok(!fs.existsSync(path.join(paths.outputPath, 'digest.json')),
            'no digest may be derived from a capture that failed the leak gate');
        assert.ok(!fs.existsSync(path.join(paths.outputPath, 'catalogue.json')));
        // sanitize writes scrubbed.har before verify judges it, so a rejected
        // scrub would otherwise leave a known-leaking file in the committable
        // directory, named as though it were the safe artifact.
        assert.ok(!fs.existsSync(path.join(paths.outputPath, 'scrubbed.har')),
            'a scrub the gate rejected must not be left in the output path');
        assert.ok(fs.existsSync(paths.harPath),
            'the raw capture is still kept -- it is the only copy of the recording');
        assert.ok(state.errors.length, 'and the failure must be reported');
    });
});

test('postProcess hands the sign-in values to the scrub and the gate on stdin, never argv (#115)', () => {
    // The values the recorder filled into a sign-in form. argv is readable by
    // every other process on the machine; stdin is not.
    const filled = ['operator@example.test', 'pp-literal-password-115'];
    withSandbox('pp-literals', [okEntry], (session) => {
        const calls = [];
        capture.postProcess(session, {
            literals: filled,
            run: (script, argv, cwd, input) => {
                calls.push({ script: path.basename(script), argv, input });
                return capture.runNode(script, argv, cwd, input);
            }
        });
        for (const name of ['sanitize-har.js', 'verify-scrub.js']) {
            const call = calls.find((c) => c.script === name);
            assert.ok(call, `${name} was not run`);
            assert.ok(call.argv.join(' ').includes('--literals -'), `${name} was not told to read stdin`);
            assert.deepStrictEqual(JSON.parse(call.input), filled, `${name} did not receive the values`);
            for (const v of filled) {
                assert.ok(!call.argv.join(' ').includes(v), `${name} received a value on its command line`);
            }
        }
    });
});

test('postProcess says so when a signed-in capture is scrubbed without its sign-in values (#115)', () => {
    // `stop` after the recorder died: the values died with it.
    withSandbox('pp-literals-missing', [okEntry], (session) => {
        session.signIn = { source: 'bitwarden', signedIn: true };
        const state = capture.postProcess(session);
        assert.ok(state.warnings.some((w) => /sign-in/.test(w) && /field name only/.test(w)),
            'the missing check must be reported, not read as a pass');
    });
    withSandbox('pp-literals-none', [okEntry], (session) => {
        const state = capture.postProcess(session);
        assert.ok(!state.warnings.some((w) => /sign-in/.test(w)), 'no sign-in, no warning');
    });
});

test('postProcess still produces artifacts when the scrub verifies', () => {
    // The mirror of the gate above. Without it, "withhold on failure" could
    // regress into "withhold always" and every test above would still pass.
    withSandbox('pp-verified', [okEntry], (session, paths) => {
        const state = capture.postProcess(session);
        assert.strictEqual(state.scrubbed.verified, true);
        assert.ok(fs.existsSync(path.join(paths.outputPath, 'digest.json')));
        assert.ok(fs.existsSync(path.join(paths.outputPath, 'catalogue.json')));
    });
});

// ---------------------------------------------------------------------------
// #492 -- post-processing says what it is doing while it does it
// ---------------------------------------------------------------------------

/**
 * Run `fn` with every stderr write recorded instead of printed. `fn` receives
 * the live array, so it can ask what had been said AT THE MOMENT something
 * else happened -- which is the property under test: a label that arrives
 * after its stage has finished tells the operator nothing.
 */
function withRecordedStderr(fn) {
    const said = [];
    const original = process.stderr.write;
    process.stderr.write = (chunk) => { said.push(String(chunk)); return true; };
    try { return fn(said); } finally { process.stderr.write = original; }
}

test('postProcess names each stage BEFORE the stage runs, in pipeline order (#492)', () => {
    // The operator's report was "it appears to have frozen". A stage that
    // prints nothing until it is over is indistinguishable from a hang, so
    // what is pinned is what had been SAID when each piece of work started.
    withSandbox('pp-progress', [okEntry], (session, paths) => {
        const saidWhen = {};
        withRecordedStderr((said) => {
            capture.postProcess(session, {
                run: (script, argv) => {
                    saidWhen[path.basename(script)] = said.join('');
                    return capture.runNode(script, argv);
                }
            });
            saidWhen.end = said.join('');
        });

        assert.match(saidWhen['sanitize-har.js'] || '', /capture-har: scrubbing \d+(\.\d)? KB \.\.\./,
            'the scrub must be announced, with the size being scrubbed, before it starts');
        assert.doesNotMatch(saidWhen['sanitize-har.js'], /verifying the scrub/,
            'and the verify stage must not be announced before it is reached');
        assert.match(saidWhen['verify-scrub.js'] || '', /capture-har: verifying the scrub \.\.\./,
            'the leak gate must be announced before it runs');
        assert.doesNotMatch(saidWhen['verify-scrub.js'], /building the digest/);
        assert.match(saidWhen.end, /capture-har: building the digest \.\.\./);
        const order = ['scrubbing', 'verifying the scrub', 'building the digest']
            .map((label) => saidWhen.end.indexOf(label));
        assert.deepStrictEqual(order.slice().sort((a, b) => a - b), order,
            `stages must be announced in pipeline order, got offsets ${order}`);
    });
});

test('the digest is announced before it is written, not after (#492)', () => {
    withSandbox('pp-progress-digest', [okEntry], (session, paths) => {
        const digestPath = path.join(paths.outputPath, 'digest.json');
        let digestExistedWhenAnnounced = null;
        const original = process.stderr.write;
        process.stderr.write = (chunk) => {
            if (/building the digest/.test(String(chunk))) {
                digestExistedWhenAnnounced = fs.existsSync(digestPath);
            }
            return true;
        };
        try { capture.postProcess(session); } finally { process.stderr.write = original; }
        assert.strictEqual(digestExistedWhenAnnounced, false,
            'the digest label must precede the digest -- a label after the fact is not progress');
        assert.ok(fs.existsSync(digestPath), 'and the digest must then actually be written');
    });
});

test('the AI catalogue child is run under the heartbeat wrapper, with its argv intact (#492)', () => {
    // ~95% of post-stop wall time is this one child, and it prints nothing
    // under `-p`. Running it through the wrapper is what makes the wait
    // visible; the argv after the wrapper must be exactly what the child was
    // always given, or the catalogue pass itself changes.
    const { command, args } = capture.catalogueChildCommand('the prompt');
    assert.strictEqual(command, process.execPath, 'the wrapper runs under this same node');
    assert.strictEqual(path.basename(args[0]), 'run-with-heartbeat.js');
    assert.ok(fs.existsSync(args[0]), `the wrapper must exist at ${args[0]}`);
    assert.deepStrictEqual(args.slice(1, 4), ['claude', '-p', 'the prompt'],
        'the prompt is the positional argument straight after -p');
});

// ---------------------------------------------------------------------------
// #149 -- the catalogue child must be ALLOWED to catalogue
//
// A bare `claude -p <prompt>` runs in the default permission mode, cannot ask,
// and so is refused every Edit and every `node` command the prompt tells it to
// run. It then exits 0. One real capture ended with 696 untouched Observed rows,
// `pending: false` and no error -- the child's own transcript showing nine
// refusals and a final message saying it had written nothing.
// ---------------------------------------------------------------------------

/** The permissions the catalogue child is launched with, from its `--settings`. */
function catalogueGrant(args) {
    const at = args.indexOf('--settings');
    assert.ok(at > 0, 'the catalogue child must be given a permissions grant (#149)');
    const settings = JSON.parse(args[at + 1]);
    assert.deepStrictEqual(Object.keys(settings), ['permissions'], 'the settings carry permissions and nothing else');
    return settings.permissions;
}

test('the catalogue child is granted exactly the read, the edit and the four commands it needs (#149)', () => {
    const { args } = capture.catalogueChildCommand('the prompt');
    const grant = catalogueGrant(args);
    const c = capture.catalogueScriptCommands();
    assert.deepStrictEqual(Object.keys(c).sort(), ['extract', 'render', 'verifyCatalogue', 'verifyReference']);

    // AN ALLOWLIST, compared whole. The child runs beside raw.har and its live
    // cookies and reads untrusted page content; any rule added here has to be
    // added to this test on purpose.
    assert.deepStrictEqual(grant.allow, [
        'Read(./**)',
        'Edit(./catalogue.json)',
        `Bash(${c.extract} *)`,
        `Bash(${c.render} *)`,
        `Bash(${c.verifyReference} *)`,
        `Bash(${c.verifyCatalogue} *)`
    ]);
    // What the tools write stays in the capture directory: the extractor writes
    // wherever --out says, cookies and all.
    assert.deepStrictEqual(grant.deny, [
        `Bash(${c.extract} *--out*)`,
        `Bash(${c.extract} *..*)`,
        `Bash(${c.render} *..*)`,
        `Bash(${c.verifyReference} *..*)`,
        `Bash(${c.verifyCatalogue} *..*)`
    ]);

    assert.ok(!args.includes('--dangerously-skip-permissions'), 'never skip permissions');
    assert.ok(!args.includes('--allowedTools'), 'the grant is the settings JSON alone');
    const mode = args.indexOf('--permission-mode');
    assert.ok(mode > 0, 'the permission mode is stated, not left to the operator settings');
    assert.strictEqual(args[mode + 1], 'default',
        'default mode: what the grant omits is refused, not judged');
});

test('a scripts path with spaces and parentheses yields rules naming it verbatim (#149)', () => {
    // `C:/Program Files (x86)/...` broke the --allowedTools argv form: the CLI
    // split the rule at the parenthesis and refused the command it named.
    const dir = path.join(tmpDir('catalogue-parens'), 'Program Files (x86)', 'scripts');
    const c = capture.catalogueScriptCommands(dir);
    const script = path.join(dir, 'har', 'extract-har-reference.js').replace(/\\/g, '/');
    assert.strictEqual(c.extract, `node "${script}"`, 'a path with a space is quoted');
    const { args } = capture.catalogueChildCommand('p', c);
    const grant = catalogueGrant(args);
    assert.ok(grant.allow.includes(`Bash(node "${script}" *)`), 'and the rule carries it whole');
});

function catalogueGrantFor(session) {
    fs.mkdirSync(session.outputPath, { recursive: true });
    const cataloguePath = path.join(session.outputPath, 'catalogue.json');
    fs.writeFileSync(cataloguePath, '[]', 'utf8');
    const calls = [];
    capture.runCatalogue(session, path.join(session.outputPath, 'digest.json'), cataloguePath,
        { errors: [], warnings: [] }, {
            runnerContext: { env: {}, isTty: true, claudeOnPath: true },
            spawn: (command, args) => { calls.push(args); return { status: 0 }; }
        });
    assert.strictEqual(calls.length, 1);
    return catalogueGrant(calls[0]);
}

test('with an explicit output path, the child may read the raw capture and step log by exact file (#149)', () => {
    // The prompt names both; with -OutputPath they stay in the session
    // directory under the captures root, outside the child's cwd.
    const root = tmpDir('catalogue-explicit-out');
    const sessionDir = path.join(root, '.har-captures', 'host', 'stamp');
    fs.mkdirSync(sessionDir, { recursive: true });
    const session = {
        harPath: path.join(sessionDir, 'raw.har'),
        agentLogPath: path.join(sessionDir, 'agent-log.txt'),
        outputPath: path.join(root, 'docs', 'har-reference'),
        describe: null
    };
    const grant = catalogueGrantFor(session);
    const reads = grant.allow.filter((r) => r.startsWith('Read('));
    // Spelling is pinned by the absoluteReadRule test below; this pins WHICH files.
    assert.deepStrictEqual(reads, [
        'Read(./**)',
        `Read(${capture.absoluteReadRule(session.harPath)})`,
        `Read(${capture.absoluteReadRule(session.agentLogPath)})`
    ], 'one rule per file, never the session directory (it holds the substitution tables)');
});

test('in the default layout the read grant is the output path alone (#149)', () => {
    // outputPath IS the session directory: raw.har is already under ./**.
    const dir = path.join(tmpDir('catalogue-default-layout'), 'stamp');
    const grant = catalogueGrantFor({
        harPath: path.join(dir, 'raw.har'), agentLogPath: path.join(dir, 'agent-log.txt'),
        outputPath: dir, describe: null
    });
    assert.deepStrictEqual(grant.allow.filter((r) => r.startsWith('Read(')), ['Read(./**)']);
});

test('an absolute file is spelled the way permission rules read it (#149)', () => {
    if (process.platform === 'win32') {
        assert.strictEqual(capture.absoluteReadRule('D:\\Git\\x\\raw.har'), '//d/Git/x/raw.har');
    } else {
        assert.strictEqual(capture.absoluteReadRule('/home/u/x/raw.har'), '//home/u/x/raw.har');
    }
});

test('every catalogue command names a script that exists (#149)', () => {
    // A rule for a path that does not exist is a grant nobody can use -- the
    // child would be refused the real command and exit 0 again.
    const commands = capture.catalogueScriptCommands();
    for (const [key, command] of Object.entries(commands)) {
        const m = /^node ("?)(.+)\1$/.exec(command);
        assert.ok(m, `${key}: '${command}' must be 'node <script>'`);
        assert.ok(fs.existsSync(m[2]), `${key}: ${m[2]} must exist`);
        assert.ok(path.isAbsolute(m[2]), `${key}: the script path must be absolute -- the child runs in the output path`);
    }
});

test('the catalogue prompt hands the child the exact commands it is allowed to run (#149)', () => {
    // The shipped prompt said `node ../har/...`, which resolves from
    // scripts/capture/ but not from the output path the child runs in.
    const dir = tmpDir('catalogue-commands');
    const cataloguePath = path.join(dir, 'catalogue.json');
    fs.writeFileSync(cataloguePath, '[]', 'utf8');
    const calls = [];
    capture.runCatalogue({ harPath: path.join(dir, 'raw.har'), outputPath: dir, describe: null },
        path.join(dir, 'digest.json'), cataloguePath, { errors: [], warnings: [] }, {
            runnerContext: { env: {}, isTty: true, claudeOnPath: true },
            spawn: (command, args) => { calls.push(args); return { status: 0 }; }
        });
    assert.strictEqual(calls.length, 1);
    const args = calls[0];
    const prompt = args[args.indexOf('-p') + 1];
    for (const command of Object.values(capture.catalogueScriptCommands())) {
        assert.ok(prompt.includes(command), `the prompt must give the child '${command}'`);
    }
    const shipped = fs.readFileSync(path.join(__dirname, 'catalogue-prompt.md'), 'utf8');
    assert.doesNotMatch(shipped, /\.\.\/har\//,
        'catalogue-prompt.md must not give a path that only resolves from scripts/capture/');
});

test('an AI pass that exits 0 having described no row is a failed catalogue, not a finished one (#149)', () => {
    // The stub is exactly what the real child did: exit 0, touch nothing.
    withSandbox('pp-catalogue-noop', [okEntry], (session) => {
        let state;
        withRecordedStderr(() => {
            state = capture.postProcess(session, {
                runnerContext: { env: {}, isTty: true, claudeOnPath: true },
                spawn: () => ({ status: 0 })
            });
        });
        assert.ok(capture.isScaffoldOnly(state.catalogue.path), 'precondition: the scaffold is untouched');
        assert.strictEqual(state.catalogue.pending, true, 'the catalogue phase is still outstanding');
        assert.ok(state.errors.some((e) => /^catalogue: .*AI pass.*no row/i.test(e)),
            `the run must say the AI pass catalogued nothing; errors were ${JSON.stringify(state.errors)}`);
        assert.strictEqual(capture.postProcessExitCode(state, false), 6,
            'exit 6 -- the catalogue failed -- not 0');
    });
});

test('an AI pass that promotes a row is reported as done, with its action (#149)', () => {
    withSandbox('pp-catalogue-promotes', [okEntry], (session) => {
        let state;
        withRecordedStderr(() => {
            state = capture.postProcess(session, {
                runnerContext: { env: {}, isTty: true, claudeOnPath: true },
                spawn: (command, args, options) => {
                    const p = path.join(options.cwd, 'catalogue.json');
                    const rows = JSON.parse(fs.readFileSync(p, 'utf8'));
                    Object.assign(rows[0], {
                        Status: 'Exercised', Action: 'thing-read', Description: 'Reads the thing.'
                    });
                    fs.writeFileSync(p, JSON.stringify(rows), 'utf8');
                    return { status: 0 };
                }
            });
        });
        assert.deepStrictEqual(state.catalogue.actions, ['thing-read']);
        assert.strictEqual(state.catalogue.pending, false);
        assert.ok(!state.errors.some((e) => /^catalogue:/.test(e)),
            `no catalogue error; errors were ${JSON.stringify(state.errors)}`);
    });
});

test('postProcess really launches the AI child through the wrapper, after announcing it (#492)', () => {
    // The helper test above proves the argv; this proves the pipeline USES it.
    // Reverting runCatalogue to a bare `spawnSync('claude', ...)` would leave
    // the helper correct and unused, and only this test would notice.
    withSandbox('pp-progress-child', [okEntry], (session, paths) => {
        const spawned = [];
        withRecordedStderr((said) => {
            capture.postProcess(session, {
                runnerContext: { env: {}, isTty: true, claudeOnPath: true },
                spawn: (command, args, options) => {
                    spawned.push({ command, args, options, saidBefore: said.join('') });
                    return { status: 0 };
                }
            });
        });
        assert.strictEqual(spawned.length, 1, 'the claude-cli branch must spawn exactly one child');
        const [child] = spawned;
        assert.strictEqual(child.command, process.execPath);
        assert.strictEqual(path.basename(child.args[0]), 'run-with-heartbeat.js');
        assert.deepStrictEqual(child.args.slice(1, 3), ['claude', '-p']);
        assert.strictEqual(child.options.stdio, 'inherit', 'the child keeps the terminal');
        assert.strictEqual(child.options.cwd, session.outputPath);
        assert.match(child.saidBefore, /capture-har: cataloguing \(AI pass -- typically several minutes\) \.\.\./,
            'the AI pass must be announced before it starts');
    });
});

const heartbeat = require(path.join(__dirname, 'run-with-heartbeat.js'));

test('a child killed by a signal is not reported as an ordinary exit 1 (#492)', () => {
    // capture-har records "catalogue: claude exited N" from this status, so a
    // signalled death must stay distinguishable from the CLI exiting 1. The
    // shell convention: 128 + the signal number.
    const os = require('os');
    assert.strictEqual(heartbeat.exitStatusFor(3, null), 3);
    assert.strictEqual(heartbeat.exitStatusFor(0, null), 0);
    assert.strictEqual(heartbeat.exitStatusFor(null, 'SIGTERM'), 128 + os.constants.signals.SIGTERM);
    assert.strictEqual(heartbeat.exitStatusFor(null, 'SIGINT'), 128 + os.constants.signals.SIGINT);
    assert.notStrictEqual(heartbeat.exitStatusFor(null, null), 0, 'no code and no signal is not success');
});

test('elapsed time reads the way the operator reads a clock (#492)', () => {
    assert.strictEqual(heartbeat.formatElapsed(5000), '5s');
    assert.strictEqual(heartbeat.formatElapsed(45999), '45s');
    assert.strictEqual(heartbeat.formatElapsed(60000), '1m00s');
    assert.strictEqual(heartbeat.formatElapsed(270000), '4m30s');
    assert.strictEqual(heartbeat.formatElapsed(15 * 60000 + 2000), '15m02s');
});

test('a running child produces a heartbeat naming its elapsed time and pid (#492)', async () => {
    const said = [];
    const result = await heartbeat.runWithHeartbeat(
        process.execPath, ['-e', 'setTimeout(() => {}, 400)'],
        { intervalMs: 60, write: (line) => said.push(line) });

    assert.strictEqual(result.status, 0);
    const beats = said.filter((l) => /elapsed/.test(l));
    assert.ok(beats.length >= 2, `a 400 ms child at a 60 ms interval must beat repeatedly, got ${said}`);
    for (const beat of beats) {
        assert.match(beat, /^capture-har: cataloguing \.\.\. \d+s elapsed \(pid \d+\)$/);
        assert.strictEqual(Number(/pid (\d+)/.exec(beat)[1]), result.pid,
            'the pid printed must be the CHILD\'s -- the one an operator would look for');
    }
    assert.match(said[said.length - 1], /^capture-har: cataloguing finished after \d+s$/,
        'the end of the wait is said too, so the last heartbeat is not left hanging');
});

test('the heartbeat stops when the child does (#492)', async () => {
    const said = [];
    await heartbeat.runWithHeartbeat(process.execPath, ['-e', 'setTimeout(() => {}, 150)'],
        { intervalMs: 40, write: (line) => said.push(line) });
    const count = said.length;
    await new Promise((r) => setTimeout(r, 200));
    assert.strictEqual(said.length, count,
        'a heartbeat after the child exited would claim work that is no longer happening');
});

test('the child\'s exit status is what the wrapper reports (#492)', async () => {
    const result = await heartbeat.runWithHeartbeat(process.execPath, ['-e', 'process.exit(3)'],
        { intervalMs: 1000, write: () => {} });
    assert.strictEqual(result.status, 3,
        'capture-har records "catalogue: claude exited N" from this -- a masked failure reads as success');
});

test('a child that cannot be started is reported, not waited on (#492)', async () => {
    const said = [];
    const result = await heartbeat.runWithHeartbeat('definitely-not-a-command-492', [],
        { intervalMs: 20, write: (line) => said.push(line) });
    assert.notStrictEqual(result.status, 0, 'a child that never ran must not report success');
    assert.ok(said.some((l) => /could not start definitely-not-a-command-492/.test(l)),
        `the failure must be named, got ${JSON.stringify(said)}`);
    assert.ok(!said.some((l) => /elapsed/.test(l)), 'and nothing may claim it is running');
});

test('run as a script, the wrapper passes the child\'s exit status through (#492)', () => {
    // This is the door capture-har actually uses: spawnSync on the script,
    // reading status. The in-process tests above cannot see a broken main.
    const res = require('child_process').spawnSync(process.execPath,
        [path.join(__dirname, 'run-with-heartbeat.js'), process.execPath, '-e', 'process.exit(4)'],
        { encoding: 'utf8', windowsHide: true });
    assert.strictEqual(res.status, 4, `stderr: ${res.stderr}`);
    assert.match(res.stderr, /capture-har: cataloguing finished after \d+s/);
});

test('postProcess does not clobber a catalogue an earlier AI pass already filled in', () => {
    withSandbox('pp-keep', [okEntry], (session, paths) => {
        fs.mkdirSync(paths.outputPath, { recursive: true });
        const cataloguePath = path.join(paths.outputPath, 'catalogue.json');
        fs.writeFileSync(cataloguePath, JSON.stringify([{
            Action: 'composer-story-create', Description: 'named by a human',
            Methods: ['POST'], Endpoints: ['api.example.com/v1/posts'],
            EntryCount: 3, Status: 'Exercised', HarFile: 'x.har',
            CapturedUtc: '2026-01-01T12:00:00Z'
        }]), 'utf8');

        const state = capture.postProcess(session);
        const rows = JSON.parse(fs.readFileSync(cataloguePath, 'utf8'));
        assert.strictEqual(rows[0].Action, 'composer-story-create',
            're-capturing must not erase actions already named and exercised');
        assert.deepStrictEqual(state.catalogue.actions, ['composer-story-create']);
    });
});

// ---------------------------------------------------------------------------
// Stage 7b -- who runs the catalogue phase
// ---------------------------------------------------------------------------

test('an agent-driven run leaves the catalogue to the calling agent', () => {
    // Shelling out to a second AI from inside one is absurd; the agent that
    // launched the capture reads the digest itself.
    const decision = capture.decideCatalogueRunner({
        env: { CLAUDECODE: '1' },
        isTty: false,
        claudeOnPath: true
    });
    assert.strictEqual(decision.delegatedTo, 'agent');
    assert.strictEqual(decision.pending, true);
});

test('a human interactive run shells out to the claude CLI', () => {
    const decision = capture.decideCatalogueRunner({
        env: {},
        isTty: true,
        claudeOnPath: true
    });
    assert.strictEqual(decision.delegatedTo, 'claude-cli');
    assert.strictEqual(decision.pending, false);
});

// ---------------------------------------------------------------------------
// The claude CLI is installed but signed out (#426)
// ---------------------------------------------------------------------------

test('a signed-out or expired claude CLI is reported; a signed-in or unreadable one is not (#426)', () => {
    const now = Date.parse('2026-12-17T06:00:00Z');
    const status = (obj) => ({ status: 0, stdout: JSON.stringify(obj) });
    assert.strictEqual(capture.claudeSignInProblem(
        status({ loggedIn: true, loginExpiresAt: '2027-01-02T05:40:48.262Z' }), now), null);
    assert.match(capture.claudeSignInProblem(status({ loggedIn: false }), now) || '',
        /not signed in/);
    // The owner's run: installed, `--version` fine, login past its time limit.
    assert.match(capture.claudeSignInProblem(
        status({ loggedIn: true, loginExpiresAt: '2026-12-16T00:00:00Z' }), now) || '',
        /expired/);
    // An older CLI with no `auth status`, or output that is not JSON, must not
    // block a run that may well work.
    assert.strictEqual(capture.claudeSignInProblem({ status: 1, stdout: 'unknown command' }, now), null);
    assert.strictEqual(capture.claudeSignInProblem({ error: new Error('ENOENT') }, now), null);
    assert.strictEqual(capture.claudeSignInProblem(status({ loggedIn: true }), now), null,
        'no expiry (a token sign-in) is signed in');
});

test('a token in the environment skips the sign-in probe (#426)', () => {
    let probed = false;
    const spawn = () => { probed = true; return { status: 0, stdout: '{"loggedIn":false}' }; };
    assert.strictEqual(capture.claudeSignedOut({ env: { CLAUDE_CODE_OAUTH_TOKEN: 'x' }, spawn }), null);
    assert.strictEqual(probed, false);
    assert.match(capture.claudeSignedOut({ env: {}, spawn }) || '', /not signed in/);
});

test('a signed-out claude CLI skips the AI catalogue pass and says how to redo it (#426)', () => {
    const decision = capture.decideCatalogueRunner({
        env: {}, isTty: true, claudeOnPath: true,
        claudeSignedOut: 'the claude CLI sign-in expired at 2026-12-16T00:00:00Z'
    });
    assert.strictEqual(decision.delegatedTo, 'none');
    assert.strictEqual(decision.pending, true);

    const out = path.join(tmpDir('catalogue-signed-out'), 'session');
    fs.mkdirSync(out, { recursive: true });
    const cataloguePath = path.join(out, 'catalogue.json');
    fs.writeFileSync(cataloguePath, '[]', 'utf8');
    let spawned = false;
    const state = { errors: [], warnings: [] };
    const result = capture.runCatalogue({ outputPath: out, harPath: path.join(out, 'raw.har') },
        path.join(out, 'digest.json'), cataloguePath, state, {
            runnerContext: { env: {}, isTty: true, claudeOnPath: true,
                claudeSignedOut: 'the claude CLI sign-in expired at 2026-12-16T00:00:00Z' },
            spawn: () => { spawned = true; return { status: 1 }; }
        });
    assert.strictEqual(spawned, false, 'a pass that cannot sign in is not started');
    assert.strictEqual(result.pending, true);
    assert.match(result.skippedReason, /expired/);
    assert.match(result.skippedReason, /claude auth login/);
    assert.ok(result.skippedReason.includes(`Invoke-HarCatalogue '${out}'`),
        'the operator is given the command that catalogues this capture after signing in');
});

test('a catalogue whose many rows name one reference records that path once (#65)', () => {
    const out = path.join(tmpDir('catalogue-files-once'), 'session');
    fs.mkdirSync(out, { recursive: true });
    const cataloguePath = path.join(out, 'catalogue.json');
    const row = (n, harFile) => ({ Action: `get-a${n}`, Description: null, Status: 'Observed', HarFile: harFile });
    const rows = [];
    for (let i = 0; i < 300; i++) rows.push(row(i, 'shop/shop-browse-2026-01-01.har'));
    rows.push(row(300, 'shop/shop-checkout-2026-01-01.har'));
    rows.push(row(301, null));
    rows.push(row(302, 'shop/shop-browse-2026-01-01.har'));
    fs.writeFileSync(cataloguePath, JSON.stringify(rows), 'utf8');
    const result = capture.runCatalogue({ outputPath: out, harPath: path.join(out, 'raw.har') },
        path.join(out, 'digest.json'), cataloguePath, { errors: [], warnings: [] }, {
            runnerContext: { env: {}, isTty: false, claudeOnPath: false, claudeSignedOut: null },
            spawn: () => { throw new Error('no runner should start'); }
        });
    assert.deepStrictEqual(result.files,
        ['shop/shop-browse-2026-01-01.har', 'shop/shop-checkout-2026-01-01.har'],
        'each reference is listed once, in first-seen order');
});

test('with no runner available the step is reported, never silently dropped', () => {
    const decision = capture.decideCatalogueRunner({
        env: {},
        isTty: true,
        claudeOnPath: false
    });
    assert.strictEqual(decision.delegatedTo, 'none');
    assert.strictEqual(decision.pending, true);
    assert.ok(decision.promptPath, 'the operator must be told the prompt to run');
});

test('the catalogue prompt is a file, not a literal buried in the driver', () => {
    // One source of truth: the shell-out reads it and SKILL.md points an agent
    // at the same file, so the two can never drift.
    const promptPath = path.join(__dirname, 'catalogue-prompt.md');
    assert.ok(fs.existsSync(promptPath), 'catalogue-prompt.md must exist');
    const text = fs.readFileSync(promptPath, 'utf8');
    assert.match(text, /digest\.json/);
    assert.match(text, /extract-har-reference\.js/);
    assert.match(text, /verify-har-reference\.js/);
    assert.match(text, /Observed/);
});

// ---------------------------------------------------------------------------
// Stage 6 -- console output is levelled (#288)
//
// The console is the product here. An operator who just wants to browse and
// get a catalogue was reading a dozen lines of resolved paths, with the one
// line that matters -- how to end the recording cleanly -- buried among them.
//
// The lines are built as (level, text) pairs by pure functions and rendered
// through a threshold, so what an operator sees at each level is assertable
// without launching a browser or spawning a process.
// ---------------------------------------------------------------------------

function fakeSession(overrides) {
    return Object.assign({
        uri: 'https://example.com/',
        profileDir: '/tmp/profile-livetest-f76b1e97',
        storageState: null,
        externalProfile: false,
        harPath: '/tmp/.har-captures/example.com/2026-08-27-210525/raw.har',
        outputPath: '/tmp/example.com',
        cdpEndpoint: 'http://localhost:9333',
        port: 9333,
        requestedPort: 9333
    }, overrides);
}

test('setLogLevel rejects a value that is not a level', () => {
    // Silently falling back to `normal` would make a typo look like a working
    // --log-level, and the operator would blame the tool for ignoring them.
    assert.throws(() => capture.setLogLevel('loud'), /log-level/);
    capture.setLogLevel('normal');
});

test('log-level is an accepted start option', () => {
    assert.ok(capture.START_OPTIONS.includes('log-level'),
        'start must accept the level its PowerShell front door forwards');
});

test('the default banner names the site and how to end, not the paths', () => {
    const text = capture.renderLines(capture.startBannerLines(fakeSession()), 'normal');
    assert.match(text, /recording https:\/\/example\.com/);
    assert.match(text, /press ENTER/);
    assert.doesNotMatch(text, /profile:/, 'the profile path is a diagnostic');
    assert.doesNotMatch(text, /raw:/, 'the raw path is a diagnostic');
    assert.doesNotMatch(text, /cdp:/, 'the debugging endpoint is a diagnostic');
});

test('the verbose banner adds the resolved paths and the endpoint', () => {
    const text = capture.renderLines(capture.startBannerLines(fakeSession()), 'verbose');
    assert.match(text, /profile:\s+\/tmp\/profile-livetest/);
    assert.match(text, /raw:\s+\/tmp\/\.har-captures\/example\.com\//);
    assert.match(text, /output:\s+\/tmp\/example\.com/);
    assert.match(text, /cdp:\s+http:\/\/localhost:9333/);
});

test('the ENTER recommendation is one sentence, with no snapshot folklore', () => {
    // The old block spent three lines on Ctrl+C and a "recovery snapshot" that
    // no longer exists. Closing the window now yields a genuine raw.har, so
    // the recommendation is a preference, not a warning.
    const text = capture.renderLines(capture.startBannerLines(fakeSession()), 'verbose');
    assert.doesNotMatch(text, /Ctrl\+C/);
    assert.doesNotMatch(text, /(?:recovery|snapshot)/i);
    const enterLines = text.split('\n').filter((l) => /ENTER/.test(l));
    assert.strictEqual(enterLines.length, 1, 'exactly one line mentions ENTER');
});

test('the caveat about borrowing another tool\'s profile survives the default level', () => {
    // This one is not a diagnostic: it tells the operator that some other tool
    // is locked out for the duration, which they need before they browse.
    const text = capture.renderLines(
        capture.startBannerLines(fakeSession({ externalProfile: true })), 'normal');
    assert.match(text, /another tool/i);
});

test('a default run still says which artifacts it produced', () => {
    // Hiding these behind -Verbose would end a default run without naming the
    // two files the operator acts on next.
    const text = capture.renderLines(capture.postProcessLines(fakeSession({
        postProcess: {
            scrubbed: { path: '/tmp/out/scrubbed.har', verified: true },
            digest: { path: '/tmp/out/digest.json' },
            catalogue: { path: '/tmp/out/catalogue.json', delegatedTo: 'agent' },
            errors: []
        }
    })), 'normal');
    assert.match(text, /scrubbed:\s+\/tmp\/out\/scrubbed\.har/);
    assert.match(text, /catalogue:\s+\/tmp\/out\/catalogue\.json/);
    assert.doesNotMatch(text, /digest:/, 'the digest is an intermediate');
    assert.doesNotMatch(text, /raw:/, 'the raw path is a diagnostic');
});

test('a leak-gate rejection is never levelled away', () => {
    // The one report that must reach an operator who never types -Verbose:
    // a scrub the gate refused, the reason, and -- since #297 Stage 7 -- where
    // the refused artifact was put, because it is no longer thrown away.
    const text = capture.renderLines(capture.postProcessLines(fakeSession({
        postProcess: {
            scrubbed: {
                path: null, verified: false, rejected: true,
                quarantined: '/tmp/caps/2026-01-01-120000/scrubbed.rejected.har'
            },
            errors: ['verify-scrub: bearer token survived the scrub']
        }
    })), 'normal');
    assert.match(text, /REJECTED/);
    assert.match(text, /bearer token survived/);
    assert.match(text, /scrubbed\.rejected\.har/,
        'a rejection that does not say where the artifact went leaves nothing to triage');
});

// ---------------------------------------------------------------------------
// The placement guard fires BEFORE anything is recorded (#300)
// ---------------------------------------------------------------------------

// A primary checkout on the protected branch that declares the no-work-on-main
// rule the way this repository does -- a tracked hooks directory. Built with
// real git, because the guard's whole job is to read what git actually says.
function makeGuardedCheckout(name) {
    const cp = require('child_process');
    const g = (cwd, ...args) => cp.execFileSync('git', args,
        { cwd, encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] }).trim();

    const seed = path.join(tmpRoot, name + '-seed');
    fs.mkdirSync(path.join(seed, '.githooks'), { recursive: true });
    g(seed, 'init', '--initial-branch', 'main');
    g(seed, 'config', 'user.email', 't@example.com');
    g(seed, 'config', 'user.name', 'Test');
    fs.writeFileSync(path.join(seed, '.githooks', 'pre-commit'), '#!/bin/sh\nexit 0\n');
    g(seed, 'add', '-A');
    g(seed, 'commit', '-m', 'seed');

    const bare = path.join(tmpRoot, name + '.git');
    g(tmpRoot, 'clone', '--bare', seed, bare);
    const work = path.join(tmpRoot, name);
    g(tmpRoot, 'clone', bare, work);
    g(work, 'config', 'core.hooksPath', '.githooks');
    return work;
}

// A MACHINE THE CHECK-ONLY START PASSES ON (#25). `--validate-only` exits 1 when
// a real start would be refused -- no browser driver, no operator profile -- and
// the placement cases below are about what the guard SAYS, on a run that is
// otherwise fine. So each stands on a machine with a stand-in driver and an
// operator profile in the folder it runs from.
const passingGates = gates.childEnv(gates.gateVars(path.join(tmpRoot, 'placement-machine')));

/** `start --validate-only` from `cwd`, where no gate would refuse a real start. */
function checkOnlyFrom(cwd, args) {
    gates.plantOperatorProfile(cwd);
    return require('child_process').spawnSync(
        process.execPath,
        [path.join(__dirname, 'capture-har.js'), 'start',
            '--uri', 'https://app.example.com', '--port', '0', '--validate-only', ...args],
        { cwd, encoding: 'utf8', env: passingGates });
}

test('the placement guard warns before any capture begins', () => {
    // --validate-only never opens a browser and never writes a HAR, so a
    // warning on this run proves the guard sits ahead of the recording rather
    // than after it. That ordering is the load-bearing part of the design: a
    // guard downstream would be choosing whether to discard a recording the
    // operator already spent minutes producing.
    //
    // --output-path is what makes the guard applicable at all since #471; the
    // default lands in the gitignored session directory and is no longer a
    // hazard to warn about. This case is still about ORDERING, not placement.
    const work = makeGuardedCheckout('guard-order');
    const res = checkOnlyFrom(work, [
        '--output-path', 'docs/har-reference',
        // Required since #366; this case is about the guard's ORDERING.
        '--describe', 'placement-guard fixture']);

    assert.strictEqual(res.status, 0, 'the guard must not turn an advisory into a failure');
    assert.match(res.stderr, /primary checkout/i, 'says what it detected');
    assert.match(res.stderr, /git worktree add/, 'gives the exact command to run instead');
    // stdout stays parseable JSON -- the warning must not corrupt the contract.
    JSON.parse(res.stdout);
});

test('the closing notice names what was written and how to relocate it (#300)', () => {
    // Since the guard proceeds, an operator who ignored it must not be left to
    // work out what to tidy. Raw captures are already confined to a gitignored
    // directory, so the polluting set is exactly one host-named folder -- which
    // is what makes reducing cleanup to a single move possible at all.
    const lines = capture.postProcessLines({
        harPath: '/repo/.har-captures/app.example.com/x/raw.har',
        outputPath: '/repo/app.example.com',
        placement: {
            shouldWarn: true,
            protectedBranch: 'main',
            topLevel: '/repo'
        },
        postProcess: { catalogue: { path: '/repo/app.example.com/catalogue.json', delegatedTo: 'agent' } }
    });
    const text = lines.map((l) => l[1]).join('\n');
    assert.match(text, /app\.example\.com/, 'names the folder actually written');
    assert.match(text, /git worktree add/, 'gives the worktree command');
    assert.match(text, /(^|\s)mv\s/m, 'reduces cleanup to a single move');
});

test('a default capture cannot strand anything, so it is not warned about (#471)', () => {
    // The regression this issue exists for. Same checkout, same branch, same
    // rule -- the only difference from the ordering case above is that no
    // destination was named, so the output goes to the gitignored session
    // directory and there is nothing to strand. Warning here is what trained
    // the operator to answer yes and keep capturing from the protected branch.
    const work = makeGuardedCheckout('guard-default');
    const res = checkOnlyFrom(work, ['--describe', 'default-destination fixture']);

    assert.strictEqual(res.status, 0);
    assert.doesNotMatch(res.stderr, /primary checkout/i,
        'the default destination is gitignored by construction (#377)');

    const session = JSON.parse(res.stdout);
    assert.strictEqual(session.placement, null,
        'and so there is no closing relocation notice to give either');
});

test('an explicitly named destination that is gitignored is not warned about (#471)', () => {
    // Naming a path is not itself the hazard -- naming one that will show up
    // as untracked is. A consumer whose .gitignore already covers the
    // destination has nothing to be told.
    const work = makeGuardedCheckout('guard-ignored');
    fs.writeFileSync(path.join(work, '.gitignore'), 'scratch/\n');
    const res = checkOnlyFrom(work, [
        '--output-path', 'scratch', '--describe', 'ignored-destination fixture']);

    assert.strictEqual(res.status, 0);
    assert.doesNotMatch(res.stderr, /primary checkout/i);
});

test('there is no closing notice when the guard never fired (#300)', () => {
    const lines = capture.postProcessLines({
        harPath: '/repo/.har-captures/app.example.com/x/raw.har',
        outputPath: '/repo/app.example.com',
        placement: null,
        postProcess: { catalogue: { path: '/repo/app.example.com/catalogue.json', delegatedTo: 'agent' } }
    });
    const text = lines.map((l) => l[1]).join('\n');
    assert.doesNotMatch(text, /git worktree add/);
});

test('the placement guard stays silent in a worktree', () => {
    const work = makeGuardedCheckout('guard-quiet');
    const wt = path.join(tmpRoot, 'guard-quiet-wt');
    require('child_process').execFileSync('git',
        ['worktree', 'add', wt, '-b', 'feat/q'],
        { cwd: work, stdio: ['ignore', 'ignore', 'ignore'] });

    const res = checkOnlyFrom(wt, ['--describe', 'worktree-guard fixture']);

    assert.strictEqual(res.status, 0);
    assert.doesNotMatch(res.stderr, /primary checkout/i,
        'a worktree is the sanctioned place to work and must never be warned about');
});

test('the agent rate watch counts only an agent that has been launched and is still driving', () => {
    // Under --ai the recorder's own first navigation -- and, when the start
    // page was refused and the agent never started, a person browsing by hand
    // -- used to be counted as "the agent is navigating faster than the pace".
    assert.strictEqual(capture.agentDriving({ ai: true, agentLaunched: false, agentRunning: false }), false,
        'not launched yet: the page loads are the recorder\'s, or a person\'s');
    assert.strictEqual(capture.agentDriving({ ai: true, agentLaunched: true, agentRunning: true }), true);
    assert.strictEqual(capture.agentDriving({ ai: true, agentLaunched: true, agentRunning: false }), false,
        'it has finished');
    assert.strictEqual(capture.agentDriving({ ai: false, agentLaunched: true, agentRunning: true }), false,
        'no --ai, no agent');
});

test('start says when it clamps a --pace wait to 10 minutes', () => {
    const work = tmpDir('pace-clamp');
    require('child_process').execFileSync('git', ['init', '-q'], { cwd: work });
    // On a machine the check passes on (#25): this case is about the note.
    const res = checkOnlyFrom(work, ['--describe', 'pace clamp fixture', '--pace', 'nav=3000000000']);
    assert.strictEqual(res.status, 0, res.stderr);
    assert.match(res.stderr, /capture-har: --pace nav=3000000000: a wait is at most 10 minutes/);
});

// ---------------------------------------------------------------------------

run().then((passed) => {
    fs.rmSync(tmpRoot, { recursive: true, force: true });
    process.stdout.write(`All capture-har tests passed (${passed})\n`);
}).catch((e) => {
    process.stderr.write(`capture-har.test.js: ${e && e.stack ? e.stack : e}\n`);
    process.exit(1);
});
