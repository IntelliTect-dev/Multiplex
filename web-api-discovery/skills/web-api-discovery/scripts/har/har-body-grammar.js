#!/usr/bin/env node
/**
 * har-body-grammar.js -- is this text a request body, or something standing in
 * for one?
 *
 * ONE answer, imported by everything that needs it. It was written for
 * verify-har-reference.js gate 7 (#358), where a reference could carry a
 * 29-character sentinel where a form body used to be, pass every gate, and be
 * catalogued as documenting request-side behaviour it contains none of.
 *
 * It lives here rather than in that CLI because har-catalogue.js needs the same
 * answer to count `RequestBodies`, and a library importing a predicate from a
 * command-line tool is a dependency pointing the wrong way (#429). The gate and
 * the catalogue must not drift into two opinions about what a body is.
 *
 * RECOGNISE THE GRAMMARS, NEVER A KNOWN SENTINEL. The placeholder that prompted
 * this was emitted by no tool in this pipeline, and the next one will be spelled
 * differently. A body is a body when it belongs to a recognised wire grammar --
 * composite JSON, form-urlencoded, multipart, NDJSON, XML, or base64 text
 * (#166, the one added since, with its measurement and its length floor).
 *
 * The measurements behind each recogniser, the two earlier versions that counted
 * punctuation and both fell to a hand-written note, and the accepted limits are
 * documented against each function. That commentary is not decoration: it is why
 * a third punctuation-counting rewrite would be a regression.
 */

'use strict';

// A composite (object or array) JSON root.
//
// The leading-character test is load-bearing twice over. It keeps JSON.parse
// off several-hundred-KB bodies that cannot be composites anyway -- and it is
// what excludes a `null` root, since `typeof null === 'object'` would
// otherwise sneak one through the check below. That is why there is no
// separate null clause: it would be unreachable code asserting nothing.
function hasCompositeJsonRoot(text) {
    if (!/^[[{]/.test(text)) return false;
    try {
        return typeof JSON.parse(text) === 'object';
    } catch {
        return false;
    }
}

// One `name=value` pair.
//
// The name must be non-empty and free of whitespace -- real form names never
// carry a raw space, they percent-encode it -- which is what stops a
// hand-written `body = redacted` from passing itself off as a field.
//
// It must also not OPEN with a bracket, and its brackets must balance. Real
// form names do carry brackets (`user[name]=x`, `items[0][id]=y`), so a flat
// ban would reject real traffic; but a name that opens with `[` and never
// closes it before the `=` is not that shape, it is a bracket-WRAPPED body.
// That distinction is what separates `user[name]=x` from `[redacted=x]` and
// `<redacted=x>` structurally, rather than by special-casing brackets.
const FORM_PAIR = /^[^&=\s]+=[^&]*$/;
const NAME_OPENS_WITH_DELIMITER = /^[[\]{}()<>"']/;

function isFormPair(part) {
    if (!FORM_PAIR.test(part)) return false;
    const name = part.slice(0, part.indexOf('='));
    if (NAME_OPENS_WITH_DELIMITER.test(name)) return false;
    let depth = 0;
    for (const ch of name) {
        if (ch === '[') depth++;
        else if (ch === ']' && --depth < 0) return false;
    }
    return depth === 0;
}

// A form-urlencoded body: at least one `&`-part is a pair, and every NON-EMPTY
// part is a pair OR at least two of them are.
//
// The second clause is not a ratio and not a tuning knob -- it is measured. 7
// of 755 real bodies carry a single valueless flag-style segment (a bare token
// with no `=`) among 26 well-formed pairs; requiring EVERY part would report
// them. Two real pairs is the point at which a body carries named fields
// whatever else is in it, and it still rejects `REDACTED&token=`, where one
// lone pair sits beside a placeholder.
//
// EMPTY SEGMENTS ARE NOT PARTS. A leading, trailing or doubled `&` is
// serializer output, and Google's web client ends EVERY RPC body with one:
// `f.req=<encoded JSON>&` splits to one pair and an empty string, which
// counted as a non-pair here and gave a real one-field body the same verdict
// as `REDACTED&token=` -- 26 of 26 entries of a correctly scrubbed reference
// reported, and its catalogue row measured `RequestBodies: 0`. The scrubber's
// own form parser (pii.js `formEncodedPairs`) already treats an empty segment
// as ordinary output. Dropping them changes nothing else: an empty segment is
// neither a pair that lifts a lone field to two, nor a non-pair that sinks a
// real body. `pairs > 0` is what keeps a body of nothing but `&` from being
// cleared by an empty list satisfying "every part is a pair".
function isFormUrlEncodedBody(text) {
    const parts = text.split('&').filter((part) => part !== '');
    const pairs = parts.filter(isFormPair).length;
    return pairs > 0 && (pairs === parts.length || pairs >= 2);
}

const escapeForRegExp = (s) => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');

// The boundary a `multipart/*` mimeType declares, if it declares one.
function declaredBoundary(mimeType) {
    const m = /boundary=("?)([^";,\s]+)\1/i.exec(mimeType || '');
    return m ? m[2] : null;
}

// Does `text` carry a multipart body delimited by `boundary`?
//
// FIND THE DELIMITER ANYWHERE IN THE BODY, NOT ON LINE ONE. A leading CRLF or
// a MIME preamble before the first delimiter is legal and common, and keying
// off the first line blinds the check for the WHOLE body -- SKILL.md already
// carries this warning for the scrubber's multipart split and it applies
// identically here.
//
// Two delimiter occurrences are required, not one, and the closing `--B--`
// must be present. That is what stops a lone `--redacted--` placeholder from
// nominating itself as a multipart body: it produces one occurrence, not two.
function isMultipartWithBoundary(text, boundary) {
    if (!boundary) return false;
    const escaped = escapeForRegExp(boundary);
    const delimiters = new RegExp('(?:^|\\r?\\n)--' + escaped, 'g');
    let seen = 0;
    while (delimiters.exec(text) !== null) seen++;
    // Found ANYWHERE, not anchored to the end: an epilogue after the closing
    // delimiter is legal MIME, and anchoring here would reject a real body for
    // the same reason anchoring the opener to line one would -- looking in one
    // place because that is where it usually is.
    const closing = new RegExp('(?:^|\\r?\\n)--' + escaped + '--');
    return seen >= 2 && closing.test(text);
}

// Prefer the declared boundary, but never REQUIRE the mimeType: a hand-edited
// reference may have lost it, and the body still declares its own delimiter.
function isMultipartBody(text, mimeType) {
    const declared = declaredBoundary(mimeType);
    if (declared && isMultipartWithBoundary(text, declared)) return true;
    const trailing = /(?:^|\r?\n)--(.+?)--[ \t]*(?:\r?\n)?$/.exec(text);
    return trailing ? isMultipartWithBoundary(text, trailing[1]) : false;
}

// NDJSON: two or more non-empty lines, every one a JSON composite.
//
// TWO or more, because one line that parses as JSON is just a JSON body -- and
// a body of `"REDACTED"` is one line that parses. Composites rather than any
// JSON value, because a stream of bare scalars is not a document either.
//
// `.every` IS LOAD-BEARING, and is not to be confused with the inert line
// count documented below. Weakened to `.some`, a single valid JSON line would
// vouch for every other line beside it, so a placeholder line sitting next to
// a real JSON line would clear -- a plausible hand edit, and exactly what this
// gate exists to catch. It is pinned by fixtures.
//
// HONEST NOTE ON THE LINE COUNT: mutation testing showed `>= 2` cannot change
// any verdict, because the text is trimmed before it gets here, so a body with
// one non-empty line IS that line and the composite-JSON rule ahead of this one
// has already cleared it. The clause is kept because it is the correct
// DEFINITION of NDJSON and this function is judged on its own terms, not on its
// position in the chain -- but it is inert, no test pins it, and it is
// documented here rather than left looking load-bearing. The composite
// requirement on each line is NOT inert and is pinned.
// 13 of the 14 NDJSON bodies in the sample declared `text/plain`, so this
// never consults the mimeType.
function isNdjsonBody(text) {
    const lines = text.split(/\r?\n/).filter((line) => line.trim() !== '');
    return lines.length >= 2 && lines.every((line) => hasCompositeJsonRoot(line.trim()));
}

// XML, and NOTHING MORE THAN THAT. This answers "does this belong to the
// markup grammar", not "is this valid XML": no parser, no well-formedness
// check, no entity or namespace resolution. A gate that tried to validate
// would reject real documents for reasons that have nothing to do with whether
// a body was replaced by a placeholder.
//
// WHY IT IS HERE despite not occurring once in 755 sampled bodies. The sample
// is three modern social providers, JSON and form-urlencoded by house style;
// that is evidence about which providers were sampled, not evidence about XML.
// This is an UPSTREAM TEMPLATE that ships to arbitrary consuming projects, and
// a consumer wrapping a SOAP or XML-RPC API would meet a gate firing on 100%
// of their traffic -- #297 failure mode 4 in its purest form, where noise
// destroys a gate's authority and the operator's rational response is to
// disable it, losing the sentinel detection this whole gate exists to provide.
// Omitting a wire grammar from a predicate whose rule is "belongs to a wire
// grammar" is an incomplete list, not a narrowing justified by measurement.
//
// The test is that the ROOT ELEMENT IS CLOSED. That is what separates a
// document from a lone angle-bracketed token: `<redacted>`, `<redacted:body>`
// and `<redacted=x>` all open something that never closes, and the last does
// not even parse as a tag. Anchoring at both ends also keeps this linear --
// a lazy scan for a closing tag that is not there is quadratic on a body that
// may run to hundreds of KB.
//
// KNOWN LIMITS, both accepted and both pinned in the suite.
//
// FALSE POSITIVE: a document whose root is self-closing (`<a/>`), which
// carries a comment or processing instruction after the root, or which opens
// with a DOCTYPE rather than an XML declaration, is not recognised -- only
// `<?xml ... ?>` is skipped before the root is looked for. All are rare as a
// REQUEST body, and the cost is a report an operator dismisses in a glance.
// Each is pinned as a fixture asserting current behaviour.
//
// FALSE NEGATIVE, and this is the one that costs something: a placeholder
// written AS a well-formed element -- `<REDACTED>body was removed</REDACTED>`
// -- belongs to the markup grammar and is cleared. That is the price of
// recognising XML at all, and it is not payable by tightening the recogniser:
// no structural test separates that document from a real one-element body,
// because there is no structural difference. It is the same trade every
// recogniser here makes (`body=redacted` is a valid form pair too), and the
// alternative -- firing on 100% of a SOAP consumer's traffic -- is worse by
// the margin that decided this gate's design.
const XML_OPENING_TAG = /^<([A-Za-z_][A-Za-z0-9_.:-]*)(?:\s[^>]*)?>/;

function isXmlBody(text) {
    let rest = text;
    if (rest.startsWith('<?xml')) {
        const close = rest.indexOf('?>');
        if (close < 0) return false;
        rest = rest.slice(close + 2).trim();
    }
    const opening = XML_OPENING_TAG.exec(rest);
    return opening ? rest.endsWith(`</${opening[1]}>`) : false;
}

// BASE64 TEXT (#166): RFC 4648 section 4 base64, read forwards or backwards,
// at least 128 characters long, not a mask, and DECODING TO A BODY -- strict
// UTF-8 that one of the five grammars above recognises.
//
// WHY IT IS HERE. A feature-flag SDK POSTs its request as `text/plain`: the
// base64 of its JSON document with the characters of the base64 REVERSED. The
// gate reported every such body as a placeholder, and the catalogue pass for
// that capture took them out of the reference to get past it -- the hollow
// reference this gate exists to prevent, reached from the other side.
//
// MEASURED, counts only, over every capture on the dev box (4 captures, 2
// providers, raw.har and scrubbed.har each) and every committed reference:
//
//   | Corpus                      | Bodies | JSON | Form | Multipart | Rejected |
//   |-----------------------------|--------|------|------|-----------|----------|
//   | raw.har (4)                 |    421 |  389 |   16 |         1 |       15 |
//   | scrubbed.har (4)            |    421 |  389 |   15 |         1 |       16 |
//   | capture-dir references (7)  |      4 |    3 |    1 |         0 |        0 |
//   | committed references (22)   |     81 |    0 |   81 |         0 |        0 |
//
//   Of the 15 raw bodies rejected:
//   | Shape                                              | Count | Length   |
//   |----------------------------------------------------|-------|----------|
//   | RFC 4648 base64, forwards (no `=` at all)          |    13 | 840-1064 |
//   | RFC 4648 base64 read backwards (`=` at the FRONT)  |     2 |      836 |
//   | unpadded base64 of a length not a multiple of 4    |     0 |          |
//   | URL-safe alphabet (RFC 4648 section 5)             |     0 |          |
//   | line-wrapped, or anything else                     |     0 |          |
//
//   What they decode to: 0 of 15 decode to a recognised grammar as sent; 12
//   decode to a JSON document read backwards (the SDK's mode, declared
//   `text/plain`) and are RECOGNISED; 3 decode to binary either way (another
//   endpoint, `application/octet-stream`) and are REPORTED, as before #166.
//   Of the 16 scrubbed rejections, 11 are recognised the same way, 1 is the
//   binary payload, and 4 are base64 or form bodies the SCRUB had put spaces
//   into -- corrupted, so reported, and correctly. A fifth capture taken
//   while this was under review adds 4 recognised and 1 binary.
//
// RECOGNISED ONLY WHEN IT DECODES TO A BODY, and this is the third version.
// The first two recognised the ENCODING alone (any byte string, then any
// text), reasoning that an encrypted payload is still a payload. An
// independent review then measured what that cost: binary, a length-prefixed
// frame (gRPC-web-text), UTF-16, Latin-1, a document with one control
// character, base64 of base64 -- every one cleared by gate 7 and read by no
// secret gate, every one reported before #166. That was the third member of
// one set, "base64 the gate accepts but cannot read", and the third member is
// where SKILL.md says to stop narrowing and restrict the language instead. So
// a reading must decode to strict UTF-8 that one of the five grammars above
// recognises (a decoded FORM body must also carry a real value): gates 2-5
// and 7 then treat the decoded body as they treat the SAME PLAIN BODY -- gate
// 1's inline truncation-marker check reads only the OUTER text, see KNOWN
// LIMITS -- and EXACTLY ONE LAYER is decoded. An encoding inside the decoded
// body -- in a field, a name, a value, a JSON string, an XML element or a
// multipart part -- is not decoded, as it is not inside a plain body on main.
// A decoded text that is ONE BARE ENCODING is not recognised: unpadded it is
// in none of the five, padded it is a form body of names only (see
// `isReadableDecodedBody`; review round 4 found the padded case open). An
// encoding with a suffix, a second encoding or a second field that leaves a
// form field with a real value IS a body, and its inner layer goes unread --
// see KNOWN LIMITS. What this costs is the
// 3 binary bodies, reported as they were before #166 -- a cataloguer leaves
// such an entry out of the reference and describes it in an Observed row.
//
// BACKWARDS, because the measurement says so: forwards alone leaves 2 of the
// SDK's 12 bodies reported, so the gate keeps firing on one body in six of
// ordinary traffic. Read backwards only when the text OPENS with its padding,
// which is the one shape reversal produces that forwards cannot read; reversing
// unpadded base64 is still unpadded base64. Padding at both ends is neither.
//
// THE FLOOR IS LOAD-BEARING, and it is the only thing that can be. Every
// alphanumeric string whose length is a multiple of four IS well-formed
// base64 -- `REDACTED`, `SCRUBBED`, `REDACTEDBODY` -- so no structural test
// tells a short all-letter sentinel from a short encoding. Length does:
//
//   | Shape                                                     | Length |
//   |-----------------------------------------------------------|--------|
//   | the sentinel behind #358, REDACTED_FORM_URLENCODED_BODY   |     29 |
//   | sanitize-har hex32 fake (base64 alphabet)                 |     32 |
//   | sanitize-har hex64 fake (base64 alphabet, the longest)    |     64 |
//   | longest base64-alphabet shape the hollow-body generator   |        |
//   |   in har-hollow-request-body.test.js (property A) can emit |    123 |
//   | FLOOR                                                     |    128 |
//   | shortest real base64 body measured                        |    836 |
//
// 128 characters is 96 encoded bytes: twice the longest base64-alphabet value
// this pipeline writes, past every sentinel shape its tests generate, and
// well short of the shortest real body. Short real base64 below it IS
// reported -- a false positive on a report path costs one look at the file.
//
// NOT A MASK. Past the floor, the natural placeholder is a length-preserving
// MASK -- `XXXX...` or `REDACTEDREDACTED...` over the body it replaced -- and
// that is well-formed base64 too. A mask need not be a PURE repeat: one that
// keeps the original's last quantum, its padding, or a short label in front
// (`REDACTED` x20 + `BODY`, `AB` x63 + `AC`, `AAAA...A==`) has no period at
// all, and an independent review found a pure-period check cleared all three.
// What they share is that ONE REPEATED UNIT reaches almost all of the text
// from one end. So the guard asks how far a unit repeated at least twice runs
// from the start, and from the end, and reports a text where either run
// covers at least 90% of it.
//
// That is a measure of reach, not a count of anything in the text, and the
// threshold sits where it does for two reasons. At the 128-character floor,
// 90% leaves 12 characters outside the unit -- room for a kept last quantum
// plus padding, or a label as long as `REDACTEDBODY` -- and the allowance
// grows with the length. And real traffic does not come close: over the 16
// raw and 12 scrubbed base64 bodies measured, the longest such run from either
// end is 0 characters (neither the first two nor the last two characters are
// alike), so the margin is the whole range.
//
// WHAT THE GUARD STILL DOES, now that the decode does most of the work. The
// fills a tool writes -- `XXXX...`, `REDACTEDREDACTED...`, `AAAA...` over
// zero bytes -- decode to binary and are reported by the decode rule alone.
// The guard is what reports a fill whose unit happens to decode to a GRAMMAR
// FRAGMENT: `YT1i` is `a=b`, and `a=b` repeated is a one-field form body.
//
// KNOWN LIMIT: a fill whose single-unit run from either end stays under 90%
// AND whose decoding is a body is cleared -- a multi-unit fill of form
// fragments, say, or one behind a label longer than a tenth of the text.
// Finding the longest run anywhere is a harder problem than a linear gate
// should carry, and on a report path the shapes left are deliberate
// constructions rather than what a fill tool writes.
//
// DECODED FOR THE SECRET GATES (#166 review). Recognising base64 widened gate
// 7: before, such a body failed it, and that failure was the only thing
// keeping a base64 body out of a committed reference -- the SCRUB DOES NOT
// DECODE BASE64 REQUEST BODIES, so a password or token inside one survives
// scrubbing untouched. `base64TextReadings` hands verify-har-reference.js
// every text reading of every body that is exactly encoder output, with no
// floor and no mask check, and gates 2-5 run over each: measured, the SDK's
// 15 decoded bodies across four scrubbed captures (the 11 above plus 4 in the
// capture taken during review) fail there, one blocking finding each, a
// credential name (`statsigMetadata.sessionID`) in the clear. Binary returns
// no reading: opaque, and reported by gate 7 instead.
//
// NEVER GATED ON THE MIMETYPE: the measured bodies declared `text/plain` and
// `application/octet-stream`, and a hand-edited reference may declare nothing.
//
// KNOWN LIMITS, pinned in the suite. Line-wrapped (MIME, RFC 2045) base64 and
// the URL-safe alphabet are reported: neither occurred once, and the URL-safe
// alphabet adds `-` and `_`, the separators a hand-written sentinel is spelled
// with. Nor are they DECODED: the secret scan reads standard-alphabet,
// unwrapped encoder output only, so such a body reaches no secret gate -- and
// a PADDED URL-safe body is cleared by the form grammar and read by nothing,
// as on main. A placeholder of 128+ characters of the base64 alphabet that is
// not a mask AND decodes to a body is cleared -- the price of recognising
// base64 at all, the same trade XML makes for
// `<REDACTED>body was removed</REDACTED>`.
//
// KNOWN LIMIT, GATE 1 READS THE OUTER TEXT: the inline truncation-marker
// check (`[... body truncated ...]`) runs on the request body as committed,
// never on its decoding, so a marker inside a base64 body is not found. Main's
// gate 7 reported such a body when its outer encoding was unpadded or read
// backwards; here it is recognised.
//
// KNOWN LIMIT, ONE LAYER (review round 5): a decoded body that is an encoding
// with a suffix, a second encoding or a second field that leaves a form field
// with a real value is recognised, and the encoding inside it is not read: a
// suffix (`<b64>==--<hex>`, `<b64>=.<sig>`, `<b64>==;v=1`, and an unpadded
// `<b64>;v=1` through the suffix's own `=`), a second encoding
// (`<b64>==<b64>==`, `<b64>=<b64>=`, `<b64>==,<b64>==`, one per line), or a
// second field (`<b64>==&b=1`). Not every shape beside an encoding does this;
// these do. Each was reported on main, by gate 7, when its outer encoding is
// unpadded or read backwards (a padded outer was already cleared by main's
// form grammar), and is cleared here with its inner layer unread -- the same
// exposure as the plain form body `sig=<b64>&v=1`, which main clears too. No
// clean tightening tells them from a real form body that carries a token in a
// field; one fixture pins the current behaviour as a known limit, not as
// correct.
//
// OVERLAP WITH THE FORM GRAMMAR, stated so nobody goes looking for it: base64
// with an `=` after its first character already reads as a form pair (`QQ==`
// is a field `QQ` with the value `=`) and is cleared before this recogniser is
// consulted -- the form grammar's existing price. So in the chain, this
// recogniser decides only base64 with no padding and base64 that opens with
// it, and a PADDED base64 body that decodes to binary is still cleared, by the
// form grammar, exactly as before #166 (measured: 1 raw body). The secret scan
// still reads every padded body that is standard-alphabet, unwrapped encoder
// output and decodes to text. Tightening the FORM
// grammar instead -- no raw `=` inside a value -- was measured (0 of 125 bodies
// the form grammar decides carry one) and not taken: one pad gives an EMPTY
// value, so it would have left both the one-pad nested case and that measured
// body where they are, at the price of reporting every client that sends
// `sig=abc==` unencoded. Its own definition is
// pinned directly as well, so a reordering of the chain cannot quietly change
// what it means.
const BASE64_MIN_LENGTH = 128;
const MASK_REACH = 0.9;

// Exactly what an RFC 4648 encoder writes for SOME byte string: the section 4
// alphabet, padded to a multiple of four with `=` only at the end, pad bits
// zero (section 3.5). The round trip is the whole check, and deliberately the
// only one -- Node's decoder is lenient (it skips whitespace, takes the
// URL-safe `-` and `_`, ignores pad bits and stops at an interior `=`), but
// its ENCODER writes none of those, so any of them makes the two differ. A
// separate alphabet regex in front of it was measured inert by mutation: it
// could be loosened every way it was tried and no verdict moved.
function isEncoderOutput(text) {
    return Buffer.from(text, 'base64').toString('base64') === text;
}

const reverse = (text) => text.split('').reverse().join('');

// The longest run from one END of the text that is one unit repeated at least
// twice, the last copy perhaps cut short: the largest L whose smallest period
// -- L minus its longest border, from the prefix function -- is at most L / 2.
// `fromEnd` reads the text right to left by index rather than reversing a
// copy, and the caller lends the border buffer, so both directions cost one
// linear pass over one shared array.
function longestRun(text, fromEnd, border) {
    const n = text.length;
    const at = fromEnd ? (i) => text.charCodeAt(n - 1 - i) : (i) => text.charCodeAt(i);
    let longest = 0;
    border[0] = 0;
    for (let i = 1, k = 0; i < n; i++) {
        const c = at(i);
        while (k > 0 && c !== at(k)) k = border[k - 1];
        if (c === at(k)) k++;
        border[i] = k;
        if (2 * (i + 1 - k) <= i + 1) longest = i + 1;
    }
    return longest;
}

// A mask: one repeated unit reaches MASK_REACH of the text from either end.
function isMask(text) {
    const border = new Int32Array(text.length);
    const reach = Math.max(longestRun(text, false, border), longestRun(text, true, border));
    return reach >= MASK_REACH * text.length;
}

// Every way the text is exactly encoder output: forwards, and -- unless it
// ends in `=`, which only the forward reading can place -- backwards. UNPADDED
// base64 is encoder output in BOTH directions, because reversing it moves no
// `=`, so it yields two readings and the caller learns which one is text.
//
// The alphabet test in front is a PRE-FILTER, not a rule: the round trip
// already rejects every character it rejects, so it cannot change a verdict.
// It is there because the secret scan asks this of EVERY request body, and a
// several-hundred-KB JSON body should cost one character, not a decode.
const BASE64_ALPHABET = /^[A-Za-z0-9+/=]+$/;

function readings(text) {
    if (!BASE64_ALPHABET.test(text)) return [];
    const found = [];
    if (isEncoderOutput(text)) found.push({ encoded: text, reading: 'forwards' });
    if (!text.endsWith('=')) {
        const backwards = reverse(text);
        if (isEncoderOutput(backwards)) found.push({ encoded: backwards, reading: 'backwards' });
    }
    return found;
}

// What an encoding decodes to, if it is TEXT: strict UTF-8 and no C0 control
// character other than tab, line breaks, vertical tab and form feed. Anything
// else -- binary, a length-prefixed frame, UTF-16 (a NUL after every letter),
// Latin-1 -- is opaque to every text gate, and returns null.
const BINARY_CONTROL = /[\u0000-\u0008\u000e-\u001f\u007f]/;

function decodeText(encoded) {
    let decoded;
    try {
        decoded = new TextDecoder('utf-8', { fatal: true })
            .decode(Buffer.from(encoded, 'base64'));
    } catch {
        return null;
    }
    return BINARY_CONTROL.test(decoded) ? null : decoded;
}

// THE SCAN DECODER: every reading of a body that is exactly encoder output and
// decodes to text, as `{ text, reading }`. No floor and no mask check -- those
// decide what gate 7 RECOGNISES, never what the secret gates READ: a 112-
// character padded login body is cleared by the form grammar and is under the
// floor, and its password must be found all the same. verify-har-reference.js
// runs gates 2-5 over each of these.
function base64TextReadings(text) {
    const found = [];
    for (const { encoded, reading } of readings(text)) {
        const decoded = decodeText(encoded);
        if (decoded !== null) found.push({ text: decoded, reading });
    }
    return found;
}

// The five structural grammars, as a plain body is judged.
function isStructuredBody(text, mimeType) {
    return hasCompositeJsonRoot(text)
        || isFormUrlEncodedBody(text)
        || isMultipartBody(text, mimeType)
        || isNdjsonBody(text)
        || isXmlBody(text);
}

// A form body at least one of whose fields carries a REAL value: not nothing,
// and not a run of `=`.
//
// ONE BARE padded encoding parses as a form body of names only -- `QQ==` is a
// field `QQ` valued `=`, `QQ=` a field valued nothing, and a prefix (`v1:QQ=`)
// only renames the field -- so this is what stops base64 of one padded
// encoding (in either alphabet, either reading, behind a prefix, or nested
// again) passing as base64 of a body (review round 4). A suffix, a second
// encoding or a second field that leaves a form field with a real value makes
// it a body; that is the one-layer limit above. It is not applied to a PLAIN
// body, where `token=` is a real minimal form body and stays one; and it asks
// for one real value, not every one, so an empty field beside a valued one is
// a body.
const REAL_VALUE = /[^=]/;

function formCarriesAValue(text) {
    return text.split('&').some((part) => isFormPair(part) && REAL_VALUE.test(part.slice(part.indexOf('=') + 1)));
}

// What a DECODED base64 body must be for gate 7 to recognise it: a body under
// the five grammars -- base64 is not among them, so one bare unpadded encoding
// is in none -- and, when it is a body only as FORM, one with a real value,
// which one bare padded encoding never has. Together: a decoded text that is
// a single encoding, padded or not, is not recognised. A decoded text that is
// an encoding with a suffix, a second encoding or a second field leaving a
// form field with a real value is a body, and gates 2-5 and 7 treat it as
// they treat the same plain body -- one layer, no further (KNOWN LIMIT, ONE
// LAYER).
function isReadableDecodedBody(text) {
    return hasCompositeJsonRoot(text)
        || isMultipartBody(text)
        || isNdjsonBody(text)
        || isXmlBody(text)
        || (isFormUrlEncodedBody(text) && formCarriesAValue(text));
}

// THE RECOGNISER'S READING, built on the scan decoder's verdict rather than a
// parallel test, so the two cannot disagree: at least the floor, not a mask,
// and a reading whose decoded text is a body under the five grammars. Whatever
// this returns, `base64TextReadings` returns too, so the secret gates always
// read what gate 7 recognised. The mask reach is the same in either direction,
// so the text is measured as given.
function decodeBase64Body(text) {
    if (text.length < BASE64_MIN_LENGTH) return null;
    const texts = base64TextReadings(text);
    if (texts.length === 0 || isMask(text)) return null;
    return texts.find((r) => isReadableDecodedBody(r.text.trim())) || null;
}

function isBase64Body(text) {
    return decodeBase64Body(text) !== null;
}

function bodyCarriesPayloadStructure(text, mimeType) {
    return isStructuredBody(text, mimeType) || isBase64Body(text);
}

// A DECLARED binary type (Multiplex #382). Google Photos' web client POSTs
// protobuf bytes as `application/binary`; uploads go as `image/*`, `video/*`
// or `application/octet-stream`. The label alone proves nothing -- a JSON
// document sent as octet-stream is still JSON -- so this only says what the
// sender CLAIMED. `isUnreadableBinaryBody` pairs it with "belongs to no
// grammar" before anything acts on it.
const BINARY_TYPES = new Set([
    'application/binary', 'application/octet-stream',
    'application/protobuf', 'application/x-protobuf', 'application/x-protobuffer',
    'application/vnd.google.protobuf', 'application/grpc', 'application/grpc+proto',
    'application/grpc-web', 'application/grpc-web+proto',
]);

function isBinaryMimeType(mimeType) {
    if (typeof mimeType !== 'string') return false;
    const base = mimeType.split(';')[0].trim().toLowerCase();
    return BINARY_TYPES.has(base) || /^(image|video|audio)\//.test(base);
}

// A body the sender declared binary AND that belongs to no wire grammar: the
// bytes of a photo or a protobuf message, which no secret gate can read. The
// scrub drops such a body and records the #442 descriptor in its place.
function isUnreadableBinaryBody(text, mimeType) {
    return typeof text === 'string' && text.trim() !== '' &&
        isBinaryMimeType(mimeType) && !bodyCarriesPayloadStructure(text, mimeType);
}

module.exports = {
    isBinaryMimeType,
    isUnreadableBinaryBody,
    hasCompositeJsonRoot,
    isFormUrlEncodedBody,
    isMultipartBody,
    isNdjsonBody,
    isXmlBody,
    isBase64Body,
    decodeBase64Body,
    base64TextReadings,
    bodyCarriesPayloadStructure,
};
