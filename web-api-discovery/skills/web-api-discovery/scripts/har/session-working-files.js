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
 * the capture's OWN WORKING STATE and CANNOT SHIP. Both halves are recognised
 * positively. Neither is "whatever the catalogue does not name" -- that would
 * let any stray file through by leaving it out of the catalogue.
 *
 *   WORKING STATE. The directory holds the recorder's manifest (the same
 *   `session.json` test capture-store.js's walk decides "is this a recorder
 *   capture" by, consumed from there rather than restated), and the file sits
 *   at the TOP LEVEL under a name the recorder writes there: `raw.har`,
 *   `scrubbed.har`, a quarantined `scrubbed.rejected[.<n>].har`, or one of the
 *   two substitution tables. Exact names and the quarantine's own grammar, not
 *   a prefix: `scrubbed.rejected-notes.har` is somebody's file. Exact CASE as
 *   well -- the recorder writes these lower-case, so `RAW.HAR` is not its file
 *   and is gated. A regular file only: a symlink under a working name points
 *   somewhere this module has not looked. The same names one level down, under
 *   `<provider>/`, are somebody's copy inside the tree the catalogue ships.
 *
 *   CANNOT SHIP. git reports the file as ignored, asked through
 *   subs-destination.js's probe -- the one that already decides whether a
 *   substitution table may be written somewhere, with its defences against an
 *   environment that forges the answer. `check-ignore` consults the index, so
 *   a raw that `git add -f` put there is NOT ignored and is gated. So is one no
 *   ignore rule covers, one outside any work tree, and one git would not answer
 *   for: on a gate path the failure direction is a REPORT, never a pass.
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

// The quarantine names a refused scrub `scrubbed.rejected.har`, then
// `scrubbed.rejected.2.har`, `.3`, ... (capture-har.js `freeName`). That
// grammar and nothing looser.
const REJECTED_SCRUB = new RegExp(`^${escapeRegExp(captureStore.REJECTED_PREFIX)}(?:\\.[0-9]+)?\\.har$`);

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

/** Does `dir` hold a manifest this recorder wrote, readable as one? */
function isSessionDirectory(dir) {
    const entry = captureStore.describeCaptureDir(dir);
    if (!entry || !entry.recorderOutput) return false;
    // The store walk only asks that the manifest EXISTS, which is right for
    // listing captures. Here it widens what a safety gate leaves unscanned, so
    // a manifest that cannot be read as one recognises nothing.
    try {
        const manifest = JSON.parse(fs.readFileSync(path.join(dir, captureStore.SESSION_FILE), 'utf8'));
        return manifest !== null && typeof manifest === 'object' && !Array.isArray(manifest);
    } catch (_) {
        return false;
    }
}

/**
 * Classify the working files at the top of `dir`.
 *
 * @param {string} dir the directory a gate was given
 * @param {{ only?: (name: string) => boolean }} [opts] narrows which working
 *   names are asked about, to the ones the calling gate would judge
 * @returns {{ session: boolean, skipped: string[], gated: { name: string, status: string }[] }}
 *   `skipped` -- names (top level, so bare) the gate must not judge;
 *   `gated`   -- working files git could not vouch for, judged as before.
 */
function classifySessionDir(dir, opts = {}) {
    const root = path.resolve(dir);
    const result = { session: false, skipped: [], gated: [] };
    if (!isSessionDirectory(root)) return result;
    result.session = true;

    const only = typeof opts.only === 'function' ? opts.only : () => true;
    const names = fs.readdirSync(root, { withFileTypes: true })
        .filter((d) => d.isFile() && isWorkingFileName(d.name) && only(d.name))
        .map((d) => d.name)
        .sort();
    for (const name of names) {
        const status = subsDestination.classifyDestination(path.join(root, name));
        if (status === subsDestination.IGNORED) result.skipped.push(name);
        else result.gated.push({ name, status });
    }
    return result;
}

const NOT_VOUCHED = {
    [subsDestination.NOT_IGNORED]:
        'does not report it as ignored (it is tracked, or no ignore rule covers it)',
    [subsDestination.OUTSIDE_WORK_TREE]:
        'cannot vouch for it: it is not inside a work tree, so nothing keeps it out of a ' +
        'repository created around it',
    [subsDestination.UNVERIFIABLE]: 'did not answer whether it is ignored',
};

/**
 * What a gate prints about the classification, one line per fact. Empty for a
 * directory that is not a session directory, which keeps today's output.
 */
function noteLines(dir, working) {
    if (!working || !working.session) return [];
    const lines = [];
    if (working.skipped.length) {
        lines.push(
            `NOTE -- ${dir} is a capture session directory (it holds ${captureStore.SESSION_FILE}). ` +
            `Not scanned, at its top level only: ${working.skipped.join(', ')} -- the capture's own ` +
            'working files, which git reports as ignored, so they are never committed. ' +
            'Everything else under it is gated.');
    }
    for (const { name, status } of working.gated) {
        lines.push(
            `NOTE -- ${name} is this capture session's own working file, but git ` +
            `${NOT_VOUCHED[status] || NOT_VOUCHED[subsDestination.UNVERIFIABLE]}, so it could be ` +
            'committed and is gated like any other file here.');
    }
    return lines;
}

module.exports = { classifySessionDir, isWorkingFileName, isSessionDirectory, noteLines };
