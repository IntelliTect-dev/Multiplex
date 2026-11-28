#!/usr/bin/env node
/**
 * session-working-files.js -- which files at the top of a capture's session
 * directory are the capture's own working state, and so are not references
 * (issue #150).
 *
 * With the default output path the catalogue pass writes its references and
 * its catalogue INTO the session directory, beside the recorder's own files:
 *
 *   .har-captures/<host>/<stamp>/
 *     session.json  raw.har  scrubbed.har  [scrubbed.rejected.har ...]
 *     .har-substitutions.json  .substitutions.json  digest.json ...
 *     catalogue.json  README.md  <provider>/<provider>-<action>-<date>.har
 *
 * Both gates walk everything under `--dir`, so on that directory a correct
 * catalogue could never pass: verify-har-catalogue.js called raw.har and
 * scrubbed.har uncatalogued references, and verify-har-reference.js reported
 * the raw's live cookies and both substitution tables. Their remedy text was
 * already "it belongs in the gitignored capture tree" -- which is exactly where
 * those files were.
 *
 * SAY THE CONCEPT OUT LOUD: a file the gates may leave unjudged is one that is
 * the capture's OWN WORKING STATE and that GIT WILL NOT ADD. Both halves are recognised
 * positively. Neither is "whatever the catalogue does not name" -- that would
 * let any stray file through by leaving it out of the catalogue.
 *
 *   WORKING STATE. The directory holds the recorder's manifest (the same
 *   `session.json` test capture-store.js's walk decides "is this a recorder
 *   capture" by, consumed from there rather than restated), and the file sits
 *   at the TOP LEVEL under a name the recorder writes there: `raw.har`,
 *   `scrubbed.har`, a quarantined `scrubbed.rejected.har` (numbered
 *   `scrubbed.rejected.<n>.har` by the recorder, `scrubbed.rejected-<n>.har`
 *   by the batch scrub), or one of the two substitution tables. Exact names
 *   and the quarantine's own grammar, not a prefix: `scrubbed.rejected-notes.har`
 *   is somebody's file. Exact CASE as
 *   well -- the recorder writes these lower-case, so `RAW.HAR` is not its file
 *   and is gated. A regular file only: a symlink under a working name points
 *   somewhere this module has not looked. The same names one level down, under
 *   `<provider>/`, are somebody's copy inside the tree the catalogue ships.
 *
 *   A `session.json` that is not a readable JSON object recognises nothing,
 *   and the gate's NOTE says why -- a directory that looked like a session and
 *   was not treated as one must not read like a directory that never was.
 *
 *   GIT WILL NOT ADD IT. git reports the file as ignored, asked through
 *   subs-destination.js's probe -- the one that already decides whether a
 *   substitution table may be written somewhere, with its defences against an
 *   environment that forges the answer. `check-ignore` consults the index, so
 *   a raw that `git add -f` put there is NOT ignored and is gated. So is one no
 *   ignore rule covers, one outside any work tree, and one git would not answer
 *   for: on a gate path the failure direction is a REPORT, never a pass.
 *
 *   That is a statement about what the NEXT `git add` takes, not about history.
 *   A raw committed earlier stays in history whatever any gate says, and one
 *   `git rm --cached` took out of the index is still in HEAD until that removal
 *   is committed. A HEAD check would cover one commit of that history and none
 *   of the rest, so none is attempted; no gate here inspects history.
 *
 * `scrubbed.har` is the leak gate's to judge, not this one's: it is the whole
 * scrubbed session, not an extracted reference, and the reference rules
 * (truncation, body grammar) are written for a reference. The catalogue command
 * asks verify-scrub.js about it again before any AI catalogue pass starts. That
 * is the expectation, not a proof about every file of that name: a hand-run
 * scrub straight onto `scrubbed.har`, or a quarantine whose rename failed, can
 * leave an unverified one -- which, being ignored, `git add` still will not take.
 *
 * What is skipped is always said, by name, with the reason -- in the gate's own
 * output, on every run. A gate that silently scanned less would read exactly
 * like a gate that found nothing.
 *
 * Nothing here reads a capture: only directory entries, the manifest, and
 * git's answer about paths.
 */

'use strict';

const fs = require('fs');
const path = require('path');

// THE definition of "this directory is a recorder session", and the names the
// recorder writes into one -- consumed whole from the store walk, which every
// other caller asking that question already uses.
const captureStore = require(path.join(__dirname, '..', 'capture', 'capture-store.js'));
// THE answer to "can this path be committed", and the table filenames.
const subsDestination = require(path.join(__dirname, 'subs-destination.js'));

const escapeRegExp = (s) => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');

// A refused scrub is quarantined as `scrubbed.rejected.har`, and a second one
// beside it is numbered -- by TWO writers, in two spellings:
//
//   scrubbed.rejected.2.har   capture-har.js `freeName` (the recorder)
//   scrubbed.rejected-2.har   HarStoreBatch.psm1 `Get-HarFreeName` (the batch
//                             scrub, Invoke-SanitizeHar.ps1 over a folder)
//
// Both, and nothing looser: one separator and digits, then `.har`. A gate that
// knew one spelling would fail every capture the other writer quarantined
// twice, and the catalogue pass is told never to rename capture files.
const REJECTED_SCRUB = new RegExp(`^${escapeRegExp(captureStore.REJECTED_PREFIX)}(?:[.-][0-9]+)?\\.har$`);

const WORKING_NAMES = new Set([
    captureStore.RAW_HAR,
    captureStore.SCRUBBED_HAR,
    subsDestination.LEGACY_SUBS_FILENAME,
    subsDestination.PII_SUBS_FILENAME,
]);

/** Is `name` one the recorder writes at the top of its session directory? */
function isWorkingFileName(name) {
    return WORKING_NAMES.has(name) || REJECTED_SCRUB.test(name);
}

/**
 * Does `dir` hold a manifest this recorder wrote, readable as one?
 *
 * @returns {{ session: boolean, problem: string|null }} `problem` says why a
 *   `session.json` that IS there was not accepted; null when there is none.
 *
 * The store walk only asks that the manifest EXISTS, which is right for
 * listing captures. Here it widens what a safety gate leaves unscanned, so a
 * manifest that cannot be read as one recognises nothing -- and says so, since
 * "this looked like a session and was not treated as one" is the first thing a
 * reader of the failure needs.
 *
 * ANY JSON OBJECT IS ACCEPTED, `{}` included, on purpose. The manifest only
 * scopes where the skip may apply; what makes skipping a file SAFE is the
 * second condition, that git reports it as ignored. Requiring particular keys
 * would add no safety and would turn away sessions written by an older
 * recorder, and the store walk asks no more of the manifest than this does.
 */
function readSessionManifest(dir) {
    const entry = captureStore.describeCaptureDir(dir);
    if (!entry || !entry.recorderOutput) return { session: false, problem: null };
    const file = path.join(dir, captureStore.SESSION_FILE);
    let text;
    try {
        if (!fs.lstatSync(file).isFile()) return { session: false, problem: 'it is not a regular file' };
        text = fs.readFileSync(file, 'utf8');
    } catch (e) {
        return { session: false, problem: `it cannot be read (${e.code || 'error'})` };
    }
    let manifest;
    try {
        manifest = JSON.parse(text);
    } catch (_) {
        return { session: false, problem: 'it is not valid JSON' };
    }
    if (manifest === null || typeof manifest !== 'object' || Array.isArray(manifest)) {
        return { session: false, problem: 'it is not a JSON object' };
    }
    return { session: true, problem: null };
}

/** Does `dir` hold a manifest this recorder wrote, readable as one? */
function isSessionDirectory(dir) {
    return readSessionManifest(path.resolve(dir)).session;
}

// A working-file NAME that is not a regular file -- a symlink, a directory.
// Not one of git's answers: the recorder never writes one, and an ignore rule
// matches the link while the bytes it serves live wherever it points.
const NOT_A_REGULAR_FILE = 'not-a-regular-file';

/**
 * Classify the working files at the top of `dir`.
 *
 * @param {string} dir the directory a gate was given
 * @param {{ only?: (name: string) => boolean }} [opts] narrows which working
 *   names are asked about, to the ones the calling gate would judge
 * @returns {{ session: boolean, manifestProblem: string|null, skipped: string[],
 *             gated: { name: string, status: string }[] }}
 *   `manifestProblem` -- why a `session.json` that is there was not accepted;
 *   `skipped` -- names (top level, so bare) the gate must not judge;
 *   `gated`   -- working-file names the skip could not vouch for, judged as before.
 */
function classifySessionDir(dir, opts = {}) {
    const root = path.resolve(dir);
    const manifest = readSessionManifest(root);
    const result = { session: manifest.session, manifestProblem: manifest.problem, skipped: [], gated: [] };
    if (!manifest.session) return result;

    const only = typeof opts.only === 'function' ? opts.only : () => true;
    const candidates = fs.readdirSync(root, { withFileTypes: true })
        .filter((d) => isWorkingFileName(d.name) && only(d.name))
        .sort((a, b) => (a.name < b.name ? -1 : a.name > b.name ? 1 : 0));
    for (const dirent of candidates) {
        const name = dirent.name;
        if (!dirent.isFile()) {
            result.gated.push({ name, status: NOT_A_REGULAR_FILE });
            continue;
        }
        const status = subsDestination.classifyDestination(path.join(root, name));
        if (status === subsDestination.IGNORED) result.skipped.push(name);
        else result.gated.push({ name, status });
    }
    return result;
}

// Why a working-file name was gated rather than skipped, by status.
const WHY_GATED = {
    [subsDestination.NOT_IGNORED]:
        'git does not report it as ignored (it is tracked, or no ignore rule covers it), so it ' +
        'could be committed',
    [subsDestination.OUTSIDE_WORK_TREE]:
        'git cannot vouch for it: it is not inside a work tree, so nothing keeps it out of a ' +
        'repository created around it',
    [subsDestination.UNVERIFIABLE]: 'git did not answer whether it is ignored',
    [NOT_A_REGULAR_FILE]:
        'it is not a regular file (a symbolic link, or a directory) and so not the recorder\'s own',
};

/**
 * What a gate prints about the classification, one line per fact. Empty for a
 * directory with no `session.json`, which keeps today's output exactly.
 */
function noteLines(dir, working) {
    if (!working) return [];
    if (!working.session) {
        return working.manifestProblem
            ? [`NOTE -- ${dir} holds ${captureStore.SESSION_FILE}, but ${working.manifestProblem}, ` +
                'so it is not treated as a capture session directory and every file under it is gated.']
            : [];
    }
    const lines = [];
    if (working.skipped.length) {
        lines.push(
            `NOTE -- ${dir} is a capture session directory (it holds ${captureStore.SESSION_FILE}). ` +
            `Not scanned, at its top level only: ${working.skipped.join(', ')} -- the capture's own ` +
            'working files, which git reports as ignored, so `git add` will not take them. ' +
            // Why the scrub in particular is not this gate's to judge (#150
            // review), said as the expectation it is -- see the header.
            (working.skipped.includes(captureStore.SCRUBBED_HAR)
                ? `${captureStore.SCRUBBED_HAR} is the leak gate's to judge, not a reference: ` +
                  'the catalogue command asks verify-scrub.js about it again before any AI ' +
                  'catalogue pass. '
                : '') +
            'Everything else under it is gated.');
    }
    for (const { name, status } of working.gated) {
        lines.push(
            `NOTE -- ${name} is named like this capture session's own working file, but ` +
            `${WHY_GATED[status] || WHY_GATED[subsDestination.UNVERIFIABLE]}. It is gated like ` +
            'any other file here.');
    }
    return lines;
}

module.exports = { classifySessionDir, isWorkingFileName, isSessionDirectory, noteLines };
