#!/usr/bin/env node
/**
 * verify-scrub.js -- CI-grade leak detector for scrubbed HAR files.
 *
 * Scans a HAR file for unredacted JWTs, long hex tokens, bearer tokens,
 * and plausible email addresses. Exits non-zero on any hit so it can be
 * wired into pre-commit and CI workflows.
 *
 * Three checks, matching the three ways a value escapes a scrub:
 *
 *   1. Shape patterns -- JWTs, long hex, bearer tokens, emails, PII.
 *   2. Known secret names, INCLUDING inside percent-encoded parameters. A
 *      form body carrying `variables=<percent-encoded JSON>` hides tokens
 *      where no flat pattern reaches them.
 *   3. Forbidden literals from the operator profile -- the operator's own
 *      identifiers, which escape (1) and (2) whenever they travel under a
 *      name nobody anticipated.
 *
 * Check 3 needs `.har-profile.json`, which is gitignored and therefore
 * absent in CI. When no profile is found the literal check is reported as
 * skipped rather than silently passing; checks 1 and 2 still gate.
 *
 * No failure message ever echoes the offending value -- that would merely
 * relocate the leak into the log that reports it.
 *
 * Alongside the console report, a non-clean run writes `scrub-findings.json`
 * beside the file it verified: kind, class, key path, entry index, occurrence
 * count and fingerprint, and NEVER a value. A location is not a secret; only
 * the value is, and a report that quoted it would merely relocate the leak
 * into the document written to explain it.
 *
 * Usage:
 *   node verify-scrub.js --in <scrubbed.har> [--profile <path>]
 *
 * Exit codes:
 *   0 -- clean
 *   1 -- I/O or parse error
 *   3 -- a GATING finding: a secret, a forbidden literal, or an identity class
 *        the consuming project opted up. The artifact must not be committed.
 *   4 -- ADVISORY findings only: identity evidence that is SHAPE alone. Still
 *        non-zero -- it is the ARTIFACT that survives an advisory finding, not
 *        the exit code, and a zero here would read as clean to every wrapper,
 *        hook and CI step that only asks whether this succeeded.
 *
 * Two distinct non-zero codes rather than one, because capture-har.js switches
 * on the code: 3 quarantines the artifact, 4 keeps it and warns. A flag would
 * have expressed the same thing while letting the caller ASK for the lenient
 * branch, which is the one thing a caller must not be able to do.
 */

'use strict';

const fs = require('fs');
const path = require('path');
const harProfile = require(path.join(__dirname, 'har-profile.js'));
const harLiterals = require(path.join(__dirname, 'har-literals.js'));
const captureSize = require(path.join(__dirname, '..', 'lib', 'capture-size.js'));
// Shape patterns live in har-shapes.js so verify-har-reference.js gates the
// committed reference on exactly the same list. The reference is the file
// that actually ships.
const harShapes = require(path.join(__dirname, 'har-shapes.js'));
const harPolicy = require(path.join(__dirname, 'har-policy.js'));
// Recognising a file as a capture happens in ONE place (issue #423), so this
// gate and every stage it guards cannot drift apart over what a HAR is.
const harDocument = require(path.join(__dirname, 'har-document.js'));

// What the gate ASKS -- collect, then gating / advisory / reported -- lives in
// har-gate.js, so the scrubber's blunting pass (#511) asks the same question
// in-process without loading this CLI. Re-exported below unchanged.
const harGate = require(path.join(__dirname, 'har-gate.js'));
const { collectFindings, classifyFindings, isAdvisory } = harGate;

const EXIT_GATING = 3;
const EXIT_ADVISORY = 4;
const FINDINGS_FILENAME = 'scrub-findings.json';

// Keys a finding may contribute to the report, whitelisted rather than
// blacklisted. Every one of these is a NAME, a LOCATION or a non-reversible
// tag. A blacklist would admit whatever key the detectors grow next, and the
// key they grow next is exactly the one that would carry a value.
const REPORT_KEYS = ['kind', 'class', 'setting', 'waived', 'identifierField', 'contradicted', 'unwalked',
    'keyPath', 'entryIndex', 'enclosing', 'count', 'fingerprint', 'length', 'againstEntry', 'againstAt'];

function reportableFinding(leak, disposition) {
    const out = { disposition };
    for (const key of REPORT_KEYS) {
        if (leak[key] !== undefined) out[key] = leak[key];
    }
    // `sample` carries a FIELD NAME for a known-secret finding and a SENTINEL
    // for a literal hit -- never the value in either case -- but it is copied
    // under a name that says which, so a reader of the report is never left
    // guessing whether a value slipped in.
    if (leak.kind === 'known-secret' && typeof leak.sample === 'string') out.field = leak.sample;
    if (leak.kind === 'forbidden-literal' && typeof leak.sample === 'string') out.sentinel = leak.sample;
    return out;
}

/**
 * The `.har-policy.project.json` fragment that would accept the identity
 * findings, ready to paste.
 *
 * Identity only. A secret waiver is a deliberate act with a reason and an
 * expiry behind it; offering one as boilerplate would make the sanctioned
 * escape from a secret finding a copy-paste, which is how a gate stops meaning
 * anything.
 *
 * `reason` is left EMPTY on purpose, and the policy loader rejects a waiver
 * without one. So the fragment cannot be pasted and forgotten: the operator
 * has to write down why, in the file a reviewer reads.
 */
function waiverFragment(findings) {
    const seen = new Set();
    const waivers = [];
    for (const l of findings) {
        if (l.class !== 'identity' || typeof l.fingerprint !== 'string') continue;
        const key = `${l.kind}:${l.fingerprint}`;
        if (seen.has(key)) continue;
        seen.add(key);
        waivers.push({ kind: l.kind, fingerprint: l.fingerprint, reason: '' });
    }
    return waivers.length ? { waivers } : null;
}

/**
 * Write the findings report beside the file that was verified.
 *
 * Beside it, and derived -- not pointed at by an option. capture-har.js then
 * moves the report wherever it moves the artifact, so the two never separate,
 * and no caller can aim the report somewhere the artifact is not.
 *
 * Best effort: a report that could not be written is announced, but it never
 * changes the verdict. The exit code is the gate; this is the triage aid.
 */
function writeFindingsReport(inPath, doc) {
    const target = path.join(path.dirname(path.resolve(inPath)), FINDINGS_FILENAME);
    try {
        fs.writeFileSync(target, `${JSON.stringify(doc, null, 2)}\n`, 'utf8');
        return target;
    } catch (e) {
        console.error(`verify-scrub: could not write ${target}: ${e.message}`);
        return null;
    }
}

function parseArgs(argv) {
    const out = {};
    for (let i = 0; i < argv.length; i++) {
        const a = argv[i];
        if (a.startsWith('--')) { out[a.slice(2)] = argv[i + 1]; i++; }
    }
    return out;
}

function main() {
    const args = parseArgs(process.argv.slice(2));
    if (!args.in) {
        console.error('usage: node verify-scrub.js --in <har> [--profile <path>]');
        process.exit(1);
    }
    let bytes;
    try {
        bytes = fs.statSync(args.in).size;
        fs.accessSync(args.in, fs.constants.R_OK);
    } catch (e) {
        console.error(`verify-scrub: cannot read ${args.in}: ${e.message}`);
        process.exit(1);
    }

    // Walk the parsed HAR so every finding carries a location, and so the
    // fields WE wrote -- log.comment, log.creator, our own annotations -- are
    // not scanned as if they were wire data. A HAR that will not parse still
    // gets the flat text sweep: a gate that skips a malformed file entirely
    // would be a gate anyone could bypass by malforming the file.
    //
    // Both halves of that matter, and issue #423 is the second one. A file
    // that parses as JSON but is not a HAR used to take the `parsed` branch,
    // find no entries, and be reported as `0 blocking leaks` with exit 0 --
    // a scrub gate issuing a clean bill of health on a document it never
    // understood. So the sweep still runs on anything, and the refusal is
    // ADDITIONAL to it: `unreadable` is remembered here and denies the success
    // path below, whatever the sweep found.
    //
    // READ AS IT IS WALKED (issue #34). The capture is never held as one
    // string, so a file past the ~512 MB a string can hold is gated by the
    // same two detectors, entry by entry, rather than not at all. The flat
    // sweep over a file that is not a HAR still needs the whole text; past
    // that size it cannot run, and the file is refused as unreadable -- the
    // closed direction, never the open one.
    let leaks;
    let raw = null;
    let unreadable = null;
    // The merged policy is discovered from the file being verified, so a
    // consuming project's `.har-policy.project.json` governs its own captures.
    let policy;
    try {
        policy = harPolicy.loadPolicy({ startDir: path.dirname(path.resolve(args.in)) });
    } catch (e) {
        console.error(`verify-scrub: ${e.message}`);
        process.exit(1);
    }
    try {
        leaks = harGate.collectFindingsFromCapture(harDocument.openHarCapture(args.in), policy);
    } catch (e) {
        unreadable = e;
        leaks = [];
        if (bytes < captureSize.MAX_STRING_LENGTH) {
            try {
                raw = fs.readFileSync(args.in, 'utf8');
            } catch (readError) {
                console.error(`verify-scrub: cannot read ${args.in}: ${readError.message}`);
                process.exit(1);
            }
            leaks = harShapes.findLeaksDeep(raw, policy);
        }
    }

    // Forbidden literals. The profile is gitignored, so it is absent in CI;
    // say so rather than reporting a check that never ran as a pass.
    let literalStatus = 'skipped (no profile)';
    // The values a recording signed in with (#115) are checked whether or not
    // there is a profile: they did not come from one.
    let sessionLiterals = [];
    if (args.literals === '-') {
        try {
            sessionLiterals = harProfile.parseSessionLiterals(fs.readFileSync(0, 'utf8'));
        } catch (e) {
            console.error(`verify-scrub: ${e.message}`);
            process.exit(1);
        }
        const hits = raw !== null
            ? harLiterals.findLiteralHits(raw, sessionLiterals)
            : harLiterals.findLiteralHitsInFile(args.in, sessionLiterals);
        for (const hit of hits) {
            leaks.push({ kind: 'forbidden-literal', sample: `${hit.sentinel} (x${hit.count})` });
        }
        literalStatus = `${sessionLiterals.length} sign-in literal(s); profile skipped`;
    }
    try {
        const profile = harProfile.loadProfile({ profilePath: args.profile });
        const hits = raw !== null
            ? harLiterals.findLiteralHits(raw, profile.literals)
            : harLiterals.findLiteralHitsInFile(args.in, profile.literals);
        for (const hit of hits) {
            leaks.push({ kind: 'forbidden-literal', sample: `${hit.sentinel} (x${hit.count})` });
        }
        literalStatus = `${profile.literals.length} literal(s)` +
            (sessionLiterals.length ? ` + ${sessionLiterals.length} sign-in literal(s)` : '');
    } catch (e) {
        if (args.profile) {
            console.error(`verify-scrub: ${e.message}`);
            process.exit(1);
        }
    }

    // Three buckets, not two.
    //
    //   gating    a secret, a forbidden literal, or an identity class the
    //             project opted up. Exit 3; capture-har.js quarantines.
    //   advisory  identity evidence that is SHAPE alone. Exit 4: non-zero, so
    //             nothing reads it as clean, but its own code, so capture-har
    //             keeps the artifact and warns rather than withholding it.
    //             Shape carries no provenance -- a Luhn-valid 16-digit run is
    //             a card, a trip id, or ~10% of digit runs by chance -- and
    //             withholding the capture over that is what cost 1413 trip ids
    //             their reference.
    //   reported  waived, disabled, or matched at a declared identifier field.
    //             It has left the gate, not the report: a finding that vanished
    //             outright would be an invisible loosening.
    const describe = (l) =>
        l.sample !== undefined ? `${l.kind}: ${l.sample}` : harShapes.describeLeak(l);
    const { gating, advising, reported } = classifyFindings(leaks);

    // A loosening the project chose is printed on EVERY run, clean or not.
    // `named-credential` is caught by name or not at all, so removing a name
    // silently hollows the class out; saying so is what keeps the cost visible.
    if (policy && policy.loosenedSecretNames && policy.loosenedSecretNames.length) {
        console.error(
            `verify-scrub: NOTE -- ${policy.path} removes ${policy.loosenedSecretNames.length} ` +
            `upstream secret name(s) from detection: ${policy.loosenedSecretNames.join(', ')}`);
    }
    for (const l of reported) console.error(`  ~ reported, not blocking: ${describe(l)}`);

    // A capture that could not be read never reaches the clean verdict, even
    // with an empty sweep -- especially with an empty sweep, since a document
    // nothing could walk is exactly the one that looks cleanest.
    if (unreadable && gating.length === 0 && advising.length === 0) {
        console.error(`verify-scrub: ${unreadable.message}`);
        console.error('verify-scrub: REFUSING to report this file as scrubbed -- it was swept as flat ' +
            'text, but nothing here read it as a capture.');
        process.exit(1);
    }

    if (gating.length === 0 && advising.length === 0) {
        console.log(
            `verify-scrub: ${args.in} -- 0 blocking leaks` +
            `${reported.length ? `, ${reported.length} reported but not blocking` : ''} ` +
            `(literal check: ${literalStatus})`);
        process.exit(0);
    }

    // The report, and the paste-ready fragment that clears the identity half
    // of it. Written before either verdict is printed, so a caller that reads
    // stderr and the file together never sees one without the other.
    const fragment = waiverFragment(advising);
    const reportPath = writeFindingsReport(args.in, {
        schemaVersion: 1,
        generatedUtc: new Date().toISOString(),
        target: path.basename(args.in),
        policy: policy && policy.path ? { path: policy.path, version: policy.version } : null,
        verdict: gating.length ? 'gating' : 'advisory',
        counts: { gating: gating.length, advisory: advising.length, reported: reported.length },
        findings: [
            ...gating.map((l) => reportableFinding(l, 'gating')),
            ...advising.map((l) => reportableFinding(l, 'advisory')),
            ...reported.map((l) => reportableFinding(l, 'reported')),
        ],
        suggestedPolicyFragment: fragment,
    });

    // Named findings print the field or the sentinel; shape findings print a
    // fingerprint and a location. Nothing here prints the value itself.
    if (advising.length) {
        // "The artifact is kept" is true only when nothing gated. Saying it
        // beside a blocking leak would tell the operator the opposite of what
        // is about to happen to the file.
        console.error(
            `verify-scrub: ${advising.length} advisory finding(s) in ${args.in} -- ` +
            'identity evidence by SHAPE, which carries no provenance. ' +
            (gating.length
                ? 'These are not what blocked this run; review them alongside the leak below:'
                : 'The artifact is kept; review these and either waive or correct them:'));
        for (const l of advising) console.error(`  ! ${describe(l)}`);
    }
    if (fragment) {
        console.error(
            `\nverify-scrub: to accept the identity findings above, paste into ` +
            `${harPolicy.POLICY_FILENAME} and FILL IN each "reason" -- a waiver ` +
            `without one is refused:\n${JSON.stringify(fragment, null, 2)}\n`);
    }
    if (reportPath) console.error(`verify-scrub: findings written to ${reportPath}`);

    if (gating.length === 0) process.exit(EXIT_ADVISORY);

    console.error(`verify-scrub: ${gating.length} blocking leak(s) detected in ${args.in}:`);
    for (const l of gating) console.error(`  - ${describe(l)}`);
    process.exit(EXIT_GATING);
}

// A CLI, and a module (issue #456). Without the guard, `require`ing the leak
// gate ran the whole gate against the REQUIRING process's tree -- reading
// `process.argv`, which belongs to the importer -- and exited that process
// with its own verdict before `require` returned. That is #446's defect in the
// script that decides whether live credentials reach version control, and it
// is why #395's test compares this gate's shape rules against the scrubber's
// by matching SOURCE TEXT: it could not import either one.
//
// The exit codes stay exactly where they were, inside main(). They are
// load-bearing for capture-har.js -- 3 quarantines the capture, 4 keeps it
// with a warning -- so nothing here touches how a command-line run ends.
if (require.main === module) main();

// The reusable surface. `main` is here so the CLI path is a callable rather
// than a side effect of loading the file; the rest are the pure pieces a
// caller would otherwise re-derive. The two exit codes in particular are what
// a caller must know to read this gate's verdict, and capture-har.js currently
// spells both of them itself.
module.exports = {
    main,
    parseArgs,
    collectFindings,
    classifyFindings,
    isAdvisory,
    reportableFinding,
    waiverFragment,
    writeFindingsReport,
    EXIT_GATING,
    EXIT_ADVISORY,
    FINDINGS_FILENAME,
};
