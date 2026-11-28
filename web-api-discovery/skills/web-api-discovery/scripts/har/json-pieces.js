'use strict';

/**
 * json-pieces.js -- where the JSON sits in a body's text, defined ONCE (#165).
 *
 * Two engines need the answer and must never disagree about it:
 *
 *   json-parity.js        holds every JSON piece that parsed before the scrub
 *                         to parsing after it, and refuses the run otherwise;
 *   json-number-tokens.js protects a bare JSON number from a replacement that
 *                         would leave it unquoted (#23, #68).
 *
 * They used to have one rule each. The parity guard held each line of a body
 * that parses on its own; the number guard protected a line only when EVERY
 * line parsed and no `for (;;);` prefix stood in front. In the gap the literal
 * pass, the sweep and the shape pass still wrote an unquoted replacement over a
 * bare number, and the guard then refused the whole capture over the line it
 * had not been allowed to protect (re-review of #165). One rule, consumed whole
 * by both, closes the gap by construction rather than by two copies agreeing.
 *
 * Dependency-free on purpose: both consumers sit low in the scrub, and one of
 * them is required by the floor (`har-blunt.js`) that the other requires.
 */

// The anti-hijacking prefix some providers put in front of a JSON response.
const XSSI_PREFIX = /^\s*for\s*\(;;\);/;
// A line `jsonCandidate` would accept: `\s` is the set `trimStart` removes.
const ANY_JSON_LINE = /(?:^|\n)[^\S\n]*[{[]/;

/** JSON-looking text: an object or an array, after leading whitespace. */
function jsonCandidate(text) {
    if (typeof text !== 'string') return false;
    const t = text.trimStart();
    return t.startsWith('{') || t.startsWith('[');
}

function parses(text) {
    try { JSON.parse(text); return true; } catch { return false; }
}

/**
 * The regions of a body's text a JSON piece is cut from, each as
 * `{ where, start, end, text, parsed }` with `text === body.slice(start, end)`:
 *
 *   - the whole body, behind a `for (;;);` prefix if it has one, when it parses
 *     as one document (`parsed: true`);
 *   - otherwise, when some line could be JSON, each non-blank line, behind the
 *     prefix too (`where: 'line N'`, `parsed` undefined: a caller that needs it
 *     asks, and only of a line `jsonCandidate` accepts);
 *   - otherwise the body itself, which did not parse (`parsed: false`).
 *
 * Split only when some line could be a piece: the live scrub sees every HTML
 * and script body, and copying each into lines to find none would be most of
 * what this costs.
 */
function bodyRegions(text) {
    if (typeof text !== 'string') return [];
    const prefix = XSSI_PREFIX.exec(text);
    const offset = prefix ? prefix[0].length : 0;
    const body = offset ? text.slice(offset) : text;
    if (jsonCandidate(body) && parses(body)) {
        return [{ where: 'body', start: offset, end: text.length, text: body, parsed: true }];
    }
    if (body.includes('\n') && ANY_JSON_LINE.test(body)) {
        const out = [];
        let pos = offset;
        body.split('\n').forEach((line, i) => {
            if (line.trim()) out.push({ where: `line ${i + 1}`, start: pos, end: pos + line.length, text: line });
            pos += line.length + 1;
        });
        return out;
    }
    return [{ where: 'body', start: offset, end: text.length, text: body, parsed: false }];
}

/** The body a region list was cut from: the text behind any prefix. */
function bodyOf(text) {
    return typeof text === 'string' ? text.replace(XSSI_PREFIX, '') : text;
}

module.exports = { XSSI_PREFIX, jsonCandidate, parses, bodyRegions, bodyOf };
