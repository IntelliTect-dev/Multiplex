#!/usr/bin/env node
// Behavior tests for both catalogue gates run over a capture's SESSION
// DIRECTORY (issue #150).
//
// With the default output path, the catalogue pass writes its references and
// its catalogue into the session directory itself:
//
//   .har-captures/<host>/<stamp>/
//     session.json  raw.har  raw.ndjson  scrubbed.har  digest.json
//     .har-substitutions.json  .substitutions.json
//     catalogue.json  README.md  <provider>/<provider>-<action>-<date>.har
//
// Both gates walked everything under `--dir`, so a correct catalogue could
// never pass: verify-har-catalogue.js called raw.har and scrubbed.har
// uncatalogued references, and verify-har-reference.js reported the raw's live
// cookies and the two tables. catalogue-prompt.md step 6 says a non-zero exit
// from either gate means the catalogue is not done -- so it was never done.
//
// THE CONCEPT, said out loud: a file the gates must not judge is one that is
// the capture's OWN WORKING STATE and that GIT WILL NOT ADD. Each half is
// recognised positively, never as "whatever the catalogue does not name":
//
//   * working state   -- the directory holds the recorder's `session.json`, and
//     the file sits at its TOP LEVEL under a name the recorder writes there;
//   * git will not add -- git reports the file as ignored. A tracked raw.har,
//     or one no ignore rule covers, is one `git add` from a remote, and is
//     gated exactly as it was before.
//
// Everything else is still gated: a stray reference at the top level, a leak
// in `<provider>/`, a working-file NAME inside `<provider>/`, and every file of
// a directory that is not a session directory.
//
// Synthetic fixtures only. The "live" cookie below is a made-up hex string.
//
// Zero-dep, runs with `node har-session-dir-gates.test.js`.

'use strict';

const assert = require('assert');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { spawnSync, execFileSync } = require('child_process');

const cat = require(path.join(__dirname, 'har-catalogue.js'));
const { initProtectedRepo } = require(path.join(__dirname, 'har-test-repo.test-support.js'));

const verifyReference = path.join(__dirname, 'verify-har-reference.js');
const verifyCatalogue = path.join(__dirname, 'verify-har-catalogue.js');
const render = path.join(__dirname, 'render-har-catalogue.js');

// realpath: os.tmpdir() can be an 8.3 short path on Windows, which git
// resolves differently than node does.
const tmp = fs.realpathSync(fs.mkdtempSync(path.join(os.tmpdir(), 'har-session-gates-')));
// On EVERY exit, a failed assertion included: a run that fails is exactly the
// run whose fixtures would otherwise be left behind in the temp directory.
process.on('exit', () => fs.rmSync(tmp, { recursive: true, force: true }));

let passed = 0;
function test(name, fn) {
    try {
        fn();
    } catch (e) {
        console.error(`FAIL: ${name}`);
        throw e;
    }
    passed++;
}

// spawnSync, not execFileSync: both streams are read on success AND failure,
// because what the gate says it did NOT scan is part of the contract.
function run(script, dir, opts = {}) {
    const r = spawnSync(process.execPath, [script, '--dir', dir],
        { encoding: 'utf8', cwd: opts.cwd, env: opts.env });
    return { code: r.status, out: `${r.stdout || ''}\n${r.stderr || ''}` };
}

// A made-up session cookie under a name the key-name gate knows, long enough
// to be a plausible secret rather than a counter.
const LIVE_COOKIE = { name: 'sessionid', value: 'Zq8xW3mK9pL2vN7rT5yU1oI4eA6sD0fG' };
const PROVIDER = 'example';
const REF = `${PROVIDER}/${PROVIDER}-create-post-2026-11-28.har`;
const FORM_BODY = 'message=hello+world&audience=SELF';

function entry({ cookie } = {}) {
    const headers = [{ name: 'Content-Type', value: 'application/x-www-form-urlencoded' }];
    const cookies = [];
    if (cookie) {
        headers.push({ name: 'Cookie', value: `${cookie.name}=${cookie.value}` });
        cookies.push(cookie);
    }
    return {
        startedDateTime: '2026-11-28T12:00:00.000Z', time: 1,
        request: {
            method: 'POST', url: 'https://api.example.invalid/v1/posts',
            httpVersion: 'HTTP/1.1', headers, queryString: [], cookies,
            headersSize: -1, bodySize: Buffer.byteLength(FORM_BODY),
            postData: { mimeType: 'application/x-www-form-urlencoded', text: FORM_BODY },
        },
        response: {
            status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: [], cookies: [],
            redirectURL: '', headersSize: -1, bodySize: 2,
            content: { size: 2, mimeType: 'application/json', text: '{}' },
        },
        cache: {}, timings: { send: 0, wait: 1, receive: 0 },
    };
}

function har(entries) {
    return JSON.stringify({
        log: { version: '1.2', creator: { name: 'test', version: '1' }, entries },
    }, null, 2);
}

const LEAKY_HAR = har([entry({ cookie: LIVE_COOKIE })]);
const CLEAN_HAR = har([entry()]);

/** A bare repository: no .gitignore, so nothing in it is ignored. */
function initUnprotectedRepo(dir) {
    fs.mkdirSync(dir, { recursive: true });
    execFileSync('git', ['init', '--quiet'], { cwd: dir, stdio: 'ignore' });
    return dir;
}

/**
 * A session directory both gates PASS on, so every failing test differs from
 * the passing one by exactly the thing it is testing.
 *
 * `state` knobs:
 *   session      -- write session.json (false: an ordinary directory)
 *   manifest     -- session.json's content instead of the recorder's: a string
 *                   is written as-is, 'directory' makes session.json a directory
 *   repo         -- 'protected' (ignores `.har-captures/`), 'unprotected' (a
 *                   bare repository) or 'none' (no repository at all)
 *   files        -- extra files, path relative to the session dir -> content
 *   rows         -- extra catalogue rows
 *   noReference  -- extract nothing: the one row stays Observed, naming no file
 *   afterWrite   -- hook run once the tree exists, before the README renders
 */
function makeSession(name, mutate) {
    const state = {
        session: true,
        manifest: null,
        repo: 'protected',
        reference: CLEAN_HAR,
        files: {},
        rows: [],
        noReference: false,
        afterWrite: null,
    };
    if (mutate) mutate(state);

    const repo = path.join(tmp, name);
    if (state.repo === 'protected') initProtectedRepo(repo);
    else if (state.repo === 'unprotected') initUnprotectedRepo(repo);
    else fs.mkdirSync(repo, { recursive: true });
    const dir = path.join(repo, '.har-captures', 'app.example.invalid', '2026-11-28-120000');
    fs.mkdirSync(path.join(dir, PROVIDER), { recursive: true });

    const write = (rel, content) => {
        fs.mkdirSync(path.dirname(path.join(dir, rel)), { recursive: true });
        fs.writeFileSync(path.join(dir, rel), content);
    };

    if (state.session && state.manifest === 'directory') {
        fs.mkdirSync(path.join(dir, 'session.json'));
    } else if (state.session && typeof state.manifest === 'string') {
        write('session.json', state.manifest);
    } else if (state.session) {
        write('session.json', JSON.stringify({
            uri: 'https://app.example.invalid/',
            describe: 'create a post',
            sessionDir: dir,
            harPath: path.join(dir, 'raw.har'),
            recordLog: path.join(dir, 'raw.ndjson'),
            outputPath: dir,
            startedUtc: '2026-11-28T12:00:00.000Z',
            endedUtc: '2026-11-28T12:05:00.000Z',
        }, null, 2));
    }
    // The capture's own working files, as the recorder leaves them.
    write('raw.har', LEAKY_HAR);
    write('raw.ndjson', '');
    write('scrubbed.har', CLEAN_HAR);
    // A scrub the leak gate refused once, kept for triage beside a later one
    // that passed.
    write('scrubbed.rejected.har', LEAKY_HAR);
    write('digest.json', '{"groups":[]}');
    write('.har-substitutions.json', JSON.stringify({ 'synthetic-original': 'synthetic-fake' }));
    write('.substitutions.json', JSON.stringify({ 'synthetic-original': 'synthetic-fake' }));
    // What the catalogue pass produced.
    if (!state.noReference) write(REF, state.reference);
    for (const [rel, content] of Object.entries(state.files)) write(rel, content);
    if (state.afterWrite) state.afterWrite({ repo, dir });

    // Nothing extracted: the row an AI pass leaves at Observed -- an endpoint
    // seen, nobody drove it, so no worked example and no file to measure.
    const row = state.noReference ? {
        Action: 'post-v1-posts',
        Description: 'Appears to create a post; driving the composer would exercise it',
        Provider: PROVIDER,
        Status: 'Observed',
        HarFile: null,
        CapturedUtc: '2026-11-28T12:00:00.000Z',
        Related: [],
        Methods: ['POST'],
        Endpoints: ['api.example.invalid/v1/posts'],
        EntryCount: 1,
        RequestBodies: null,
        RequestBytes: null,
        ResponseBytes: null,
    } : Object.assign({
        Action: 'create-post',
        Description: 'Published one post',
        Provider: PROVIDER,
        Status: 'Exercised',
        HarFile: REF,
        CapturedUtc: '2026-11-28T12:00:00.000Z',
        Related: [150],
    }, Object.fromEntries(cat.MEASURED_FIELDS.map((f) =>
        [f, cat.measureReference(path.join(dir, REF))[f]])));
    fs.writeFileSync(path.join(dir, 'catalogue.json'),
        JSON.stringify([row, ...state.rows], null, 2) + '\n');
    const rendered = spawnSync(process.execPath, [render, '--dir', dir], { encoding: 'utf8' });
    assert.strictEqual(rendered.status, 0, `fixture README did not render:\n${rendered.stderr}`);
    return { repo, dir };
}

// The capture's own working files the gates would otherwise judge.
const WORKING_HARS = ['raw.har', 'scrubbed.har', 'scrubbed.rejected.har'];
const WORKING_TABLES = ['.har-substitutions.json', '.substitutions.json'];

// ---------------------------------------------------------------------------
// The baseline: a correct catalogue in a session directory passes BOTH gates,
// and each gate says what it did not scan.
// ---------------------------------------------------------------------------

test('verify-har-reference passes on a session directory and names every working file it skipped', () => {
    const { dir } = makeSession('baseline-reference');
    const r = run(verifyReference, dir);
    assert.strictEqual(r.code, 0,
        `the safety gate failed on the capture's own working files:\n${r.out}`);
    // The exclusion is REPORTED, never silent: a reader of the gate's output
    // must see what was not scanned and why.
    assert.match(r.out, /session\.json/, 'the output must say why: the directory holds session.json');
    for (const name of [...WORKING_HARS, ...WORKING_TABLES]) {
        assert.ok(r.out.includes(name), `the output must name the skipped ${name}:\n${r.out}`);
    }
    assert.match(r.out, /ignored/i, 'the output must say the skipped files are gitignored');
    assert.match(r.out, /1 reference\(s\)/, `exactly the one extracted reference is gated:\n${r.out}`);
});

test('verify-har-catalogue passes on a session directory and names every working file it skipped', () => {
    const { dir } = makeSession('baseline-catalogue');
    const r = run(verifyCatalogue, dir);
    assert.strictEqual(r.code, 0,
        `the catalogue gate called the capture's own working files uncatalogued:\n${r.out}`);
    assert.match(r.out, /session\.json/, 'the output must say why: the directory holds session.json');
    for (const name of WORKING_HARS) {
        assert.ok(r.out.includes(name), `the output must name the skipped ${name}:\n${r.out}`);
    }
    assert.match(r.out, /1 reference\(s\)/, `exactly the one extracted reference is counted:\n${r.out}`);
});

// ---------------------------------------------------------------------------
// Everything that is not a working file is still gated.
// ---------------------------------------------------------------------------

test('an uncatalogued stray reference at the top of a session directory still fails the catalogue gate', () => {
    const { dir } = makeSession('stray-top', (s) => { s.files['notes.har'] = CLEAN_HAR; });
    const r = run(verifyCatalogue, dir);
    assert.notStrictEqual(r.code, 0, 'a stray reference passed because it sat in a session directory');
    assert.match(r.out, /notes\.har: is committed but no catalogue entry names it/);
});

test('an uncatalogued reference under <provider>/ still fails the catalogue gate', () => {
    const { dir } = makeSession('stray-provider', (s) => {
        s.files[`${PROVIDER}/${PROVIDER}-second-2026-11-28.har`] = CLEAN_HAR;
    });
    const r = run(verifyCatalogue, dir);
    assert.notStrictEqual(r.code, 0);
    assert.match(r.out, /example-second-2026-11-28\.har: is committed but no catalogue entry names it/);
});

test('a leaking reference under <provider>/ still fails the safety gate', () => {
    const { dir } = makeSession('leak-provider', (s) => { s.reference = LEAKY_HAR; });
    const r = run(verifyReference, dir);
    assert.strictEqual(r.code, 3, `a leaking reference passed:\n${r.out}`);
    assert.match(r.out, /example-create-post-2026-11-28\.har: .*sessionid/);
});

test('a leaking stray reference at the top of a session directory still fails the safety gate', () => {
    const { dir } = makeSession('leak-top', (s) => { s.files['notes.har'] = LEAKY_HAR; });
    const r = run(verifyReference, dir);
    assert.strictEqual(r.code, 3, `a leaking stray reference passed:\n${r.out}`);
    assert.match(r.out, /notes\.har: /);
});

test('a working-file NAME under <provider>/ is gated: only the top level is the recorder\'s', () => {
    // Adjacent shape: the recorder writes raw.har and the tables at the TOP of
    // the session directory and nowhere else. The same names one level down
    // are somebody's copy, inside the tree the catalogue ships.
    const { dir } = makeSession('names-in-provider', (s) => {
        s.files[`${PROVIDER}/raw.har`] = LEAKY_HAR;
        s.files[`${PROVIDER}/.substitutions.json`] = '{}';
    });
    const r = run(verifyReference, dir);
    assert.strictEqual(r.code, 3, `a raw copied into <provider>/ passed:\n${r.out}`);
    assert.ok(r.out.includes(path.join(PROVIDER, 'raw.har')), `example/raw.har must be reported:\n${r.out}`);
    assert.ok(r.out.includes(path.join(PROVIDER, '.substitutions.json')),
        `a table under example/ must be reported:\n${r.out}`);

    const c = run(verifyCatalogue, dir);
    assert.notStrictEqual(c.code, 0);
    assert.match(c.out, /example\/raw\.har: is committed but no catalogue entry names it/);
});

test('a name that only resembles a working file is gated: the recorder\'s grammar, not a prefix', () => {
    // The quarantine writes `scrubbed.rejected.har`, then `.2`, `.3` ... --
    // never anything else after the stem. A prefix match would wave these
    // through.
    const { dir } = makeSession('lookalikes', (s) => {
        s.files['scrubbed.rejected.2.har'] = LEAKY_HAR;          // the recorder's: skipped
        s.files['scrubbed.rejected-notes.har'] = LEAKY_HAR;      // not the recorder's
        s.files['scrubbed.rejected-2b.har'] = LEAKY_HAR;         // not the recorder's
        s.files['scrubbed.rejected--2.har'] = LEAKY_HAR;         // not the recorder's
        s.files['raw.har.har'] = LEAKY_HAR;                      // not the recorder's
    });
    const r = run(verifyReference, dir);
    assert.strictEqual(r.code, 3, `a look-alike passed as a working file:\n${r.out}`);
    assert.match(r.out, /scrubbed\.rejected-notes\.har: /);
    assert.match(r.out, /scrubbed\.rejected-2b\.har: /);
    assert.match(r.out, /scrubbed\.rejected--2\.har: /);
    assert.match(r.out, /raw\.har\.har: /);
    assert.doesNotMatch(r.out, /scrubbed\.rejected\.2\.har: /,
        'the recorder\'s own second quarantine is a working file');
});

test('working-file names are matched in exact case: RAW.HAR is not the recorder\'s file', () => {
    // The recorder writes lower case. Removed first, so that on a
    // case-insensitive filesystem the upper-case name is the one stored rather
    // than an overwrite of raw.har that keeps the old spelling.
    const { dir } = makeSession('upper-case-raw', (s) => {
        s.afterWrite = ({ dir: sessionDir }) => {
            fs.unlinkSync(path.join(sessionDir, 'raw.har'));
            fs.writeFileSync(path.join(sessionDir, 'RAW.HAR'), LEAKY_HAR);
        };
    });
    const r = run(verifyReference, dir);
    assert.strictEqual(r.code, 3, `RAW.HAR passed as the recorder's raw.har:\n${r.out}`);
    assert.match(r.out, /- RAW\.HAR: [^\n]*sessionid/);
    assert.doesNotMatch(r.out, /Not scanned, at its top level only: [^\n]*RAW\.HAR/);
    const c = run(verifyCatalogue, dir);
    assert.notStrictEqual(c.code, 0);
    assert.match(c.out, /- RAW\.HAR: is committed but no catalogue entry names it/);
});

test('the batch scrub\'s second quarantine, scrubbed.rejected-2.har, is a working file too', () => {
    // Two writers, two spellings, one artifact: the recorder numbers a second
    // refused scrub `scrubbed.rejected.2.har` (capture-har.js freeName), the
    // store batch `scrubbed.rejected-2.har` (HarStoreBatch.psm1
    // Get-HarFreeName). The catalogue pass is told never to rename capture
    // files, so a gate that knew only one spelling could never pass the other.
    const { dir } = makeSession('batch-quarantine', (s) => {
        s.files['scrubbed.rejected-2.har'] = LEAKY_HAR;
    });
    const r = run(verifyReference, dir);
    assert.strictEqual(r.code, 0, `the batch scrub's quarantine failed the safety gate:\n${r.out}`);
    assert.match(r.out, /Not scanned, at its top level only: [^\n]*scrubbed\.rejected-2\.har/);
    const c = run(verifyCatalogue, dir);
    assert.strictEqual(c.code, 0, `the batch scrub's quarantine failed the catalogue gate:\n${c.out}`);
    assert.match(c.out, /Not scanned, at its top level only: [^\n]*scrubbed\.rejected-2\.har/);
});

test('a tracked scrubbed.rejected-2.har is gated, and the NOTE says why', () => {
    const { dir } = makeSession('batch-quarantine-tracked', (s) => {
        s.files['scrubbed.rejected-2.har'] = LEAKY_HAR;
        s.afterWrite = ({ repo, dir: sessionDir }) => {
            execFileSync('git', ['add', '-f', '--', path.join(sessionDir, 'scrubbed.rejected-2.har')],
                { cwd: repo, stdio: 'ignore' });
        };
    });
    const r = run(verifyReference, dir);
    assert.strictEqual(r.code, 3, `a tracked quarantine passed the safety gate:\n${r.out}`);
    assert.match(r.out, /- scrubbed\.rejected-2\.har: /);
    assert.match(r.out, /scrubbed\.rejected-2\.har[^\n]*not report it as ignored/);
});

test('a row naming a working file is told so, not that the file is missing', () => {
    const { dir } = makeSession('row-names-raw', (s) => {
        s.rows.push({
            Action: 'whole-session', Description: 'the whole capture', Provider: PROVIDER,
            Status: 'Exercised', HarFile: 'scrubbed.har', Related: [],
            Methods: ['POST'], Endpoints: ['api.example.invalid/v1/posts'], EntryCount: 1,
            RequestBodies: 1, RequestBytes: Buffer.byteLength(FORM_BODY), ResponseBytes: 2,
        });
    });
    const r = run(verifyCatalogue, dir);
    assert.notStrictEqual(r.code, 0, 'a row naming the session\'s scrubbed.har passed');
    assert.match(r.out, /row 'whole-session': names scrubbed\.har, .*working file/);
});

// ---------------------------------------------------------------------------
// Working files that COULD be committed are gated exactly as before.
// ---------------------------------------------------------------------------

test('a tracked raw.har in a session directory still fails the safety gate, and says why it was not skipped', () => {
    // `.har-captures/` is ignored, but `git add -f` put the raw in the index.
    // git no longer calls it ignored -- the next commit takes it -- so it is
    // not a file that cannot ship.
    const { dir } = makeSession('tracked-raw', (s) => {
        s.afterWrite = ({ repo, dir: sessionDir }) => {
            execFileSync('git', ['add', '-f', '--', path.join(sessionDir, 'raw.har')],
                { cwd: repo, stdio: 'ignore' });
        };
    });
    const r = run(verifyReference, dir);
    assert.strictEqual(r.code, 3, `a tracked raw.har passed the safety gate:\n${r.out}`);
    assert.match(r.out, /- raw\.har: /, `raw.har must be gated:\n${r.out}`);
    assert.match(r.out, /raw\.har[^\n]*not[^\n]*ignored/i,
        `the output must say raw.har was gated because git does not ignore it:\n${r.out}`);
    // The others are still ignored, and still skipped.
    assert.doesNotMatch(r.out, /- scrubbed\.har: /);

    const c = run(verifyCatalogue, dir);
    assert.notStrictEqual(c.code, 0);
    assert.match(c.out, /raw\.har: is committed but no catalogue entry names it/);
});

test('a session directory no ignore rule covers is gated in full', () => {
    const { dir } = makeSession('unprotected', (s) => { s.repo = 'unprotected'; });
    const r = run(verifyReference, dir);
    assert.strictEqual(r.code, 3, `an unprotected session directory passed:\n${r.out}`);
    assert.match(r.out, /- raw\.har: /);
    assert.match(r.out, /- \.substitutions\.json: substitution table/);

    const c = run(verifyCatalogue, dir);
    assert.notStrictEqual(c.code, 0);
    assert.match(c.out, /scrubbed\.har: is committed but no catalogue entry names it/);
});

test('a session directory where nothing was extracted yet passes the safety gate, and says so', () => {
    // Every row Observed: the pass found endpoints and drove none of them --
    // prompt step 4 says to leave such rows exactly so. Nothing under the
    // directory but the capture's own working files, all skipped, so nothing
    // here ships. The catalogue gate alone then decides whether the catalogue
    // is right; a non-zero exit from the safety gate would make an honest
    // all-Observed catalogue impossible to finish.
    const { dir } = makeSession('nothing-extracted', (s) => { s.noReference = true; });
    const r = run(verifyReference, dir);
    assert.strictEqual(r.code, 0, `an all-Observed session directory failed the safety gate:\n${r.out}`);
    assert.match(r.out, /no reference has been extracted/i,
        `the gate must say it found nothing to check, distinctly from a clean reference:\n${r.out}`);
    assert.match(r.out, /Not scanned, at its top level only: [^\n]*raw\.har/);
    assert.doesNotMatch(r.out, /-- clean/, 'nothing was checked, so nothing may be called clean');

    const c = run(verifyCatalogue, dir);
    assert.strictEqual(c.code, 0, `an all-Observed catalogue failed the catalogue gate:\n${c.out}`);
    assert.match(c.out, /0 reference\(s\)/);
});

test('a session.json with nothing skipped beside it is not "nothing extracted yet": no reference is still exit 1', () => {
    // The exit-0 branch speaks for a SESSION whose only .har files are its
    // own skipped working files. A manifest alone proves no such thing -- a
    // real session always holds an ignored raw.har -- so a folder holding
    // nothing but a session.json, committable or not, is still a wrong --dir.
    for (const repoKind of ['unprotected', 'protected']) {
        const repo = path.join(tmp, `only-manifest-${repoKind}`);
        if (repoKind === 'protected') initProtectedRepo(repo); else initUnprotectedRepo(repo);
        const dir = path.join(repo, '.har-captures', 'app.example.invalid', '2026-11-28-120000');
        fs.mkdirSync(dir, { recursive: true });
        fs.writeFileSync(path.join(dir, 'session.json'), '{}');
        const r = run(verifyReference, dir);
        assert.strictEqual(r.code, 1,
            `a folder holding only session.json (${repoKind}) passed as "nothing extracted yet":\n${r.out}`);
        assert.match(r.out, /no \.har reference found/);
        assert.doesNotMatch(r.out, /no reference has been extracted/);
    }
});

test('the exit 0 for "nothing extracted yet" cannot hide a missing reference: the catalogue gate fails', () => {
    // The pair the exit 0 relies on. An Exercised row naming a reference that
    // was never written leaves the safety gate nothing to check, and the
    // catalogue gate -- which checks coverage both ways -- must refuse it.
    const { dir } = makeSession('exercised-but-absent', (s) => {
        s.noReference = true;
        s.rows.push({
            Action: 'create-post', Description: 'Published one post', Provider: PROVIDER,
            Status: 'Exercised', HarFile: REF, CapturedUtc: '2026-11-28T12:00:00.000Z', Related: [150],
            Methods: ['POST'], Endpoints: ['api.example.invalid/v1/posts'], EntryCount: 1,
            RequestBodies: 1, RequestBytes: Buffer.byteLength(FORM_BODY), ResponseBytes: 2,
        });
    });
    const r = run(verifyReference, dir);
    assert.strictEqual(r.code, 0, `expected nothing for the safety gate to check:\n${r.out}`);
    assert.match(r.out, /no reference has been extracted/);
    const c = run(verifyCatalogue, dir);
    assert.strictEqual(c.code, 3, `an Exercised row naming no file on disk passed the catalogue gate:\n${c.out}`);
    assert.match(c.out, /row 'create-post': names example\/example-create-post-2026-11-28\.har, which is not in this directory/);
});

test('outside a session directory, finding no reference at all is still an error', () => {
    // The exit-1 refusal is what catches a gate pointed at the wrong folder,
    // and only a session directory's own manifest says the folder is right.
    const { dir } = makeSession('nothing-not-a-session', (s) => {
        s.noReference = true;
        s.session = false;
        s.afterWrite = ({ dir: d }) => {
            for (const name of WORKING_HARS.concat(WORKING_TABLES)) fs.unlinkSync(path.join(d, name));
        };
    });
    const r = run(verifyReference, dir);
    assert.strictEqual(r.code, 1, `an empty non-session directory passed:\n${r.out}`);
    assert.match(r.out, /no \.har reference found/);
});

// ---------------------------------------------------------------------------
// FAIL CLOSED. Every case the skip cannot vouch for is gated, and the NOTE says
// why -- a gate that quietly scanned more would be safe and unexplained, and
// one that quietly scanned less would be the defect.
// ---------------------------------------------------------------------------

/** A directory holding no git, so `git` is not on PATH for a child given it. */
const NO_GIT_PATH = fs.mkdtempSync(path.join(tmp, 'no-git-on-path-'));

/** Is `dir` outside every git work tree? Asked as the probe asks it. */
function outsideAnyWorkTree(dir) {
    const r = spawnSync('git', ['rev-parse', '--is-inside-work-tree'],
        { cwd: dir, encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] });
    return r.status !== 0 || (r.stdout || '').trim() !== 'true';
}

/** Make a symlink, or say why this platform cannot and skip the test. */
function trySymlink(target, link, type) {
    try {
        fs.symlinkSync(target, link, type);
        return true;
    } catch (e) {
        console.log(`  (skipped: cannot create a symlink here -- ${e.code})`);
        return false;
    }
}

test('when git cannot be run, the working files are gated and the NOTE says git did not answer', () => {
    const { dir } = makeSession('git-missing');
    const env = Object.assign({}, process.env, { PATH: NO_GIT_PATH, Path: NO_GIT_PATH });
    const r = run(verifyReference, dir, { env });
    assert.strictEqual(r.code, 3, `working files passed with no git to vouch for them:\n${r.out}`);
    assert.match(r.out, /- raw\.har: /);
    assert.match(r.out, /- \.substitutions\.json: substitution table/);
    assert.match(r.out, /raw\.har[^\n]*git did not answer whether it is ignored/,
        `the NOTE must say why raw.har was gated:\n${r.out}`);

    const c = run(verifyCatalogue, dir, { env });
    assert.notStrictEqual(c.code, 0);
    assert.match(c.out, /- scrubbed\.har: is committed but no catalogue entry names it/);
    assert.match(c.out, /scrubbed\.har[^\n]*git did not answer whether it is ignored/);
});

test('a session directory reached through a symlink is gated: git will not answer beyond one', () => {
    const { repo, dir } = makeSession('dir-through-symlink');
    const link = path.join(repo, 'linked-session');
    if (!trySymlink(dir, link, 'dir')) return;
    const r = run(verifyReference, link);
    assert.strictEqual(r.code, 3, `working files passed when reached through a symlink:\n${r.out}`);
    assert.match(r.out, /- raw\.har: /);
    assert.match(r.out, /raw\.har[^\n]*git did not answer whether it is ignored/,
        `the NOTE must say why raw.har was gated:\n${r.out}`);
});

test('a session directory outside any git work tree is gated, and the NOTE says so', () => {
    if (!outsideAnyWorkTree(tmp)) {
        console.log(`  (skipped: ${tmp} is inside a git work tree, so there is no outside to test)`);
        return;
    }
    const { dir } = makeSession('no-repo', (s) => { s.repo = 'none'; });
    const r = run(verifyReference, dir);
    assert.strictEqual(r.code, 3, `working files passed outside any repository:\n${r.out}`);
    assert.match(r.out, /- raw\.har: /);
    assert.match(r.out, /- \.har-substitutions\.json: substitution table/);
    assert.match(r.out, /raw\.har[^\n]*not inside a work tree/,
        `the NOTE must say why raw.har was gated:\n${r.out}`);

    const c = run(verifyCatalogue, dir);
    assert.notStrictEqual(c.code, 0);
    assert.match(c.out, /- raw\.har: is committed but no catalogue entry names it/);
});

test('a working-file name that is a symlink is gated: it is not the recorder\'s file', () => {
    // The ignore rule matches the LINK; the bytes it serves live wherever it
    // points, and nothing here has looked there.
    const { dir } = makeSession('raw-symlink', (s) => {
        s.afterWrite = ({ repo, dir: sessionDir }) => {
            const target = path.join(repo, 'elsewhere', 'capture-copy.json');
            fs.mkdirSync(path.dirname(target), { recursive: true });
            fs.writeFileSync(target, LEAKY_HAR);
            fs.unlinkSync(path.join(sessionDir, 'raw.har'));
            s.linked = trySymlink(target, path.join(sessionDir, 'raw.har'), 'file');
        };
    });
    if (!fs.existsSync(path.join(dir, 'raw.har'))) return;   // symlinks unavailable: skipped above
    const r = run(verifyReference, dir);
    assert.strictEqual(r.code, 3, `a symlinked raw.har passed as a working file:\n${r.out}`);
    assert.match(r.out, /- raw\.har: [^\n]*sessionid/);
    assert.match(r.out, /raw\.har[^\n]*not a regular file/,
        `the NOTE must say why raw.har was gated:\n${r.out}`);
});

for (const [label, manifest, why] of [
    ['malformed', '{ "uri": "https://app.example.invalid/", ', /not valid JSON/],
    ['an array', '[]', /not a JSON object/],
    ['a directory', 'directory', /not a regular file/],
]) {
    test(`a session.json that is ${label} recognises nothing, and the NOTE says why`, () => {
        const { dir } = makeSession(`manifest-${label.replace(/\W+/g, '-')}`, (s) => { s.manifest = manifest; });
        const r = run(verifyReference, dir);
        assert.strictEqual(r.code, 3, `a directory with an unreadable manifest skipped files:\n${r.out}`);
        assert.match(r.out, /- raw\.har: /);
        assert.match(r.out, /- \.substitutions\.json: substitution table/);
        assert.match(r.out, /session\.json[^\n]*not treated as a capture session directory/,
            `the NOTE must say the manifest was not accepted:\n${r.out}`);
        assert.match(r.out, why, `the NOTE must say what is wrong with the manifest:\n${r.out}`);

        const c = run(verifyCatalogue, dir);
        assert.notStrictEqual(c.code, 0);
        assert.match(c.out, /- raw\.har: is committed but no catalogue entry names it/);
        assert.match(c.out, /not treated as a capture session directory/);
    });
}

test('a relative --dir with a trailing separator is the same session directory', () => {
    const { repo } = makeSession('relative-dir');
    const rel = ['.har-captures', 'app.example.invalid', '2026-11-28-120000'].join(path.sep) + path.sep;
    const r = run(verifyReference, rel, { cwd: repo });
    assert.strictEqual(r.code, 0, `the relative spelling of a session directory failed:\n${r.out}`);
    assert.match(r.out, /Not scanned, at its top level only: [^\n]*raw\.har/);
    assert.match(r.out, /1 reference\(s\)/);

    const c = run(verifyCatalogue, rel, { cwd: repo });
    assert.strictEqual(c.code, 0, `the relative spelling of a session directory failed:\n${c.out}`);
    assert.match(c.out, /Not scanned, at its top level only: [^\n]*raw\.har/);
});

// ---------------------------------------------------------------------------
// A directory that is not a session directory keeps today's behaviour.
// ---------------------------------------------------------------------------

test('without session.json the same tree is gated in full, exactly as before', () => {
    const { dir } = makeSession('not-a-session', (s) => { s.session = false; });
    const r = run(verifyReference, dir);
    assert.strictEqual(r.code, 3, `a raw.har outside a session directory passed:\n${r.out}`);
    assert.match(r.out, /- raw\.har: /);
    assert.match(r.out, /- \.har-substitutions\.json: substitution table/);
    assert.doesNotMatch(r.out, /session directory/i,
        'no exclusion note may appear for a directory that is not a session directory');

    const c = run(verifyCatalogue, dir);
    assert.notStrictEqual(c.code, 0);
    assert.match(c.out, /- raw\.har: is committed but no catalogue entry names it/);
    assert.match(c.out, /- scrubbed\.har: is committed but no catalogue entry names it/);
    assert.doesNotMatch(c.out, /session directory/i);
});

console.log(`All har-session-dir-gates tests passed (${passed} tests)`);
