#!/usr/bin/env node
/**
 * har-secrets.js -- the key-name half of the scrub.
 *
 * These are secrets by IDENTITY, not by shape: short, non-hex, non-JWT values
 * that no pattern matches, so they have to be redacted by the name they
 * travel under. Shared by the scrubber (which redacts them) and the verifiers
 * (which fail when one is still readable).
 *
 * This list is necessary and not sufficient. It can only ever cover names
 * somebody anticipated -- see har-literals.js for the second control that
 * covers the same value appearing under a name nobody knew about.
 */

'use strict';

const {
    isPlausibleSecretValue,
    decodeNestedJson,
    transformEncodedParams,
} = require('./har-literals.js');
const harPolicy = require('./har-policy.js');
const { transformNested, looksFormEncoded } = require('./har-nested.js');

// Request-signing / CSRF-adjacent body & query parameters, session cookies
// too short to trip the 16-character cookie-value heuristic, and the headers
// that carry app credentials.
//
// The names are DATA and live in `har-policy.default.json`, so the scrubber,
// both verifiers and a consuming project all read one list. These two Sets are
// the default view of it, for callers that have no merged policy in hand; a
// caller that does passes it and gets the project's additions and vetoes.
const DEFAULT_POLICY = harPolicy.loadDefaultPolicy();
const KNOWN_SECRET_FIELD_NAMES = new Set(DEFAULT_POLICY.secretFields.map((n) => n.toLowerCase()));
const KNOWN_SECRET_HEADER_NAMES = new Set(DEFAULT_POLICY.secretHeaders.map((n) => n.toLowerCase()));

/**
 * True when `value` is one of the scrubber's own redaction markers.
 *
 * The bug this replaces: `['redacted-', '<'].some((p) => value.startsWith(p))`
 * -- case-sensitive, so a value of literally `REDACTED`, the most obvious
 * spelling of "already handled" there is, was reported as a live credential.
 * Noise of that kind is not cosmetic: it is what destroyed the gate's
 * authority, and an ignored gate is how the three real leaks survived a run
 * that produced 1134 findings.
 *
 * Deliberately anchored, never a substring test. `myredacted-token` is not a
 * redaction, and treating it as one would be a hole rather than a cleanup.
 */
const SENTINEL_RE = /^(?:<[^<>]*>|redacted(?:[-_:]\S*)?|\[redacted\]|\*{3,})$/i;

/**
 * A cookie value split into its wire FORM and its value (issue #165).
 *
 * RFC 6265: `cookie-value = *cookie-octet / ( DQUOTE *cookie-octet DQUOTE )`,
 * and a cookie-octet is never a DQUOTE. So exactly one matching pair, with no
 * DQUOTE between them, is the quoted form; anything else -- a lone leading or
 * trailing quote, a quote in the middle -- is an opaque value and is returned
 * whole, unquoted.
 *
 * The quotes are form, not value: the scrub records and replaces the INNER
 * value and writes the fake back inside the same quotes. Recording them as
 * part of the value is how the substitution sweep came to match a JSON string
 * literal -- delimiters included -- wherever the inner value was echoed in a
 * JSON body, and wrote `"key":redacted-<hex>`.
 *
 * Here, beside the gate's sentinel test, which has to read the one quoted form
 * the scrubber then writes (`QUOTED_COOKIE_FAKE_RE`).
 *
 * @returns {{inner: string, quoted: boolean}}
 */
function cookieValueParts(value) {
    if (typeof value === 'string' && value.length >= 2 && value[0] === '"'
        && value[value.length - 1] === '"' && !value.slice(1, -1).includes('"')) {
        return { inner: value.slice(1, -1), quoted: true };
    }
    return { inner: value, quoted: false };
}

/**
 * The cookies of a `Set-Cookie` header value, with the joins between them
 * (issue #178).
 *
 * A HAR keeps several Set-Cookie headers of one response as ONE header and
 * joins their values: Chrome with `\n` (`\r\n` seen too), some producers with
 * `, `. Reading the joined value as one cookie scrubbed the first pair and
 * took every later cookie for an attribute of it.
 *
 * The comma join is told apart from the commas a cookie legitimately carries
 * by its GRAMMAR, not by counting: a join is a comma, whitespace, then the
 * next cookie's `name=`. `Expires=Wed, 21 Oct ...` has a date after its
 * comma, never `token=`, and a cookie-octet is never whitespace (RFC 6265), so
 * a compliant value cannot hold `, name=`.
 *
 * @returns {string[]} cookies at even indexes, the joins at odd ones, so
 *   `.join('')` gives the value back byte for byte.
 */
const SET_COOKIE_JOIN_RE = /(\r?\n|,[ \t]+(?=[^\s;,=]+=))/;
function splitSetCookie(value) {
    return value.split(SET_COOKIE_JOIN_RE);
}

/**
 * Each `name=value` cookie pair of a `Cookie` header (every `;` segment) or of
 * a `Set-Cookie` header (the first segment of each joined cookie -- the rest
 * are attributes). Shared by the gate, which must read the pairs the scrub
 * rewrites.
 *
 * @returns {{name: string, value: string}[]} name and value trimmed
 */
function cookieHeaderPairs(value, setCookie) {
    if (typeof value !== 'string') return [];
    const cookies = setCookie ? splitSetCookie(value).filter((_, i) => i % 2 === 0) : [value];
    const pairs = [];
    for (const cookie of cookies) {
        const segments = cookie.split(';');
        for (const segment of setCookie ? segments.slice(0, 1) : segments) {
            const eq = segment.indexOf('=');
            if (eq < 0) continue;
            pairs.push({ name: segment.slice(0, eq).trim(), value: segment.slice(eq + 1).trim() });
        }
    }
    return pairs;
}

// The ONE quoted value the scrubber writes: a DQUOTE-wrapped cookie's fake,
// `"redacted-<24 hex>"` (#165). The fake's spelling is `fakeFor('cookie', ...)`
// in sanitize-har.js, which requires this module and so cannot be required by
// it; har-secrets-value.test.js holds the two together against the real fake.
const QUOTED_COOKIE_FAKE_RE = /^"redacted-[0-9a-f]{24}"$/;

function isRedacted(value) {
    if (typeof value !== 'string') return false;
    const v = value.trim();
    // A DQUOTE-wrapped cookie keeps its quotes around the fake, so the gate
    // must read the scrubber's own quoted fake as a redaction -- or it reports
    // it under a secret cookie name and the floor blunts a value that was
    // already clean. Only THAT spelling, though: a quoted `<...>`, `***` or
    // `redacted...` is not something the scrubber writes, and accepting every
    // sentinel in quotes would hand a live value arriving in that shape a pass.
    return SENTINEL_RE.test(v) || QUOTED_COOKIE_FAKE_RE.test(v);
}

function secretFieldNames(policy) {
    if (!policy || !Array.isArray(policy.secretFields)) return KNOWN_SECRET_FIELD_NAMES;
    return new Set(policy.secretFields.map((n) => n.toLowerCase()));
}

function secretHeaderNames(policy) {
    if (!policy || !Array.isArray(policy.secretHeaders)) return KNOWN_SECRET_HEADER_NAMES;
    return new Set(policy.secretHeaders.map((n) => n.toLowerCase()));
}

function isKnownSecretField(key, policy) {
    return typeof key === 'string' && secretFieldNames(policy).has(key.toLowerCase());
}

// A multipart field puts its name in a Content-Disposition header and its
// value on its own line after a blank line:
//
//   ------Boundary
//   Content-Disposition: form-data; name="lsd"
//
//   AVliveCsrfToken123
//   ------Boundary--
//
// So neither `name=value` nor `"name":"value"` matches, and the tokens on the
// name list are short and non-hex by nature -- that is why they are on a name
// list at all -- so no shape pattern catches them either. Without this the
// value survives the scrub AND every verifier: a silent bypass, which is
// worse than no scrub, because the file looks checked.
// Parsed by splitting on the body's OWN declared boundary, not by scanning for
// the next line that happens to start with `--`. A lazy "stop at the first
// `\n--`" match truncates on a value that contains such a line -- wrapped
// base64 routinely does -- leaving the tail of the real secret in the clear;
// and because the scrubber and the detector share one definition, neither
// notices. Anchoring on the declared boundary removes both blind spots.
const NAME_ATTR_RE = /\bname="((?:[^"\\]|\\.)*)"/i;

// The opening delimiter is the first line that starts with `--`, ANYWHERE in
// the body -- not necessarily the first line. A leading CRLF or a MIME
// preamble (legal per RFC 2046) is enough to push it down, and keying off
// line one meant one odd leading byte blinded the control for the entire
// body, in the scrubber and the detector alike. Failing closed on a whole
// request body is a worse shape of bug than mis-parsing one field.
// KNOWN LIMITATIONS -- accepted, not oversights. This is a split heuristic,
// not a MIME parser, and closing these properly means writing one:
//
//  1. The delimiter is the first `--` line found. A preamble or an earlier
//     field whose value contains a line consisting only of `--...` would be
//     picked instead, mis-scoping the split for that body.
//  2. A boundary token that also occurs inside a field value over-segments
//     the split.
//
// Both need an uncommon body shape and fail toward a missed redaction in one
// body, which the literal-value and shape controls still cover. If either
// starts showing up in real captures, replace this with a real parser rather
// than adding another heuristic on top.
const DELIMITER_LINE_RE = /^(--[^\r\n]+?)[ \t]*$/m;

function detectBoundary(text) {
    const match = DELIMITER_LINE_RE.exec(text);
    if (!match) return null;
    const delimiter = match[1];

    // A boundary token may itself end in `-` (RFC 2046 allows it), so a
    // trailing `--` cannot be assumed to be the closing marker. Only strip it
    // when the shorter string is what the rest of the body actually uses --
    // which is the case when we happened to find the CLOSING delimiter first.
    if (delimiter.endsWith('--')) {
        const withoutClosing = delimiter.slice(0, -2);
        // CRLF first: RFC 2046 mandates it around delimiters, so a check for
        // the bare-LF spelling alone would never fire on a real capture and
        // this branch would silently never run.
        if (withoutClosing.length > 2
            && (text.includes(withoutClosing + '\r\n') || text.includes(withoutClosing + '\n'))) {
            return withoutClosing;
        }
    }
    return delimiter;
}

/**
 * Visit each multipart field whose name is a known secret.
 *
 * `replacer(name, value)` returns a replacement value, or null/undefined to
 * leave it alone (which is how a detector uses this without mutating).
 * Returns the rewritten text.
 *
 * `options.includeRedacted` decides what happens to a value that LOOKS like a
 * redaction marker, and the right answer differs by caller:
 *
 *   * a DETECTOR (the default, false) skips it. Reporting our own sentinel is
 *     the noise that destroyed the gate's authority.
 *   * a SCRUBBER passes true. It is looking at data it has not replaced yet,
 *     and a live credential that arrives already looking masked --
 *     `REDACTED_FOR_PRIVACY...`, `<token>`, `***` -- is still a live
 *     credential. Skipping it on its shape is a bypass the upstream controls.
 *
 * A scrubber that must not re-replace its OWN output distinguishes it by
 * identity (did I emit this value?), never by shape.
 */
function replaceMultipartSecretFields(text, replacer, policy, options) {
    const includeRedacted = !!(options && options.includeRedacted);
    // `fieldTest(name)`, when given, chooses the parts instead of the secret
    // list -- the harvest's key test (#197). Every non-empty value of a chosen
    // part is offered: a harvest field is chosen by name, whatever its value.
    const fieldTest = options && typeof options.fieldTest === 'function' ? options.fieldTest : null;
    if (typeof text !== 'string' || !text.includes('Content-Disposition')) return text;

    const boundary = detectBoundary(text);
    if (!boundary) return text;

    // Split on the declared boundary. The delimiters are preserved by
    // rebuilding with the same separator, so an untouched body is returned
    // byte-identical.
    const segments = text.split(boundary);
    for (let i = 0; i < segments.length; i++) {
        const segment = segments[i];
        const headerEnd = segment.search(/\r?\n\r?\n/);
        if (headerEnd < 0) continue;

        const headers = segment.slice(0, headerEnd);
        if (!/Content-Disposition/i.test(headers)) continue;
        const nameMatch = NAME_ATTR_RE.exec(headers);
        if (!nameMatch) continue;
        if (fieldTest ? !fieldTest(nameMatch[1]) : !isKnownSecretField(nameMatch[1], policy)) continue;

        const separator = /\r?\n\r?\n/.exec(segment.slice(headerEnd))[0];
        const valueStart = headerEnd + separator.length;
        // The value runs to the end of the segment; a trailing CRLF belongs to
        // the delimiter, not to the value. A final part with no closing
        // boundary still parses -- the segment simply ends at end of input.
        const rest = segment.slice(valueStart);
        const trailing = /\r?\n$/.exec(rest);
        const value = trailing ? rest.slice(0, rest.length - trailing[0].length) : rest;

        if (fieldTest ? value === '' : !isPlausibleSecretValue(value)) continue;
        if (!fieldTest && !includeRedacted && isRedacted(value)) continue;
        const replacement = replacer(nameMatch[1], value);
        if (replacement === null || replacement === undefined) continue;

        segments[i] = segment.slice(0, valueStart) + replacement + (trailing ? trailing[0] : '');
    }
    return segments.join(boundary);
}

function isKnownSecretHeader(name, policy) {
    return typeof name === 'string' && secretHeaderNames(policy).has(name.toLowerCase());
}

// A FORM-BODY-ONLY secret name (`at`, #280): secret as a field of a urlencoded
// REQUEST body and nowhere else. See csrf-form-fields.js for why it is not an
// ordinary secret name.
function formSecretFieldNames(policy) {
    const names = policy && Array.isArray(policy.formSecretFields)
        ? policy.formSecretFields : DEFAULT_POLICY.formSecretFields || [];
    return new Set(names.map((n) => n.toLowerCase()));
}

const URLENCODED_MIME_RE = /application\/x-www-form-urlencoded/i;

function decodeFormName(raw) {
    try { return decodeURIComponent(raw.replace(/\+/g, ' ')); } catch { return raw; }
}

/**
 * Visit each form-body-only secret field of one `request.postData`: a pair in
 * `params[]`, and a top-level field of `text` when the body is DECLARED
 * urlencoded (so a JSON body with an "at" key is not read as one).
 *
 * `replacer(name, value)` returns the replacement, or null/undefined to leave
 * it alone -- the scrubber rewrites through it, the gate reports through it,
 * so the two reach exactly the same fields. Empty values are never offered.
 * Mutates `postData` only where the replacer returns a value.
 */
function replaceFormSecretFields(postData, replacer, policy) {
    if (!postData || typeof postData !== 'object' || Array.isArray(postData)) return;
    const names = formSecretFieldNames(policy);
    if (names.size === 0) return;
    if (Array.isArray(postData.params)) {
        for (const p of postData.params) {
            if (!p || typeof p.name !== 'string' || typeof p.value !== 'string' || p.value === '') continue;
            if (!names.has(p.name.toLowerCase())) continue;
            const r = replacer(p.name, p.value, 'params');
            if (r !== null && r !== undefined) p.value = r;
        }
    }
    if (typeof postData.text === 'string' && URLENCODED_MIME_RE.test(String(postData.mimeType || ''))) {
        let changed = false;
        const parts = postData.text.split('&').map((part) => {
            const eq = part.indexOf('=');
            if (eq <= 0) return part;
            const name = decodeFormName(part.slice(0, eq));
            const value = part.slice(eq + 1);
            if (value === '' || !names.has(name.toLowerCase())) return part;
            const r = replacer(name, value, 'text');
            if (r === null || r === undefined) return part;
            changed = true;
            return `${part.slice(0, eq)}=${r}`;
        });
        if (changed) postData.text = parts.join('&');
    }
}

/**
 * True for a string worth splitting into percent-encoded `k=v` parameters.
 *
 * Without a percent escape there is nothing hidden -- the value is already on
 * the wire under a name the walk can see -- and a `; `-separated string is a
 * Cookie header, which has its own pairs in the HAR.
 *
 * The scrubber applies the same test before its own decode pass, and the two
 * MUST agree: the gate reporting less than the scrubber reaches is exactly how
 * a file gets labelled `(verified)` while carrying a credential -- the defect
 * this module's #378 change exists to close.
 *
 * So it is EXPORTED, and this is the canonical copy. `sanitize-har.js` still
 * carries a private one; that file already requires this module for
 * `isKnownSecretField`, so retiring its copy in favour of this export is a
 * one-line change whenever that file is next touched. Until then, a change to
 * either regex must be made to both -- nothing can detect the drift, because
 * neither copy imports the other.
 */
// RE-EXPORTED, not redefined (#454). The definition now lives beside the
// traversal that uses it, in `har-nested.js`, because a predicate is only half
// of a reach: the scrubber and this gate agreed about which strings were form
// bodies and still descended to different depths. Callers that want the
// predicate keep importing it from here.

/**
 * True when `value` under `name` is a credential still readable in the clear.
 *
 * Deliberately exempts values below the plausible-secret length: a verifier
 * that flags `client_mutation_id: "1"` or `actor_id: "0"` trains its readers
 * to ignore it, and an ignored gate is worse than no gate. Counters and
 * placeholders are not credentials.
 */
function isUnredactedSecret(name, value, policy) {
    if (!isKnownSecretField(name, policy) && !isKnownSecretHeader(name, policy)) return false;
    if (!isPlausibleSecretValue(value)) return false;
    return !isRedacted(value);
}

/**
 * Walk a parsed HAR for known secret names whose values are still readable,
 * descending into percent-encoded JSON parameters on the way -- a form body
 * carrying `variables=<encoded JSON>` hides tokens whose keys never appear in
 * the outer parameter list.
 *
 * `report(name, where, at)` receives the offending NAME, a human-readable
 * location label, and `{ keyPath, entryIndex, enclosing }` -- the same
 * structured location every other finding kind in the gate carries, so a
 * report can say which entry and which field rather than only which name.
 * It never receives the value: the value is what we are trying not to spread,
 * and a failure message that quotes it relocates the leak into the log.
 *
 * Shared by verify-scrub.js and verify-har-reference.js so both gate on
 * exactly the same definition of "readable credential".
 */
function walkForUnredactedSecrets(root, report, options) {
    // `policy` is optional and absent means the shipped defaults, so the
    // existing two-argument callers keep exactly today's behaviour. The
    // recursion state moved into a closure rather than trailing parameters:
    // an options bag that a caller could accidentally fill with a `where`
    // string is a bag that silently changes what the walk reports.
    const policy = options && options.policy;
    const onEntries = options && typeof options.onEntries === 'function' ? options.onEntries : null;
    const visited = new Set();

    // WHERE, not just WHAT (issue #529). The walk always knew the position it
    // was standing at; it just had no way to say so, because the only thing it
    // carried was the word `entry`. Every other finding kind in the gate
    // reports an `entryIndex` and a `keyPath`, so a known-secret finding that
    // reported neither left the operator to locate it by hand -- on the
    // capture that raised this, 75 findings in a 57 MB document.
    //
    // The key path is ENTRY-RELATIVE and the entry index separate, matching
    // what `har-shapes.js` already emits, so the two kinds read alike in one
    // report rather than each in its own dialect.
    //
    // `report(name, where, at)` keeps `where` a human-readable string in the
    // position it has always occupied, so the existing two-argument callers
    // are untouched. The structured pair arrives as a third argument a caller
    // may ignore.
    function describe(keyPath, entryIndex) {
        if (entryIndex === undefined) return keyPath || 'entry';
        return keyPath ? `entry ${entryIndex} ${keyPath}` : `entry ${entryIndex}`;
    }

    // Built only when a finding actually fires. This walk visits every string
    // in the document, and a capture is tens of megabytes of them -- a label
    // and a location object assembled per leaf would be pure garbage on the
    // overwhelmingly common path where nothing is reported.
    //
    // The path SEGMENTS are still built during the descent, because there is
    // no parent chain to walk back up: deferring them would mean allocating a
    // link object per node instead of a string, which is the same order of
    // garbage for a worse read. The cost is bounded by the number of
    // structural nodes, not by the bytes of text they hold.
    function emit(name, keyPath, entryIndex, suffix, enclosing) {
        const where = describe(keyPath, entryIndex) + (suffix || '');
        const at = { keyPath, entryIndex };
        if (enclosing) at.enclosing = enclosing;
        report(name, where, at);
    }

    function walk(node, keyPath, entryIndex) {
        if (node === null || typeof node !== 'object') return;
        if (visited.has(node)) return;
        visited.add(node);

        if (Array.isArray(node)) {
            node.forEach((item, i) => walk(item, `${keyPath}[${i}]`, entryIndex));
            return;
        }

        // HAR name/value pairs: headers, cookies, queryString, postData.params.
        if (typeof node.name === 'string' && typeof node.value === 'string'
            && isUnredactedSecret(node.name, node.value, policy)) {
            emit(node.name, keyPath, entryIndex);
        }
        // A cookie header carries its pairs in one string, so the pair check
        // above never saw them: a secret cookie that survived at the header
        // and nowhere else passed the gate (#178).
        if (typeof node.name === 'string' && typeof node.value === 'string') {
            const lname = node.name.toLowerCase();
            if (lname === 'cookie' || lname === 'set-cookie') {
                for (const pair of cookieHeaderPairs(node.value, lname === 'set-cookie')) {
                    if (isUnredactedSecret(pair.name, pair.value, policy)) {
                        emit(pair.name, keyPath, entryIndex, ` (${lname} header)`);
                    }
                }
            }
        }

        for (const key of Object.keys(node)) {
            const value = node[key];
            if (typeof value !== 'string') {
                // Crossing into `entries` restarts the path: from here down it
                // is relative to the entry, and the index is carried beside it.
                // Keyed on the NAME rather than on `log.entries` specifically,
                // because this walk is also handed entry-shaped fragments that
                // have no `log` above them.
                //
                // ONLY ABOVE THE FIRST ENTRY, though. Matching the name at any
                // depth would let a captured payload that happens to carry its
                // own `entries` key restart the numbering, and a finding inside
                // it would then be reported under a confidently WRONG entry and
                // path -- the same defect this reports exist to fix, arrived at
                // from the other side. `entryIndex === undefined` is true
                // exactly while nothing has claimed an entry yet.
                if (key === 'entries' && Array.isArray(value) && entryIndex === undefined) {
                    // A streaming caller (issue #34) holds no entries array: it
                    // hands the walk each entry as it reads it, at exactly the
                    // point the array would have been walked, so findings keep
                    // the order the whole-document walk gave them.
                    if (onEntries) {
                        onEntries((item, i) => {
                            // Nothing is shared between separately parsed
                            // entries, so remembering one entry's nodes past it
                            // would only hold the document this exists to avoid
                            // holding.
                            visited.clear();
                            walk(item, '', i);
                            visited.clear();
                        });
                        continue;
                    }
                    value.forEach((item, i) => walk(item, '', i));
                    continue;
                }
                const childPath = keyPath ? `${keyPath}.${key}` : key;
                // A form-body-only secret name (`at`, #280) is reported only
                // here, at the request body -- the same reach the scrubber's
                // `replaceFormSecretFields` call has.
                if (key === 'postData') {
                    replaceFormSecretFields(value, (name, v, where) => {
                        if (isPlausibleSecretValue(v) && !isRedacted(v)) {
                            emit(name, `${childPath}.${where}`, entryIndex, ' (form field)');
                        }
                        return null;
                    }, policy);
                }
                walk(value, childPath, entryIndex);
                continue;
            }
            const valuePath = keyPath ? `${keyPath}.${key}` : key;
            if (isUnredactedSecret(key, value, policy)) emit(key, valuePath, entryIndex);
            // A multipart body is one opaque string, so there is no structured
            // pair to walk -- detect the field in the text itself. The replacer
            // returns null, so this reports without mutating.
            replaceMultipartSecretFields(value, (name) => {
                emit(name, valuePath, entryIndex, ' (multipart field)');
                return null;
            }, policy);
            // Descend through every encoding layer inside this string.
            //
            // ONE TRAVERSAL, SHARED WITH THE SCRUBBER (issue #454). The gate
            // and `sanitize-har.js` each used to own a private descent, and
            // they did not descend equally: this one followed JSON at
            // unbounded depth while the scrubber's stopped at the first JSON
            // document by construction. So the gate reported secrets the
            // scrubber could not reach, and three real captures in one day
            // were refused for values both engines already had a rule for.
            //
            // Reporting MORE than the scrubber removes refuses good captures;
            // reporting LESS lets a file be labelled `(verified)` over a
            // credential (issue #378). Both are the same defect -- unequal
            // reach -- and only a shared traversal makes them equal by
            // construction rather than by two walks happening to agree.
            //
            // `transformNested` is used in VISITOR mode: the callback returns
            // its input unchanged, so this read-only gate cannot rewrite
            // anything even though the traversal it shares is able to.
            transformNested(value, (node) => {
                if (node.name && isUnredactedSecret(node.name, node.value, policy)) {
                    emit(node.name, valuePath, entryIndex,
                        ` (inside encoded '${node.name}')`, node.name);
                }
                // AT EVERY DEPTH, not just the top-level string. The walk this
                // replaced called the multipart detector at every level it
                // visited; running it only on the outer value narrowed the
                // gate, so a multipart field nested inside an encoded payload
                // -- a shape the old gate caught -- was certified clean.
                //
                // The scrubber's `scrubFlat` runs its multipart pass at every
                // depth, so today's pipeline removes such a value before the
                // gate sees it. That is not a reason to leave the gate blind:
                // `verify-har-reference.js` runs this same gate over files
                // this scrubber did not produce.
                replaceMultipartSecretFields(node.value, (name) => {
                    emit(name, valuePath, entryIndex,
                        ' (multipart field, nested)', node.name);
                    return null;
                }, policy);
                return node.value;
            }, {
                // A traversal that stopped early has not looked everywhere.
                // Staying silent about it is how a capped gate fails OPEN --
                // the D3 half of this issue, one layer further down.
                onDepthLimit: () => emit(
                    '<nesting deeper than MAX_DEPTH>', valuePath, entryIndex,
                    ' (traversal stopped at the depth limit)',
                ),
            });
        }
    }

    walk(root, '', undefined);
}

module.exports = {
    replaceFormSecretFields,
    KNOWN_SECRET_FIELD_NAMES,
    KNOWN_SECRET_HEADER_NAMES,
    cookieHeaderPairs,
    cookieValueParts,
    isKnownSecretField,
    isKnownSecretHeader,
    isRedacted,
    isUnredactedSecret,
    looksFormEncoded,
    walkForUnredactedSecrets,
    replaceMultipartSecretFields,
    splitSetCookie,
};
