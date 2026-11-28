#!/usr/bin/env node
/**
 * pipeline-check.js -- "the pipeline worked", as five mechanical checks over a
 * pinned set of raw captures (issue #21).
 *
 * Every verification of the post-capture pipeline used to be a person running
 * stages by hand against one or two captures and reading the output. That is
 * how a fix that passed eleven unit tests and left the real capture untouched
 * got as far as a pull request. This runs the real stages, as subprocesses,
 * over captures named by SHA-256, and answers five questions per capture:
 *
 *   1. gate        verify-scrub exits 0 (or 4: advisory findings only).
 *   2. survivors   no value this run's own substitution table says to replace
 *                  survives. sanitize-har.js enforces this itself and refuses
 *                  with exit 5; the runner reads that verdict rather than
 *                  re-deriving it, because the originals exist only inside the
 *                  scrub's process.
 *   3. payloads    every JSON body that parsed before the scrub still parses
 *                  after it (#25). The gate does not ask this, and it has
 *                  already passed captures whose bodies the scrub broke.
 *                  sanitize-har.js now asks it too, of the same pieces
 *                  (json-parity.js), and refuses with exit 6 (#165); the
 *                  runner reads that as this check failing.
 *   4. catalogue   the catalogue scaffold's rows account for every scrubbed
 *                  entry -- a row per group, and the groups' counts summing to
 *                  the entry count.
 *   5. urls        every URL that parsed before the scrub still parses after it
 *                  (#66): the request URL, the redirect URL and the URL-valued
 *                  headers. A fake person's name written over a hostname label
 *                  broke 160 URLs in one real capture while the gate passed;
 *                  every reader that parses URLs then fails on them.
 *
 * NEVER PRINTS A VALUE. Output and run records carry counts, kinds, entry
 * indexes and exit codes. The children's own stderr can name fingerprints and
 * sentinels, so it is written to a log inside the (gitignored) work directory
 * and never echoed.
 *
 * A RATCHET, NOT A SNAPSHOT. Each run is recorded, and compared with the last
 * record for the same manifest. A capture that passed before and fails now is
 * a regression and exits 4 -- the one outcome a fix loop must never accept.
 * Comparison is refused when the salt changed: every fake would differ, and a
 * 100% diff answers nothing.
 *
 * Usage:
 *   node pipeline-check.js --manifest <pinned.json> [--out <dir>]
 *                          [--profile <.har-profile.json>] [--only <label>]
 *                          [--heap-mb <n>] [--keep-work]
 *
 * The manifest:
 *   { "captures": [ { "label": "fb-login", "path": "<relative to the manifest>",
 *                     "sha256": "<hex>", "why": "<why it is pinned>" } ] }
 *
 * Exit codes:
 *   0 -- every capture passed (skips are reported, and are not passes)
 *   1 -- I/O, manifest or profile error
 *   2 -- usage error
 *   3 -- at least one capture failed a check; nothing regressed
 *   4 -- REGRESSION: a capture that passed in the previous run fails now
 */

'use strict';

const fs = require('fs');
const path = require('path');
const crypto = require('crypto');
const { spawnSync } = require('child_process');

const harDocument = require('./har-document.js');
const harProfile = require('./har-profile.js');
const jsonParity = require('./json-parity.js');

const HAR_DIR = __dirname;
const EXIT = { ok: 0, error: 1, usage: 2, failed: 3, regressed: 4 };
const SCRUB_SURVIVOR_EXIT = 5;
// sanitize-har.js refuses a run that broke a JSON body (#165): check 3's own
// question, asked by the scrub itself before it writes anything.
const SCRUB_PARITY_EXIT = 6;
const GATE_ADVISORY_EXIT = 4;
const RECORD_SCHEMA = 1;
// What the checks ASK. Bumped whenever a check starts asking something new: a
// capture that passed an older, weaker check and fails a stricter one has not
// regressed, and comparing the two runs would say it had. 3: request URLs (#66).
// 4: check 3 decodes base64 response bodies, and no longer counts a JSON
// field, parameter or body the scrub replaced WHOLE -- with one of the run's
// own fakes or the floor's sentinel -- as broken (#165).
const CHECKS_VERSION = 4;
// Bodies a check lists by location. Counts are always complete; the list is
// capped so one badly broken capture cannot bury the rest of the report.
const MAX_LOCATIONS = 20;

function usage(msg) {
    if (msg) console.error(`pipeline-check: ${msg}`);
    console.error('usage: node pipeline-check.js --manifest <pinned.json> [--out <dir>] ' +
        '[--profile <path>] [--only <label>] [--heap-mb <n>] [--keep-work]');
    process.exit(EXIT.usage);
}

function parseArgs(argv) {
    const out = {};
    for (let i = 0; i < argv.length; i++) {
        const a = argv[i];
        if (a === '--keep-work') { out['keep-work'] = true; continue; }
        if (a.startsWith('--')) { out[a.slice(2)] = argv[++i]; continue; }
        usage(`unexpected argument ${a}`);
    }
    return out;
}

/** Read and check the manifest. Paths resolve against the manifest's folder. */
function loadManifest(manifestPath) {
    const doc = JSON.parse(fs.readFileSync(manifestPath, 'utf8'));
    if (!doc || !Array.isArray(doc.captures) || doc.captures.length === 0) {
        throw new Error(`${manifestPath}: no "captures" array`);
    }
    const base = path.dirname(path.resolve(manifestPath));
    const labels = new Set();
    return doc.captures.map((c, i) => {
        for (const field of ['label', 'path', 'sha256']) {
            if (typeof c[field] !== 'string' || !c[field]) {
                throw new Error(`${manifestPath}: captures[${i}] has no "${field}"`);
            }
        }
        if (!/^[a-z0-9][a-z0-9._-]*$/i.test(c.label)) {
            throw new Error(`${manifestPath}: captures[${i}].label must be a plain name`);
        }
        if (labels.has(c.label)) throw new Error(`${manifestPath}: label "${c.label}" is repeated`);
        labels.add(c.label);
        return { label: c.label, file: path.resolve(base, c.path), sha256: c.sha256.toLowerCase() };
    });
}

function sha256File(file) {
    const hash = crypto.createHash('sha256');
    const fd = fs.openSync(file, 'r');
    const buf = Buffer.alloc(1 << 20);
    try {
        let n;
        while ((n = fs.readSync(fd, buf, 0, buf.length, null)) > 0) hash.update(buf.subarray(0, n));
    } finally {
        fs.closeSync(fd);
    }
    return hash.digest('hex');
}

/**
 * A non-reversible name for the salt. Two records with different salt ids
 * cannot be compared: every substituted value differs between them.
 */
function saltId(salt) {
    return crypto.createHash('sha256').update(`pipeline-check salt id\0${salt}`).digest('hex').slice(0, 16);
}

function pipelineCommit() {
    const git = (args) => spawnSync('git', args, { cwd: HAR_DIR, encoding: 'utf8', windowsHide: true });
    const head = git(['rev-parse', 'HEAD']);
    if (head.status !== 0) return { commit: null, dirty: null };
    const status = git(['status', '--porcelain', '--', path.join(HAR_DIR, '..')]);
    return { commit: head.stdout.trim(), dirty: status.stdout.trim().length > 0 };
}

/** Run one stage. Its stderr goes to the work log, never to the console. */
function runStage(name, script, args, ctx) {
    const started = Date.now();
    const r = spawnSync(process.execPath,
        [`--max-old-space-size=${ctx.heapMb}`, path.join(HAR_DIR, script), ...args],
        { encoding: 'utf8', windowsHide: true, maxBuffer: 64 * 1024 * 1024 });
    fs.appendFileSync(ctx.log,
        `== ${name}: exit ${r.status}${r.signal ? ` signal ${r.signal}` : ''}\n` +
        `${r.stdout || ''}${r.stderr || ''}${r.error ? `${r.error.message}\n` : ''}`, 'utf8');
    const outOfMemory = /heap out of memory|Allocation failed/i.test(r.stderr || '');
    return { status: r.status, signal: r.signal || (outOfMemory ? 'out of memory' : null),
        stdout: r.stdout || '', ms: Date.now() - started };
}

/**
 * A stage that never reached its own exit code -- killed for memory, or never
 * started -- says nothing about the pipeline. It is an ERROR, kept out of the
 * ratchet: counting it as a failure turns a machine running out of memory
 * into a "regression" the next run then has to explain away.
 */
// Every stage's own exit codes are small. 128 and above is the process being
// ended from outside -- on Windows an out-of-memory abort arrives as 134 with no
// signal at all.
const ABNORMAL_EXIT = 128;

function died(stage) {
    return stage.status === null || stage.status === undefined
        || stage.status >= ABNORMAL_EXIT || stage.signal === 'out of memory';
}

/**
 * The scrub's input and output in lockstep, one entry of each at a time, so a
 * check holds two entries whatever the size of the capture. `visit(before,
 * after, index)` sees each pair; the counts say how many entries each side had.
 *
 * Entries are paired by POSITION. The scrub neither drops, adds nor reorders
 * entries, and a changed count fails the check outright; a scrub that dropped
 * one entry and duplicated another would pair unrelated entries, and the
 * checks would not notice.
 */
function walkLockstep(beforePath, afterPath, result, visit) {
    const before = harDocument.iterateHarEntries(beforePath);
    const after = harDocument.iterateHarEntries(afterPath);
    result.entriesBefore = 0;
    result.entriesAfter = 0;
    for (let index = 0; ; index++) {
        const b = before.next();
        const a = after.next();
        if (!b.done) result.entriesBefore++;
        if (!a.done) result.entriesAfter++;
        if (b.done && a.done) break;
        // One side ran out: keep walking the other so both counts are true.
        if (b.done || a.done) continue;
        visit(b.value, a.value, index);
    }
    return result;
}

/**
 * The strings this capture's scrub wrote in place of values -- read back from
 * the two tables it wrote into the work directory, plus the profile's literal
 * sentinels -- so check 3 can tell a JSON field REPLACED WHOLE by a fake (the
 * redaction) from one the scrub broke, exactly as the live guard does.
 *
 * VALUES ONLY. The legacy table's keys are the plaintext originals; nothing
 * here reads one out, and nothing here is printed. A table that cannot be read
 * leaves the set smaller, so check 3 errs toward reporting, never toward a pass.
 */
function runReplacements(work, literalSentinels) {
    const out = new Set(literalSentinels || []);
    try {
        const legacy = JSON.parse(fs.readFileSync(path.join(work, 'subs.legacy.json'), 'utf8'));
        for (const v of Object.values(legacy)) {
            if (typeof v !== 'string') continue;
            out.add(v);
            if (/^Bearer\s+/i.test(v)) out.add(v.replace(/^Bearer\s+/i, ''));
        }
    } catch { /* see above */ }
    try {
        const pii = JSON.parse(fs.readFileSync(path.join(work, 'subs.pii.json'), 'utf8'));
        for (const sub of pii.substitutions || []) if (sub && sub.replacement !== undefined) out.add(String(sub.replacement));
    } catch { /* see above */ }
    return out;
}

/** Check 3's numbers from a scrub that refused over them (exit 6). Counts and places only. */
function scrubParity(stdout) {
    const counts = /^sanitize-har: parse-parity: (\d+) of (\d+) piece\(s\) broken in (\d+) entr/m.exec(stdout || '');
    const locations = [...String(stdout || '').matchAll(/^sanitize-har: parse-parity-at: entry (\d+) (.+)$/gm)]
        .slice(0, MAX_LOCATIONS).map((m) => ({ entry: Number(m[1]), where: m[2] }));
    if (!counts) return { broken: null, locations };
    return { parsedBefore: Number(counts[2]), broken: Number(counts[1]), entries: Number(counts[3]), locations };
}

/**
 * Check 3: every JSON piece that parsed before the scrub still parses.
 *
 * The pieces, and what counts as a break, are `json-parity.js`'s -- the same
 * module the live scrub holds itself to (#165), so this check and the scrub's
 * own post-condition cannot disagree about what a JSON body is.
 */
function comparePayloads(beforePath, afterPath, options) {
    const result = { entriesBefore: 0, entriesAfter: 0, parsedBefore: 0, broken: 0, locations: [] };
    return walkLockstep(beforePath, afterPath, result, (b, a, index) => {
        const snap = jsonParity.snapshot(b);
        if (!snap) return;
        result.parsedBefore += snap.pieces.size;
        for (const { where } of jsonParity.brokenPieces(snap, a, options)) {
            result.broken++;
            // A place, never a name -- the live refusal's spelling (#165 m5).
            if (result.locations.length < MAX_LOCATIONS) {
                result.locations.push({ entry: index, where: jsonParity.placeOf(where) });
            }
        }
    });
}

// Headers whose value is one absolute URL or origin. The names are this
// fixed vocabulary, so a location naming one can never carry captured text.
const URL_HEADERS = ['location', 'content-location', 'referer', 'origin', 'access-control-allow-origin'];

/**
 * Every place an entry writes a URL, keyed by a fixed location name: the
 * request URL, the redirect URL, and each URL-valued header (by position, so
 * two Referer headers stay two places). Values are returned to be parsed and
 * never leave this module.
 */
function urlsOf(entry) {
    const out = new Map();
    const req = (entry && entry.request) || {};
    const res = (entry && entry.response) || {};
    if (typeof req.url === 'string') out.set('request.url', req.url);
    if (typeof res.redirectURL === 'string' && res.redirectURL !== '') out.set('response.redirectURL', res.redirectURL);
    for (const [side, headers] of [['request', req.headers], ['response', res.headers]]) {
        if (!Array.isArray(headers)) continue;
        headers.forEach((h, i) => {
            const name = h && typeof h.name === 'string' ? h.name.toLowerCase() : '';
            if (URL_HEADERS.includes(name) && typeof h.value === 'string') out.set(`${side}.header ${name}#${i}`, h.value);
        });
    }
    return out;
}

function urlParses(url) {
    try { new URL(url); return true; } catch { return false; }
}

/**
 * Check 5: every URL that parsed before the scrub still parses (#66) -- the
 * request URL, the redirect URL, and the Location, Referer and other
 * URL-valued headers, which carry the same hosts and were reached by the same
 * pass.
 *
 * A location is an ENTRY INDEX and a fixed place name, nothing more. A URL is
 * captured data -- a query value, a path segment, the fake that broke it -- so
 * not even its host is printed.
 */
function compareUrls(beforePath, afterPath) {
    const result = { entriesBefore: 0, entriesAfter: 0, parsedBefore: 0, broken: 0, locations: [] };
    return walkLockstep(beforePath, afterPath, result, (b, a, index) => {
        const now = urlsOf(a);
        for (const [key, was] of urlsOf(b)) {
            if (!urlParses(was)) continue;
            result.parsedBefore++;
            const twin = now.get(key);
            if (twin !== undefined && urlParses(twin)) continue;
            result.broken++;
            if (result.locations.length < MAX_LOCATIONS) {
                result.locations.push({ entry: index, where: key.replace(/#\d+$/, '') });
            }
        }
    });
}

/** Check 4. The scaffold the capture pipeline would write, reconciled. */
function reconcileCatalogue(scrubbedPath) {
    // Loaded here, not at the top: capture-har.js is large and only this
    // check needs it.
    const captureHar = require('../capture/capture-har.js');
    // Each entry is read as it streams past and only what the digest GROUPS
    // on is kept -- URL, method, status, content type, timing. The bodies it
    // would read for shapes decide no row and no count, and holding them is
    // what would make the largest capture exhaust memory.
    const entries = [];
    for (const e of harDocument.iterateHarEntries(scrubbedPath)) {
        const req = (e && e.request) || {};
        const res = (e && e.response) || {};
        entries.push({
            startedDateTime: e && e.startedDateTime,
            time: e && e.time,
            request: { url: req.url, method: req.method },
            response: { status: res.status, content: { mimeType: res.content && res.content.mimeType } },
        });
    }
    const digest = captureHar.buildDigest({ log: { entries } }, { capturedUtc: '1970-01-01T00:00:00.000Z' });
    const rows = captureHar.buildCatalogueScaffold(digest, {});
    const rowEntries = rows.reduce((n, r) => n + (r.EntryCount || 0), 0);
    return { entries: entries.length, rows: rows.length, rowEntries };
}

/** The numbers sanitize-har reports on its stable stdout lines. Counts only. */
function scrubCounts(stdout) {
    const counts = {};
    const wrote = /\((\d+) legacy \+ (\d+) typed-PII substitutions;.*substitution sweep: (\d+) occurrence/.exec(stdout);
    if (wrote) {
        counts.legacySubstitutions = Number(wrote[1]);
        counts.typedPiiSubstitutions = Number(wrote[2]);
        counts.sweptOccurrences = Number(wrote[3]);
    }
    const blunted = /^sanitize-har: blunted: (.+)$/m.exec(stdout);
    if (blunted) {
        const numbers = blunted[1].match(/\d+/g);
        counts.bluntedValues = numbers ? Number(numbers[0]) : null;
    }
    return counts;
}

/** Gate findings by class and kind, from the report verify-scrub writes. */
function gateCounts(scrubbedPath) {
    const report = path.join(path.dirname(scrubbedPath), 'scrub-findings.json');
    if (!fs.existsSync(report)) return { gating: 0, advisory: 0, reported: 0, byKind: {} };
    const doc = JSON.parse(fs.readFileSync(report, 'utf8'));
    const byKind = {};
    for (const f of doc.findings || []) {
        const key = `${f.class || 'unknown'}:${f.kind || 'unknown'}`;
        byKind[key] = (byKind[key] || 0) + 1;
    }
    return Object.assign({}, doc.counts || {}, { byKind });
}

/** Everything about one capture. Never throws: a failure is a result. */
function checkCapture(capture, ctx) {
    const result = { label: capture.label, sha256: capture.sha256, status: 'fail', checks: {}, counts: {} };
    const work = path.join(ctx.runDir, capture.label);
    fs.mkdirSync(work, { recursive: true });
    const stageCtx = Object.assign({}, ctx, { log: path.join(work, 'stages.log') });
    const fail = (reason) => { result.reason = reason; return result; };
    const infra = (name, stage) => {
        result.status = 'error';
        result.reason = `the ${name} stage did not finish (${stage.signal || 'no exit code'}) -- not a pipeline verdict`;
        return result;
    };

    if (!fs.existsSync(capture.file)) return fail('the pinned capture is missing');
    result.bytes = fs.statSync(capture.file).size;
    if (sha256File(capture.file) !== capture.sha256) {
        return fail('the file at the pinned path no longer has the pinned SHA-256');
    }

    const trimmed = path.join(work, 'trimmed.har');
    const trim = runStage('trim', 'trim-har-capture.js', ['--in', capture.file, '--out', trimmed], stageCtx);
    if (died(trim)) return infra('trim', trim);
    result.checks.trim = trim.status === 0 ? 'pass' : `exit ${trim.status}`;
    if (trim.status !== 0) return fail('the trim failed');
    result.counts.trimmedBytes = fs.statSync(trimmed).size;

    const scrubbed = path.join(work, 'scrubbed.har');
    const scrub = runStage('scrub', 'sanitize-har.js', [
        '--in', trimmed, '--out', scrubbed,
        '--subs', path.join(work, 'subs.legacy.json'),
        '--pii-subs', path.join(work, 'subs.pii.json'),
        '--profile', ctx.profilePath,
        '--fixed-time', '1970-01-01T00:00:00.000Z',
    ], stageCtx);
    if (died(scrub)) return infra('scrub', scrub);
    result.checks.survivors = scrub.status === SCRUB_SURVIVOR_EXIT ? 'fail'
        : scrub.status === 0 || scrub.status === SCRUB_PARITY_EXIT ? 'pass' : 'not reached';
    if (scrub.status === SCRUB_PARITY_EXIT) {
        // Check 3, answered by the scrub: it would have broken a JSON body,
        // so it wrote nothing for checks 1, 4 and 5 to read. Its own counts
        // and places are on its stable stdout lines.
        result.checks.payloads = 'fail';
        result.counts.payloads = scrubParity(scrub.stdout);
        return fail('the scrub refused: it would have broken a JSON body that parsed before it');
    }
    if (scrub.status !== 0) {
        return fail(scrub.status === SCRUB_SURVIVOR_EXIT
            ? 'values the scrub itself said to replace survived it'
            : `the scrub failed (exit ${scrub.status})`);
    }
    Object.assign(result.counts, scrubCounts(scrub.stdout));

    const gate = runStage('gate', 'verify-scrub.js', ['--in', scrubbed, '--profile', ctx.profilePath], stageCtx);
    if (died(gate)) return infra('gate', gate);
    result.checks.gate = gate.status === 0 ? 'pass'
        : gate.status === GATE_ADVISORY_EXIT ? 'advisory' : `exit ${gate.status}`;
    result.counts.gate = gateCounts(scrubbed);

    try {
        const fakes = runReplacements(work, ctx.literalSentinels);
        const payloads = comparePayloads(trimmed, scrubbed, { isReplacement: (t) => fakes.has(t) });
        result.checks.payloads = payloads.broken === 0 && payloads.entriesBefore === payloads.entriesAfter
            ? 'pass' : 'fail';
        result.counts.payloads = payloads;
    } catch (e) {
        result.checks.payloads = 'error';
        result.counts.payloads = { error: e.code || e.name };
    }

    try {
        const urls = compareUrls(trimmed, scrubbed);
        result.checks.urls = urls.broken === 0 && urls.entriesBefore === urls.entriesAfter ? 'pass' : 'fail';
        result.counts.urls = urls;
    } catch (e) {
        result.checks.urls = 'error';
        result.counts.urls = { error: e.code || e.name };
    }

    try {
        const cat = reconcileCatalogue(scrubbed);
        result.checks.catalogue = cat.rowEntries === cat.entries && (cat.entries === 0 || cat.rows > 0)
            ? 'pass' : 'fail';
        result.counts.catalogue = cat;
    } catch (e) {
        result.checks.catalogue = 'error';
        result.counts.catalogue = { error: e.code || e.name };
    }

    const failed = Object.entries(result.checks)
        .filter(([, v]) => v !== 'pass' && v !== 'advisory').map(([k]) => k);
    if (failed.length) return fail(`failed: ${failed.join(', ')}`);
    result.status = 'pass';
    return result;
}

/** The newest earlier record for the same manifest, or null. */
function previousRecord(outDir, manifestId, excludeFile) {
    if (!fs.existsSync(outDir)) return null;
    const files = fs.readdirSync(outDir).filter((f) => /^run-.*\.json$/.test(f)).sort().reverse();
    for (const f of files) {
        const full = path.join(outDir, f);
        if (full === excludeFile) continue;
        try {
            const doc = JSON.parse(fs.readFileSync(full, 'utf8'));
            if (doc.schema === RECORD_SCHEMA && doc.manifestId === manifestId) return Object.assign(doc, { file: full });
        } catch { /* not a record */ }
    }
    return null;
}

/**
 * The ratchet. A capture that passed and now fails is a regression; so is one
 * whose broken-payload or gating count went up, even while it was already
 * failing -- a fix loop that trades one defect for two has not converged.
 */
function compare(previous, current) {
    if (!previous) return { comparable: false, reason: 'no earlier run for this manifest', regressions: [] };
    if (previous.saltId !== current.saltId) {
        return { comparable: false, reason: 'the salt changed since the earlier run', regressions: [] };
    }
    if (previous.checksVersion !== current.checksVersion) {
        return { comparable: false, reason: 'the checks changed since the earlier run', regressions: [] };
    }
    const regressions = [];
    const before = new Map(previous.captures.map((c) => [c.label, c]));
    for (const now of current.captures) {
        const was = before.get(now.label);
        if (!was || was.sha256 !== now.sha256) continue;
        if (was.status === 'pass' && now.status === 'fail') {
            regressions.push({ label: now.label, what: 'passed before, fails now' });
            continue;
        }
        // Per check, too: a capture already failing on one check must still
        // be caught failing on ANOTHER. The survivor guard going red inside a
        // capture that was already red for its catalogue is exactly the leak
        // this runner exists to see. A run that did not finish says nothing.
        if (now.status !== 'error' && now.status !== 'skipped' && was.status !== 'error' && was.status !== 'skipped') {
            const ok = (v) => v === 'pass' || v === 'advisory';
            for (const [name, before] of Object.entries(was.checks || {})) {
                const after = (now.checks || {})[name];
                if (ok(before) && !ok(after)) {
                    regressions.push({ label: now.label, what: `check ${name}: ${before} -> ${after || 'not reached'}` });
                }
            }
        }
        const worse = (get, what) => {
            const a = get(was); const b = get(now);
            if (Number.isFinite(a) && Number.isFinite(b) && b > a) regressions.push({ label: now.label, what: `${what} ${a} -> ${b}` });
        };
        worse((c) => c.counts && c.counts.payloads && c.counts.payloads.broken, 'broken payloads');
        worse((c) => c.counts && c.counts.urls && c.counts.urls.broken, 'broken URLs');
        worse((c) => c.counts && c.counts.gate && c.counts.gate.gating, 'gating findings');
    }
    return { comparable: true, against: path.basename(previous.file), regressions };
}

function summaryLines(record, comparison) {
    const lines = [];
    const cols = ['trim', 'survivors', 'gate', 'payloads', 'catalogue', 'urls'];
    lines.push(['capture'.padEnd(28), 'status'.padEnd(8), ...cols.map((c) => c.padEnd(10))].join(' '));
    for (const c of record.captures) {
        lines.push([c.label.padEnd(28), c.status.padEnd(8),
            ...cols.map((k) => String(c.checks[k] || '-').padEnd(10))].join(' ').trimEnd());
        if (c.reason) lines.push(`    ${c.reason}`);
        const p = c.counts.payloads;
        if (p && p.broken) {
            lines.push(`    ${p.broken} of ${p.parsedBefore} JSON bodies no longer parse, e.g. ` +
                p.locations.slice(0, 5).map((l) => `entry ${l.entry} ${l.where}`).join(', '));
        }
        const u = c.counts.urls;
        if (u && u.broken) {
            lines.push(`    ${u.broken} of ${u.parsedBefore} URLs no longer parse, e.g. ` +
                u.locations.slice(0, 5).map((l) => `entry ${l.entry} ${l.where}`).join(', '));
        }
        const g = c.counts.gate;
        if (g && (g.gating || g.advisory)) {
            lines.push(`    gate: ${g.gating || 0} gating, ${g.advisory || 0} advisory -- ` +
                Object.entries(g.byKind).map(([k, n]) => `${k} x${n}`).join(', '));
        }
    }
    const tally = (s) => record.captures.filter((c) => c.status === s).length;
    lines.push(`pipeline-check: ${tally('pass')} passed, ${tally('fail')} failed, ${tally('skipped')} skipped, ` +
        `${tally('error')} did not finish ` +
        `(pipeline ${record.pipeline.commit ? record.pipeline.commit.slice(0, 7) : 'unknown'}` +
        `${record.pipeline.dirty ? '+dirty' : ''}, salt id ${record.saltId})`);
    if (!comparison.comparable) lines.push(`pipeline-check: not compared -- ${comparison.reason}`);
    else if (!comparison.regressions.length) lines.push(`pipeline-check: no regressions against ${comparison.against}`);
    else {
        lines.push(`pipeline-check: REGRESSION against ${comparison.against}:`);
        for (const r of comparison.regressions) lines.push(`    ${r.label}: ${r.what}`);
    }
    return lines;
}

function main() {
    const args = parseArgs(process.argv.slice(2));
    if (!args.manifest) usage('--manifest is required');
    const heapMb = args['heap-mb'] ? Number(args['heap-mb']) : 4096;
    if (!Number.isInteger(heapMb) || heapMb < 64) usage('--heap-mb must be a whole number of megabytes, at least 64');

    let captures; let profile; let profilePath;
    try {
        captures = loadManifest(args.manifest);
        if (args.only) {
            captures = captures.filter((c) => c.label === args.only);
            if (!captures.length) throw new Error(`no capture labelled "${args.only}" in the manifest`);
        }
        // An absent profile is a hard failure: without the salt nothing is
        // deterministic, and a run nobody can compare is not a measurement.
        profilePath = args.profile ? path.resolve(args.profile)
            : harProfile.findProfilePath(path.dirname(path.resolve(args.manifest)));
        if (!profilePath) throw new Error('no .har-profile.json above the manifest; pass --profile');
        profile = harProfile.loadProfile({ profilePath });
    } catch (e) {
        console.error(`pipeline-check: ${e.message}`);
        return EXIT.error;
    }

    const outDir = path.resolve(args.out || path.join(path.dirname(path.resolve(args.manifest)), 'runs'));
    // An earlier run's work directories hold scrubbed copies and substitution
    // tables -- a reverse lookup of live credentials -- kept only so a failure
    // could be looked into. They are not kept past the next run.
    if (fs.existsSync(outDir)) {
        for (const d of fs.readdirSync(outDir).filter((x) => x.startsWith('work-'))) {
            fs.rmSync(path.join(outDir, d), { recursive: true, force: true });
        }
    }
    const runId = new Date().toISOString().replace(/[:.]/g, '-');
    const runDir = path.join(outDir, `work-${runId}`);
    fs.mkdirSync(runDir, { recursive: true });
    const manifestId = crypto.createHash('sha256')
        .update(captures.map((c) => `${c.label}\0${c.sha256}`).join('\n')).digest('hex').slice(0, 16);

    const record = {
        schema: RECORD_SCHEMA,
        checksVersion: CHECKS_VERSION,
        runId,
        manifestId,
        saltId: saltId(profile.salt),
        pipeline: pipelineCommit(),
        node: process.version,
        captures: [],
    };
    const ctx = { runDir, heapMb, profilePath, literalSentinels: profile.literals.map((l) => l.sentinel) };
    for (const capture of captures) {
        console.log(`pipeline-check: ${capture.label} ...`);
        const started = Date.now();
        const result = checkCapture(capture, ctx);
        result.ms = Date.now() - started;
        record.captures.push(result);
        // A passing capture's work directory holds a scrubbed copy and two
        // substitution tables -- a reverse lookup of live credentials. Nothing
        // needs them once the capture passed.
        if (result.status === 'pass' && !args['keep-work']) {
            fs.rmSync(path.join(runDir, capture.label), { recursive: true, force: true });
        }
    }
    if (!args['keep-work'] && fs.readdirSync(runDir).length === 0) fs.rmdirSync(runDir);

    const recordPath = path.join(outDir, `run-${runId}.json`);
    const comparison = compare(previousRecord(outDir, manifestId, recordPath), record);
    record.comparison = comparison;
    fs.writeFileSync(recordPath, `${JSON.stringify(record, null, 2)}\n`, 'utf8');
    for (const line of summaryLines(record, comparison)) console.log(line);
    console.log(`pipeline-check: record written to ${recordPath}`);

    if (comparison.regressions.length) return EXIT.regressed;
    return record.captures.some((c) => c.status === 'fail' || c.status === 'error') ? EXIT.failed : EXIT.ok;
}

if (require.main === module) process.exit(main());

module.exports = { loadManifest, comparePayloads, compareUrls, reconcileCatalogue, compare, saltId, scrubCounts, EXIT };
