#!/usr/bin/env node
/**
 * verify-har-reference.js -- the gate on committed HAR references.
 *
 * Verify the ARTIFACT, not the report of it. A capture-extraction commit once
 * stated "structure and all keys preserved verbatim" while the file it
 * described had every request body truncated away. The defect was found by
 * parsing the artifact, not by reading the description of it -- so this script
 * parses every committed reference and asserts on its content.
 *
 * Seven gates:
 *
 *   1. A truncated request body, in either spelling -- the structured
 *      `truncated` marker or one written into the payload. Only responses may
 *      be capped; a reference whose request bodies were shortened cannot be
 *      replayed or diffed, and it looks authoritative anyway. The inline
 *      spelling is claimed HERE rather than by gate 7, which would otherwise
 *      call it a replacement and tell the reader no marker exists.
 *   2. An unredacted credential header or parameter (the key-name control),
 *      including a multipart field, where the name lives in a header and the
 *      value on its own line.
 *   3. A secret nested inside a JSON-valued parameter -- the class that
 *      escapes any flat scan, because the wire body is percent-encoded.
 *   4. A forbidden literal from the operator profile (the literal-value
 *      control), reported by SENTINEL only.
 *   5. A shape-detected secret -- a JWT, a long hex token, a bearer header,
 *      an email. Gates 2-4 only catch what somebody named or declared; a
 *      per-session token belongs to neither set, and the reference is the
 *      file that actually ships. Same list verify-scrub.js uses, so the
 *      committed artifact is gated at least as hard as the intermediate.
 *
 *      Gates 2, 4 and 5 (and 3, which is part of 2's walk) also run over the
 *      DECODED text of every request body that is exactly base64 encoder
 *      output and decodes to text (#166). The scrub does not decode base64
 *      request bodies, so a secret inside one survives it; this is where it is
 *      caught.
 *   6. A substitution table anywhere in the directory. Both tables are keyed
 *      by the plaintext values the scrub replaced, so either one here is a
 *      reverse lookup of live credentials one `git add -A` away from a
 *      remote. The scrub no longer writes them here, but a copy left by an
 *      earlier run is exactly what a gate is for (issue #294).
 *   7. A request body that is PRESENT but belongs to no wire grammar -- a
 *      placeholder standing in for a body. Gate 1 catches a body that was
 *      SHORTENED; nothing caught one that was REPLACED, so a reference could
 *      carry a 29-character sentinel where a form body used to be, pass every
 *      gate, and be catalogued as documenting a protocol it contains none of
 *      (issue #358). A body is a body when it belongs to a recognised wire
 *      grammar: composite JSON, form-urlencoded, multipart, NDJSON, XML, or
 *      base64 text (#166). Two earlier versions counted punctuation instead
 *      and both fell to a hand-written note; see the gate for why the answer
 *      was not a third threshold.
 *
 * No failure message ever echoes an offending value: that would relocate the
 * leak into the CI log that reports it.
 *
 * The profile is gitignored and therefore absent in CI, where gate 4 reports
 * as skipped rather than silently passing. Gates 1-3 always run.
 *
 * Usage:
 *   node verify-har-reference.js [--dir <references>] [--profile <path>]
 *
 * PASS --dir IN CI. It defaults to the current directory, which is right when
 * run from a capture's own output folder (where the cataloguer runs it) and
 * wrong anywhere else: the walk is recursive, so from a repo root it sweeps in
 * every unrelated .har in the tree -- test fixtures with deliberately planted
 * secrets included -- and reports them as violations of a reference they have
 * nothing to do with. It fails loudly rather than silently passing, but the
 * findings are noise. `.har-captures`, `node_modules` and `.git` are skipped
 * outright; nothing else is guessed at.
 *
 * A CAPTURE'S SESSION DIRECTORY is the one place the walk leaves anything else
 * out (issue #150). With the default output path the catalogue pass writes its
 * references into `.har-captures/<host>/<stamp>/` itself, beside the raw and
 * the substitution tables -- so this gate reported the raw's live cookies and
 * both tables, and a correct catalogue could never pass. When `--dir` holds the
 * recorder's `session.json`, the recorder's own working files AT ITS TOP LEVEL
 * (`raw.har`, `scrubbed.har`, a quarantined `scrubbed.rejected.har`,
 * `scrubbed.rejected.<n>.har` or `scrubbed.rejected-<n>.har`, the two tables)
 * are not scanned -- but only those git reports as IGNORED, and every one is
 * named on stderr with the reason. A tracked raw, an unprotected session
 * directory, a stray `.har` beside them, and the same names under `<provider>/`
 * are all gated exactly as before. A session directory with no reference
 * extracted yet exits 0 and says so, never "clean". See session-working-files.js.
 *
 * Exit codes:
 *   0 -- every reference is clean; or, in a capture's session directory only,
 *        no reference has been extracted yet -- nothing there but the working
 *        files it skipped (said distinctly, never "clean")
 *   1 -- the reference directory is missing, a file cannot be parsed, or --
 *        outside a session directory -- no .har reference is found at all
 *   3 -- one or more gate violations (reported on stderr)
 */

'use strict';

const fs = require('fs');
const path = require('path');

const harProfile = require(path.join(__dirname, 'har-profile.js'));
const harLiterals = require(path.join(__dirname, 'har-literals.js'));
const harSecrets = require(path.join(__dirname, 'har-secrets.js'));
const harShapes = require(path.join(__dirname, 'har-shapes.js'));
const harPolicy = require(path.join(__dirname, 'har-policy.js'));
// One place recognises a file as a capture, and refuses it when it is not
// one (issue #423).
const harDocument = require(path.join(__dirname, 'har-document.js'));
// The canonical substitution-table filenames, imported rather than re-spelled
// (issue #446). This gate refuses a reference tree containing one, so a name
// spelled differently here than by the scrub is a table waved through.
const subsDestination = require(path.join(__dirname, 'subs-destination.js'));
// Which files at the top of a capture's session directory are its own working
// state, gitignored, and so not references (issue #150). One answer, shared
// with verify-har-catalogue.js, so the two gates cannot disagree about it.
const sessionFiles = require(path.join(__dirname, 'session-working-files.js'));

// Matches extract-har-reference.js: references live beside the capture output,
// not under a second 'docs/har-reference' nested inside it.
const DEFAULT_DIR = '.';

function parseArgs(argv) {
    const out = {};
    for (let i = 0; i < argv.length; i++) {
        const a = argv[i];
        if (!a.startsWith('--')) continue;
        const next = argv[i + 1];
        out[a.slice(2)] = next === undefined || next.startsWith('--') ? true : (i++, next);
    }
    return out;
}

// Directories the walk never descends into.
//
// `.har-captures` is the one that matters: it holds the UNSCRUBBED capture, and
// it sits directly beside the reference the default `--dir .` scans. Walking
// into it gates the one file that is deliberately never committed, reporting
// its secrets as violations of the reference and burying every real finding
// under them. The rest are excluded for size and noise.
const SKIP_DIRS = new Set(['.har-captures', 'node_modules', '.git']);

// Recorder state, never a deliverable: the substitution tables are keyed by
// the plaintext values the scrub replaced. `.har-captures` is already skipped
// above, which is where they now belong, so anything this walk reaches is in
// a directory the operator commits.
// Compared lower-cased: readdirSync reports the name as stored, and Windows --
// this project's primary platform -- is case-preserving but case-insensitive.
// An exact-case lookup would wave `.Substitutions.json` through while git, on
// the same filesystem, still treats it as the ignored file.
// Lower-cased on the way in rather than assumed: both constants are lowercase
// today, so the map is a no-op, and it is there so that the day one of them is
// not, this Set does not quietly stop matching what readdirSync reports.
const FORBIDDEN_FILENAMES = new Set([
    subsDestination.PII_SUBS_FILENAME,
    subsDestination.LEGACY_SUBS_FILENAME,
].map((n) => n.toLowerCase()));
const isForbiddenFilename = (name) => FORBIDDEN_FILENAMES.has(name.toLowerCase());

function listForbiddenFiles(dir) {
    const found = [];
    for (const name of fs.readdirSync(dir)) {
        const full = path.join(dir, name);
        if (fs.statSync(full).isDirectory()) {
            if (SKIP_DIRS.has(name.toLowerCase())) continue;
            found.push(...listForbiddenFiles(full));
        } else if (isForbiddenFilename(name)) found.push(full);
    }
    return found.sort();
}

// Both comparisons are lower-cased, for the reason the comment above already
// gives: Windows is case-preserving but case-insensitive. The two directions
// fail differently and both are wrong. An exact-case SKIP_DIRS lookup descends
// into `.Har-Captures` and gates the raw captures inside it as though they were
// references -- noisy. An exact-case `.har` test skips `capture.HAR`
// ENTIRELY, so a reference nobody verified sits in the committed tree looking
// checked, which is the worse of the two by far.
function listHarFiles(dir) {
    const found = [];
    for (const name of fs.readdirSync(dir)) {
        const full = path.join(dir, name);
        const stat = fs.statSync(full);
        if (stat.isDirectory()) {
            if (SKIP_DIRS.has(name.toLowerCase())) continue;
            found.push(...listHarFiles(full));
        } else if (name.toLowerCase().endsWith('.har')) found.push(full);
    }
    return found.sort();
}

// The inline marker the consumer-side `Export-HarReference.ps1` appends INSIDE
// the body text. A structured scan alone is a false negative for every
// reference that tool produced -- measured on the consuming repo, a scan for
// `content.truncated` found ZERO across 12 references while this found 27
// truncated entries across 6 of them.
//
// It is also worse than a missing marker: cutting mid-string leaves the payload
// unparseable, so a consumer calling JSON.parse gets an exception rather than a
// truncation signal, and a consumer reading it sees plausible JSON that
// silently lacks everything after the cut.
//
// Recognised here until both tools emit the same structured marker (SKILL.md
// documents the contract). Until then, "no truncated references" would keep
// meaning "none that THIS tool truncated".
const INLINE_TRUNCATION_MARKER = /\[\s*(?:response|request)?\s*body truncated[^\]]*\]/i;

function checkTruncation(entries, report) {
    for (const [i, entry] of entries.entries()) {
        const postData = entry.request && entry.request.postData;
        if (postData && postData.truncated) {
            report(`entry ${i}: request body is marked truncated -- request bodies are never capped`);
        } else if (postData && typeof postData.text === 'string'
            && INLINE_TRUNCATION_MARKER.test(postData.text)) {
            // The same spelling the response rule below already claims, on the
            // request side, where the consumer-side exporter also writes it.
            // Without this the entry falls through to gate 7, which reports it
            // as a wholesale REPLACEMENT and tells the reader there is no
            // truncation marker to go looking for -- while the marker is
            // sitting in the body. An ambiguous finding is survivable; a
            // finding that is affirmatively false sends an operator away
            // confident in the wrong direction.
            report(
                `entry ${i}: request body carries an INLINE truncation marker. Request bodies ` +
                'are never capped, and a cut written into the payload is invisible to a ' +
                'structured audit -- re-extract from the preserved raw capture. If the client ' +
                'genuinely SENT this text (posting a log, say), this is a false positive; to ' +
                'tell them apart, a cut body no longer parses and sent text still does');
        }

        // Responses, on exactly the reasoning the request rule already used. A
        // reference exists to be replayed and diffed; a shortened body looks
        // authoritative and proves nothing. Extending the same rule here would
        // have caught all 27 at commit time.
        const content = entry.response && entry.response.content;
        if (!content) continue;
        if (content.truncated) {
            const { originalBytes, keptBytes } = content.truncated;
            report(
                `entry ${i}: response body is truncated ` +
                `(${keptBytes} of ${originalBytes} bytes kept) -- re-extract without ` +
                '--max-response-bytes, from the preserved raw capture');
        } else if (typeof content.text === 'string' && INLINE_TRUNCATION_MARKER.test(content.text)) {
            // Two readings, and the gate cannot tell them apart: an exporter
            // wrote this marker, or the PROVIDER sent it as genuine content --
            // logging and webhook APIs really do emit `[response body
            // truncated]` in a payload. Telling the operator to re-extract is
            // wrong advice for the second reading, since the pipeline did not
            // write it and re-extracting changes nothing.
            //
            // So give the discriminator rather than guess. A cut this pipeline
            // (or the consumer exporter) made leaves the payload unterminated;
            // provider-authored text does not.
            report(
                `entry ${i}: response body carries an INLINE truncation marker. If an exporter ` +
                'wrote it, the payload is cut mid-string and the cut is invisible to a ' +
                'structured audit -- re-extract from the preserved raw capture. If the PROVIDER ' +
                'sent it as genuine content, this is a false positive. To tell them apart: a cut ' +
                'body no longer parses, provider text still parses');
        }
    }
}

// Gate 7 -- a request body that is present but belongs to no wire grammar.
//
// SAY THE CONCEPT OUT LOUD, because everything below is an approximation of it
// and the two must be checked against each other: "this body is not a body --
// it stands in for one."
//
// The predicate is NOT a match against a known sentinel string. The one that
// prompted this gate was written by a hand this repo has never seen, and the
// next one will be written by a different hand again. So RECOGNISE THE
// GRAMMARS a body can belong to, and report a body that belongs to none.
//
// TWO EARLIER VERSIONS COUNTED PUNCTUATION, AND BOTH FELL TO A FRESH PROBE.
// The first asked whether ANY separator sat in the body's interior: one colon
// cleared `[REDACTED: form body]`. The second asked for TWO, on the reasoning
// that "one is the count a hand-written note reaches on its own" -- and a note
// is precisely where a second mark shows up, so `[REDACTED: form body,
// unused]`, `it's, redacted` and `body: (removed)` all walked through.
//
// The response is NOT a third threshold. Design doc beat 4: fixing a third
// member of the same set means the set is the wrong unit of work -- stop
// narrowing and restrict the language so the dangerous input cannot be
// expressed. A three-mark rule has a three-mark placeholder waiting for it.
// So punctuation counting is GONE, replaced by positive recognition of the
// grammars an operator's captures actually contain.
//
// MEASURED, NOT GUESSED. Classified over 755 request bodies from 14 real
// captures across three providers (counts only; no body content was printed or
// retained): 80.3% form-urlencoded, 10.9% multipart, 7.0% composite JSON, 1.9%
// NDJSON -- and ZERO belonging to none of the four. The punctuation net was
// carrying nothing at the low end that a grammar does not carry better, and
// deleting it without these two extra recognisers would have reported 39 of
// 208 real bodies in an earlier sample. Noise on that scale destroys a gate's
// authority, which is how real leaks survive.
//
// BASE64 TEXT WAS ADDED THAT WAY (#166), and it is the worked example of the
// sentence at the end of this block. A later measurement over 4 captures found
// 15 of 421 raw request bodies in none of the five grammars, and all 15 were
// base64 text of 836 to 1064 characters -- one SDK's encoded-body mode and one
// endpoint's binary payload. Base64 that decodes to a BODY in one of the other
// five grammars is now a recogniser, with its measurement, its length floor
// and its mask guard, in har-body-grammar.js; the SDK's 12 are that. The 3
// binary ones still sit in the list below, because no secret gate can read
// what they carry.
//
// RESIDUAL FALSE POSITIVES, stated rather than papered over: a body in a
// grammar not listed here -- raw GraphQL SOURCE (`application/graphql`),
// raw protobuf bytes, base64 that decodes to anything but a body (binary, a
// frame, UTF-16, text with a control character, base64 again, prose),
// unpadded base64 shorter than 128 characters, line-wrapped or URL-safe
// base64, plain prose -- is reported. GraphQL is the one
// worth naming, because it looks like a bigger gap than it is: GraphQL over
// HTTP is conventionally POSTed as `{"query": "..."}`, which is composite JSON
// and already recognised. A raw `query { me { id } }` body needs
// `application/graphql`, which is genuinely uncommon. This is the correct
// direction for this path:
// beat 2 says fail toward a MISS on a replace path and toward a REPORT on a
// gate path. This gate only reports, and it names a file and an entry index,
// so a false positive costs an operator one look at the file. A grammar that
// starts showing up in real captures should be ADDED AS A RECOGNISER here,
// with a measurement behind it -- never by relaxing one of these back into a
// punctuation count.
// The wire-grammar recognisers moved to har-body-grammar.js (#429).
// har-catalogue.js needs the same answer to count `RequestBodies`, and a
// library importing a predicate from a command-line tool is a dependency
// pointing the wrong way. The reasoning for each recogniser, and the
// measurements behind it, moved with the code.
const bodyGrammar = require(path.join(__dirname, 'har-body-grammar.js'));
const { bodyCarriesPayloadStructure } = bodyGrammar;

// THREE STATES, DECIDED SEPARATELY rather than left to a truthiness check --
// `undefined` falling through an `if (text)` would have collapsed all three:
//
//   * `postData` absent entirely -- a GET. Legal, and the majority of entries.
//   * `postData` present with no `text` string (a decoded `params[]` only, or
//     a body the exporter recorded structurally) -- nothing to judge, so this
//     gate says nothing. `params[]` is itself decomposed structure.
//   * `text` present but empty or whitespace-only -- LEGAL, deliberately. A
//     zero-length body is a real wire state (`Content-Length: 0`) and, more to
//     the point, it is VISIBLY empty. This gate exists for the body that looks
//     like content and is not; an empty string misleads nobody.
function checkHollowRequestBody(entries, report) {
    for (const [i, entry] of entries.entries()) {
        const postData = entry.request && entry.request.postData;
        if (!postData || typeof postData.text !== 'string') continue;

        // Already reported by gate 1 as truncated -- in either spelling, the
        // structural flag or the marker written into the payload. Reporting
        // the same entry a second time as "replaced" would contradict the
        // first finding and send the reader hunting for the wrong repair.
        if (postData.truncated || INLINE_TRUNCATION_MARKER.test(postData.text)) continue;

        const text = postData.text.trim();
        if (text === '') continue;
        if (bodyCarriesPayloadStructure(text, postData.mimeType)) continue;

        // Names the file (the caller prefixes it) and the entry index, and
        // quotes NOTHING of the body: a finding that echoed the placeholder
        // would be one habit away from echoing a real payload.
        // The declared type and the size are the wire's own description of the
        // body, not its content: they tell the operator which recogniser is
        // missing without anyone opening the file.
        // Mime-token characters only, and short: the type comes from the file.
        const declared = (typeof postData.mimeType === 'string' ? postData.mimeType : '')
            .split(';')[0].trim().replace(/[^A-Za-z0-9!#$&^_.+\/-]/g, '?').slice(0, 80) || 'no declared type';
        report(
            `entry ${i}: request body is present but carries NO payload structure (${declared}, ${postData.text.length} chars) -- ` +
            'nothing in it separates one component from another, so it stands in for a ' +
            'body rather than being one. This is a wholesale REPLACEMENT, not a ' +
            'truncation: there is no truncation marker to go looking for. Re-extract ' +
            'this entry from the preserved raw capture, or drop the reference -- as ' +
            'committed it documents the response and nothing about what a client sends');
    }
}

// Gates 2-5 over the DECODED text of a base64 request body (#166 review).
//
// WIDEN AFTER YOU NARROW. Gate 7 recognising base64 text as a body made this
// gate see more, and nothing limited what it did with what it saw: neither
// the scrub nor gates 2-5 decode base64, so before #166 the gate-7 failure was
// the only thing keeping such a body out of a committed reference, and after
// it a password, a bearer token or an email inside one was reported clean.
//
// So every request body that is exactly base64 encoder output is decoded --
// by `base64TextReadings`, consumed whole from the engine that owns the
// reading, never re-derived here -- and the SAME three engines run over every
// reading that decodes to text: the credential-name walk (including nested
// JSON), the shape detectors, and the forbidden literals. Each finding names
// the entry, says it sits inside a base64 request body and which way it was
// read, and quotes nothing.
//
// NOT bounded by gate 7's floor or mask guard (review round 3): those decide
// what is RECOGNISED as a body, not what is READ. A short login body padded
// with `=` is cleared by the form grammar and never reaches the recogniser,
// and its password is found here all the same. And what gate 7 does recognise
// is always among these readings, so nothing it clears goes unread.
//
// A body that decodes to binary -- or to text with a control character in it
// -- is opaque to all three engines and adds nothing here. Gate 7 reports it
// as a body in no wire grammar, as it did before base64 was recognised.
function checkBase64RequestBodies(entries, { policy, literals }, report, advise) {
    const decoded = [];
    for (const [index, entry] of entries.entries()) {
        const postData = entry && entry.request && entry.request.postData;
        if (!postData || typeof postData.text !== 'string') continue;
        for (const body of bodyGrammar.base64TextReadings(postData.text.trim())) {
            decoded.push({ index, reading: body.reading, mimeType: postData.mimeType, text: body.text });
        }
    }
    if (decoded.length === 0) return;

    const inside = (d) => `inside a base64 request body, decoded ${d.reading}`;
    // An entry-shaped view of each decoded body, so the engines walk it exactly
    // as they walk a plain one; their entry index is the position in this view.
    const view = { log: { entries: decoded.map((d) => ({
        request: { postData: { mimeType: d.mimeType, text: d.text } },
    })) } };

    // The walk's own location text, re-pointed from the view's entry index to
    // the reference's, so a finding here reads exactly like one on a plain body.
    harSecrets.walkForUnredactedSecrets(view, (name, where, at) => {
        const d = decoded[at.entryIndex];
        report(`${where.replace(/^entry \d+/, `entry ${d.index}`)} (${inside(d)}): ` +
            `credential '${name}' is readable in the clear`);
    }, { policy });

    for (const leak of harShapes.findLeaksInHar(view, policy)) {
        const d = decoded[leak.entryIndex];
        const against = leak.againstEntry != null && decoded[leak.againstEntry]
            ? { againstEntry: decoded[leak.againstEntry].index } : {};
        const message = `${harShapes.describeLeak(Object.assign({}, leak, { entryIndex: d.index }, against))} (${inside(d)})`;
        if (blocks(leak)) report(message);
        else advise(`not blocking ${message}`);
    }

    for (const d of decoded) {
        for (const hit of harLiterals.findLiteralHits(d.text, literals)) {
            report(`entry ${d.index} (${inside(d)}): forbidden literal ${hit.sentinel} ` +
                `appears ${hit.count} time(s) unscrubbed`);
        }
    }
}

// Does a finding fail the run? One definition, in har-shapes.js, so the gate
// on the committed reference cannot drift away from the gate on the
// intermediate it came from. See `blocksLeak` there for what each setting
// means and why an identifier-shaped finding is reported rather than dropped.
const blocks = harShapes.blocksLeak;

function main() {
    const args = parseArgs(process.argv.slice(2));
    const dir = path.resolve(typeof args.dir === 'string' ? args.dir : DEFAULT_DIR);

    if (!fs.existsSync(dir)) {
        console.error(
            `verify-har-reference: ${dir} does not exist. A capture worth keeping belongs in ` +
            `<provider>/ beside the capture output, indexed by ${path.join(dir, 'README.md')}; ` +
            'pass --dir if this project keeps its references elsewhere.');
        process.exit(1);
    }

    let literalStatus = 'skipped (no profile)';
    let literals = [];
    try {
        const profile = harProfile.loadProfile({ profilePath: args.profile, startDir: dir });
        literals = profile.literals;
        literalStatus = `${literals.length} literal(s)`;
    } catch (e) {
        if (args.profile) {
            console.error(`verify-har-reference: ${e.message}`);
            process.exit(1);
        }
    }

    // The merged policy is discovered from the reference directory, so the
    // consuming project's own posture governs its committed references.
    let policy;
    try {
        policy = harPolicy.loadPolicy({ startDir: dir });
    } catch (e) {
        console.error(`verify-har-reference: ${e.message}`);
        process.exit(1);
    }

    const violations = [];
    const advisories = [];

    // The capture's own working files, when `dir` is its session directory
    // (#150). Said BEFORE anything else, and whatever the verdict: a reader
    // must see what this run did not scan, and why, before reading that it
    // passed.
    const working = sessionFiles.classifySessionDir(dir);
    const unscanned = new Set(working.skipped.map((name) => path.join(dir, name)));
    for (const line of sessionFiles.noteLines(dir, working)) {
        console.error(`verify-har-reference: ${line}`);
    }

    // Checked before the "is there anything to verify" question: a directory
    // holding a substitution table and no reference at all is the worst case,
    // not an exempt one. Only the path is reported -- naming a key would
    // relocate the leak into the log that reports it.
    for (const found of listForbiddenFiles(dir)) {
        if (unscanned.has(found)) continue;
        violations.push(
            `${path.relative(dir, found)}: substitution table in the reference directory -- ` +
            'its keys are the values the scrub replaced; it belongs in the gitignored capture tree');
    }

    const files = listHarFiles(dir).filter((file) => !unscanned.has(file));
    if (files.length === 0 && violations.length === 0) {
        // A SESSION DIRECTORY WITH NOTHING EXTRACTED YET is not a wrong --dir
        // (#150 review). Its own manifest says it is the right folder, and an
        // all-Observed catalogue -- endpoints seen, none driven -- is a result
        // the catalogue prompt asks for. Refusing it would leave that honest
        // catalogue impossible to finish. Said distinctly, never as "clean":
        // nothing was checked, and the catalogue gate decides the rest.
        //
        // ONLY WHEN SOMETHING WAS SKIPPED. A real session always holds its
        // ignored raw.har, so that is what proves "this folder is a capture
        // whose only .har files are its own working state". A manifest with
        // nothing skipped beside it proves no such thing -- `{}` alone in a
        // committable folder would otherwise pass, pointing at a NOTE that
        // was never printed.
        if (working.session && working.skipped.length > 0) {
            console.log(
                `verify-har-reference: no reference has been extracted under ${dir} yet -- ` +
                'it holds no .har file but this capture session\'s own working files, which are ' +
                'not scanned (see NOTE). Nothing for this gate to check; verify-har-catalogue.js ' +
                'decides whether the catalogue is complete.');
            process.exit(0);
        }
        console.error(`verify-har-reference: no .har reference found under ${dir}.`);
        process.exit(1);
    }

    for (const file of files) {
        const rel = path.relative(dir, file);
        const report = (message) => violations.push(`${rel}: ${message}`);

        let raw;
        let har;
        let entries;
        try {
            raw = fs.readFileSync(file, 'utf8');
            // `raw` is needed for the flat sweeps below, so the recognition
            // runs on the text already in hand rather than opening the file
            // twice. A reference that is not a HAR now fails here instead of
            // being verified as a reference containing nothing (issue #423) --
            // which is the one result that would have passed every gate.
            const read = harDocument.parseHarDocument(raw, rel);
            har = read.document;
            entries = read.entries;
        } catch (e) {
            console.error(`verify-har-reference: ${e.message}`);
            process.exit(1);
        }

        checkTruncation(entries, report);
        checkHollowRequestBody(entries, report);
        harSecrets.walkForUnredactedSecrets(har, (name, where) => {
            report(`${where}: credential '${name}' is readable in the clear`);
        }, { policy });

        // Structural walk, not a sweep of the serialized document: a finding
        // needs a location to be triageable, and our own envelope annotations
        // are not wire data. A finding the policy does not gate is reported as
        // advisory and does not fail the reference -- shape carries no
        // provenance for an identity, and failing on it is what deleted 1413
        // trip ids.
        for (const leak of harShapes.findLeaksInHar(har, policy)) {
            if (blocks(leak)) report(harShapes.describeLeak(leak));
            else advisories.push(`${rel}: not blocking ${harShapes.describeLeak(leak)}`);
        }

        for (const hit of harLiterals.findLiteralHits(raw, literals)) {
            report(`forbidden literal ${hit.sentinel} appears ${hit.count} time(s) unscrubbed`);
        }

        checkBase64RequestBodies(entries, { policy, literals }, report,
            (message) => advisories.push(`${rel}: ${message}`));
    }

    // Printed whether or not the run passes: a loosening the project chose
    // stays visible on every run, and an advisory finding is still a finding
    // somebody should look at.
    if (policy.loosenedSecretNames.length) {
        console.error(
            `verify-har-reference: NOTE -- ${policy.path} removes ` +
            `${policy.loosenedSecretNames.length} upstream secret name(s) from detection: ` +
            `${policy.loosenedSecretNames.join(', ')}`);
    }
    for (const a of advisories) console.error(`  ~ ${a}`);

    if (violations.length === 0) {
        console.log(
            `verify-har-reference: ${files.length} reference(s) under ${dir} -- clean` +
            `${advisories.length ? `, ${advisories.length} advisory` : ''} ` +
            `(literal check: ${literalStatus})` +
            (unscanned.size ? `; ${unscanned.size} session working file(s) not scanned, see NOTE` : ''));
        process.exit(0);
    }

    console.error(`verify-har-reference: ${violations.length} violation(s):`);
    for (const v of violations) console.error(`  - ${v}`);
    process.exit(3);
}

// Run as a CLI, but stay requirable as a module.
//
// `bodyCarriesPayloadStructure` is the project's ONE answer to "is this a
// request body, or a placeholder standing in for one" -- recognised by wire
// grammar rather than by a list of known sentinels, for the reasons documented
// at length above gate 7. har-catalogue.js imports it so the committed
// catalogue's `RequestBodies` count and this gate cannot drift apart into two
// implementations that merely agree today.
//
// Without the guard, `require`ing this file would run the whole gate against
// the requiring script's own directory and exit the process.
if (require.main === module) main();

module.exports = { bodyCarriesPayloadStructure, checkBase64RequestBodies };
