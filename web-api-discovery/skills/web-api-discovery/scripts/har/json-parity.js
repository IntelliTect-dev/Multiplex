'use strict';

/**
 * json-parity.js -- "every JSON body that parsed before the scrub still parses
 * after it", defined ONCE (issue #165).
 *
 * The question was asked offline only: `pipeline-check.js` check 3 (#25), over
 * a pinned manifest. The live scrub never asked it, so a capture whose bodies
 * the scrub broke was written, passed the leak gate -- which asks about leaks,
 * not parsing -- and was marked verified. #165 shipped three such bodies from
 * one capture and two from another: a quoted cookie value swept together with
 * the JSON string delimiters around its echo.
 *
 * Now both ask it, of the same pieces, through this module: `sanitize-har.js`
 * as a post-condition on every entry it writes, and `pipeline-check.js` over a
 * raw and scrubbed pair. One definition, so the two cannot drift into
 * disagreeing about what a JSON body is.
 *
 * WHAT A PIECE IS. The JSON a body carries, keyed by where it sits: the whole
 * body, a body behind a `for (;;);` prefix, each line of a line-delimited
 * body, each form-encoded field whose value is JSON (`variables=` is where
 * #25's damage was), and each `postData.params[]` value. Request and response
 * alike; a base64 response body is DECODED first, because the scrub reads its
 * text as text and can rewrite it, and undecoded it is not even JSON-looking.
 *
 * WHAT IS NOT A BREAK. A body that did not parse before the scrub is not held
 * to parsing after it. And a body the scrub's floor replaced WHOLE with its
 * sentinel (`har-blunt.js`, pass 2) is a recorded, deliberate loss of fidelity
 * -- the alternative there was refusing the artifact, which is what the floor
 * exists to avoid -- so it is exempt here, by the floor's own predicate.
 *
 * PLACES AND COUNTS, NEVER A VALUE. A piece's key is a side, a fixed place
 * name and an index; a field name appears only when it is a plain one
 * (`safeName`). A break is reported with the offset of the scrub's first
 * change in that piece -- a number -- and never with `JSON.parse`'s message,
 * which quotes the text around the error.
 */

const path = require('path');
const harBlunt = require(path.join(__dirname, 'har-blunt.js'));

// The anti-hijacking prefix some providers put in front of a JSON response.
const XSSI_PREFIX = /^\s*for\s*\(;;\);/;
// A line `jsonCandidate` would accept: `\s` is the set `trimStart` removes.
const ANY_JSON_LINE = /(?:^|\n)[^\S\n]*[{[]/;

/** JSON-looking text: the only pieces this holds the scrub to. */
function jsonCandidate(text) {
    if (typeof text !== 'string') return false;
    const t = text.trimStart();
    return t.startsWith('{') || t.startsWith('[');
}

function parses(text) {
    try { JSON.parse(text); return true; } catch { return false; }
}

// A field name is printed as a location, so only a plain one is: anything else
// could be data wearing a name's position.
function safeName(name) {
    return /^[A-Za-z0-9_.[\]-]{1,40}$/.test(name) ? name : '?';
}

function formPairs(text) {
    if (typeof text !== 'string' || !text.includes('=') || /\s/.test(text.trim())) return null;
    const out = [];
    for (const part of text.split('&')) {
        const eq = part.indexOf('=');
        if (eq <= 0) return null;
        let value;
        try { value = decodeURIComponent(part.slice(eq + 1).replace(/\+/g, ' ')); } catch { value = null; }
        out.push({ name: part.slice(0, eq), value });
    }
    return out;
}

/**
 * The JSON pieces of one body, added to `out` as `side:where` -> text. Keys a
 * piece already PARSED to decide its place are added to `parsed`, so a caller
 * does not parse a large body twice.
 */
function collectPieces(side, text, params, out, parsed) {
    const add = (where, piece, known) => {
        if (!jsonCandidate(piece)) return;
        out.set(`${side}:${where}`, piece);
        if (known && parsed) parsed.add(`${side}:${where}`);
    };
    if (typeof text === 'string') {
        const body = text.replace(XSSI_PREFIX, '');
        if (jsonCandidate(body) && parses(body)) add('body', body, true);
        // Split only when some line could be a piece: the live scrub sees
        // every HTML and script body, and copying each into lines to find none
        // is most of what this would otherwise cost.
        else if (body.includes('\n') && ANY_JSON_LINE.test(body)) {
            body.split('\n').forEach((line, i) => { if (line.trim()) add(`line ${i + 1}`, line); });
        } else add('body', body);
        const pairs = formPairs(text);
        if (pairs) {
            pairs.forEach((p, i) => { if (p.value !== null) add(`field ${safeName(p.name)}#${i}`, p.value); });
        }
    }
    if (Array.isArray(params)) {
        params.forEach((p, i) => {
            if (p && typeof p.value === 'string') add(`param ${safeName(String(p.name))}#${i}`, p.value);
        });
    }
}

// Whitespace a JSON text may begin with, and the first bytes of one: `{`, `[`,
// or the `f` of a `for (;;);` prefix.
const JSON_LEAD = new Set([0x7b, 0x5b, 0x66]);
const JSON_WS = new Set([0x20, 0x09, 0x0a, 0x0d]);
const PEEK_CHARS = 64;

/**
 * A response body as text: itself, or decoded from base64 -- but only when its
 * first byte could begin JSON. An image or a font is most of a capture's
 * base64, and is only peeked at, never decoded whole.
 */
function responseText(content) {
    if (!content || typeof content.text !== 'string') return null;
    if (content.encoding !== 'base64') return content.text;
    const head = Buffer.from(content.text.slice(0, PEEK_CHARS), 'base64');
    let i = 0;
    while (i < head.length && JSON_WS.has(head[i])) i++;
    if (i >= head.length || !JSON_LEAD.has(head[i])) return null;
    return Buffer.from(content.text, 'base64').toString('utf8');
}

function requestPieces(entry, out, parsed) {
    const pd = entry && entry.request && entry.request.postData;
    if (pd) collectPieces('request', pd.text, pd.params, out, parsed);
}

function responsePieces(entry, out, parsed) {
    const text = responseText(entry && entry.response && entry.response.content);
    if (text !== null) collectPieces('response', text, null, out, parsed);
}

// The strings the pieces of each side are cut from. When none of a side's
// changed, none of its pieces did, and nothing on that side is parsed again.
function requestLeaves(entry) {
    const pd = entry && entry.request && entry.request.postData;
    if (!pd) return [];
    return [pd.text, ...(Array.isArray(pd.params) ? pd.params.map((p) => p && p.value) : [])];
}

function responseLeaves(entry) {
    const c = entry && entry.response && entry.response.content;
    return c ? [c.text, c.encoding] : [];
}

function sameLeaves(a, b) {
    return a.length === b.length && a.every((v, i) => v === b[i]);
}

/**
 * The pieces of `entry` that parse, taken BEFORE the scrub touches it, with
 * the leaves they came from. Null when there are none -- most entries -- so
 * nothing is held for them.
 */
function snapshot(entry) {
    const all = new Map();
    const parsed = new Set();
    requestPieces(entry, all, parsed);
    responsePieces(entry, all, parsed);
    const pieces = new Map();
    for (const [where, text] of all) {
        if (parsed.has(where) || parses(text)) pieces.set(where, text);
    }
    if (pieces.size === 0) return null;
    return { pieces, request: requestLeaves(entry), response: responseLeaves(entry) };
}

/** The HAR string a piece was cut from, in `entry`. */
function containingLeaf(entry, where) {
    if (where.startsWith('response:')) {
        const c = entry && entry.response && entry.response.content;
        return c ? c.text : undefined;
    }
    const pd = entry && entry.request && entry.request.postData;
    if (!pd) return undefined;
    const param = /^request:param .*#(\d+)$/.exec(where);
    if (param) return Array.isArray(pd.params) && pd.params[Number(param[1])] ? pd.params[Number(param[1])].value : undefined;
    return pd.text;
}

function firstDifference(a, b) {
    const n = Math.min(a.length, b.length);
    let i = 0;
    while (i < n && a.charCodeAt(i) === b.charCodeAt(i)) i++;
    return i;
}

/**
 * The pieces `snap` holds that no longer parse in `after`: `{ where, offset }`,
 * where `offset` is the scrub's first change in the piece, or null when the
 * piece is gone (the body no longer even looks like JSON).
 */
function brokenPieces(snap, after) {
    if (!snap) return [];
    const reqSame = sameLeaves(snap.request, requestLeaves(after));
    const resSame = sameLeaves(snap.response, responseLeaves(after));
    if (reqSame && resSame) return [];
    const now = new Map();
    const nowParsed = new Set();
    if (!reqSame) requestPieces(after, now, nowParsed);
    if (!resSame) responsePieces(after, now, nowParsed);
    const broken = [];
    for (const [where, text] of snap.pieces) {
        if ((where.startsWith('request:') ? reqSame : resSame)) continue;
        const twin = now.get(where);
        if (twin === text) continue;
        if (twin !== undefined && (nowParsed.has(where) || parses(twin))) continue;
        if (harBlunt.isSentinel(containingLeaf(after, where))) continue;
        broken.push({ where, offset: twin === undefined ? null : firstDifference(text, twin) });
    }
    return broken;
}

/** One operator-facing line per break. A place and a number; never a value. */
function describeBreak(b) {
    const at = `entry ${b.entryIndex} ${b.where}`;
    return b.offset === null || b.offset === undefined
        ? `${at} (no longer JSON-looking)`
        : `${at} (first change at offset ${b.offset})`;
}

module.exports = {
    snapshot,
    brokenPieces,
    describeBreak,
};
