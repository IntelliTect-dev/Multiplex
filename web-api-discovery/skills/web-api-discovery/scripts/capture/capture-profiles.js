'use strict';
/**
 * WHICH PROFILE A RECORDING OPENS (#419).
 *
 * `--profile` takes one of:
 *
 *   (nothing)  the MINIMAL profile: only the operator's password manager and
 *              Claude in Chrome. Folder `profile-clean`, so `clean` is the same
 *              profile under its older name. HAR_CAPTURE_PROFILE moves it.
 *   blank      a profile with no extensions and no sign-ins.
 *   an email   the Chrome profile SIGNED IN as that Google account. Matched on
 *              the account (Local State's `user_name`), never on the display
 *              name, and in any letter case. Capture folders are searched
 *              first, so the operator's existing signed-in profile is reused.
 *              Only when none has the account is that profile copied, once,
 *              from the operator's everyday Chrome into a capture folder.
 *   a name     a separate profile under the capture root, `profile-<name>`.
 *   a path     a profile another tool owns.
 *
 * WHY A COPY AND NEVER THE EVERYDAY PROFILE ITSELF. Chrome 136 and later ignore
 * --remote-debugging-port and --remote-debugging-pipe on Chrome's own
 * user-data-dir, so no recorder -- native or Playwright -- can drive it. A
 * copy in a capture folder is a different user-data-dir, and Chrome allows it.
 *
 * An email can name one of several profiles in one user-data-dir, so its
 * choice carries `profileDirectory`: the launch passes --profile-directory and
 * Chrome opens that account rather than whichever was used last (#264).
 */

const fs = require('fs');
const os = require('os');
const path = require('path');

const MINIMAL_FOLDER = 'profile-clean';
const MINIMAL_NAMES = ['minimal', 'clean'];
const BLANK_NAME = 'blank';
const EVERYDAY_COPY_PREFIX = 'profile-everyday-';
const COPYING_MARK = '.copying-';

// Rebuilt by Chrome on demand; copying them only costs time and space.
// Top-level folders of a profile only: an extension may ship a folder with one
// of these names, and it needs it.
const SKIPPED_FOLDERS = new Set([
    'Cache', 'Code Cache', 'GPUCache', 'DawnGraphiteCache', 'DawnWebGPUCache',
    'GrShaderCache', 'ShaderCache'
]);

function captureProfileRoot(env = process.env) {
    const base = env.LOCALAPPDATA || env.XDG_DATA_HOME || path.join(os.homedir(), '.local', 'share');
    return path.join(base, 'har-capture');
}

/** Chrome's own user-data-dir on this machine: the operator's everyday Chrome. */
function everydayChromeDir(env = process.env, platform = process.platform) {
    if (platform === 'win32') {
        return env.LOCALAPPDATA ? path.join(env.LOCALAPPDATA, 'Google', 'Chrome', 'User Data') : null;
    }
    if (platform === 'darwin') return path.join(os.homedir(), 'Library', 'Application Support', 'Google', 'Chrome');
    return path.join(env.XDG_CONFIG_HOME || path.join(os.homedir(), '.config'), 'google-chrome');
}

function slug(value) {
    return value.trim().toLowerCase().replace(/[^a-z0-9]/g, '-');
}

function looksLikePath(value) {
    return path.isAbsolute(value) || value.includes('/') || value.includes('\\');
}

function looksLikeEmail(value) {
    return /^[^@\s]+@[^@\s]+\.[^@\s]+$/.test(value.trim());
}

/**
 * The signed-in accounts of one user-data-dir: [{ directory, email }]. A
 * profile with no account is left out. Never throws: an unreadable Local State
 * has no accounts.
 */
function chromeAccounts(userDataDir) {
    let state;
    try { state = JSON.parse(fs.readFileSync(path.join(userDataDir, 'Local State'), 'utf8')); } catch (e) { void e; return []; }
    const cache = state && state.profile && state.profile.info_cache;
    if (!cache || typeof cache !== 'object') return [];
    return Object.entries(cache)
        .filter(([, info]) => info && typeof info.user_name === 'string' && info.user_name.trim())
        // Local State can list a profile whose folder is gone; that is no match.
        .filter(([directory]) => fs.existsSync(path.join(userDataDir, directory)))
        .map(([directory, info]) => ({ directory, email: info.user_name.trim() }));
}

function localStateTime(userDataDir) {
    try { return fs.statSync(path.join(userDataDir, 'Local State')).mtimeMs; } catch (e) { void e; return 0; }
}

/** The user-data-dirs under the capture root. */
function captureFolders(root) {
    let entries;
    try { entries = fs.readdirSync(root, { withFileTypes: true }); } catch (e) { void e; return []; }
    // A `.copying-` folder is a copy still being made, or one a killed run
    // left behind: never a profile.
    return entries.filter((e) => e.isDirectory() && !e.name.includes(COPYING_MARK)).map((e) => path.join(root, e.name));
}

function settings(opts = {}) {
    const env = opts.env || process.env;
    return {
        env,
        root: opts.root || captureProfileRoot(env),
        everyday: opts.everyday === undefined ? everydayChromeDir(env, opts.platform) : opts.everyday
    };
}

function choice(kind, userDataDir, extra = {}) {
    return Object.assign({ kind, userDataDir, profileDirectory: null, copyFrom: null }, extra);
}

/**
 * Resolve a --profile value. Returns { kind, userDataDir, profileDirectory,
 * copyFrom } or { error }. Reads Local State files; writes nothing.
 */
function resolveProfileChoice(value, opts = {}) {
    const { env, root, everyday } = settings(opts);
    const asked = typeof value === 'string' ? value.trim() : '';
    if (!asked) {
        return choice('minimal', env.HAR_CAPTURE_PROFILE || path.join(root, MINIMAL_FOLDER));
    }
    if (looksLikePath(asked)) return choice('path', path.resolve(asked));
    const lower = asked.toLowerCase();
    if (MINIMAL_NAMES.includes(lower)) return choice('minimal', path.join(root, MINIMAL_FOLDER));
    if (lower === BLANK_NAME) return choice('blank', path.join(root, `profile-${BLANK_NAME}`));
    if (!looksLikeEmail(asked)) return choice('named', path.join(root, `profile-${slug(asked)}`));

    const matches = [];
    for (const dir of captureFolders(root)) {
        for (const account of chromeAccounts(dir)) {
            if (account.email.toLowerCase() === lower) matches.push({ dir, directory: account.directory, time: localStateTime(dir) });
        }
    }
    if (matches.length) {
        matches.sort((a, b) => b.time - a.time);
        return choice('email', matches[0].dir, { profileDirectory: matches[0].directory });
    }
    const source = everyday ? chromeAccounts(everyday).find((a) => a.email.toLowerCase() === lower) : null;
    if (source) {
        // Named after the everyday profile's DIRECTORY, never the account: the
        // folder path is written to session.json, and an account identity has
        // no business there (#264).
        return choice('email', path.join(root, EVERYDAY_COPY_PREFIX + slug(source.directory)), {
            profileDirectory: source.directory,
            copyFrom: { userDataDir: everyday, directory: source.directory }
        });
    }
    const known = knownEmails({ root, everyday });
    return {
        error: `no Chrome profile is signed in as ${asked}.\n` +
            (known.length
                ? `  Profiles are signed in as: ${known.join(', ')}\n`
                : '  No Chrome profile on this machine is signed in to a Google account.\n') +
            '  Sign in to Chrome with that account first, or pick one of the above.'
    };
}

function knownEmails({ root, everyday }) {
    const seen = new Map();
    for (const dir of [...captureFolders(root), ...(everyday ? [everyday] : [])]) {
        for (const a of chromeAccounts(dir)) {
            if (!seen.has(a.email.toLowerCase())) seen.set(a.email.toLowerCase(), a.email.toLowerCase());
        }
    }
    return [...seen.values()];
}

/**
 * The values to offer for --profile, in order: minimal, blank, clean, the
 * named profiles under the capture root, then every signed-in email, once.
 */
function profileCompletions(opts = {}) {
    const { root, everyday } = settings(opts);
    const names = ['minimal', BLANK_NAME, 'clean'];
    const emails = knownEmails({ root, everyday });
    // A folder an earlier run made by typing an email as a NAME is left out:
    // offered beside that email, it would look like the same account.
    const emailSlugs = new Set(emails.map(slug));
    for (const dir of captureFolders(root)) {
        const base = path.basename(dir);
        if (!base.startsWith('profile-') || base.startsWith(EVERYDAY_COPY_PREFIX)) continue;
        const name = base.slice('profile-'.length);
        if (!name || names.includes(name) || emailSlugs.has(name)) continue;
        names.push(name);
    }
    for (const email of emails) {
        if (!names.includes(email)) names.push(email);
    }
    return names;
}

function copyTree(src, dest, topLevel, copyFile) {
    fs.mkdirSync(dest, { recursive: true });
    for (const entry of fs.readdirSync(src, { withFileTypes: true })) {
        if (topLevel && entry.isDirectory() && SKIPPED_FOLDERS.has(entry.name)) continue;
        const from = path.join(src, entry.name);
        const to = path.join(dest, entry.name);
        if (entry.isDirectory()) copyTree(from, to, false, copyFile);
        else if (entry.isFile()) copyFile(from, to);
    }
}

/**
 * Local State for the copy, listing ONLY the copied profile. The everyday
 * Local State lists every everyday account; carried over whole, a later
 * lookup of another account would match this copy and open a profile folder
 * that was never copied. `os_crypt` (the cookie key) and the rest stay.
 */
function singleProfileLocalState(text, directory) {
    const state = JSON.parse(text);
    const profile = state.profile && typeof state.profile === 'object' ? state.profile : {};
    const info = profile.info_cache && profile.info_cache[directory];
    profile.info_cache = info ? { [directory]: info } : {};
    profile.last_used = directory;
    delete profile.last_active_profiles;
    delete profile.profiles_order;
    state.profile = profile;
    return JSON.stringify(state);
}

function chromeIsRunningOn(userDataDir, platform) {
    // Windows locks the profile's databases, and the copy fails on them.
    // macOS and Linux do not, so Chrome's own lock link is checked instead.
    if (platform === 'win32') return false;
    try { fs.lstatSync(path.join(userDataDir, 'SingletonLock')); return true; } catch (e) { void e; return false; }
}

const CLOSE_CHROME = '  Close Chrome (every window), then run this again. The copy is made once.\n';

/**
 * Copy one Chrome profile -- Local State and that profile's folder, without
 * caches -- into a new capture user-data-dir. All or nothing: the copy is made
 * in a `.copying-` folder that lookups ignore, Local State is written last,
 * and the folder is renamed into place. Returns { copied: true } or { error }.
 */
function copyChromeProfile({ from, directory, to, copyFile = fs.copyFileSync, platform = process.platform }) {
    const fail = (why, hint = '') => ({
        error: `could not copy the Chrome profile "${directory}" from ${from}\n  into ${to}: ${why}\n${hint}`
    });
    if (chromeIsRunningOn(from, platform)) return fail('Chrome is running on it', CLOSE_CHROME);
    // Leftovers of a copy a killed run never finished.
    const parent = path.dirname(to);
    const stem = path.basename(to) + COPYING_MARK;
    try {
        for (const name of fs.readdirSync(parent)) {
            if (name.startsWith(stem)) fs.rmSync(path.join(parent, name), { recursive: true, force: true });
        }
    } catch (e) { void e; }
    const staging = path.join(parent, stem + process.pid);
    let step = 'copy';
    try {
        fs.mkdirSync(staging, { recursive: true });
        copyTree(path.join(from, directory), path.join(staging, directory), true, copyFile);
        const localState = singleProfileLocalState(fs.readFileSync(path.join(from, 'Local State'), 'utf8'), directory);
        fs.writeFileSync(path.join(staging, 'Local State'), localState);
        step = 'rename';
        fs.renameSync(staging, to);
        return { copied: true };
    } catch (e) {
        fs.rmSync(staging, { recursive: true, force: true });
        // Another run finished the same copy first: that copy is as good.
        if (step === 'rename' && fs.existsSync(path.join(to, 'Local State'))) return { copied: true };
        const busy = step === 'copy' && ['EBUSY', 'EPERM', 'EACCES'].includes(e.code);
        return fail(e.message, busy ? CLOSE_CHROME : '');
    }
}

module.exports = {
    MINIMAL_FOLDER,
    captureProfileRoot,
    everydayChromeDir,
    chromeAccounts,
    resolveProfileChoice,
    profileCompletions,
    copyChromeProfile
};

// `node capture-profiles.js complete [prefix]`: the -Profile completions, one
// per line, for Invoke-HarCapture's tab completion. Guarded, so requiring this
// file never prints.
if (require.main === module && process.argv[2] === 'complete') {
    const prefix = String(process.argv[3] || '').toLowerCase();
    for (const name of profileCompletions()) {
        if (name.toLowerCase().startsWith(prefix)) process.stdout.write(name + '\n');
    }
}
