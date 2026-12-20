#!/usr/bin/env node
// Behavior tests for issue #419 -- which profile a recording opens.
// Zero-dep; runs with `node capture-profiles.test.js`.
//
//   C1  no --profile is the minimal profile (profile-clean): the operator's
//       password manager and Claude in Chrome only; HAR_CAPTURE_PROFILE still
//       moves it
//   C2  `minimal` and `clean` name the same folder; `blank` is its own folder
//   C3  an email finds the capture profile SIGNED IN as that Google account --
//       the account, not the display name -- in any letter case, and names its
//       profile directory so Chrome opens that account and no other
//   C4  two capture folders with that account: the one used most recently wins
//   C5  no capture profile has it, the operator's everyday Chrome does: a copy
//       is planned into a capture folder, once
//   C6  no profile anywhere has it: refused, listing the accounts that exist
//   C7  the copy takes Local State and that profile only, leaves caches, and
//       writes nothing when a file Chrome holds open cannot be read
//   C8  completion lists minimal, clean, blank, the named profiles, and every
//       signed-in email, each once
//   C9  other names and paths are unchanged
//   C10 a start with an email records the chosen profile directory -- never the
//       account -- and --validate-only copies nothing
//   C11 a start with an email no profile has is refused before anything starts
//
// Every user-data-dir here is a synthetic temp folder. No real profile is read.
'use strict';

const assert = require('assert');
const fs = require('fs');
const os = require('os');
const path = require('path');

const { spawnSync } = require('child_process');

const profiles = require(path.join(__dirname, 'capture-profiles.js'));
const gates = require(path.join(__dirname, 'capture-start-gates.test-support.js'));
const captureJs = path.join(__dirname, 'capture-har.js');

const tmp = fs.realpathSync(fs.mkdtempSync(path.join(os.tmpdir(), 'capture-profiles-')));
let seq = 0;

/** A fake Chrome user-data-dir: accounts maps profile directory -> email. */
function userDataDir(parent, name, accounts, opts = {}) {
    const dir = path.join(parent, name);
    fs.mkdirSync(dir, { recursive: true });
    const info = {};
    for (const [directory, email] of Object.entries(accounts)) {
        info[directory] = { user_name: email, name: `display-${directory}` };
        fs.mkdirSync(path.join(dir, directory, 'Cache'), { recursive: true });
        fs.writeFileSync(path.join(dir, directory, 'Cookies'), `cookies-of-${directory}`);
        fs.writeFileSync(path.join(dir, directory, 'Cache', 'big'), 'cache');
    }
    fs.writeFileSync(path.join(dir, 'Local State'), JSON.stringify({ profile: { info_cache: info } }));
    if (opts.mtime) fs.utimesSync(path.join(dir, 'Local State'), opts.mtime, opts.mtime);
    return dir;
}

function world() {
    const base = path.join(tmp, `w${++seq}`);
    const root = path.join(base, 'har-capture');
    const everyday = path.join(base, 'Chrome', 'User Data');
    fs.mkdirSync(root, { recursive: true });
    return { base, root, everyday, env: {} };
}

let failures = 0;
function test(name, fn) {
    try { fn(); console.log(`  ok   ${name}`); } catch (e) { failures++; console.log(`  FAIL ${name}\n       ${e.stack.split('\n').slice(0, 3).join('\n       ')}`); }
}

test('C1 no profile is the minimal profile', () => {
    const w = world();
    const choice = profiles.resolveProfileChoice(undefined, w);
    assert.strictEqual(choice.userDataDir, path.join(w.root, 'profile-clean'));
    assert.strictEqual(choice.kind, 'minimal');
    assert.strictEqual(choice.profileDirectory, null);
    const moved = profiles.resolveProfileChoice(undefined, Object.assign({}, w, { env: { HAR_CAPTURE_PROFILE: path.join(w.base, 'mine') } }));
    assert.strictEqual(moved.userDataDir, path.join(w.base, 'mine'));
});

test('C2 minimal and clean are one folder; blank is another', () => {
    const w = world();
    assert.strictEqual(profiles.resolveProfileChoice('minimal', w).userDataDir, path.join(w.root, 'profile-clean'));
    assert.strictEqual(profiles.resolveProfileChoice('Clean', w).userDataDir, path.join(w.root, 'profile-clean'));
    const blank = profiles.resolveProfileChoice('blank', w);
    assert.strictEqual(blank.userDataDir, path.join(w.root, 'profile-blank'));
    assert.strictEqual(blank.kind, 'blank');
});

test('C3 an email opens the profile signed in as that account', () => {
    const w = world();
    userDataDir(w.root, 'profile', { Default: 'other@example.org', 'Profile 1': 'Owner@Example.com' });
    userDataDir(w.root, 'profile-owner-example-com', { Default: '' });
    const choice = profiles.resolveProfileChoice('owner@example.COM', w);
    assert.strictEqual(choice.kind, 'email');
    assert.strictEqual(choice.userDataDir, path.join(w.root, 'profile'));
    assert.strictEqual(choice.profileDirectory, 'Profile 1');
    assert.strictEqual(choice.copyFrom, null);
    assert.strictEqual(profiles.resolveProfileChoice('display-Profile 1', w).kind, 'named',
        'a display name is not an account');
});

test('C4 the most recently used capture folder wins', () => {
    const w = world();
    userDataDir(w.root, 'profile-a', { Default: 'owner@example.com' }, { mtime: new Date('2026-01-01') });
    userDataDir(w.root, 'profile-b', { 'Profile 3': 'owner@example.com' }, { mtime: new Date('2026-06-01') });
    const choice = profiles.resolveProfileChoice('owner@example.com', w);
    assert.strictEqual(choice.userDataDir, path.join(w.root, 'profile-b'));
    assert.strictEqual(choice.profileDirectory, 'Profile 3');
});

test('C5 only the everyday Chrome has it: a copy is planned', () => {
    const w = world();
    userDataDir(path.dirname(w.everyday), path.basename(w.everyday), { Default: 'owner@example.com' });
    const choice = profiles.resolveProfileChoice('owner@example.com', w);
    assert.strictEqual(choice.kind, 'email');
    assert.strictEqual(choice.userDataDir, path.join(w.root, 'profile-everyday-default'));
    assert.strictEqual(choice.profileDirectory, 'Default');
    assert.deepStrictEqual(choice.copyFrom, { userDataDir: w.everyday, directory: 'Default' });
});

test('C6 no profile has it: refused with the accounts that exist', () => {
    const w = world();
    userDataDir(w.root, 'profile', { Default: 'other@example.org' });
    userDataDir(path.dirname(w.everyday), path.basename(w.everyday), { Default: 'third@example.net' });
    const choice = profiles.resolveProfileChoice('nobody@example.com', w);
    assert.ok(choice.error, 'refused');
    assert.match(choice.error, /nobody@example\.com/);
    assert.match(choice.error, /other@example\.org/);
    assert.match(choice.error, /third@example\.net/);
});

test('C7 the copy takes Local State and one profile, without caches', () => {
    const w = world();
    userDataDir(path.dirname(w.everyday), path.basename(w.everyday), { Default: 'a@example.com', 'Profile 1': 'b@example.com' });
    const target = path.join(w.root, 'profile-everyday-profile-1');
    const result = profiles.copyChromeProfile({ from: w.everyday, directory: 'Profile 1', to: target });
    assert.strictEqual(result.error, undefined);
    assert.ok(fs.existsSync(path.join(target, 'Local State')));
    assert.strictEqual(fs.readFileSync(path.join(target, 'Profile 1', 'Cookies'), 'utf8'), 'cookies-of-Profile 1');
    assert.ok(!fs.existsSync(path.join(target, 'Profile 1', 'Cache')), 'no cache copied');
    assert.ok(!fs.existsSync(path.join(target, 'Default')), 'no other profile copied');

    const held = path.join(w.root, 'profile-everyday-held');
    const failing = profiles.copyChromeProfile({
        from: w.everyday, directory: 'Default', to: held,
        copyFile: (src, dest) => { if (src.endsWith('Cookies')) { throw Object.assign(new Error('busy'), { code: 'EBUSY' }); } fs.copyFileSync(src, dest); }
    });
    assert.match(failing.error, /Close Chrome/);
    assert.ok(!fs.existsSync(held), 'nothing left behind');
});

test('C8 completion lists every choice once', () => {
    const w = world();
    userDataDir(w.root, 'profile', { Default: 'other@example.org', 'Profile 1': 'owner@example.com' });
    userDataDir(w.root, 'profile-clean', { Default: '' });
    userDataDir(w.root, 'profile-google-flights', { Default: '' });
    userDataDir(w.root, 'profile-owner-example-com', { Default: '' });
    userDataDir(path.dirname(w.everyday), path.basename(w.everyday), { Default: 'Owner@example.com', 'Profile 1': 'third@example.net' });
    const names = profiles.profileCompletions(w);
    assert.deepStrictEqual(names.slice(0, 3), ['minimal', 'blank', 'clean']);
    for (const n of ['google-flights', 'owner@example.com', 'other@example.org', 'third@example.net']) {
        assert.ok(names.includes(n), `${n} is offered`);
    }
    assert.strictEqual(names.filter((n) => n.toLowerCase() === 'owner@example.com').length, 1, 'each email once');
    assert.ok(!names.includes(''), 'a profile with no account adds no entry');
    assert.ok(!names.includes('owner-example-com'), 'a folder named after an email is not offered beside it');
});

test('C9 other names and paths are unchanged', () => {
    const w = world();
    const named = profiles.resolveProfileChoice('Google Flights', w);
    assert.strictEqual(named.userDataDir, path.join(w.root, 'profile-google-flights'));
    assert.strictEqual(named.kind, 'named');
    const p = path.join(w.base, 'elsewhere');
    assert.strictEqual(profiles.resolveProfileChoice(p, w).userDataDir, p);
    assert.strictEqual(profiles.resolveProfileChoice(p, w).kind, 'path');
});

/** `start --validate-only` with LOCALAPPDATA pointed at a synthetic world. */
function startWith(w, profile) {
    const cwd = path.join(w.base, 'repo');
    fs.mkdirSync(cwd, { recursive: true });
    spawnSync('git', ['init', '--quiet', '-b', 'main'], { cwd, windowsHide: true });
    fs.writeFileSync(path.join(cwd, '.gitignore'), '.har-captures/\n.har-profile.json\n');
    fs.writeFileSync(path.join(cwd, '.har-profile.json'), JSON.stringify({ salt: 'a'.repeat(48), literals: {} }));
    const env = gates.childEnv(Object.assign(gates.gateVars(w.base), { LOCALAPPDATA: w.base, XDG_CONFIG_HOME: path.join(w.base, 'config'), HAR_CAPTURE_PROFILE: '' }));
    const r = spawnSync(process.execPath, [captureJs, 'start', '--uri', 'https://example.com',
        '--describe', 'profile fixture', '--validate-only', '--browser', 'native', '--profile', profile],
    { cwd, encoding: 'utf8', windowsHide: true, env });
    return { status: r.status, stdout: r.stdout || '', stderr: r.stderr || '' };
}

function worldUnderLocalAppData() {
    const w = world();
    w.root = path.join(w.base, 'har-capture');
    // The everyday Chrome sits where Chrome keeps it on this platform.
    w.everyday = profiles.everydayChromeDir({ LOCALAPPDATA: w.base, XDG_CONFIG_HOME: path.join(w.base, 'config') });
    return w;
}

test('C10 a start with an email records the profile directory, not the account', () => {
    const w = worldUnderLocalAppData();
    userDataDir(w.root, 'profile', { Default: 'other@example.org', 'Profile 1': 'owner@example.com' });
    userDataDir(path.dirname(w.everyday), path.basename(w.everyday), { 'Profile 2': 'copyme@example.net' });
    const r = startWith(w, 'Owner@Example.com');
    assert.strictEqual(r.status, 0, r.stderr);
    const session = JSON.parse(r.stdout);
    assert.strictEqual(session.profileDir, path.join(w.root, 'profile'));
    assert.strictEqual(session.profileDirectory, 'Profile 1');
    assert.strictEqual(session.chromeProfile.directory, 'Profile 1');
    assert.strictEqual(session.chromeProfile.warning, null, 'no last-used guess to warn about');
    assert.ok(!/owner@example\.com/i.test(r.stdout), 'the account is not in the session');

    const copy = startWith(w, 'copyme@example.net');
    assert.strictEqual(copy.status, 0, copy.stderr);
    assert.strictEqual(JSON.parse(copy.stdout).profileDir, path.join(w.root, 'profile-everyday-profile-2'));
    assert.ok(!fs.existsSync(path.join(w.root, 'profile-everyday-profile-2')), '--validate-only copies nothing');
});

test('C11 an email no profile has is refused', () => {
    const w = worldUnderLocalAppData();
    userDataDir(w.root, 'profile', { Default: 'other@example.org' });
    const r = startWith(w, 'nobody@example.com');
    assert.strictEqual(r.status, 1);
    assert.match(r.stderr, /no Chrome profile is signed in as nobody@example\.com/);
});

test('C12 a copy lists only its own account', () => {
    const w = world();
    userDataDir(w.root, 'profile', { 'Profile 1': 'owner@example.com' }, { mtime: new Date('2026-01-01') });
    userDataDir(path.dirname(w.everyday), path.basename(w.everyday), { Default: 'owner@example.com', 'Profile 1': 'b@example.com' });
    const plan = profiles.resolveProfileChoice('b@example.com', w);
    assert.ok(plan.copyFrom);
    assert.ok(profiles.copyChromeProfile({ from: w.everyday, directory: 'Profile 1', to: plan.userDataDir }).copied);
    assert.deepStrictEqual(profiles.chromeAccounts(plan.userDataDir), [{ directory: 'Profile 1', email: 'b@example.com' }]);
    const owner = profiles.resolveProfileChoice('owner@example.com', w);
    assert.strictEqual(owner.userDataDir, path.join(w.root, 'profile'), 'the real capture profile still wins');
    assert.strictEqual(owner.profileDirectory, 'Profile 1');
    // An account listed in Local State whose folder is gone is not a match.
    fs.rmSync(path.join(w.root, 'profile', 'Profile 1'), { recursive: true });
    const gone = profiles.resolveProfileChoice('owner@example.com', w);
    assert.deepStrictEqual(gone.copyFrom, { userDataDir: w.everyday, directory: 'Default' });
});

test('C13 a leftover half-made copy is never used', () => {
    const w = world();
    userDataDir(path.dirname(w.everyday), path.basename(w.everyday), { Default: 'owner@example.com' });
    userDataDir(w.root, 'profile-everyday-default.copying-999', { Default: 'owner@example.com' });
    const plan = profiles.resolveProfileChoice('owner@example.com', w);
    assert.strictEqual(plan.userDataDir, path.join(w.root, 'profile-everyday-default'));
    assert.ok(plan.copyFrom, 'the copy is still planned');
    assert.ok(!profiles.profileCompletions(w).some((n) => n.includes('copying')), 'not offered either');
    assert.ok(profiles.copyChromeProfile({ from: w.everyday, directory: 'Default', to: plan.userDataDir }).copied);
    assert.ok(!fs.existsSync(path.join(w.root, 'profile-everyday-default.copying-999')), 'the leftover is cleared');
});

test('C14 both launches pass --profile-directory only when chosen', () => {
    const capture = require(captureJs);
    const spawned = [];
    const fake = (exe, args) => { spawned.push(args); return { unref() {} }; };
    capture.launchNativeChrome({ executable: 'chrome', profileDir: 'u', port: 1, profileDirectory: 'Profile 1', spawn: fake });
    capture.launchNativeChrome({ executable: 'chrome', profileDir: 'u', port: 1, spawn: fake });
    assert.ok(spawned[0].includes('--profile-directory=Profile 1'), 'one argv element, space and all');
    assert.ok(!spawned[1].some((a) => a.startsWith('--profile-directory')));
    const opts = (extra) => capture.persistentLaunchOptions(Object.assign({ harPath: 'h', port: 1, platform: 'win32' }, extra));
    assert.ok(opts({ isolated: false, profileDirectory: 'Profile 1' }).args.includes('--profile-directory=Profile 1'));
    assert.ok(!opts({ isolated: false }).args.some((a) => a.startsWith('--profile-directory')));
    assert.ok(!opts({ isolated: true, profileDirectory: 'Profile 1' }).args.some((a) => a.startsWith('--profile-directory')));
});

test('C15 caches are skipped at the top level only', () => {
    const w = world();
    const src = userDataDir(path.dirname(w.everyday), path.basename(w.everyday), { Default: 'owner@example.com' });
    const ext = path.join(src, 'Default', 'Extensions', 'abc', '1.0', 'Cache');
    fs.mkdirSync(ext, { recursive: true });
    fs.writeFileSync(path.join(ext, 'needed.js'), 'x');
    const to = path.join(w.root, 'profile-everyday-default');
    assert.ok(profiles.copyChromeProfile({ from: src, directory: 'Default', to }).copied);
    assert.ok(fs.existsSync(path.join(to, 'Default', 'Extensions', 'abc', '1.0', 'Cache', 'needed.js')), 'an extension file is kept');
    assert.ok(!fs.existsSync(path.join(to, 'Default', 'Cache')), 'the profile cache is not');
});

fs.rmSync(tmp, { recursive: true, force: true });
if (failures) { console.log(`${failures} capture-profiles test(s) failed`); process.exit(1); }
console.log('All capture-profiles tests passed');
