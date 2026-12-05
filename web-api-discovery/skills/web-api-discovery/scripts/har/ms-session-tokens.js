'use strict';

/**
 * ms-session-tokens.js -- the ONE rule for Google's `<token>:<ms>` session
 * tokens (issue #292), read by the scrubber and by the gate.
 *
 * Google Maps mints short-lived, session-bound write and anti-forgery tokens
 * of one shape: 20+ base64url characters, a colon (`%3A` on the wire), and a
 * 13-digit millisecond timestamp. The `/maps` page carries the list-write
 * tokens in its `APP_OPTIONS` array; the client sends them back in
 * `entitylist/*` `pb` parameters as `!9s` / `!6s` / `!4s` / `!3s` fields, and
 * the directions token as `!50s`. They are not JWT-, hex- or bearer-shaped,
 * and no name carries them, so before this rule the scrub shipped them and
 * both gates passed the file.
 *
 * The shape alone is NOT the evidence -- an id followed by a timestamp is
 * common -- so a match needs a POSITION that marks it a token:
 *
 *   * the whole value of a `pb` string field: `!<n>s<token>` up to the next
 *     `!`, `&`, quote, whitespace or the end (`!` and `&` may be spelled
 *     `%21` / `%26`);
 *   * the whole content of a quoted string literal, `"<token>"` or
 *     `'<token>'` -- the `APP_OPTIONS` array elements, and any JSON string
 *     holding nothing but a token.
 *
 * An echo of a token already replaced at such a position -- in prose, a
 * header, a query parameter -- is reached by the scrub's substitution sweep,
 * which carries every original it replaced, in both separator spellings.
 *
 * Left alone: a bare millisecond timestamp, a short id followed by one
 * (`abc123:<ms>`), a digit run that is not exactly 13 long, and a token-shaped
 * run in prose that no token position ever held.
 *
 * `sanitize-har.js` lists `MS_SESSION_TOKEN_RE` in its shape PATTERNS and
 * `har-shapes.js` in its LEAK_PATTERNS -- the same RegExp object, so the
 * scrub and the gate cannot disagree about what a token is -- and both
 * recognise the scrubber's fake through `isMsSessionTokenFake`.
 */

const crypto = require('crypto');

const KIND = 'ms-session-token';

// BOUNDED above. An open `{20,}` run makes V8 backtrack through the whole run
// when no `:<ms>` follows, and a 24 MB quoted body overflowed the regex stack
// (RangeError), which failed the scrub outright. Real tokens are ~34 chars.
const MAX_TOKEN_CHARS = 256;
const TOKEN = `[A-Za-z0-9_-]{20,${MAX_TOKEN_CHARS}}(?:%3[Aa]|:)\\d{13}`;
const MS_SESSION_TOKEN_RE = new RegExp(
    // A `pb` string field's whole value.
    `(?<=(?:!|%21)\\d{1,4}s)${TOKEN}(?=$|[!&"'\\\\\\s]|%2[16])`
    // A quoted string literal's whole content (the quote may be JSON-escaped).
    + `|(?<=["'])${TOKEN}(?=\\\\*["'])`,
    'g');

const SPLIT_RE = /^([A-Za-z0-9_-]+)(%3[Aa]|:)(\d{13})$/;

// The fake's token part opens with this sentinel and runs on in lowercase hex
// to the original's length, so the fake keeps the token's shape (and so still
// matches the rule above -- hence the exemption) while no live token, which is
// mixed-case base64url, is spelled that way.
const FAKE_PREFIX = 'redactedMsToken';
const FAKE_RE = /^redactedMsToken[0-9a-f]+(?:%3[Aa]|:)\d{13}$/;

/** True for the scrubber's own fake. */
function isMsSessionTokenFake(value) {
    return typeof value === 'string' && FAKE_RE.test(value);
}

/**
 * `{ token, sep, ms }` for a value of the token shape, or null.
 */
function splitMsSessionToken(value) {
    const m = typeof value === 'string' ? SPLIT_RE.exec(value) : null;
    return m ? { token: m[1], sep: m[2], ms: m[3] } : null;
}

/**
 * The fake for `original`, in `original`'s own separator spelling.
 *
 * Keyed on the token with its separator DECODED, so the page's `<t>:<ms>` and
 * the request's `<t>%3A<ms>` get one fake and the link between them survives.
 * The timestamp is kept: it is when the token was minted, not the secret.
 */
function msSessionTokenFake(original, salt) {
    const parts = splitMsSessionToken(original);
    if (!parts) return null;
    const h = crypto.createHmac('sha256', salt).update(`${parts.token}:${parts.ms}`).digest('hex');
    let body = FAKE_PREFIX;
    while (body.length < parts.token.length) body += h;
    body = body.slice(0, Math.max(parts.token.length, FAKE_PREFIX.length + 2));
    return `${body}${parts.sep}${parts.ms}`;
}

module.exports = {
    KIND,
    MS_SESSION_TOKEN_RE,
    isMsSessionTokenFake,
    msSessionTokenFake,
    splitMsSessionToken,
};
