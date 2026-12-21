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
 * to parsing after it. And a piece the scrub replaced WHOLE -- a JSON-valued
 * form field, parameter or body that is now exactly one fake, or exactly the
 * floor's sentinel (`har-blunt.js`) -- is the redaction itself, not damage:
 * see `brokenPieces`.
 *
 * PLACES AND COUNTS, NEVER A VALUE. A piece's key is a side, a fixed place
 * name and an index, plus a field name when it is a plain one (`safeName`);
 * what the live refusal PRINTS drops even that name (`placeOf`). A break is
 * reported with the offset of the scrub's first change in that piece -- a
 * number -- and never with `JSON.parse`'s message, which quotes the text
 * around the error.
 */

const path = require('path');
const harBlunt = require(path.join(__dirname, 'har-blunt.js'));
const wsFrames = require(path.join(__dirname, 'websocket-frames.js'));

// Where the JSON sits in a body's text is json-pieces.js's answer, consumed
// whole: the bare-number guard protects exactly these regions, so the two
// cannot drift into one holding a line the other does not protect.
const { jsonCandidate, parses, bodyRegions, bodyOf } = require(path.join(__dirname, 'json-pieces.js'));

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
 * does not parse a large body twice. `own`, when given, receives EVERY piece's
 * own text at its key, JSON-looking or not: after the scrub, a piece that is
 * no longer JSON may be exactly a fake, which is a redaction, not a break.
 */
function collectPieces(side, text, params, out, parsed, own) {
    const add = (where, piece, known) => {
        if (own) own.set(`${side}:${where}`, piece);
        if (!jsonCandidate(piece)) return;
        out.set(`${side}:${where}`, piece);
        if (known && parsed) parsed.add(`${side}:${where}`);
    };
    if (typeof text === 'string') {
        const regions = bodyRegions(text);
        for (const r of regions) add(r.where, r.text, r.parsed === true);
        // A body cut into lines is still a body: a piece held as the whole
        // body is compared against it, so its offset is reported (review m3).
        if (own && regions.length && regions[0].where !== 'body') own.set(`${side}:body`, bodyOf(text));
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

function requestPieces(entry, out, parsed, own) {
    const pd = entry && entry.request && entry.request.postData;
    if (pd) collectPieces('request', pd.text, pd.params, out, parsed, own);
}

function responsePieces(entry, out, parsed, own) {
    const text = responseText(entry && entry.response && entry.response.content);
    if (text !== null) collectPieces('response', text, null, out, parsed, own);
}

// WebSocket TEXT frames (#262) are bodies too: each one's pieces sit under its
// own side, `frame#<index>`, so a scrub that breaks a frame is refused as one
// that breaks a body is. Which frames are text is websocket-frames.js's answer.
function textFrameIndexes(entry) {
    return wsFrames.textFrames(entry).map((f) => f.index);
}

function framePieces(entry, out, parsed, own) {
    for (const i of textFrameIndexes(entry)) {
        collectPieces(`frame#${i}`, entry._webSocketMessages[i].data, null, out, parsed, own);
    }
}

function frameLeaves(entry) {
    const messages = entry && entry._webSocketMessages;
    return Array.isArray(messages) ? messages.map((m) => m && m.data) : [];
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
    framePieces(entry, all, parsed);
    const pieces = new Map();
    for (const [where, text] of all) {
        if (parsed.has(where) || parses(text)) pieces.set(where, text);
    }
    if (pieces.size === 0) return null;
    return { pieces, request: requestLeaves(entry), response: responseLeaves(entry), frames: frameLeaves(entry) };
}

/** The HAR string a piece was cut from, in `entry`. */
function containingLeaf(entry, where) {
    const frame = /^frame#(\d+):/.exec(where);
    if (frame) {
        const m = entry && Array.isArray(entry._webSocketMessages) && entry._webSocketMessages[Number(frame[1])];
        return m ? m.data : undefined;
    }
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

function percentDecodedOrSelf(t) {
    if (!/%[0-9A-Fa-f]{2}/.test(t)) return t;
    try { return decodeURIComponent(t); } catch { return t; }
}

/**
 * The pieces `snap` holds that no longer parse in `after`: `{ where, offset }`,
 * where `offset` is the scrub's first change in the piece, or null when the
 * piece is gone altogether.
 *
 * A piece REPLACED WHOLE is not a break: a JSON-valued form field, parameter or
 * body that is now exactly one fake is the redaction itself, and refusing it
 * would refuse a correct scrub (review of #165). Whole means the piece's OWN
 * value -- or the HAR string it was cut from -- is now exactly a replacement:
 * the floor's sentinel (`har-blunt.js` `isSentinel`, always), or one of the
 * run's own fakes (`options.isReplacement`, which only the caller can answer,
 * because only it knows what this run wrote). A piece with the fake INSIDE
 * structure that no longer parses -- `{"k":redacted-<hex>}` -- is still a break.
 *
 * @param {object} [options]
 * @param {(text: string) => boolean} [options.isReplacement]
 */
function brokenPieces(snap, after, options) {
    if (!snap) return [];
    const reqSame = sameLeaves(snap.request, requestLeaves(after));
    const resSame = sameLeaves(snap.response, responseLeaves(after));
    const framesSame = sameLeaves(snap.frames || [], frameLeaves(after));
    if (reqSame && resSame && framesSame) return [];
    const isReplacement = options && typeof options.isReplacement === 'function' ? options.isReplacement : null;
    const isWhole = (t) => {
        if (typeof t !== 'string' || t === '') return false;
        const d = percentDecodedOrSelf(t);
        return harBlunt.isSentinel(t) || harBlunt.isSentinel(d)
            || (isReplacement !== null && (isReplacement(t) || isReplacement(d)));
    };
    const now = new Map();
    const nowParsed = new Set();
    const own = new Map();
    if (!reqSame) requestPieces(after, now, nowParsed, own);
    if (!resSame) responsePieces(after, now, nowParsed, own);
    if (!framesSame) framePieces(after, now, nowParsed, own);
    const broken = [];
    for (const [where, text] of snap.pieces) {
        const sideSame = where.startsWith('request:') ? reqSame
            : where.startsWith('frame#') ? framesSame : resSame;
        if (sideSame) continue;
        const twin = now.get(where);
        if (twin === text) continue;
        if (twin !== undefined && (nowParsed.has(where) || parses(twin))) continue;
        const ownText = own.get(where);
        if (isWhole(ownText) || isWhole(containingLeaf(after, where))) continue;
        // Measured against the piece as it now stands, JSON-looking or not:
        // a body cut into lines after the scrub is still that body.
        const current = twin !== undefined ? twin : ownText;
        if (current === undefined) {
            broken.push({ where, offset: null });
        } else {
            const offset = firstDifference(text, current);
            broken.push({ where, offset, shape: breakShape(text, current, offset) });
        }
    }
    return broken;
}

/**
 * A piece's place without the name it sits under: `request:field #3`, not
 * `request:field <name>#3`. A form or parameter name can be data -- an id in
 * `items[1000123456789]`, a hex key -- and this place is printed to stderr and
 * kept in the session record. Side, kind and index are enough to find it.
 */
function placeOf(where) {
    return where.replace(/^((?:request|response):(?:field|param)) .*(#\d+)$/, '$1 $2');
}

/**
 * How many characters either side of a break the shape keeps. Enough to show
 * the structure the scrub touched; small enough that a long body stays one line.
 */
const SHAPE_RADIUS = 40;

/** The characters JSON structure is made of: the only ones a shape keeps. */
const STRUCTURAL = new Set(['{', '}', '[', ']', '"', ':', ',', '\\']);

/**
 * The text with every value character hidden: ASCII letters become `a`, digits
 * `9`, and every other character that is not JSON structure (`{}[]":,\`) --
 * punctuation, whitespace, control and non-ASCII characters -- becomes `*`.
 * The length is unchanged, so the shape shows what a scrub did to the
 * structure -- an unescaped quote, a cut escape, a lost brace -- without
 * carrying the value it did it to: a secret made of punctuation masks to stars
 * like any other (#468, review).
 */
function maskShape(text) {
    let out = '';
    for (let i = 0; i < text.length; i++) {
        const c = text.charCodeAt(i);
        if ((c >= 0x41 && c <= 0x5a) || (c >= 0x61 && c <= 0x7a)) out += 'a';
        else if (c >= 0x30 && c <= 0x39) out += '9';
        else if (STRUCTURAL.has(text[i])) out += text[i];
        else out += '*';
    }
    return out;
}

function shapeWindow(text, offset) {
    const from = Math.max(0, offset - SHAPE_RADIUS);
    const to = Math.min(text.length, offset + SHAPE_RADIUS);
    return (from > 0 ? '…' : '') + maskShape(text.slice(from, to)) + (to < text.length ? '…' : '');
}

/**
 * The masked shape of a broken piece around its first change, before and
 * after, and where the parser gave up. The parser's own message is NOT kept:
 * V8 quotes the input in it, which would put the value back.
 */
function breakShape(before, after, offset) {
    let error = 'parses';
    let failAt = null;
    try { JSON.parse(after); } catch (e) {
        // Anchored to V8's own wording: an "Unexpected token" message quotes
        // the input, and an unanchored match could read a number from it.
        const at = / at position (\d+)(?: \(line \d+ column \d+\))?$/.exec(String(e && e.message));
        if (at) failAt = Number(at[1]);
        error = at ? `parse fails at position ${at[1]}` : 'parse fails';
    }
    const shape = { before: shapeWindow(before, offset), after: shapeWindow(after, offset), error };
    // The first change can be a correct replacement far from the damage, and a
    // letter replaced by a letter masks to the same shape. Where the parser gave
    // up is where the damage shows.
    if (failAt !== null && Math.abs(failAt - offset) > SHAPE_RADIUS) {
        shape.failBefore = shapeWindow(before, failAt);
        shape.failAfter = shapeWindow(after, failAt);
    }
    return shape;
}

/** One operator-facing line per break. A place, numbers and a masked shape; never a value. */
function describeBreak(b) {
    const at = `entry ${b.entryIndex} ${placeOf(b.where)}`;
    if (b.offset === null || b.offset === undefined) return `${at} (no longer present)`;
    const line = `${at} (first change at offset ${b.offset})`;
    if (!b.shape) return line;
    const s = b.shape;
    const fail = s.failAfter !== undefined
        ? `; at the failure, before ${s.failBefore} after ${s.failAfter}` : '';
    return `${line}; shape before ${s.before} after ${s.after} (${s.error})${fail}`;
}

module.exports = {
    snapshot,
    brokenPieces,
    placeOf,
    describeBreak,
    maskShape,
    breakShape,
    SHAPE_RADIUS,
};
