#!/usr/bin/env node
// Behavior tests for issue #352 -- the pipeline is re-enterable at the
// CATALOGUE stage.
//
// Zero-dep, runs with `node capture-recatalogue.test.js`.
//
// The gap. `capture-har.js` had exactly three commands -- start, stop, status
// -- and the digest/catalogue phases were reachable only as a side effect of a
// full recording. Scrubbing alone was already possible (Invoke-SanitizeHar.ps1
// wraps sanitize-har.js + verify-scrub.js). Cataloguing alone was possible in
// no way at all: an operator who wanted the catalogue regenerated had to
// re-record the browser session, which for a hand-driven capture is not a
// repeat of anything.
//
// That matters since #343. A rejected scrub is now quarantined rather than
// destroyed, and an advisory finding can be waived and the run repeated -- but
// "repeat the run" meant "capture the traffic again".
//
// What is added is an ENTRY POINT, and nothing else. The `catalogue` command
// runs the SAME digest + decideCatalogueRunner path a full capture runs. It
// does not re-decide who catalogues, it does not promote or quarantine
// anything, and it does not restate a single one of #343's invariants -- those
// stay where they are.
//
// The properties pinned here:
//
//  1. The entry point exists and is reachable from the command line.
//  2. Re-entry regenerates the digest and the catalogue from an already
//     published scrubbed HAR, with nothing recorded.
//  3. Invariant 4 survives the new door: a HAR that did not pass the leak gate
//     produces NO digest and NO catalogue, whichever door it arrives at.
//  4. A session whose scrub was rejected (verify exit 3, quarantined) has
//     nothing catalogueable, and says so.
//  5. An advisory verdict (verify exit 4) still carries exit 7 through the new
//     command, exactly as it does through a full capture.
//  6. An existing catalogue is never clobbered.
//  7. The delegation decision has ONE implementation. The command routes
//     through decideCatalogueRunner rather than owning a second copy of it.

'use strict';

const assert = require('assert');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { spawnSync } = require('child_process');
const { execFileSync } = require('child_process');

const captureJs = path.join(__dirname, 'capture-har.js');
const capture = require(captureJs);
const { initProtectedRepo } = require(path.join(__dirname, '..', 'har', 'har-test-repo.test-support.js'));

const tmpRoot = fs.realpathSync(fs.mkdtempSync(path.join(os.tmpdir(), 'capture-recatalogue-')));

const queued = [];
function test(name, fn) { queued.push({ name, fn }); }

const SCRUBBED_HAR = 'scrubbed.har';
const REJECTED_HAR = 'scrubbed.rejected.har';
const DIGEST_FILE = 'digest.json';
const CATALOGUE_FILE = 'catalogue.json';
const SESSION_FILE = 'session.json';

function entry(url, extra) {
    return Object.assign({
        startedDateTime: '2026-01-01T12:00:00Z', time: 5,
        request: {
            method: 'GET', url,
            headers: [], queryString: [], cookies: [], headersSize: 10, bodySize: 0
        },
        response: {
            status: 200, statusText: 'OK', headers: [], cookies: [], redirectURL: '',
            headersSize: 10, bodySize: 2,
            content: { size: 2, mimeType: 'application/json', text: '{}' }
        },
        cache: {}, timings: { send: 1, wait: 3, receive: 1 }
    }, extra || {});
}

const okEntry = entry('https://api.example.com/v1/thing');

// A HAR nobody scrubbed: it still carries the Authorization header a live
// session hands out. This is the "catalogue something that was never scrubbed"
// shape, and it has to be built deliberately -- a generator that cannot express
// it cannot falsify the rule that refuses it.
const rawEntry = entry('https://api.example.com/v1/thing', {
    request: {
        method: 'GET', url: 'https://api.example.com/v1/thing',
        headers: [{ name: 'Authorization', value: 'Bearer eyJhbGciOiJIUzI1NiJ9.c2VjcmV0LXBheWxvYWQ.7Qk3vZ1xY9' }],
        queryString: [], cookies: [], headersSize: 10, bodySize: 0
    }
});

// Identity evidence by SHAPE and nothing worse: verify-scrub.js exits 4 on it.
// A published, gate-passed artifact can legitimately contain this -- keeping it
// instead of shredding the capture over it is the whole of #343.
const advisoryEntry = entry('https://api.example.com/v1/thing', {
    response: {
        status: 200, statusText: 'OK', headers: [], cookies: [], redirectURL: '',
        headersSize: 10, bodySize: 2,
        content: {
            size: 2, mimeType: 'application/json',
            text: JSON.stringify({ amount_paid: '4539578763621486' })
        }
    }
});

function har(entries) {
    return { log: { version: '1.2', creator: { name: 'recat-test', version: '1' }, entries } };
}

// A repository that looks like a consumer's: the scrub refuses to write to a
// destination git will not confirm is ignored (#318).
function repo(name) {
    const dir = path.join(tmpRoot, name);
    initProtectedRepo(dir);
    fs.writeFileSync(path.join(dir, '.har-profile.json'), JSON.stringify({
        salt: 'test-salt',
        literals: { 'operator@example.com': '<UserEmail>' }
    }), 'utf8');
    return dir;
}

function session(dir, stamp, entries) {
    const sessionDir = path.join(dir, '.har-captures', 'app.example.com', stamp);
    fs.mkdirSync(sessionDir, { recursive: true });
    const harPath = path.join(sessionDir, 'raw.har');
    fs.writeFileSync(harPath, JSON.stringify(har(entries || [okEntry])), 'utf8');
    const s = {
        uri: 'https://app.example.com/start',
        describe: 'the worked flow',
        sessionDir,
        harPath,
        outputPath: path.join(dir, 'docs', 'har-reference'),
        startedUtc: '2026-01-01T12:00:00Z'
    };
    fs.writeFileSync(path.join(sessionDir, SESSION_FILE), JSON.stringify(s, null, 2), 'utf8');
    return s;
}

function inDir(dir, fn) {
    const cwd = process.cwd();
    process.chdir(dir);
    try { return fn(); } finally { process.chdir(cwd); }
}

/** As in capture-quarantine.test.js: inject verify-scrub's verdict, run the real scrub. */
function verdict(status) {
    return (script, argv) => {
        if (!script.endsWith('verify-scrub.js')) return capture.runNode(script, argv);
        const target = argv[argv.indexOf('--in') + 1];
        if (status !== 0) {
            fs.writeFileSync(path.join(path.dirname(target), 'scrub-findings.json'), JSON.stringify({
                schemaVersion: 1,
                verdict: status === 4 ? 'advisory' : 'gating',
                findings: [{
                    disposition: status === 4 ? 'advisory' : 'gating',
                    kind: 'credit-card', class: 'identity', setting: 'advise',
                    keyPath: null, entryIndex: 0, count: 1,
                    fingerprint: '9bbef1947662', length: 16
                }],
                suggestedPolicyFragment: null
            }, null, 2), 'utf8');
        }
        return {
            ok: status === 0, status, stdout: '',
            stderr: status === 0 ? '' : `verify-scrub: ${status === 4 ? 'advisory' : 'blocking'} finding`
        };
    };
}

/** A published, gate-passed capture: exactly what a re-entry starts from. */
function published(dir, stamp, opts) {
    const s = session(dir, stamp || '2026-01-01-120000');
    const state = inDir(dir, () => capture.postProcess(s, opts || {}));
    return { session: s, state };
}

/** Capture what the command writes to stderr, which is where all of it goes. */
function withStderr(onLine, fn) {
    const original = process.stderr.write;
    process.stderr.write = (chunk, ...rest) => {
        onLine(String(chunk));
        return original.call(process.stderr, chunk, ...rest);
    };
    try { return fn(); } finally { process.stderr.write = original; }
}

function withEnv(overrides, fn) {
    const saved = {};
    for (const k of Object.keys(overrides)) {
        saved[k] = process.env[k];
        if (overrides[k] === undefined) delete process.env[k];
        else process.env[k] = overrides[k];
    }
    try { return fn(); } finally {
        for (const k of Object.keys(saved)) {
            if (saved[k] === undefined) delete process.env[k];
            else process.env[k] = saved[k];
        }
    }
}

// The command must run with no agent env leaking in from whoever ran the
// suite: CLAUDECODE set in the ambient shell would pin every case to the
// `agent` branch and quietly stop covering the others.
const NO_AGENT = { CLAUDECODE: undefined, CLAUDE_CODE_ENTRYPOINT: undefined };

function runCatalogue(dir, args, env) {
    return withEnv(Object.assign({}, NO_AGENT, env || {}),
        () => inDir(dir, () => capture.catalogueCommand(args)));
}

// ---------------------------------------------------------------------------
// 1 -- the entry point exists, from the command line
// ---------------------------------------------------------------------------

test('`capture-har.js catalogue` is a command, not a usage error', () => {
    const dir = repo('cli-wired');
    const { session: s } = published(dir);
    const target = path.join(s.outputPath, SCRUBBED_HAR);
    assert.ok(fs.existsSync(target), 'fixture: the capture must have published a scrubbed HAR');
    fs.rmSync(path.join(s.outputPath, DIGEST_FILE));
    fs.rmSync(path.join(s.outputPath, CATALOGUE_FILE));

    const run = spawnSync(process.execPath, [captureJs, 'catalogue', target], {
        cwd: dir, encoding: 'utf8', windowsHide: true,
        env: Object.assign({}, process.env, { CLAUDECODE: '', CLAUDE_CODE_ENTRYPOINT: '' })
    });
    assert.notStrictEqual(run.status, 2,
        `'catalogue' must be a real command, not an unknown one:\n${run.stderr}`);
    assert.strictEqual(run.status, 0,
        `cataloguing a verified capture must succeed:\n${run.stderr}`);
    assert.ok(fs.existsSync(path.join(s.outputPath, DIGEST_FILE)),
        'the digest must be rebuilt by the command line entry point');
    assert.ok(fs.existsSync(path.join(s.outputPath, CATALOGUE_FILE)),
        'and so must the catalogue');
});

// ---------------------------------------------------------------------------
// The placement notice belongs to the DESTINATION, not the checkout (#471)
//
// `catalogue` used to ask only where the operator was standing, so a default
// run from the protected branch was told to `mv` its own output -- output that
// sits in the gitignored captures root and was never misplaced. That is the
// false warning this issue exists to remove, and it survived the first pass
// because only `start` was fixed. These two cases are what stop it returning.
// ---------------------------------------------------------------------------

/** `repo()`, plus the tracked pre-commit hook that makes it DECLARE the rule. */
function guardedRepo(name) {
    const dir = repo(name);
    const g = (...args) => execFileSync('git', args, { cwd: dir, stdio: 'ignore' });
    fs.mkdirSync(path.join(dir, '.githooks'), { recursive: true });
    fs.writeFileSync(path.join(dir, '.githooks', 'pre-commit'), '#!/bin/sh\nexit 0\n', 'utf8');
    g('config', 'user.email', 't@example.com');
    g('config', 'user.name', 'Test');
    g('add', '-A');
    g('commit', '-m', 'seed', '--quiet');
    g('config', 'core.hooksPath', '.githooks');
    // The guard discovers the protected branch from origin/HEAD and falls back
    // to a conventional trunk name when there is no remote. Pin the branch so
    // the fixture does not depend on the machine's init.defaultBranch.
    g('branch', '-M', 'main');
    return dir;
}

test('cataloguing into the gitignored captures root is not warned about (#471)', () => {
    const dir = guardedRepo('cat-default');
    const s = session(dir, '2026-01-01-120000');
    // The #377 default: output IS the session directory, under `.har-captures`.
    s.outputPath = s.sessionDir;
    fs.writeFileSync(path.join(s.sessionDir, SESSION_FILE), JSON.stringify(s, null, 2), 'utf8');
    inDir(dir, () => capture.postProcess(s, {}));
    fs.rmSync(path.join(s.outputPath, CATALOGUE_FILE), { force: true });

    let said = '';
    withStderr((line) => { said += line; },
        () => { inDir(dir, () => capture.catalogueCommand({ _: [s.outputPath] })); });

    assert.doesNotMatch(said, /primary checkout/i,
        'the captures root is gitignored by construction; there is nothing to relocate');
    assert.doesNotMatch(said, /git worktree add/, 'and so no worktree command to give');
});

test('cataloguing into a committable destination still is (#471)', () => {
    // The other half: narrowing the guard must not have turned it off. Same
    // checkout, same branch -- only the destination differs.
    const dir = guardedRepo('cat-committable');
    const { session: s } = published(dir);
    fs.rmSync(path.join(s.outputPath, CATALOGUE_FILE), { force: true });

    let said = '';
    withStderr((line) => { said += line; },
        () => { inDir(dir, () => capture.catalogueCommand({ _: [s.outputPath] })); });

    assert.match(said, /primary checkout/i,
        'docs/har-reference is committable, so this run really does strand output');
    assert.match(said, /git worktree add/, 'and the operator is given the command that fixes it');
});

// ---------------------------------------------------------------------------
// 2 -- re-entry, with nothing recorded
// ---------------------------------------------------------------------------

test('re-entry rebuilds the digest and catalogue without recording anything', () => {
    const dir = repo('re-enter');
    const { session: s } = published(dir);
    const before = JSON.parse(fs.readFileSync(path.join(s.outputPath, DIGEST_FILE), 'utf8'));
    const rawBytes = fs.statSync(s.harPath).size;

    fs.rmSync(path.join(s.outputPath, CATALOGUE_FILE));

    const code = runCatalogue(dir, { _: [s.outputPath] });
    assert.strictEqual(code, 0, 'a verified capture catalogues cleanly');

    const after = JSON.parse(fs.readFileSync(path.join(s.outputPath, DIGEST_FILE), 'utf8'));
    assert.strictEqual(after.entryCount, before.entryCount,
        're-entry must derive the same digest from the same scrubbed capture');
    assert.deepStrictEqual(after.groups, before.groups);
    assert.strictEqual(after.capturedUtc, before.capturedUtc,
        'capturedUtc is when the RECORDING happened -- re-cataloguing must not re-date it');
    assert.strictEqual(after.uri, before.uri,
        'and the capture it came from must not be forgotten on the way through the new door');

    assert.ok(fs.existsSync(path.join(s.outputPath, CATALOGUE_FILE)));
    assert.strictEqual(fs.statSync(s.harPath).size, rawBytes,
        'nothing under .har-captures/ may be touched by a catalogue-only run');
});

test('re-entry through the session directory recovers the capture it belongs to', () => {
    // The awkward half of the same case: BOTH derived artifacts are gone, so
    // there is no previous digest to inherit from. Pointed at the session, the
    // command has session.json -- and must use it, because a digest that dates
    // the capture to the day somebody regenerated its catalogue answers "how
    // old is this evidence of their API" with the wrong number.
    const dir = repo('re-enter-session');
    const { session: s } = published(dir);
    const before = JSON.parse(fs.readFileSync(path.join(s.outputPath, DIGEST_FILE), 'utf8'));
    fs.rmSync(path.join(s.outputPath, DIGEST_FILE));
    fs.rmSync(path.join(s.outputPath, CATALOGUE_FILE));

    const code = runCatalogue(dir, { _: [s.sessionDir] });
    assert.strictEqual(code, 0);

    const after = JSON.parse(fs.readFileSync(path.join(s.outputPath, DIGEST_FILE), 'utf8'));
    assert.strictEqual(after.capturedUtc, s.startedUtc,
        'the session knows when it recorded; a re-catalogue must not re-date the capture');
    assert.strictEqual(after.uri, before.uri);
    assert.strictEqual(after.describe, s.describe,
        "and the operator's intent hint must survive the second door");
    assert.deepStrictEqual(after.groups, before.groups);
});

// ---------------------------------------------------------------------------
// 2b -- the run is written back into the capture's own record (#167)
//
// `session.json` is what `status`, `Get-HarCapture` and anyone asking "did the
// catalogue name actions?" read. The command used to leave it exactly as the
// recording's post-process wrote it, so a capture catalogued successfully
// afterwards went on saying `delegatedTo: none, pending: true, actions: []`.
// That is the inverse of #149: there the record claimed work that never
// happened, here it denied work that did.
//
// The record now says what the LAST catalogue run did, and keeps what the
// recording reported beside it instead of erasing it.
// ---------------------------------------------------------------------------

// The runner a human at a terminal gets, with no real CLI behind it: the AI
// pass is a stub, exactly as capture-har.test.js stubs it for #149.
const AT_A_TERMINAL = { env: {}, isTty: true, claudeOnPath: true };
const NO_RUNNER = { env: {}, isTty: false };

/** An AI pass that promotes the first row, as a real one does. */
function promotes(action, harFile, write) {
    return (command, args, options) => {
        const p = path.join(options.cwd, CATALOGUE_FILE);
        const rows = JSON.parse(fs.readFileSync(p, 'utf8'));
        Object.assign(rows[0], {
            Status: 'Exercised', Action: action, Description: `Did ${action}.`, HarFile: harFile
        });
        (write || fs.writeFileSync).call(fs, p, JSON.stringify(rows, null, 2), 'utf8');
        return { status: 0 };
    };
}

function quietly(fn) {
    let said = '';
    const original = process.stderr.write;
    process.stderr.write = (chunk) => { said += String(chunk); return true; };
    try { return { result: fn(), said }; } finally { process.stderr.write = original; }
}

/**
 * A capture exactly as #167 found it: recorded with no terminal, so its own
 * post-process had no AI runner, in the default layout (the output path IS the
 * session directory), with that post-process written into session.json the way
 * the recorder writes it.
 */
function recorded(dir) {
    const s = session(dir, '2026-01-01-120000');
    s.outputPath = s.sessionDir;
    // Something the catalogue run knows nothing about, so it can be seen to
    // survive.
    s.pauses = [{ reason: 'site-refused', phone: true, startedUtc: '2026-01-01T12:01:00Z' }];
    s.postProcess = quietly(() => inDir(dir, () =>
        capture.postProcess(s, { runnerContext: NO_RUNNER }))).result;
    capture.writeSessionWhole(s);
    return s;
}

function sessionFile(s) { return path.join(s.sessionDir, SESSION_FILE); }
function readRecord(s) { return JSON.parse(fs.readFileSync(sessionFile(s), 'utf8')); }

/** What `Invoke-HarCapture <capture> -Catalogue` runs, with the AI pass stubbed. */
function recatalogue(dir, s, opts) {
    const { result: code, said } = quietly(() => withEnv(NO_AGENT, () => inDir(dir, () =>
        capture.catalogueCommand({ _: [s.sessionDir], 'output-path': s.sessionDir }, opts))));
    return { code, said };
}

test('a catalogue run writes what it did into session.json (#167)', () => {
    const dir = repo('record-updated');
    const s = recorded(dir);
    const was = readRecord(s).postProcess.catalogue;
    assert.deepStrictEqual([was.delegatedTo, was.pending, was.actions], ['none', true, []],
        'fixture: the recording had no runner, so its catalogue is pending');

    const { code, said } = recatalogue(dir, s,
        { runnerContext: AT_A_TERMINAL, spawn: promotes('thing-read', 'example/thing-read.har') });
    assert.strictEqual(code, 0, said);

    const now = readRecord(s).postProcess.catalogue;
    assert.strictEqual(now.delegatedTo, 'claude-cli',
        'the record must name the runner THIS run used, not the recording\'s');
    assert.strictEqual(now.pending, false, 'the pass named an action, so nothing is outstanding');
    assert.deepStrictEqual(now.actions, ['thing-read'], 'the actions are the Exercised rows');
    assert.ok(now.files.includes('example/thing-read.har'), `files: ${JSON.stringify(now.files)}`);
    assert.strictEqual(now.path, path.join(s.sessionDir, CATALOGUE_FILE));
    assert.deepStrictEqual(now.errors, [], 'a clean run records that it had no errors');
    assert.deepStrictEqual(now.warnings, []);
});

test('the record says when and by which command, and keeps what the recording reported (#167)', () => {
    const dir = repo('record-provenance');
    const s = recorded(dir);
    const before = readRecord(s);
    const from = Date.now();

    recatalogue(dir, s, { runnerContext: AT_A_TERMINAL, spawn: promotes('thing-read', 'a/thing-read.har') });
    const after = readRecord(s);
    const now = after.postProcess.catalogue;
    assert.strictEqual(now.command, 'catalogue', 'which command produced this result');
    const started = Date.parse(now.startedUtc);
    const completed = Date.parse(now.completedUtc);
    assert.ok(started >= from - 1000 && completed >= started && completed <= Date.now(),
        `when: ${now.startedUtc} .. ${now.completedUtc}`);
    assert.deepStrictEqual(after.postProcess.recordingCatalogue, before.postProcess.catalogue,
        'the recording\'s own result must be kept, unchanged, under its own name');
    // Everything else is the recording's, field for field -- its scrub verdict,
    // its errors and warnings, its times, and every field outside postProcess.
    const rest = (r) => {
        const c = JSON.parse(JSON.stringify(r));
        delete c.postProcess.catalogue;
        delete c.postProcess.recordingCatalogue;
        return c;
    };
    assert.deepStrictEqual(rest(after), rest(before));

    // A second run replaces the latest result -- never the recording's.
    fs.renameSync(path.join(s.sessionDir, CATALOGUE_FILE), path.join(s.sessionDir, 'catalogue.reviewed.json'));
    recatalogue(dir, s, { runnerContext: AT_A_TERMINAL, spawn: promotes('thing-listed', 'a/thing-listed.har') });
    const third = readRecord(s);
    assert.deepStrictEqual(third.postProcess.catalogue.actions, ['thing-listed']);
    assert.deepStrictEqual(third.postProcess.recordingCatalogue, before.postProcess.catalogue,
        'still the recording\'s result, not the first re-run\'s');
});

test('an AI pass that leaves the scaffold untouched records pending and an error (#149, #167)', () => {
    const dir = repo('record-noop');
    const s = recorded(dir);

    const { code, said } = recatalogue(dir, s, { runnerContext: AT_A_TERMINAL, spawn: () => ({ status: 0 }) });
    assert.strictEqual(code, 6, said);

    const now = readRecord(s).postProcess.catalogue;
    assert.strictEqual(now.delegatedTo, 'claude-cli');
    assert.ok((now.errors || []).some((e) => /^catalogue: .*AI pass.*no row/i.test(e)),
        `exit 0 is not a catalogue -- the record must say so; errors were ${JSON.stringify(now.errors)}`);
    assert.strictEqual(now.pending, true, 'and the phase is still outstanding');
    assert.deepStrictEqual(now.actions, []);
});

test('a failing AI pass records its error (#167)', () => {
    const dir = repo('record-failed');
    const s = recorded(dir);

    const { code, said } = recatalogue(dir, s, { runnerContext: AT_A_TERMINAL, spawn: () => ({ status: 3 }) });
    assert.strictEqual(code, 6, said);

    const now = readRecord(s).postProcess.catalogue;
    assert.deepStrictEqual(now.errors, ['catalogue: claude exited 3']);
    assert.strictEqual(now.pending, true);
});

test('the gate\'s warnings for this run are recorded with it (#167)', () => {
    const dir = repo('record-advisory');
    const s = recorded(dir);
    // As in the advisory case above: the CATALOGUE stage asks the real gate, so
    // the artifact must genuinely provoke exit 4.
    fs.writeFileSync(path.join(s.sessionDir, SCRUBBED_HAR), JSON.stringify(har([advisoryEntry])), 'utf8');

    const { code, said } = recatalogue(dir, s, { runnerContext: NO_RUNNER });
    assert.strictEqual(code, 7, said);

    const now = readRecord(s).postProcess.catalogue;
    assert.ok((now.warnings || []).some((w) => /^verify-scrub/.test(w)),
        `the advisory verdict belongs to this run; warnings were ${JSON.stringify(now.warnings)}`);
    assert.deepStrictEqual(readRecord(s).postProcess.warnings, [],
        'and the recording\'s own warnings are left as the recording reported them');
});

test('`status` reports the catalogue as it was last run (#167)', () => {
    const dir = repo('record-status');
    const s = recorded(dir);
    recatalogue(dir, s, { runnerContext: AT_A_TERMINAL, spawn: promotes('thing-read', 'a/thing-read.har') });

    const run = spawnSync(process.execPath, [captureJs, 'status', '--session', s.sessionDir], {
        cwd: dir, encoding: 'utf8', windowsHide: true
    });
    assert.strictEqual(run.status, 0, run.stderr);
    const reported = JSON.parse(run.stdout).postProcess;
    assert.deepStrictEqual(reported.catalogue.actions, ['thing-read']);
    assert.strictEqual(reported.catalogue.pending, false);
    assert.strictEqual(reported.catalogue.command, 'catalogue');
    assert.strictEqual(reported.recordingCatalogue.pending, true,
        'and what the recording reported is still there to see');
});

test('session.json is re-read when the run ends, not overwritten with a copy from its start (#167)', () => {
    const dir = repo('record-reread');
    const s = recorded(dir);
    // Another writer adds a field WHILE the AI pass runs. The record written
    // back must be the one on disk then, with only the catalogue changed.
    const pass = promotes('thing-read', 'a/thing-read.har');
    const spawn = (command, args, options) => {
        const r = readRecord(s);
        r.addedDuringThePass = { by: 'another writer' };
        fs.writeFileSync(sessionFile(s), JSON.stringify(r, null, 2), 'utf8');
        return pass(command, args, options);
    };

    recatalogue(dir, s, { runnerContext: AT_A_TERMINAL, spawn });
    const after = readRecord(s);
    assert.deepStrictEqual(after.postProcess.catalogue.actions, ['thing-read']);
    assert.deepStrictEqual(after.addedDuringThePass, { by: 'another writer' },
        'a field written while the pass ran must survive the write-back');
});

test('session.json is never seen half-written by a reader (#167)', () => {
    // `status` may read it from another process at any instant. This stops
    // halfway through every write the run makes, and looks.
    const dir = repo('record-atomic');
    const s = recorded(dir);
    const realWrite = fs.writeFileSync;
    const realRename = fs.renameSync;
    const seen = [];
    const look = (when) => {
        let text;
        try { text = fs.readFileSync(sessionFile(s), 'utf8'); } catch (e) { seen.push(`${when}: unreadable (${e.code})`); return; }
        try { JSON.parse(text); } catch (e) { seen.push(`${when}: ${text.length} bytes, not whole`); }
    };
    fs.writeFileSync = function (file, data, ...rest) {
        if (typeof file === 'string' && typeof data === 'string' && data.length > 1) {
            realWrite.call(fs, file, data.slice(0, Math.floor(data.length / 2)), ...rest);
            look(`halfway through writing ${path.basename(file)}`);
        }
        return realWrite.call(fs, file, data, ...rest);
    };
    fs.renameSync = function (from, to) {
        look(`before renaming ${path.basename(from)}`);
        return realRename.call(fs, from, to);
    };
    try {
        recatalogue(dir, s, { runnerContext: AT_A_TERMINAL, spawn: promotes('thing-read', 'a/thing-read.har', realWrite) });
    } finally {
        fs.writeFileSync = realWrite;
        fs.renameSync = realRename;
    }
    assert.deepStrictEqual(readRecord(s).postProcess.catalogue.actions, ['thing-read'],
        'the record must have been written at all, or the look below proves nothing');
    assert.deepStrictEqual(seen, [], 'a reader found session.json half-written');
    assert.ok(!fs.existsSync(`${sessionFile(s)}.writing`), 'nothing is left staged');
});

test('a capture whose recording never finished post-processing keeps its record as it is (#167)', () => {
    // A recorder killed during its AI pass leaves "ended, no postProcess" --
    // the case -Catalogue exists for. To `stop` and `status` a postProcess
    // means "post-processing finished", so writing one here would tell `stop`
    // there is nothing left for it to do. That record is `stop`'s to write.
    const dir = repo('record-unfinished');
    const s = recorded(dir);
    const r = readRecord(s);
    delete r.postProcess;
    fs.writeFileSync(sessionFile(s), JSON.stringify(r, null, 2) + '\n', 'utf8');
    const bytes = fs.readFileSync(sessionFile(s), 'utf8');

    const { code, said } = recatalogue(dir, s,
        { runnerContext: AT_A_TERMINAL, spawn: promotes('thing-read', 'a/thing-read.har') });
    assert.strictEqual(code, 0, said);
    assert.strictEqual(fs.readFileSync(sessionFile(s), 'utf8'), bytes,
        'no postProcess may be invented for a capture whose recording never finished one');
    // Said at the DEFAULT level: a multi-minute AI pass that leaves no trace
    // in the record must not do so silently.
    assert.match(said, /session\.json records no finished post-processing, so this catalogue run is not recorded there/,
        `the operator must be told the run was not recorded:\n${said}`);
});

test("a later run's result supersedes the recording's catalogue error in the listing, not in the record (#167)", () => {
    // The recording's own AI pass failed -- the real error text, from the real
    // runCatalogue -- and a later run then succeeded. The record keeps what the
    // recording reported; the store listing stops presenting a failure that is
    // no longer true of the capture.
    const dir = repo('record-superseded');
    const s = session(dir, '2026-01-01-120000');
    s.outputPath = s.sessionDir;
    s.postProcess = quietly(() => inDir(dir, () => capture.postProcess(s,
        { runnerContext: AT_A_TERMINAL, spawn: () => ({ status: 1 }) }))).result;
    capture.writeSessionWhole(s);
    const store = require(path.join(__dirname, 'capture-store.js'));
    assert.deepStrictEqual(store.describeCaptureDir(s.sessionDir).postProcessErrors,
        ['catalogue: claude exited 1'], 'fixture: the recording reports its failed pass');

    const { code, said } = recatalogue(dir, s,
        { runnerContext: AT_A_TERMINAL, spawn: promotes('thing-read', 'a/thing-read.har') });
    assert.strictEqual(code, 0, said);

    assert.deepStrictEqual(readRecord(s).postProcess.errors, ['catalogue: claude exited 1'],
        'session.json keeps what the recording reported');
    const listed = store.describeCaptureDir(s.sessionDir);
    assert.deepStrictEqual(listed.postProcessErrors, [],
        'a catalogue failure a later run has since replaced is not a failure of this capture any more');
    assert.deepStrictEqual([listed.cataloguePending, listed.catalogueActions], [false, ['thing-read']]);
});

test('a run that catalogued nothing writes nothing into session.json (#167)', () => {
    // The gate refusing the scrubbed HAR: the command says "Nothing was
    // written", and the record must agree.
    const dir = repo('record-refused');
    const s = recorded(dir);
    fs.writeFileSync(path.join(s.sessionDir, SCRUBBED_HAR), JSON.stringify(har([rawEntry])), 'utf8');
    const bytes = fs.readFileSync(sessionFile(s), 'utf8');

    const { code, said } = recatalogue(dir, s, { runnerContext: AT_A_TERMINAL, spawn: promotes('x', 'a/x.har') });
    assert.strictEqual(code, 6, said);
    assert.strictEqual(fs.readFileSync(sessionFile(s), 'utf8'), bytes);
});

// ---------------------------------------------------------------------------
// 2c -- the catalogue FILE is the truth about what was catalogued (#167 review)
//
// Inside an agent the command delegates (`delegatedTo: agent`, pending) and the
// agent then edits catalogue.json itself; nothing writes session.json after
// that, and a second run is refused because the rows are described. So the
// listing reads the file, and the record only when there is no file.
// ---------------------------------------------------------------------------

const AN_AGENT = { env: { CLAUDECODE: '1' } };
const store = require(path.join(__dirname, 'capture-store.js'));

/** A recording, default layout, whose own AI pass ran and failed. */
function recordedFailure(dir) {
    const s = session(dir, '2026-01-01-120000');
    s.outputPath = s.sessionDir;
    s.postProcess = quietly(() => inDir(dir, () => capture.postProcess(s,
        { runnerContext: AT_A_TERMINAL, spawn: () => ({ status: 1 }) }))).result;
    capture.writeSessionWhole(s);
    return s;
}

/** The agent doing its work: describe the first row and exercise it. */
function agentCatalogues(s, action) {
    const p = path.join(s.sessionDir, CATALOGUE_FILE);
    const rows = JSON.parse(fs.readFileSync(p, 'utf8'));
    Object.assign(rows[0], { Status: 'Exercised', Action: action, Description: `Did ${action}.` });
    fs.writeFileSync(p, JSON.stringify(rows, null, 2), 'utf8');
}

test('an in-agent catalogue run, then the agent\'s own work, are what the listing shows (#167)', () => {
    const dir = repo('file-agent');
    const s = recordedFailure(dir);

    // 1. Catalogued inside an agent: delegated, so still pending.
    const first = recatalogue(dir, s, { runnerContext: AN_AGENT });
    assert.strictEqual(first.code, 0, first.said);
    let listed = store.describeCaptureDir(s.sessionDir);
    assert.strictEqual(listed.cataloguePending, true, 'delegated is not done');
    assert.deepStrictEqual(listed.postProcessErrors, ['catalogue: claude exited 1'],
        'while the work is still pending, the recording\'s failed AI pass is still the latest attempt');

    // 2. The agent does the work, in the file, and nothing else.
    agentCatalogues(s, 'thing-read');
    listed = store.describeCaptureDir(s.sessionDir);
    assert.strictEqual(listed.cataloguePending, false, 'the file holds described rows');
    assert.deepStrictEqual(listed.catalogueActions, ['thing-read'], 'the Exercised rows, from the file');
    assert.deepStrictEqual(listed.postProcessErrors, [],
        'and a failed pass whose work has since been done is no longer a failure of the capture');

    // 3. Another run is refused, writes nothing, and the listing stays true.
    const bytes = fs.readFileSync(sessionFile(s), 'utf8');
    const again = recatalogue(dir, s, { runnerContext: AN_AGENT });
    assert.strictEqual(again.code, 2, again.said);
    assert.strictEqual(fs.readFileSync(sessionFile(s), 'utf8'), bytes, 'a refusal writes nothing');
    assert.deepStrictEqual(
        [store.describeCaptureDir(s.sessionDir).cataloguePending, store.describeCaptureDir(s.sessionDir).catalogueActions],
        [false, ['thing-read']]);
});

test('a capture catalogued before this fix is listed from its catalogue.json, not its stale record (#167)', () => {
    // The record says what the recording's post-process said -- pending, no
    // actions -- and the catalogue was finished afterwards by hand or by an
    // agent. That is every capture catalogued before #167.
    const dir = repo('file-prefix');
    const s = recorded(dir);
    agentCatalogues(s, 'thing-listed');
    const record = readRecord(s).postProcess.catalogue;
    assert.deepStrictEqual([record.pending, record.actions, record.command], [true, [], undefined],
        'fixture: the record is stale, as a pre-fix one is');

    const listed = store.describeCaptureDir(s.sessionDir);
    assert.strictEqual(listed.cataloguePending, false);
    assert.deepStrictEqual(listed.catalogueActions, ['thing-listed']);
});

test('a session.json that cannot be read is said to leave the run unrecorded, and is left alone (#167)', () => {
    const dir = repo('record-unreadable');
    const s = recorded(dir);
    fs.writeFileSync(sessionFile(s), '{ "truncated": ', 'utf8');

    const { code, said } = recatalogue(dir, s,
        { runnerContext: AT_A_TERMINAL, spawn: promotes('thing-read', 'a/thing-read.har') });
    assert.strictEqual(code, 0, said);
    assert.strictEqual(fs.readFileSync(sessionFile(s), 'utf8'), '{ "truncated": ',
        'an unreadable record is never replaced with a reconstruction of it');
    assert.match(said, /session\.json could not be read, so this catalogue run will not be recorded/,
        `a run nothing records must say so:\n${said}`);
});

test('a run into another output path is not recorded; one into the recording\'s own is (#167)', () => {
    // Elsewhere: the capture's own digest and catalogue were not regenerated,
    // so its record must not claim they were.
    const dir = repo('record-elsewhere');
    const s = recorded(dir);
    const elsewhere = path.join(dir, 'elsewhere');
    fs.mkdirSync(elsewhere, { recursive: true });
    fs.copyFileSync(path.join(s.sessionDir, SCRUBBED_HAR), path.join(elsewhere, SCRUBBED_HAR));
    const bytes = fs.readFileSync(sessionFile(s), 'utf8');
    const away = quietly(() => withEnv(NO_AGENT, () => inDir(dir, () => capture.catalogueCommand(
        { _: [s.sessionDir], 'output-path': elsewhere },
        { runnerContext: AT_A_TERMINAL, spawn: promotes('thing-read', 'a/thing-read.har') }))));
    assert.strictEqual(away.result, 0, away.said);
    assert.strictEqual(fs.readFileSync(sessionFile(s), 'utf8'), bytes);
    assert.match(away.said, /not this capture's own directory, so .*session\.json is left as it is/, away.said);

    // The recording's own output path, which is not its session directory:
    // a capture recorded with -OutputPath. That is the capture's own output.
    const dir2 = repo('record-own-output');
    const t = session(dir2, '2026-01-01-120000');
    t.postProcess = quietly(() => inDir(dir2, () => capture.postProcess(t, { runnerContext: NO_RUNNER }))).result;
    capture.writeSessionWhole(t);
    const own = quietly(() => withEnv(NO_AGENT, () => inDir(dir2, () => capture.catalogueCommand(
        { _: [t.sessionDir] },
        { runnerContext: AT_A_TERMINAL, spawn: promotes('thing-read', 'a/thing-read.har') }))));
    assert.strictEqual(own.result, 0, own.said);
    assert.strictEqual(readRecord(t).postProcess.catalogue.command, 'catalogue',
        'a run into the output path the recording used is that capture\'s own');
});

test('a recording whose digest failed, then a later successful run: the listing drops it, the record keeps it (#167)', () => {
    // The digest stage's error, by its real text: the scrub stage is stubbed
    // to publish a file that passes the gate but is not a HAR document.
    const dir = repo('record-digest-failed');
    const s = session(dir, '2026-01-01-120000');
    s.outputPath = s.sessionDir;
    const notAHar = (script, argv) => {
        const out = argv[argv.indexOf('--out') + 1];
        if (script.endsWith('sanitize-har.js')) {
            fs.writeFileSync(out, JSON.stringify({ log: { version: '1.2', entries: 'none' } }), 'utf8');
        }
        return { ok: true, status: 0, stdout: '', stderr: '' };
    };
    s.postProcess = quietly(() => inDir(dir, () => capture.postProcess(s,
        { run: notAHar, runnerContext: NO_RUNNER }))).result;
    capture.writeSessionWhole(s);
    const recordedErrors = readRecord(s).postProcess.errors;
    assert.ok(recordedErrors.length === 1 && /^digest: /.test(recordedErrors[0]),
        `fixture: the recording's digest failed; errors were ${JSON.stringify(recordedErrors)}`);
    assert.deepStrictEqual(store.describeCaptureDir(s.sessionDir).postProcessErrors, recordedErrors);

    // Scrubbed again (as -Scrub would), then catalogued.
    fs.writeFileSync(path.join(s.sessionDir, SCRUBBED_HAR), JSON.stringify(har([okEntry])), 'utf8');
    const { code, said } = recatalogue(dir, s,
        { runnerContext: AT_A_TERMINAL, spawn: promotes('thing-read', 'a/thing-read.har') });
    assert.strictEqual(code, 0, said);

    assert.deepStrictEqual(readRecord(s).postProcess.errors, recordedErrors, 'the record keeps what the recording reported');
    assert.deepStrictEqual(store.describeCaptureDir(s.sessionDir).postProcessErrors, [],
        'a later run rebuilt the digest, so the recording\'s digest failure no longer stands');
});

test('`stop` on a re-catalogued capture prints the later run\'s errors and marks what they replaced (#167)', () => {
    // postProcessLines is what `stop` prints for a capture that is already
    // finished. Its exit code is still the recording's (see SKILL.md).
    const dir = repo('record-stop-lines');
    const s = recordedFailure(dir);
    recatalogue(dir, s, { runnerContext: AT_A_TERMINAL, spawn: () => ({ status: 2 }) });

    const text = capture.postProcessLines(readRecord(s)).map(([level, line]) => `${level} ${line}`).join('\n');
    assert.match(text, /^error\s+ERROR:\s+catalogue run \S+: catalogue: claude exited 2$/m,
        `the later run's own error must be printed:\n${text}`);
    assert.match(text, /^error\s+ERROR:\s+catalogue: claude exited 1\s+\(superseded/m,
        `and the recording's error it replaced marked as such:\n${text}`);
});

test('`stop` marks the recording\'s error superseded, never the later run\'s identical one (#167)', () => {
    // A repeat failure is the common case: the same exit code, or the fixed
    // #149 message. Each origin is marked by its own rule.
    const dir = repo('record-stop-same');
    const s = recordedFailure(dir);
    recatalogue(dir, s, { runnerContext: AT_A_TERMINAL, spawn: () => ({ status: 1 }) });

    const text = capture.postProcessLines(readRecord(s)).map(([level, line]) => `${level} ${line}`).join('\n');
    assert.match(text, /^error\s+ERROR:\s+catalogue run \S+: catalogue: claude exited 1$/m,
        `the later run's error is current and must not be marked:\n${text}`);
    assert.match(text, /^error\s+ERROR:\s+catalogue: claude exited 1\s+\(superseded/m,
        `the recording's, replaced by that later attempt, is:\n${text}`);
});

// ---------------------------------------------------------------------------
// A finished catalogue describes EVERY row -- Exercised and Observed alike
// (catalogue-prompt.md step 4, SKILL.md 3a). Some rows described is a pass that
// stopped part-way: still pending, and the failure that stopped it stands.
// ---------------------------------------------------------------------------

/** A capture with two digest groups, so the scaffold has two rows. */
function twoGroups(dir) {
    const s = session(dir, '2026-01-01-120000',
        [okEntry, entry('https://api.example.com/v1/other')]);
    s.outputPath = s.sessionDir;
    return s;
}

/** An AI pass that describes the first row only, then dies. */
function diesPartWay(command, args, options) {
    const p = path.join(options.cwd, CATALOGUE_FILE);
    const rows = JSON.parse(fs.readFileSync(p, 'utf8'));
    Object.assign(rows[0], { Status: 'Exercised', Action: 'thing-read', Description: 'Read the thing.' });
    fs.writeFileSync(p, JSON.stringify(rows, null, 2), 'utf8');
    return { status: 137 };
}

function describeTheRest(s) {
    const p = path.join(s.sessionDir, CATALOGUE_FILE);
    const rows = JSON.parse(fs.readFileSync(p, 'utf8'));
    for (const r of rows) if (!r.Description) r.Description = 'Seen, not driven.';
    fs.writeFileSync(p, JSON.stringify(rows, null, 2), 'utf8');
}

test('a recording whose own AI pass died part-way is listed pending, with its error, until the rest is done (#167)', () => {
    const dir = repo('partial-recording');
    const s = twoGroups(dir);
    s.postProcess = quietly(() => inDir(dir, () => capture.postProcess(s,
        { runnerContext: AT_A_TERMINAL, spawn: diesPartWay }))).result;
    capture.writeSessionWhole(s);
    assert.strictEqual(JSON.parse(fs.readFileSync(path.join(s.sessionDir, CATALOGUE_FILE), 'utf8')).length, 2,
        'fixture: two rows, one of them described');

    let listed = store.describeCaptureDir(s.sessionDir);
    assert.strictEqual(listed.cataloguePending, true, 'one row of two described is not a finished catalogue');
    assert.deepStrictEqual(listed.postProcessErrors, ['catalogue: claude exited 137'],
        'and the failure that stopped it stands');
    assert.deepStrictEqual([listed.catalogueDescribed, listed.catalogueRows], [1, 2]);

    describeTheRest(s);
    listed = store.describeCaptureDir(s.sessionDir);
    assert.strictEqual(listed.cataloguePending, false, 'every row described: finished');
    assert.deepStrictEqual(listed.postProcessErrors, [], 'and the failure no longer stands');
});

test('`stop` on a copied store reads the copy\'s catalogue, not the original\'s (#167)', () => {
    // The record names the directory it was written in, which still exists:
    // the original. `stop` on the copy must describe the copy.
    const dir = repo('record-stop-copied');
    const s = recordedFailure(dir);
    recatalogue(dir, s, { runnerContext: AN_AGENT });
    const copy = path.join(dir, 'copied', 'app.example.com', '2026-01-01-120000');
    fs.cpSync(s.sessionDir, copy, { recursive: true });
    agentCatalogues({ sessionDir: copy }, 'thing-read');   // finished in the copy only

    const run = spawnSync(process.execPath, [captureJs, 'stop', '--session', copy, '--min-bytes', '1'], {
        cwd: dir, encoding: 'utf8', windowsHide: true,
        env: Object.assign({}, process.env, { CLAUDECODE: '', CLAUDE_CODE_ENTRYPOINT: '' })
    });
    assert.match(run.stderr, /ERROR:\s+catalogue: claude exited 1\s+\(superseded/,
        `the copy's finished catalogue replaces the recording's failure:\n${run.stderr}`);
});

test('a copied capture catalogued into the original\'s directory is not recorded in the copy (#167)', () => {
    // Without --output-path the command takes the output path the record
    // names -- the ORIGINAL's, which still exists. The copy's record must not
    // claim a catalogue the copy does not have.
    const dir = repo('record-copy-no-output');
    const s = recorded(dir);
    const copy = path.join(dir, 'copied', 'app.example.com', '2026-01-01-120000');
    fs.cpSync(s.sessionDir, copy, { recursive: true });
    const bytes = fs.readFileSync(path.join(copy, SESSION_FILE), 'utf8');

    const run = quietly(() => withEnv(NO_AGENT, () => inDir(dir, () => capture.catalogueCommand(
        { _: [copy] },
        { runnerContext: AT_A_TERMINAL, spawn: promotes('thing-read', 'a/thing-read.har') }))));
    assert.strictEqual(run.result, 0, run.said);
    assert.strictEqual(fs.readFileSync(path.join(copy, SESSION_FILE), 'utf8'), bytes,
        'the copy\'s record is left exactly as it was');
    assert.match(run.said, /not this capture's own directory, so .*session\.json is left as it is/, run.said);
});

test('a capture reached through a symlinked parent is still its own, and is recorded (#167)', () => {
    // The same directory under another spelling -- a symlink here; on Windows a
    // junction, a subst drive or a different letter case -- is not a copy.
    const dir = repo('record-symlinked');
    const s = recorded(dir);
    const link = path.join(dir, 'linked-captures');
    fs.symlinkSync(path.join(dir, '.har-captures'), link, 'junction');
    const via = path.join(link, path.relative(path.join(dir, '.har-captures'), s.sessionDir));

    const run = quietly(() => withEnv(NO_AGENT, () => inDir(dir, () => capture.catalogueCommand(
        { _: [via] },
        { runnerContext: AT_A_TERMINAL, spawn: promotes('thing-read', 'a/thing-read.har') }))));
    assert.strictEqual(run.result, 0, run.said);
    assert.strictEqual(readRecord(s).postProcess.catalogue.command, 'catalogue',
        'the capture\'s own run must be recorded, whatever the spelling it was reached by');
    assert.doesNotMatch(run.said, /not this capture's own directory/, run.said);

    // And an --output-path naming it under the other spelling is its own too.
    const dir2 = repo('record-symlinked-output');
    const t = recorded(dir2);
    const link2 = path.join(dir2, 'linked-captures');
    fs.symlinkSync(path.join(dir2, '.har-captures'), link2, 'junction');
    const out = path.join(link2, path.relative(path.join(dir2, '.har-captures'), t.sessionDir));
    const second = quietly(() => withEnv(NO_AGENT, () => inDir(dir2, () => capture.catalogueCommand(
        { _: [t.sessionDir], 'output-path': out },
        { runnerContext: AT_A_TERMINAL, spawn: promotes('thing-read', 'a/thing-read.har') }))));
    assert.strictEqual(second.result, 0, second.said);
    assert.strictEqual(readRecord(t).postProcess.catalogue.command, 'catalogue', second.said);

    // A capture recorded with -OutputPath, reached under the other spelling:
    // the output path its recording used is still its own, because the record
    // is still where it was written.
    const dir3 = repo('record-symlinked-own-output');
    const u = session(dir3, '2026-01-01-120000');   // outputPath: docs/har-reference
    u.postProcess = quietly(() => inDir(dir3, () => capture.postProcess(u, { runnerContext: NO_RUNNER }))).result;
    capture.writeSessionWhole(u);
    const link3 = path.join(dir3, 'linked-captures');
    fs.symlinkSync(path.join(dir3, '.har-captures'), link3, 'junction');
    const via3 = path.join(link3, path.relative(path.join(dir3, '.har-captures'), u.sessionDir));
    const third = quietly(() => withEnv(NO_AGENT, () => inDir(dir3, () => capture.catalogueCommand(
        { _: [via3] },
        { runnerContext: AT_A_TERMINAL, spawn: promotes('thing-read', 'a/thing-read.har') }))));
    assert.strictEqual(third.result, 0, third.said);
    assert.strictEqual(readRecord(u).postProcess.catalogue.command, 'catalogue', third.said);
});

test('`stop` on a copy with no catalogue of its own says so, and shows nobody else\'s (#167)', () => {
    const dir = repo('record-stop-copy-missing');
    const s = recorded(dir);
    const copy = path.join(dir, 'copied', 'app.example.com', '2026-01-01-120000');
    fs.cpSync(s.sessionDir, copy, { recursive: true });
    fs.rmSync(path.join(copy, CATALOGUE_FILE));

    const text = capture.postProcessLines(JSON.parse(fs.readFileSync(path.join(copy, SESSION_FILE), 'utf8')), copy)
        .map(([, line]) => line).join('\n');
    const line = (text.match(/^ {2}catalogue: .*$/m) || [''])[0];
    assert.ok(line.includes(path.join(copy, CATALOGUE_FILE)) && line.includes('(not found)'),
        `the path must be this capture's own, and say there is none:\n${text}`);
    assert.ok(!line.includes(s.sessionDir), `never the original's:\n${line}`);
    assert.doesNotMatch(text, /get-v1-thing/, `no table from the original's catalogue:\n${text}`);
    assert.doesNotMatch(text, /Every row is still Observed/, `and no hint about a file that is not there:\n${text}`);
});

test('`stop` on a copied store shows the copy\'s catalogue in its table and its hint, as in its marks (#167)', () => {
    // The original is finished; the copy is still a scaffold. Everything
    // `stop` prints about the catalogue must come from the same file.
    const dir = repo('record-stop-copy-table');
    const s = recordedFailure(dir);
    recatalogue(dir, s, { runnerContext: AN_AGENT });
    const copy = path.join(dir, 'copied', 'app.example.com', '2026-01-01-120000');
    fs.cpSync(s.sessionDir, copy, { recursive: true });
    agentCatalogues(s, 'done-in-the-original');   // the original only

    const text = capture.postProcessLines(JSON.parse(fs.readFileSync(path.join(copy, SESSION_FILE), 'utf8')), copy)
        .map(([, line]) => line).join('\n');
    assert.doesNotMatch(text, /done-in-the-original/, `the table must not show the original's rows:\n${text}`);
    assert.match(text, /Every row is still Observed -- the catalogue needs its AI pass/,
        `the copy is a scaffold, and the hint must say so:\n${text}`);
    assert.match(text, /ERROR:\s+catalogue: claude exited 1$/m,
        `and its recording's failure stands, unmarked:\n${text}`);
});

test('a later run that died part-way is listed pending, with its error, until the rest is done (#167)', () => {
    const dir = repo('partial-later');
    const s = twoGroups(dir);
    s.postProcess = quietly(() => inDir(dir, () => capture.postProcess(s, { runnerContext: NO_RUNNER }))).result;
    capture.writeSessionWhole(s);

    const { code, said } = recatalogue(dir, s, { runnerContext: AT_A_TERMINAL, spawn: diesPartWay });
    assert.strictEqual(code, 6, said);
    let listed = store.describeCaptureDir(s.sessionDir);
    assert.strictEqual(listed.cataloguePending, true);
    assert.deepStrictEqual(listed.catalogueErrors, ['catalogue: claude exited 137']);
    const text = capture.postProcessLines(readRecord(s)).map(([, line]) => line).join('\n');
    assert.match(text, /catalogue run \S+: catalogue: claude exited 137$/m,
        `stop must not mark the run's own failure superseded:\n${text}`);

    describeTheRest(s);
    listed = store.describeCaptureDir(s.sessionDir);
    assert.strictEqual(listed.cataloguePending, false);
    assert.deepStrictEqual(listed.catalogueErrors, []);
});

// ---------------------------------------------------------------------------
// 3 -- invariant 4 survives the new door
// ---------------------------------------------------------------------------

test('a HAR that was never scrubbed produces no digest and no catalogue', () => {
    // The awkward case the entry point makes possible for the first time:
    // pointing the catalogue phase at a capture the leak gate has not passed.
    // "The digest and catalogue derive from the SCRUBBED capture, and are not
    // produced when the scrub did not verify" is not a property of the capture
    // path -- it is a property of the pipeline, and it has to hold at every
    // door into it.
    const dir = repo('never-scrubbed');
    const out = path.join(dir, 'docs', 'har-reference');
    fs.mkdirSync(out, { recursive: true });
    const unscrubbed = path.join(out, 'not-scrubbed.har');
    fs.writeFileSync(unscrubbed, JSON.stringify(har([rawEntry])), 'utf8');

    const code = runCatalogue(dir, { _: [unscrubbed] });
    assert.strictEqual(code, 6,
        'a capture the leak gate refuses must fail the way a refused capture fails');
    assert.ok(!fs.existsSync(path.join(out, DIGEST_FILE)),
        'no digest may be derived from a capture that failed the leak gate');
    assert.ok(!fs.existsSync(path.join(out, CATALOGUE_FILE)),
        'and no catalogue either -- a catalogue of a leaking capture looks safe');
});

test('a session whose scrub was rejected has nothing to catalogue, and says so', () => {
    const dir = repo('rejected-session');
    const { session: s, state } = published(dir, '2026-01-01-120000', { run: verdict(3) });
    assert.ok(fs.existsSync(path.join(s.sessionDir, REJECTED_HAR)),
        'fixture: the rejection must have quarantined the candidate');
    assert.ok(!fs.existsSync(path.join(s.outputPath, SCRUBBED_HAR)),
        'fixture: and left nothing in the output path');
    assert.ok(state.errors.length);

    let said = '';
    const code = withStderr((line) => { said += line; },
        () => runCatalogue(dir, { _: [s.sessionDir] }));
    assert.notStrictEqual(code, 0,
        'cataloguing a session the gate rejected must not report success');
    // "It is not here" is not enough. The operator arrived at this door BECAUSE
    // a scrub was refused, so the answer has to name the quarantined evidence
    // #343 kept for them -- otherwise the run reads as a missing file and the
    // triage they came to do never starts.
    assert.ok(said.includes(REJECTED_HAR) && said.includes(s.sessionDir),
        `the refusal must name the quarantined artifact:
${said}`);
    assert.ok(!fs.existsSync(path.join(s.outputPath, DIGEST_FILE)));
    assert.ok(!fs.existsSync(path.join(s.outputPath, CATALOGUE_FILE)));
    assert.ok(fs.existsSync(path.join(s.sessionDir, REJECTED_HAR)),
        'and the quarantined evidence must still be there afterwards');
});

// ---------------------------------------------------------------------------
// 5 -- the advisory verdict carries through the new command unchanged
// ---------------------------------------------------------------------------

test('an advisory scrub can be re-catalogued, and still exits 7', () => {
    // The #343 loop end to end: verify exits 4, the artifact is KEPT and
    // published, and the operator re-runs the catalogue stage over it. The
    // advisory verdict must survive the second door -- a zero here would read
    // as clean to every wrapper and CI step that only asks whether this
    // succeeded.
    const dir = repo('advisory');
    const { session: s, state } = published(dir, '2026-01-01-120000', { run: verdict(4) });
    assert.ok(state.warnings.length, 'fixture: an advisory verdict warns');
    assert.ok(fs.existsSync(path.join(s.outputPath, SCRUBBED_HAR)),
        'fixture: an advisory verdict KEEPS the artifact -- that is what #343 changed');
    fs.rmSync(path.join(s.outputPath, DIGEST_FILE));
    fs.rmSync(path.join(s.outputPath, CATALOGUE_FILE));

    // The published artifact carries the value the gate advised on. The scrub
    // stage's verdict was injected above (as in capture-quarantine.test.js,
    // and for the same reason), but the CATALOGUE stage asks the real gate --
    // it has to, since a HAR arriving at this door may never have been scrubbed
    // at all. So the artifact must genuinely provoke exit 4 rather than being
    // told to: a Luhn-valid, valid-IIN 16-digit run, which is identity evidence
    // by SHAPE and is a card, a trip id, or nothing.
    fs.writeFileSync(path.join(s.outputPath, SCRUBBED_HAR),
        JSON.stringify(har([advisoryEntry])), 'utf8');

    const code = runCatalogue(dir, { _: [s.outputPath] });
    assert.strictEqual(code, 7,
        'advisory findings must not read as a clean run through the catalogue command either');
    assert.ok(fs.existsSync(path.join(s.outputPath, DIGEST_FILE)),
        'an advisory verdict still produces the digest -- the artifact was kept');
    assert.ok(fs.existsSync(path.join(s.outputPath, CATALOGUE_FILE)));
});

// ---------------------------------------------------------------------------
// 6 -- an existing catalogue is never clobbered
// ---------------------------------------------------------------------------

test('a catalogue that carries work is never replaced by a second AI pass', () => {
    // Cataloguing is an AI pass over the digest, not a recomputation: two runs
    // may group the same session differently. So a catalogue somebody reviewed
    // -- or corrected by hand, which is the case with no other copy anywhere --
    // must not be silently replaced by a fresh one.
    const dir = repo('keep-catalogue');
    const { session: s } = published(dir);
    const cataloguePath = path.join(s.outputPath, CATALOGUE_FILE);
    const finished = [{
        Action: 'list-things', Description: 'the operator listed the things',
        Methods: ['GET'], Endpoints: ['api.example.com/v1/thing'], EntryCount: 1,
        Status: 'Exercised', HarFile: 'list-things.har', CapturedUtc: '2026-01-01T12:00:00Z'
    }];
    fs.writeFileSync(cataloguePath, JSON.stringify(finished, null, 2), 'utf8');
    const digestBefore = fs.readFileSync(path.join(s.outputPath, DIGEST_FILE), 'utf8');

    let said = '';
    const code = withStderr((line) => { said += line; },
        () => runCatalogue(dir, { _: [s.outputPath] }));

    assert.strictEqual(code, 2,
        'a refusal to overwrite reviewed work must be reported, not swallowed as success');
    assert.deepStrictEqual(JSON.parse(fs.readFileSync(cataloguePath, 'utf8')), finished,
        'a described catalogue must survive a catalogue-only re-run untouched');
    assert.strictEqual(fs.readFileSync(path.join(s.outputPath, DIGEST_FILE), 'utf8'), digestBefore,
        'and the run must write NOTHING, not merely spare the catalogue');
    // A refusal the operator cannot act on is an obstruction, not a safeguard.
    assert.ok(/move the existing file aside|--output-path/.test(said),
        `the refusal must say how to catalogue afresh:
${said}`);
});

test('a scaffold nobody has worked on is regenerated without comment', () => {
    // The other half, and the case this command exists for: the advisory loop
    // is capture, waive a false positive, catalogue again -- and by then a
    // scaffold is already sitting in the output path. Refusing on EXISTENCE
    // rather than on work would block the common path to protect the rare one.
    const dir = repo('scaffold-rerun');
    const { session: s } = published(dir);
    const cataloguePath = path.join(s.outputPath, CATALOGUE_FILE);
    const scaffold = JSON.parse(fs.readFileSync(cataloguePath, 'utf8'));
    assert.ok(scaffold.length && scaffold.every((r) => !r.Description),
        'fixture: a scaffold is exactly a catalogue with nothing described in it');

    const code = runCatalogue(dir, { _: [s.outputPath] });
    assert.strictEqual(code, 0,
        'a scaffold carries no work, so re-cataloguing over it is not destructive');
    assert.ok(fs.existsSync(path.join(s.outputPath, DIGEST_FILE)),
        'and the run must actually do its work rather than decline');
});

// ---------------------------------------------------------------------------
// 7 -- one delegation decision, not two
// ---------------------------------------------------------------------------

test('inside Claude Code the command delegates to the calling agent', () => {
    const dir = repo('branch-agent');
    const { session: s } = published(dir);
    fs.rmSync(path.join(s.outputPath, CATALOGUE_FILE));

    let said = '';
    const code = withStderr((line) => { said += line; },
        () => runCatalogue(dir, { _: [s.outputPath] }, { CLAUDECODE: '1' }));
    assert.strictEqual(code, 0);
    // The branch actually taken, not merely an artifact both branches produce.
    // A scaffold is written by every runner, so asserting one exists cannot
    // tell 'agent' from 'none' -- and a case that cannot tell them apart is
    // not covering either.
    assert.ok(/catalogue:.*\(agent\)/.test(said),
        `the run must report that it delegated to the calling agent:
${said}`);
    const rows = JSON.parse(fs.readFileSync(path.join(s.outputPath, CATALOGUE_FILE), 'utf8'));
    assert.ok(Array.isArray(rows) && rows.length,
        'the scaffold the agent fills in must be written for it');
    assert.ok(rows.every((r) => r.Status === 'Observed'),
        'and nothing may be claimed exercised before the agent has run');
});

test('with no agent and no TTY the catalogue is left visibly pending', () => {
    const dir = repo('branch-none');
    const { session: s } = published(dir);
    fs.rmSync(path.join(s.outputPath, CATALOGUE_FILE));

    let said = '';
    const code = withStderr((line) => { said += line; },
        () => runCatalogue(dir, { _: [s.outputPath] }));
    assert.strictEqual(code, 0, 'no runner is not a failure -- the step is outstanding, not lost');
    assert.ok(fs.existsSync(path.join(s.outputPath, CATALOGUE_FILE)),
        'the scaffold is what makes the pending step visible');
    assert.ok(/catalogue:.*\(none\)/.test(said),
        `the run must report that no runner was available:
${said}`);
    assert.ok(/no AI runner available/.test(said),
        'and say so in words, so the step is visibly outstanding rather than silently dropped');
});

test("the claude-cli branch is still the decision function's to make", () => {
    const decision = capture.decideCatalogueRunner({
        env: {}, isTty: true, claudeOnPath: true
    });
    assert.strictEqual(decision.delegatedTo, 'claude-cli');
    assert.strictEqual(decision.pending, false);
    assert.ok(fs.existsSync(decision.promptPath), 'the prompt an AI reads must exist');
});

test('the delegation decision has exactly one call site', () => {
    // The two-engines defect this subsystem has spent a dozen PRs removing.
    // The catalogue command is an ENTRY POINT to code that already exists: if
    // it grows a second copy of "who runs the catalogue", the two drift and the
    // console starts disagreeing with itself about what happened.
    const src = fs.readFileSync(captureJs, 'utf8');
    const code = src.replace(/\/\*[\s\S]*?\*\//g, ' ').replace(/(^|\s)\/\/[^\n]*/g, ' ');
    // The DECLARATION matches the same shape a call does, so it is excluded
    // explicitly. A guard that counts its own subject is a guard that reports a
    // number nobody can act on.
    const calls = code.match(/(?<!function\s)decideCatalogueRunner\s*\(/g) || [];
    assert.strictEqual(calls.length, 1,
        `decideCatalogueRunner must be CALLED once (found ${calls.length}); ` +
        'the catalogue command invokes the existing path, it does not re-decide it');
    assert.ok(/function decideCatalogueRunner\s*\(/.test(code),
        'and there must be exactly one of it to call');
});

(async () => {
    let passed = 0;
    for (const { name, fn } of queued) {
        try { await fn(); passed++; } catch (e) {
            process.stderr.write(`FAIL: ${name}\n  ${e.message}\n`);
            if (e.stack) process.stderr.write(e.stack.split('\n').slice(1, 4).join('\n') + '\n');
            process.exit(1);
        }
    }
    fs.rmSync(tmpRoot, { recursive: true, force: true });
    console.log(`All capture-recatalogue tests passed (${passed})`);
})();
