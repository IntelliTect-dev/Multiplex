#!/usr/bin/env node
/**
 * har-literals.js -- literal-value scrubbing, the second scrub control.
 *
 * Key-name scrubbing (`sanitize-har.js`'s secret field/header lists) can only
 * ever redact a value whose NAME somebody anticipated. Two classes escape it:
 *
 *   (a) a secret nested inside a percent-encoded JSON parameter -- the wire
 *       body is encoded, so no flat pattern matches, and the inner key never
 *       appears in the form's own parameter list;
 *   (b) the same value under several names, one of them undocumented -- an
 *       account id observed as a nested `default_actor.id`, as a permalink
 *       `&id=`, and as an undiscovered `target_id=`. Extending a key list
 *       cannot fix this, because the failure is that you do not know all the
 *       names.
 *
 * So: key-name scrubbing handles secrets you can name; a literal-value pass
 * over the identifiers you know you are exposing handles the ones you cannot.
 * You need both. The literals come from the operator's gitignored
 * `.har-profile.json` (see `har-profile.js`) and are never defaulted.
 *
 * The pass is applied LAST, over the SERIALIZED entry, so a single sweep
 * covers URLs, headers, request bodies and response bodies alike.
 */

'use strict';

// Values shorter than this are placeholders and counters, not credentials.
// A verifier that flags `client_mutation_id: "1"` or `actor_id: "0"` trains
// its readers to ignore it, which is worse than not running it.
const MIN_SECRET_LENGTH = 4;

/**
 * Every serialization of `literal` that can appear in a HAR: raw, the
 * percent-encoded form, its lowercase-hex spelling, the form-encoded `+`
 * spelling, and the double-encoded form (a value nested inside an already
 * encoded parameter). Deduplicated and ordered longest-first so a more
 * specific spelling is consumed before a shorter one that is its prefix.
 */
function encodedForms(literal) {
    const once = encodeURIComponent(literal);
    // The pass runs over the SERIALIZED document, where a quote is `\"`, a
    // backslash is `\\` and a non-ASCII character may be `\uXXXX`. A literal
    // containing any of those never appears raw in the text being scanned --
    // and names, the most common literal after an id, routinely contain them.
    const jsonEscaped = JSON.stringify(literal).slice(1, -1);
    const jsonAscii = JSON.stringify(literal)
        .slice(1, -1)
        .replace(/[\u0080-\uffff]/g, (c) => '\\u' + c.charCodeAt(0).toString(16).padStart(4, '0'));
    // Escaped twice: a JSON response body is stored in the HAR as a STRING, so
    // serializing the HAR escapes its quotes a second time. A literal inside a
    // JSON body therefore reaches the pass as `\\\"Countess\\\"`.
    const jsonEscapedTwice = JSON.stringify(jsonEscaped).slice(1, -1);
    // The FORM spelling (application/x-www-form-urlencoded, as a browser writes
    // a form body): a space is `+`, and `!'()*~` are escaped too, which
    // `encodeURIComponent` leaves alone. So `O'Brien Co` travels as
    // `O%27Brien+Co` -- a spelling neither the raw nor the URI-component form
    // matches (#197 review I4).
    const form = once.replace(/[!'()*~]/g, (c) => `%${c.charCodeAt(0).toString(16).toUpperCase()}`)
        .replace(/%20/g, '+');
    const candidates = [
        literal,
        jsonEscaped,
        jsonEscapedTwice,
        jsonAscii,
        once,
        once.replace(/%[0-9A-F]{2}/g, (m) => m.toLowerCase()),
        once.replace(/%20/g, '+'),
        form,
        form.replace(/%[0-9A-F]{2}/g, (m) => m.toLowerCase()),
        encodeURIComponent(once),
        ...base64Forms(literal),
    ];
    return Array.from(new Set(candidates.filter((c) => c.length > 0)))
        .sort((a, b) => b.length - a.length);
}

// A base64 spelling shorter than this is not looked for. It is a run that
// random base64 -- a token, an image body -- carries by chance, and this pass
// REPLACES what it finds: at 8 characters a chance match is about one in 2^48
// per position. A literal of 6 bytes clears it encoded on its own; one of 7
// bytes or more clears it at every offset of a longer value. A 4- or 5-byte
// literal -- MIN_SECRET_LENGTH admits it -- has no base64 spelling at all.
const BASE64_MIN_LENGTH = 8;

/**
 * The literal's base64 spellings (issue #190): standard, URL-safe, and the
 * standard one percent-encoded, as a URL or form field carries it. An
 * analytics beacon sent the operator's own identifier as the base64 of its
 * UTF-8 bytes, and neither this pass nor the gate -- which reads this same
 * list -- had a spelling for it.
 *
 * AT ANY OFFSET, NOT ONLY AS A WHOLE VALUE (independent review). A beacon
 * that encodes a JSON blob or `id=<literal>` carries the literal at byte
 * offset 0, 1 or 2 of a 3-byte group, with more bytes after it -- and a
 * base64 character spans a byte boundary, so the characters at each edge
 * carry bits of the NEIGHBOURS. The needle for each offset is therefore only
 * the run of characters the literal's own bits decide: its stable core. The
 * three cores cover every position; at most one character at each edge is
 * left, which says a few bits of the literal and never the literal. The edge
 * characters and the `=` padding are why no needle is a prefix of another, so
 * one occurrence is counted once -- the inflated hit count
 * `applyLiteralPass`'s placeholders exist to prevent.
 *
 * NOT COVERED: base64 wrapped into lines (MIME), and a JSON body that writes
 * `/` as `\/` inside the standard spelling. Neither has been seen; the
 * URL-safe spelling has no `/` at all.
 */
function base64Forms(literal) {
    const bytes = Buffer.from(literal, 'utf8');
    const forms = [];
    for (let offset = 0; offset < 3; offset++) {
        const encoded = Buffer.concat([Buffer.alloc(offset), bytes]).toString('base64');
        // Character i holds bits [6i, 6i + 6); keep those inside the literal's.
        const core = encoded.slice(Math.ceil((8 * offset) / 6), Math.floor((8 * (offset + bytes.length)) / 6));
        const percent = encodeURIComponent(core);
        forms.push(core, core.replace(/\+/g, '-').replace(/\//g, '_'), percent,
            percent.replace(/%[0-9A-F]{2}/g, (m) => m.toLowerCase()));
    }
    return forms.filter((s) => s.length >= BASE64_MIN_LENGTH);
}

/**
 * Longest literal first, regardless of declaration order.
 *
 * If a short literal runs first it consumes its own substring out of a longer
 * one -- replacing `Lovelace` inside `Ada Lovelace` strands `Ada ` next to a
 * sentinel, and the longer literal records no hit, so nothing reports the
 * partial name that just leaked. The operator should not have to know that
 * declaration order is load-bearing.
 */
function byDescendingLength(literals) {
    return (literals || []).slice().sort((a, b) => b.literal.length - a.literal.length);
}

function countAndReplace(text, needle, replacement) {
    if (!needle) return { text, count: 0 };
    const parts = text.split(needle);
    return { text: parts.join(replacement), count: parts.length - 1 };
}

/**
 * Replace every literal (in every encoding) with its sentinel.
 *
 * @returns {{text: string, hits: Array<{sentinel: string, count: number}>}}
 *   The hit records name the SENTINEL and a count only -- never the literal.
 *   A failure report that quotes the offending value merely relocates the
 *   leak into the log that reports it.
 */
// Text already replaced by an earlier literal is off-limits to later ones.
// Sentinels are readable words -- `<DisplayName>`, `<AccountId>` -- so an
// operator who also declares a short literal like `Name` would otherwise see
// the second pass match INSIDE the first pass's sentinel, producing
// `<Display<ShortHandle>>`: a corrupted marker that no longer reads as a
// redaction, plus a silently inflated hit count. So each replacement parks a
// placeholder that cannot occur in captured text, and the sentinels are
// restored once every literal has run.
// U+0001 / U+0002: control characters that cannot appear unescaped in a JSON
// document, so a placeholder cannot collide with captured text or a sentinel.
const PLACEHOLDER_OPEN = String.fromCharCode(1) + 'har-literal:';
const PLACEHOLDER_CLOSE = String.fromCharCode(2);

function applyLiteralPass(text, literals) {
    const ordered = byDescendingLength(literals);
    let out = text;
    const hits = [];

    for (const [index, { literal, sentinel }] of ordered.entries()) {
        const placeholder = `${PLACEHOLDER_OPEN}${index}${PLACEHOLDER_CLOSE}`;
        let count = 0;
        for (const form of encodedForms(literal)) {
            const r = countAndReplace(out, form, placeholder);
            out = r.text;
            count += r.count;
        }
        if (count > 0) hits.push({ sentinel, count });
    }

    for (const [index, { sentinel }] of ordered.entries()) {
        out = countAndReplace(out, `${PLACEHOLDER_OPEN}${index}${PLACEHOLDER_CLOSE}`, sentinel).text;
    }

    return { text: out, hits };
}

/**
 * Detect forbidden literals without mutating the text. Same non-echoing
 * contract as `applyLiteralPass`.
 */
function findLiteralHits(text, literals) {
    const hits = [];
    for (const { literal, sentinel } of byDescendingLength(literals)) {
        let count = 0;
        for (const form of encodedForms(literal)) {
            count += countAndReplace(text, form, '').count;
        }
        if (count > 0) hits.push({ sentinel, count });
    }
    return hits;
}

/**
 * `findLiteralHits` over a FILE, read in chunks, never held as one string
 * (issue #34). Same needles, same order, and the same count: each needle is
 * matched leftmost and non-overlapping exactly as `split` counts it, with the
 * tail of one chunk carried into the next so a match spanning a boundary is
 * found once.
 */
function findLiteralHitsInFile(filePath, literals, chunkBytes) {
    const fs = require('fs');
    const { StringDecoder } = require('string_decoder');
    const plan = byDescendingLength(literals).map(({ literal, sentinel }) => ({
        sentinel,
        // `consumed`: the absolute offset where this needle's last match
        // ended, so text a match already consumed is never offered again.
        needles: encodedForms(literal).map((needle) => ({ needle, consumed: 0, count: 0 })),
    }));
    const longest = plan.reduce((m, p) => Math.max(m, ...p.needles.map((n) => n.needle.length)), 1);
    // ONE buffer per chunk, shared by every needle (#207). Each needle used to
    // build its own `carry + text` and keep a slice of it as its carry -- a
    // slice that holds the whole chunk alive -- so memory grew with needles x
    // chunk size, and a store's worth of literals ran the gate out of heap.
    let carry = '';
    let base = 0;   // absolute offset of the buffer's first character
    const scan = (text, final) => {
        const buf = carry + text;
        for (const p of plan) {
            for (const n of p.needles) {
                let from = Math.max(0, n.consumed - base);
                for (;;) {
                    const at = buf.indexOf(n.needle, from);
                    if (at === -1) break;
                    n.count++;
                    from = at + n.needle.length;
                    n.consumed = base + from;
                }
            }
        }
        // Keep what could still begin a match. Copied out, so the carry holds
        // a few characters and not the chunk it was cut from.
        const keep = final ? '' : buf.slice(Math.max(0, buf.length - (longest - 1)));
        carry = Buffer.from(keep, 'utf16le').toString('utf16le');
        base += buf.length - carry.length;
    };
    const decoder = new StringDecoder('utf8');
    const fd = fs.openSync(filePath, 'r');
    // 1 MB, not 8 (#271): a chunk is decoded, joined to the carry and
    // flattened, and at 8 MB that alone outgrew a 16 MB heap once a real
    // profile's needles were scanned against it.
    const chunk = Buffer.alloc(chunkBytes || 1024 * 1024);
    try {
        let n;
        while ((n = fs.readSync(fd, chunk, 0, chunk.length, null)) > 0) {
            scan(decoder.write(chunk.subarray(0, n)), false);
        }
        scan(decoder.end(), true);
    } finally {
        fs.closeSync(fd);
    }
    const hits = [];
    for (const p of plan) {
        const count = p.needles.reduce((sum, n) => sum + n.count, 0);
        if (count > 0) hits.push({ sentinel: p.sentinel, count });
    }
    return hits;
}

function percentDecode(value) {
    try {
        return decodeURIComponent(String(value).replace(/\+/g, ' '));
    } catch {
        // A malformed escape is not an error here -- it just means this value
        // is not an encoded payload.
        return null;
    }
}

/** The JSON object/array `text` parses to, or null when it is not one. */
function parseJsonObject(text) {
    if (typeof text !== 'string') return null;
    const trimmed = text.trim();
    if (!trimmed.startsWith('{') && !trimmed.startsWith('[')) return null;
    try {
        const parsed = JSON.parse(trimmed);
        return parsed !== null && typeof parsed === 'object' ? parsed : null;
    } catch {
        return null;
    }
}

/**
 * Return the JSON object/array a value carries, percent-encoded or not, or
 * null when it carries neither.
 *
 * PARSE FIRST, DECODE SECOND (issue #454, defect D3). This used to
 * percent-decode unconditionally before parsing, which made a JSON document
 * that was ALREADY decoded and contained a bare `%` -- "discount 50%off" --
 * unreadable: `decodeURIComponent` throws on the invalid escape,
 * `percentDecode` returns null, and the document was skipped entirely.
 *
 * It was skipped by BOTH engines, because the gate (`har-secrets.js`) and the
 * scrubber (`sanitize-har.js`) both reach nested payloads through here. So a
 * secret inside such a document survived the scrub AND the gate reported the
 * artifact clean -- the one outcome the gate exists to prevent. Decoding is
 * the fallback now, not the precondition.
 */
function decodeNestedJson(value) {
    const direct = parseJsonObject(value);
    if (direct !== null) return direct;
    const decoded = percentDecode(value);
    if (decoded === null) return null;
    return parseJsonObject(decoded);
}

/**
 * Visit every parameter of a form-encoded body or query string with its value
 * DECODED, so key-name scrubbing reaches secrets nested inside an encoded
 * JSON parameter.
 *
 * `transform(name, decodedValue)` returns the replacement decoded value. A
 * parameter whose value is returned unchanged keeps its original bytes --
 * re-encoding an untouched value would churn the committed reference for no
 * reason and defeat diffing against a fresh capture.
 */
function transformEncodedParams(text, transform) {
    if (typeof text !== 'string' || text.length === 0) return text;
    return text
        .split('&')
        .map((pair) => {
            const eq = pair.indexOf('=');
            if (eq < 0) return pair;
            const rawName = pair.slice(0, eq);
            const rawValue = pair.slice(eq + 1);
            const decoded = percentDecode(rawValue);
            if (decoded === null) return pair;
            const name = percentDecode(rawName) ?? rawName;
            const replaced = transform(name, decoded);
            if (replaced === decoded) return pair;
            return `${rawName}=${encodeURIComponent(replaced)}`;
        })
        .join('&');
}

/** B.3: counters and placeholders are not credentials. */
function isPlausibleSecretValue(value) {
    return typeof value === 'string' && value.length >= MIN_SECRET_LENGTH;
}

module.exports = {
    MIN_SECRET_LENGTH,
    BASE64_MIN_LENGTH,
    encodedForms,
    base64Forms,
    byDescendingLength,
    applyLiteralPass,
    findLiteralHits,
    findLiteralHitsInFile,
    decodeNestedJson,
    transformEncodedParams,
    isPlausibleSecretValue,
};
