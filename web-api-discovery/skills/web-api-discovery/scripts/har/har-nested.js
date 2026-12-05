'use strict';

/**
 * har-nested.js -- ONE traversal of the encoding layers inside a string,
 * shared by the gate (`har-secrets.js`) and the scrubber (`sanitize-har.js`).
 *
 * WHY THIS EXISTS (issue #454).
 *
 * The two engines each grew their own descent into nested payloads, and they
 * did not descend equally:
 *
 *   - `sanitize-har.js:scrubString` recursed only when `looksFormEncoded(out)`
 *     held. That predicate's character class excludes `{` and `"`, so once the
 *     scrubber decoded a form parameter and landed on a JSON document it could
 *     never re-enter -- structurally, at any depth.
 *   - `har-secrets.js:walkForUnredactedSecrets` had no such limit and
 *     descended through JSON at unbounded depth.
 *
 * So the gate could SEE secrets the scrubber could not REACH, and reported
 * them as unremovable. Three real captures in one day were refused that way,
 * every one for a value both engines already had a rule for.
 *
 * This is the third instance of the same class:
 *
 *   #378  gate did NOT decode form params, scrubber did      -> failed OPEN
 *   #395  gate detected pwd-envelope, scrubber had no rule   -> failed CLOSED
 *   #454  gate descended past JSON, scrubber stopped at it   -> failed CLOSED
 *
 * Note the directions. Unequal reach is not "the gate is too strict" or "the
 * scrubber is too weak" -- it is a single defect that surfaces as whichever
 * engine happens to be behind. Sharing the PREDICATE was already tried
 * (commit b4c1a57) and was not enough, because each engine still owned its own
 * walk. This module shares the WALK.
 *
 * TWO PROPERTIES CARRY THE DESIGN.
 *
 * 1. BYTE PRESERVATION. A level whose subtree is unchanged returns its
 *    ORIGINAL bytes -- never a re-encoded or re-serialized equivalent. The
 *    committed reference is diffed against fresh captures, and re-spelling an
 *    untouched value would churn every such diff for no gain. Only a subtree
 *    that actually changed is written back.
 *
 * 2. ONE `MAX_DEPTH`, EXPORTED, USED BY BOTH CALLERS. This is the parity
 *    guarantee, and it is the whole point. Leaving the gate uncapped while the
 *    scrubber capped at 3 is what reintroduces this bug one layer further
 *    down; two different caps are two different reaches wearing the same name.
 *
 * REACHING THE CAP IS REPORTABLE, NOT SILENT. A traversal that stopped early
 * has, by definition, not looked everywhere -- and a gate that stops early
 * while reporting nothing is a gate that fails OPEN, which is the D3 half of
 * #454 all over again. `onDepthLimit` fires when the cap is hit so the caller
 * can treat "I stopped before the bottom" as a finding rather than as silence.
 */

const {
    decodeNestedJson,
    transformEncodedParams,
} = require('./har-literals.js');

/**
 * How many encoding layers deep either engine will go.
 *
 * Real Meta traffic nests three to four layers routinely -- a form body
 * carrying `variables=<urlencoded JSON>` whose fields carry further JSON
 * documents as strings -- so 3 (the scrubber's old cap) stopped inside the
 * payloads this tooling exists to read. Eight is chosen to sit well past
 * observed traffic while still bounding the work, and hitting it is reported
 * rather than swallowed.
 */
const MAX_DEPTH = 8;

// A form-encoded body or query string worth DECODING: `k=v` pairs that
// actually carry percent escapes. Without an escape there is nothing hidden --
// the value is already visible on the wire in the spelling it will be read in.
//
// A `; `-separated string is a Cookie header, not a form body; it has its own
// scrubber and must keep its separators intact.
//
// A literal JSON document -- object, array or top-level string -- is not a form
// body even when it holds `=` and `&`; splitting it would shred the document
// the JSON branch of `transformNested` can read, or glue a quote onto the
// boundary names so neither engine recognises the name a value travels under.
//
// THE SINGLE DEFINITION. `sanitize-har.js` and `har-secrets.js` each carried a
// byte-identical private copy, and the comment above the second said outright
// that nothing could detect their drift because neither imported the other.
//
// NO NAME ALPHABET IS GUESSED (#487). The first name used to be tested against
// a guessed alphabet, and the guess failed twice in the same shape: first it
// excluded `{` and `"` (#454), then `[` and `]` -- and Meta bodies lead with
// `route_urls[0]=`, so the descent never started and the scrubber could not
// reach a secret the gate reported. Now the first name only has to BE a name:
// non-empty, free of `=`, `&` and whitespace.
//
// AND NOTHING LATER IS JUDGED. The first cut of #487 judged every segment, and
// independent review found that fail OPEN: one later segment with a space in
// its name disabled descent into the whole body, in both engines at once. The
// split is byte-preserving whatever a segment holds, so a per-segment rule buys
// nothing and costs reach. This predicate is therefore a strict superset of
// the one it replaced -- it may descend further, never less far.
function looksFormEncoded(text) {
    return typeof text === 'string'
        && /%[0-9A-Fa-f]{2}/.test(text)
        && !/;\s/.test(text)
        && !/^\s*["[{]/.test(text)
        && /^[^=&\s]+=/.test(text);
}

/**
 * Does `transformNested` read this string as a layer with NAMES of its own --
 * a form body (its branch 1) or a JSON document (its branch 2)?
 *
 * Asked by a caller that is about to pass blind text over the same string and
 * needs to know whether some of that text is structure the walk will keep:
 * parameter names, object keys (issue #66). The walk's own two predicates, in
 * its own order, so the answer cannot drift from what the walk then does.
 */
function isNamedLayer(text) {
    return looksFormEncoded(text) || decodeNestedJson(text) !== null;
}

// Characters every percent-encoder escapes: whitespace, quotes, brackets and
// braces, `<>`, `\`, `^`, a backtick, `|`, and anything outside ASCII. Text
// holding one was never encoded, whatever `%XX` it also carries (#249).
const NEVER_LEFT_BY_AN_ENCODER = /[\s"<>[\]{}\\^`|]|[^\x00-\x7f]/;

/**
 * A string that is ONE percent-encoded payload rather than `k=v` pairs.
 *
 * A `%XX` somewhere is not enough (#249). Google's guarded JSON -- `)]}'`, a
 * newline, a JSON array whose strings hold a URL fragment -- has escapes and no
 * `=` or `&`, and was decoded whole and written back through
 * `encodeURIComponent`: every newline, bracket and quote in the body escaped,
 * and the parse-parity guard refused the capture. Encoded text carries none of
 * the characters an encoder always escapes -- judged without the whitespace
 * around it, so a payload ending in a newline is still one (see `encodedCore`).
 */
function looksWhollyEncoded(text) {
    if (typeof text !== 'string') return false;
    const core = encodedCore(text).core;
    return /%[0-9A-Fa-f]{2}/.test(core)
        && !/[=&]/.test(core)
        && !NEVER_LEFT_BY_AN_ENCODER.test(core);
}

// Characters `encodeURIComponent` leaves, and `%`. `+` is left out, so a `+`
// beside a run is never decoded into a space it may not have meant.
const ENCODED_RUN_CHAR = /[A-Za-z0-9\-_.!~*'()%]/;

/**
 * The `[start, end)` spans of literal text that can each be one encoded value:
 * a `%XX` widened over the characters an encoder leaves. One linear scan -- a
 * regex with a run on both sides of the escape backtracks quadratically over a
 * long run that holds none.
 */
function encodedRuns(text) {
    const runs = [];
    const escape = /%[0-9A-Fa-f]{2}/g;
    let m;
    while ((m = escape.exec(text)) !== null) {
        let start = m.index;
        const floor = runs.length ? runs[runs.length - 1][1] : 0;
        while (start > floor && ENCODED_RUN_CHAR.test(text[start - 1])) start--;
        // A run never begins inside a JSON escape (review of #249): Google
        // spells `=` as `=`, and a run taking `u003d` handed its letters
        // to a fake, leaving `\us...` -- no escape at all. A `\` cannot be in
        // a run, so an escape can only stand at its left edge.
        start = pastEscape(text, start);
        if (start > m.index) {
            escape.lastIndex = m.index + 1;
            continue;
        }
        let end = m.index + 3;
        while (end < text.length && ENCODED_RUN_CHAR.test(text[end])) end++;
        runs.push([start, end]);
        escape.lastIndex = end;
    }
    return runs;
}

/**
 * `start`, moved past the body of a JSON escape whose backslash stands just
 * before it: `u` and four hex digits, or one character. A backslash that is
 * itself escaped (an even run of them) opens nothing.
 */
function pastEscape(text, start) {
    let slashes = 0;
    while (start - slashes - 1 >= 0 && text[start - slashes - 1] === '\\') slashes++;
    if (slashes % 2 === 0) return start;
    if (text[start] === 'u' && /^[0-9A-Fa-f]{4}$/.test(text.slice(start + 1, start + 5))) return start + 5;
    return start + 1;
}

/** `text` as leading whitespace, the payload, and trailing whitespace. */
function encodedCore(text) {
    const start = text.length - text.trimStart().length;
    const end = text.trimEnd().length;
    if (end <= start) return { lead: text, core: '', trail: '' };
    return { lead: text.slice(0, start), core: text.slice(start, end), trail: text.slice(end) };
}

/**
 * Walk the encoding layers inside one string, visiting every nested value.
 *
 * `visit({ name, value, path, depth })` returns the replacement for that value.
 * READ-ONLY MODE IS JUST A CALLER WHOSE `visit` RETURNS ITS INPUT -- the
 * pattern `transformEncodedParams` already established, and the reason the
 * gate and the scrubber can share one traversal without the gate acquiring the
 * ability to rewrite anything.
 *
 * `path` IS A LOCATION, NEVER A VALUE, and it is what makes a nested finding
 * reportable (#24). A caller that can only say "somewhere inside
 * `request.postData.text`" has told an operator nothing they can act on -- #297
 * measured 135 of 176 findings resolving no key path for exactly this reason.
 * The composed path names the form parameter, object keys and array indices the
 * traversal passed through, so the engines report WHERE without reporting WHAT.
 * For a `{name, value}` pair the path carries the pair's NAME rather than the
 * literal `value` key, matching the `name` substitution below.
 *
 * Additive for every pre-existing caller: `har-secrets.js`, `sanitize-har.js`
 * and `har-blunt.js` all ignore the field.
 *
 * @param {string} text the string to walk
 * @param {(node: {name: string|null, value: string, path: string|null,
 *                 depth: number}) => string} visit
 * @param {{depth?: number, name?: string|null, path?: string|null,
 *          onDepthLimit?: (info: {name: string|null, path: string|null,
 *                                 depth: number}) => void}} [options]
 * @returns {string} `text` with every changed subtree written back, or the
 *   ORIGINAL bytes when nothing changed
 */
function transformNested(text, visit, options) {
    if (typeof text !== 'string' || text.length === 0) return text;
    const opts = options || {};
    const depth = opts.depth || 0;
    const name = opts.name === undefined ? null : opts.name;
    const path = opts.path === undefined ? null : opts.path;

    if (depth >= MAX_DEPTH) {
        if (typeof opts.onDepthLimit === 'function') opts.onDepthLimit({ name, path, depth });
        return text;
    }

    const descend = (childName, childValue, childPath) => {
        const at = childPath === undefined ? path : childPath;
        const replaced = visit({ name: childName, value: childValue, path: at, depth: depth + 1 });
        const next = typeof replaced === 'string' ? replaced : childValue;
        return transformNested(next, visit, {
            depth: depth + 1,
            name: childName,
            path: at,
            onDepthLimit: opts.onDepthLimit,
        });
    };

    // 1. A form-encoded body: `k=v&k=v`. Its parameter names are not object
    //    keys, so nothing that walks parsed JSON can see them.
    //    `transformEncodedParams` already preserves the original bytes of any
    //    parameter whose value comes back unchanged.
    if (looksFormEncoded(text)) {
        return transformEncodedParams(text, (paramName, decoded) =>
            descend(paramName, decoded, joinPath(path, paramName)));
    }

    // 2. A JSON document, percent-encoded or not. `decodeNestedJson` parses
    //    first and only percent-decodes as a fallback (#454 D3).
    const parsed = decodeNestedJson(text);
    if (parsed !== null) return transformJsonDocument(text, parsed, descend, path);

    // 3. One wholly percent-encoded payload carrying neither `=` nor `&`.
    //    The whitespace around it is kept as it stood, never encoded.
    if (looksWhollyEncoded(text)) {
        const { lead, core, trail } = encodedCore(text);
        let decoded;
        try {
            decoded = decodeURIComponent(core.replace(/\+/g, ' '));
        } catch {
            return text;
        }
        const replaced = descend(name, decoded, path);
        return replaced === decoded ? text : `${lead}${encodeURIComponent(replaced)}${trail}`;
    }

    // 4. Literal text that carries encoded RUNS -- a `%40` address inside a
    //    JSON string, say (#249). Each run is decoded, visited and re-encoded
    //    on its own, so the text around it -- the newlines, quotes and
    //    brackets that make it a body -- is never touched.
    if (/%[0-9A-Fa-f]{2}/.test(text)) {
        let changed = false;
        let out = '';
        let from = 0;
        for (const [start, end] of encodedRuns(text)) {
            const run = text.slice(start, end);
            let decoded;
            try { decoded = decodeURIComponent(run); } catch { continue; }
            const replaced = descend(name, decoded, path);
            if (replaced === decoded) continue;
            changed = true;
            out += text.slice(from, start) + encodeURIComponent(replaced);
            from = end;
        }
        return changed ? out + text.slice(from) : text;
    }

    // A plain string: there is no further layer here. The caller's own flat
    // passes are what act on it.
    return text;
}

/**
 * Rewrite the string leaves of an already-parsed JSON document.
 *
 * Returns `originalText` UNCHANGED when no leaf changed -- `JSON.stringify`
 * would otherwise re-spell the document's whitespace and drop its original
 * formatting, churning a committed reference that nothing actually edited.
 */
function transformJsonDocument(originalText, parsed, descend, basePath) {
    let changed = false;

    const walk = (node, key, at) => {
        if (typeof node === 'string') {
            const replaced = descend(key, node, at);
            if (replaced !== node) changed = true;
            return replaced;
        }
        if (Array.isArray(node)) return node.map((item, i) => walk(item, key, `${at || ''}[${i}]`));
        if (node !== null && typeof node === 'object') {
            // A `{name, value}` pair is keyed by its SIBLING, not by its key.
            //
            // HAR stores headers, cookies, query parameters and form params
            // this way, and those objects turn up inside nested payloads too
            // -- a batched request carrying its own header list, say. Under
            // the plain rule the traversal would offer `('value', <secret>)`,
            // and `value` is on nobody's secret-name list, so BOTH engines
            // would miss it.
            //
            // Resolving it HERE rather than in either caller is what keeps the
            // engines symmetric. The gate's old private walk had this rule and
            // the scrubber's did not, so a nested pair was reported as an
            // unremovable secret and gated the capture -- this issue's exact
            // failure, one layer further down. One traversal, one rule, and
            // the gate reports it while the scrubber removes it.
            const pairKeyed = typeof node.name === 'string' && typeof node.value === 'string';
            const out = {};
            for (const k of Object.keys(node)) {
                // THE PAIR'S NAME REACHES THE PATH TOO, not only the `name`.
                //
                // Substituting it into one and not the other was this field's
                // first bug, found in independent review. HAR stores query
                // parameters, cookies, headers and form fields as
                // `{name, value}`, so the pair IS the common shape -- and for
                // exactly that shape the location read `...queryString[0].value`
                // while the sensitivity decision correctly used `first_name`.
                // A finding that cannot name the field it sat in is the
                // "somewhere inside request.postData.text" report this field
                // exists to replace, so the feature was failing precisely where
                // it was needed most.
                const childName = pairKeyed && k === 'value' ? node.name : k;
                out[k] = walk(node[k], childName, joinPath(at, childName));
            }
            return out;
        }
        return node;
    };

    const result = walk(parsed, null, basePath === undefined ? null : basePath);
    if (!changed) return originalText;

    const serialized = JSON.stringify(result);
    // The document reached us percent-encoded, so it must leave that way or
    // the surrounding layer stops being able to read it.
    return decodeNestedJson(originalText) !== null && looksWhollyEncodedJson(originalText)
        ? encodeURIComponent(serialized)
        : serialized;
}

/**
 * One segment appended to a key path, with no leading dot when there is no
 * path yet.
 *
 * A path is a LOCATION. Segments are form parameter names and object keys,
 * which a provider chose and which a finding may name; the VALUE under them
 * never enters a path.
 */
function joinPath(at, segment) {
    if (segment === null || segment === undefined || segment === '') return at || null;
    return at ? `${at}.${segment}` : String(segment);
}

/** Was this JSON document carried percent-encoded rather than as literal JSON? */
function looksWhollyEncodedJson(text) {
    const trimmed = String(text).trim();
    return !trimmed.startsWith('{') && !trimmed.startsWith('[');
}

module.exports = {
    MAX_DEPTH,
    looksFormEncoded,
    isNamedLayer,
    transformNested,
};
