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
 *   * the whole value of a `pb` string field: `!<n>s<token>` (or `%21<n>s`,
 *     or a place URL's `*<n>s`), ended by any character that cannot continue
 *     a token;
 *   * the whole content of a quoted string, the quote spelled `"`, `'`, a
 *     backtick, `&quot;`, `\x22`, `"` or `%22` -- the `APP_OPTIONS`
 *     array elements, and any JSON string holding nothing but a token;
 *   * a query or form value, `name=<token>` up to `&`, `#` or the end;
 *   * a whole string: a header value, a decoded query or form value. The
 *     scrub's nested descent also hands it each percent-encoded run on its
 *     own, so `<token>%3A<ms>` standing alone in text is read as one value.
 *
 * And the 13 digits start with `1` (a millisecond time from 2001 to 2286).
 *
 * An echo of a token already replaced at such a position -- in prose, split
 * from its `:<ms>`, or spelled `:` -- is reached by the scrub's
 * substitution sweep, which carries every original it replaced: the token in
 * every separator spelling, and the token part alone.
 *
 * Left alone: a bare millisecond timestamp, a short id followed by one
 * (`abc123:<ms>`), a digit run that is not exactly 13 long or does not start
 * with `1`, a token-shaped run that more id characters follow, and a
 * token-shaped run in plain prose that no token position ever held.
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
// The 13 digits start with `1`: a millisecond time between 2001 and 2286
// (#296 review M4), so `<id>:2733400000000` is not read as a token.
const ID = '[A-Za-z0-9_-]';
const TOKEN = String.raw`${ID}{20,${MAX_TOKEN_CHARS}}(?:%3[Aa]|:)1\d{12}`;
// A quote, in every spelling a page or a body writes one (#296 review M3):
// plain `"` `'` and backtick, HTML `&quot;`, JS `\x22` / `"`, URL `%22`.
const OPEN_QUOTE = String.raw`(?<=["'` + '`' + String.raw`]|&quot;|\\x22|\\u0022|%22)`;
const CLOSE_QUOTE = String.raw`(?=\\*["'` + '`' + String.raw`]|&quot;|\\+(?:x22|u0022)|%22)`;
const MS_SESSION_TOKEN_RE = new RegExp([
    // A `pb` string field's whole value: `!<n>s`, `%21<n>s`, or the `*<n>s`
    // of a place URL's `data=`. It ends at any non-id character, so `,` `)`
    // `;` `#` and every `%XX` escape end it (#296 review M1).
    String.raw`(?<=(?:!|%21|\*)\d{1,4}s)${TOKEN}(?!${ID})`,
    // A quoted string's whole content.
    `${OPEN_QUOTE}${TOKEN}${CLOSE_QUOTE}`,
    // A query or form value, `name=<token>`, up to `&`, `#` or the end.
    String.raw`(?<=(?:^|[?&])[^=&?#\s"'<>]{1,64}=)${TOKEN}(?=$|[&#])`,
    // A whole string: a header, a decoded query or form value (#296 review I1).
    `^${TOKEN}$`,
].join('|'), 'g');

const SPLIT_RE = /^([A-Za-z0-9_-]+)(%3[Aa]|:)(\d{13})$/;

// The separator spellings the scrub records a replaced token in, so the
// substitution sweep reaches an echo in any of them (#296 review M2):
// decoded, percent-encoded either case, and encoded twice.
const SEPARATOR_SPELLINGS = Object.freeze([':', '%3A', '%3a', '%253A', '%253a']);

// The fake's token part opens with this sentinel and runs on in lowercase hex
// to the original's length, so the fake keeps the token's shape (and so still
// matches the rule above -- hence the exemption) while no live token, which is
// mixed-case base64url, is spelled that way.
const FAKE_PREFIX = 'redactedMsToken';
// Every separator spelling the sweep writes it in (#296 review M2).
const FAKE_RE = /^redactedMsToken[0-9a-f]+(?:%(?:25)?3[Aa]|:)\d{13}$/;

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
    SEPARATOR_SPELLINGS,
    isMsSessionTokenFake,
    msSessionTokenFake,
    splitMsSessionToken,
};
