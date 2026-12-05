'use strict';

/**
 * json-number-tokens.js -- replace inside JSON NUMBERS without breaking JSON
 * (issues #23, #68).
 *
 * Two scrub passes work on text: the literal pass swaps an operator's own
 * identifiers for `<Sentinel>`s, and the substitution sweep swaps originals
 * for fakes. Both are blind to JSON structure, which is right for everything
 * they cover -- prose, headers, HTML, URLs -- and wrong for exactly one case:
 * a value written as a bare JSON NUMBER. `"userID":100012345678` became
 * `"userID":<FacebookUserId>`, and the body no longer parsed. The #21 runner
 * measured it on real captures: 4 and 15 Facebook bodies, one Instagram
 * request.
 *
 * WHY THIS IS STRUCTURAL. The first fix looked at the punctuation around a
 * match (`:` before, `,` after) and quoted the sentinel. It corrupted prose
 * (`Name: 123, Age: 5`) and CSV (`a,123,c`), because punctuation is not
 * structure. Here nothing is decided from punctuation: a text is treated as
 * JSON only if it PARSES as JSON, and then its number tokens are found by a
 * tokenizer that skips strings. Text that does not parse is left for the
 * blind passes, exactly as before.
 *
 * WHAT HAPPENS TO A NUMBER. A number token that contains a needle -- equal to
 * it, or merely containing its digits -- becomes a JSON STRING with the
 * needle replaced: `100012345678` -> `"<FacebookUserId>"`, `91000123456789`
 * -> `"9<FacebookUserId>9"`. The value's type changes from number to string;
 * it is a redaction marker either way, and a document that parses is worth
 * more than one that keeps a type and cannot be read.
 *
 * Runs BEFORE the blind passes, on the parsed entry, so by the time they run
 * there is no bare number left for them to break.
 */

// One JSON number, from the grammar: optional minus, integer part without a
// leading zero, optional fraction, optional exponent.
const NUMBER = /-?(?:0|[1-9]\d*)(?:\.\d+)?(?:[eE][+-]?\d+)?/y;

// Where the JSON sits in a text is json-pieces.js's answer -- the SAME regions
// the parse-parity guard holds (#165). This guard used to keep a narrower rule
// of its own (a line only when every line parsed, and never behind a prefix),
// and the guard refused captures over exactly the lines it had not protected.
const path = require('path');
const wsFrames = require(path.join(__dirname, 'websocket-frames.js'));
const { jsonCandidate: looksLikeJson, parses, bodyRegions } = require(path.join(__dirname, 'json-pieces.js'));

/**
 * Rewrite every number token in `text` -- which must be valid JSON -- that
 * contains a needle. `needles` is a list of `{ needle, replacement }`, longest
 * first. Returns the text unchanged (same string) when nothing matched.
 *
 * `counts`, when given, is a Map that receives how many times each needle was
 * replaced: a caller that records what it replaced (the blunting floor) learns
 * it here, in whatever spelling the text is later written back in.
 */
function rewriteNumbers(text, needles, counts) {
    let out = null;
    let last = 0;
    forEachNumber(text, (start, token) => {
        let replaced = token;
        for (const { needle, replacement } of needles) {
            if (!replaced.includes(needle)) continue;
            const parts = replaced.split(needle);
            if (counts) counts.set(needle, (counts.get(needle) || 0) + parts.length - 1);
            replaced = parts.join(replacement);
        }
        if (replaced === token) return;
        if (out === null) out = [];
        out.push(text.slice(last, start), JSON.stringify(replaced));
        last = start + token.length;
    });
    if (out === null) return text;
    out.push(text.slice(last));
    return out.join('');
}

/** Visit every number token of `text` -- valid JSON -- as `(start, token)`. */
function forEachNumber(text, visit) {
    for (let i = 0; i < text.length;) {
        const c = text.charCodeAt(i);
        if (c === 0x22) { // a string: skip it whole, escapes included
            i++;
            while (i < text.length) {
                const d = text.charCodeAt(i);
                if (d === 0x5c) { i += 2; continue; }
                i++;
                if (d === 0x22) break;
            }
            continue;
        }
        if (c === 0x2d || (c >= 0x30 && c <= 0x39)) {
            NUMBER.lastIndex = i;
            const m = NUMBER.exec(text);
            if (!m) { i++; continue; }
            visit(i, m[0]);
            i += m[0].length;
            continue;
        }
        i++;
    }
}

/**
 * Where the bare numbers of a body's JSON regions sit, as `{ from, to }`
 * offsets into `text`, ascending: the same regions `rewriteJsonText` rewrites.
 *
 * For a pass that cannot QUOTE what it writes and must instead leave a number
 * alone (#183): typed PII replaces by text over a body that does not parse
 * whole, and its JSON branch already leaves every number as it is.
 */
function numberSpans(text) {
    const spans = [];
    for (const r of bodyRegions(text)) {
        if (r.parsed === false) continue;
        if (r.parsed !== true && !(looksLikeJson(r.text) && parses(r.text))) continue;
        forEachNumber(r.text, (start, token) => {
            spans.push({ from: r.start + start, to: r.start + start + token.length });
        });
    }
    return spans;
}

/**
 * A body's text with the number tokens of its JSON regions rewritten: the
 * whole body, behind a `for (;;);` prefix or not, when it parses as one
 * document; otherwise each line that parses on its own, prefix or not.
 * Everything outside those regions -- a line that does not parse, the HTML
 * around a JSON line -- is left for the blind passes, exactly as before.
 */
function rewriteJsonText(text, needles, counts) {
    let out = null;
    let last = 0;
    for (const r of bodyRegions(text)) {
        if (r.parsed === false) continue;
        if (r.parsed !== true && !(looksLikeJson(r.text) && parses(r.text))) continue;
        const next = rewriteNumbers(r.text, needles, counts);
        if (next === r.text) continue;
        if (out === null) out = [];
        out.push(text.slice(last, r.start), next);
        last = r.end;
    }
    if (out === null) return text;
    out.push(text.slice(last));
    return out.join('');
}

function decode(value) {
    try { return decodeURIComponent(value.replace(/\+/g, ' ')); } catch { return null; }
}

/**
 * A form-encoded body whose field values carry JSON (`variables=...`). A field
 * that changed is re-encoded; one that did not is left byte for byte, because
 * decode-then-encode is not the identity and the body is a record.
 */
function rewriteFormText(text, needles, counts) {
    if (!text.includes('=') || /\s/.test(text.trim())) return text;
    const parts = text.split('&');
    let changed = false;
    const next = parts.map((part) => {
        const eq = part.indexOf('=');
        if (eq <= 0) return part;
        const value = decode(part.slice(eq + 1));
        if (value === null || !looksLikeJson(value)) return part;
        const rewritten = rewriteJsonText(value, needles, counts);
        if (rewritten === value) return part;
        changed = true;
        return `${part.slice(0, eq + 1)}${encodeURIComponent(rewritten)}`;
    });
    return changed ? next.join('&') : text;
}

/** A `params[]` value, which HAR stores still percent-encoded. */
function rewriteParamValue(value, needles, counts) {
    if (looksLikeJson(value)) return rewriteJsonText(value, needles, counts);
    const decoded = decode(value);
    if (decoded === null || !looksLikeJson(decoded)) return value;
    const rewritten = rewriteJsonText(decoded, needles, counts);
    return rewritten === decoded ? value : encodeURIComponent(rewritten);
}

/**
 * A URL whose query parameters carry JSON (GraphQL over GET sends
 * `?variables=...`). Only the query is read; a parameter that changed is
 * re-encoded, the rest of the URL is left byte for byte.
 */
function rewriteUrl(url, needles, counts) {
    const q = url.indexOf('?');
    if (q === -1) return url;
    const hash = url.indexOf('#', q);
    const end = hash === -1 ? url.length : hash;
    const query = url.slice(q + 1, end);
    const next = rewriteFormText(query, needles, counts);
    return next === query ? url : url.slice(0, q + 1) + next + url.slice(end);
}

/**
 * Rewrite, in place, the numbers matching `needles` in one entry: the URL's
 * query and its `queryString[]` twins, the request body (as JSON, or as a form
 * whose fields carry JSON), its `params[]` twins, the response body
 * unless it is base64, and every WebSocket text frame.
 *
 * @param {Array<{needle: string, replacement: string}>} needles
 * @param {Map<string, number>} [counts] receives the replacements per needle
 */
function rewriteEntryNumbers(entry, needles, counts) {
    if (!needles || needles.length === 0 || !entry || typeof entry !== 'object') return;
    const req = entry.request;
    if (req && typeof req.url === 'string') req.url = rewriteUrl(req.url, needles, counts);
    if (req && Array.isArray(req.queryString)) {
        for (const p of req.queryString) {
            if (p && typeof p.value === 'string') p.value = rewriteParamValue(p.value, needles, counts);
        }
    }
    const post = req && req.postData;
    if (post && typeof post.text === 'string') {
        const asJson = rewriteJsonText(post.text, needles, counts);
        post.text = asJson !== post.text ? asJson : rewriteFormText(post.text, needles, counts);
    }
    if (post && Array.isArray(post.params)) {
        for (const p of post.params) {
            if (p && typeof p.value === 'string') p.value = rewriteParamValue(p.value, needles, counts);
        }
    }
    const content = entry.response && entry.response.content;
    if (content && typeof content.text === 'string' && content.encoding !== 'base64') {
        content.text = rewriteJsonText(content.text, needles, counts);
    }
    // A WebSocket text frame is a body too (#262): an identifier stands there
    // as a bare number at least as often as in a response.
    for (const { message } of wsFrames.textFrames(entry)) {
        message.data = rewriteJsonText(message.data, needles, counts);
    }
}

/**
 * The needles, longest first so a longer needle is replaced before a shorter
 * one it contains. Only a needle that can occur inside a number is kept.
 */
function numericNeedles(pairs) {
    return pairs
        .filter(({ needle }) => /\d/.test(needle) && /^[-+.eE\d]+$/.test(needle))
        .sort((a, b) => b.needle.length - a.needle.length);
}

module.exports = { rewriteNumbers, rewriteJsonText, rewriteFormText, rewriteEntryNumbers, numericNeedles, numberSpans };
