#!/usr/bin/env node
// Behavior tests for issue #264 -- WHICH Chrome profile a native launch opens.
// Zero-dep; runs with `node capture-chrome-profile.test.js`.
//
// Without a profile chosen by its Google account (#419; capture-profiles.test.js),
// `launchNativeChrome` passes `--user-data-dir` and no `--profile-directory`, so
// Chrome opens whichever profile in that folder was LAST USED. A capture
// user-data-dir holding two profiles (one Google account in `Default`, another
// in `Profile 1`) can record as the wrong account with nothing saying so.
//
// What is fixed here is the record and the warning, not the choice: choosing a
// profile is an API decision waiting on the owner.
//
//   P1  the last-used profile is read from `Local State`, by directory only, with
//       the count of profiles -- no display name, email address or gaia id
//   P2  a native start records that profile in the session and WARNS on stderr
//       when the user-data-dir holds more than one
//   P3  one profile: recorded, no warning
//   P4  no `Local State` yet: Chrome makes `Default`, and that is what is said
//   P5  --attach: no user-data-dir is known, so nothing is claimed
//
// Every user-data-dir here is a synthetic temp folder. No real Chrome profile
// is read.
'use strict';

const assert = require('assert');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { execFileSync, spawnSync } = require('child_process');

const captureJs = path.join(__dirname, 'capture-har.js');
const capture = require(captureJs);
const gates = require(path.join(__dirname, 'capture-start-gates.test-support.js'));

function real(p) {
    try { return fs.realpathSync.native(p); } catch (e) { void e; return fs.realpathSync(p); }
}

const tmpRoot = real(fs.mkdtempSync(path.join(os.tmpdir(), 'capture-chrome-profile-')));
let seq = 0;
function scratch(name) {
    const dir = path.join(tmpRoot, `${name}-${seq++}`);
    fs.mkdirSync(dir, { recursive: true });
    return real(dir);
}

const queued = [];
function test(name, fn) { queued.push({ name, fn }); }

// Values that must never reach session.json or stderr.
const EMAIL = 'someone.fixture@example.invalid';
const GAIA_ID = '000000000000000000001';
const GAIA_NAME = 'Fixture Person Gaia';
// Chrome derives a profile's display name from the account (#264 review I1),
// so it is an identity too.
const DISPLAY = 'DisplayFixture';

/** A user-data-dir whose `Local State` lists `profiles` and last used `lastUsed`. */
function userDataDir(name, profiles, lastUsed) {
    const dir = scratch(name);
    const infoCache = {};
    for (const [directory, display] of Object.entries(profiles)) {
        fs.mkdirSync(path.join(dir, directory), { recursive: true });
        infoCache[directory] = {
            name: DISPLAY + display,
            gaia_name: GAIA_NAME,
            gaia_id: GAIA_ID,
            user_name: EMAIL,
            is_using_default_name: false
        };
    }
    const localState = { profile: { info_cache: infoCache } };
    if (lastUsed !== undefined) localState.profile.last_used = lastUsed;
    fs.writeFileSync(path.join(dir, 'Local State'), JSON.stringify(localState), 'utf8');
    return dir;
}

function git(cwd, args) {
    return execFileSync('git', args, {
        cwd, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true
    }).trim();
}

function makeRepo(name) {
    const dir = scratch(name);
    git(dir, ['init', '--quiet', '-b', 'main']);
    fs.writeFileSync(path.join(dir, '.gitignore'), '.har-captures/\n.har-profile.json\n', 'utf8');
    fs.writeFileSync(path.join(dir, '.har-profile.json'),
        JSON.stringify({ salt: 'a'.repeat(48), literals: {} }, null, 2) + '\n', 'utf8');
    return dir;
}

const passingGates = gates.childEnv(gates.gateVars(tmpRoot));

/** `start --validate-only`: what the recorder resolves, launching nothing. */
function resolveViaRecorder(cwd, args) {
    const r = spawnSync(process.execPath, [
        captureJs, 'start', '--uri', 'https://example.com',
        '--describe', 'profile fixture', '--validate-only', ...(args || [])
    ], { cwd, encoding: 'utf8', windowsHide: true, env: passingGates });
    return {
        status: r.status,
        stdout: r.stdout || '',
        stderr: r.stderr || '',
        session: r.status === 0 ? JSON.parse(r.stdout) : null
    };
}

function assertNoIdentity(text, where) {
    for (const v of [EMAIL, GAIA_ID, GAIA_NAME, DISPLAY]) {
        assert.ok(!String(text).includes(v), `${where} carries ${v}, an account identity it must never record`);
    }
}

// ---------------------------------------------------------------------------

test('P1: the last-used profile is read from Local State, with no account identity', () => {
    assert.strictEqual(typeof capture.chromeProfileInUse, 'function',
        'capture-har.js exports chromeProfileInUse');
    const dir = userDataDir('two', { 'Default': 'Work', 'Profile 1': 'Personal' }, 'Profile 1');
    const p = capture.chromeProfileInUse(dir);
    assert.strictEqual(p.directory, 'Profile 1');
    assert.ok(!('name' in p), 'no display name is recorded: Chrome derives it from the account');
    assert.strictEqual(p.profileCount, 2);
    assert.deepStrictEqual(p.profiles.slice().sort(), ['Default', 'Profile 1']);
    assert.match(p.warning, /more than one Chrome profile/i);
    assertNoIdentity(JSON.stringify(p), 'chromeProfileInUse');
});

test('P2: a native start records the opened profile and warns about several', () => {
    const repo = makeRepo('native-two');
    const dir = userDataDir('udd-two', { 'Default': 'Work', 'Profile 1': 'Personal' }, 'Profile 1');
    const r = resolveViaRecorder(repo, ['--browser', 'native', '--profile', dir]);
    assert.strictEqual(r.status, 0, r.stderr);
    assert.ok(r.session.chromeProfile, 'session.chromeProfile is recorded for a native launch');
    assert.strictEqual(r.session.chromeProfile.directory, 'Profile 1');
    assert.ok(!('name' in r.session.chromeProfile), 'no display name in the session');
    assert.strictEqual(r.session.chromeProfile.profileCount, 2);
    assert.match(r.session.chromeProfile.warning || '', /more than one Chrome profile/i,
        'the warning rides on the session record too');
    assert.match(r.stderr, /more than one Chrome profile/i, 'the warning is printed on stderr');
    assert.match(r.stderr, /expected to open/i, 'the warning is a prediction, not an observation');
    assert.match(r.stderr, /profile picker/i, 'the warning says Chrome may show its picker instead');
    assert.match(r.stderr, /Profile 1/, 'the warning names the profile that will open');
    assertNoIdentity(r.stdout, 'the session');
    assertNoIdentity(r.stderr, 'stderr');
});

test('P3: one profile is recorded, and nothing is warned', () => {
    const repo = makeRepo('native-one');
    const dir = userDataDir('udd-one', { 'Default': 'Capture' }, 'Default');
    const r = resolveViaRecorder(repo, ['--browser', 'native', '--profile', dir]);
    assert.strictEqual(r.status, 0, r.stderr);
    assert.strictEqual(r.session.chromeProfile.directory, 'Default');
    assertNoIdentity(r.stdout, 'the session');
    assert.strictEqual(r.session.chromeProfile.profileCount, 1);
    assert.strictEqual(r.session.chromeProfile.warning, null);
    assert.ok(!/Chrome profile/i.test(r.stderr), `no profile warning expected, got:\n${r.stderr}`);
});

test('P4: a user-data-dir with no Local State opens Default, and says why', () => {
    const dir = scratch('udd-empty');
    const p = capture.chromeProfileInUse(dir);
    assert.strictEqual(p.directory, 'Default');
    assert.strictEqual(p.profileCount, 0);
    assert.strictEqual(p.basis, 'chrome-default');
    assert.strictEqual(p.warning, null);
    // last_used absent but profiles present: still Default, as Chrome does.
    const noLast = userDataDir('udd-nolast', { 'Default': 'A', 'Profile 2': 'B' });
    const q = capture.chromeProfileInUse(noLast);
    assert.strictEqual(q.directory, 'Default');
    assert.strictEqual(q.basis, 'chrome-default');
    assert.match(q.warning, /more than one Chrome profile/i);
    // A malformed Local State (review M4): unreadable is the same as none, and
    // an array where Chrome writes an object counts no profiles.
    const bad = scratch('udd-bad');
    fs.writeFileSync(path.join(bad, 'Local State'), '{ not json', 'utf8');
    const b = capture.chromeProfileInUse(bad);
    assert.strictEqual(b.directory, 'Default');
    assert.strictEqual(b.profileCount, 0);
    const arr = scratch('udd-array');
    fs.writeFileSync(path.join(arr, 'Local State'),
        JSON.stringify({ profile: { info_cache: ['Default', 'Profile 1'] } }), 'utf8');
    const a = capture.chromeProfileInUse(arr);
    assert.strictEqual(a.profileCount, 0, 'an array info_cache is not a profile map');
    assert.strictEqual(a.warning, null);
});

test('P5: --attach knows no user-data-dir, so no profile is claimed', () => {
    const repo = makeRepo('attach');
    const r = resolveViaRecorder(repo, ['--attach', '127.0.0.1:9321']);
    assert.strictEqual(r.status, 0, r.stderr);
    assert.ok(Object.prototype.hasOwnProperty.call(r.session, 'chromeProfile'),
        'the key is present, so a reader can tell "unknown" from "not recorded"');
    assert.strictEqual(r.session.chromeProfile, null);
});

(async () => {
    let passed = 0;
    const failures = [];
    for (const { name, fn } of queued) {
        try { await fn(); passed++; } catch (e) {
            failures.push(name);
            process.stderr.write(`FAIL: ${name}\n  ${e.message}\n`);
        }
    }
    try { fs.rmSync(tmpRoot, { recursive: true, force: true }); } catch (e) { void e; }
    if (failures.length) {
        process.stderr.write(`\n${failures.length} of ${queued.length} capture-chrome-profile tests FAILED:\n` +
            failures.map((f) => `  - ${f}\n`).join(''));
        process.exit(1);
    }
    console.log(`All capture-chrome-profile tests passed (${passed})`);
})();
