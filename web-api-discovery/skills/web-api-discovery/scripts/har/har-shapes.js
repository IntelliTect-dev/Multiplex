#!/usr/bin/env node
/**
 * har-shapes.js -- shape-based leak detection, shared by both verifiers.
 *
 * These patterns catch credentials by what they LOOK like -- a JWT, a long
 * hex token, a bearer header, an email, a phone number. They are the third
 * control, alongside key-name and literal-value scrubbing, and they are the
 * only one that catches a secret nobody named and nobody declared: a
 * per-session bearer token, a third party's email in a response body.
 *
 * `verify-scrub.js` gates the scrubbed HAR and `verify-har-reference.js`
 * gates the committed reference. The reference is the file that actually
 * ships, so it must be gated at least as hard -- one list, both callers.
 *
 * Findings NEVER carry the matched text. A report that quotes the value it
 * found relocates the leak into the CI log that reports it; callers get the
 * kind and a short non-reversible fingerprint, which is enough to tell two
 * findings apart and to confirm a fix without ever printing the secret.
 */

'use strict';

const crypto = require('crypto');
const harPolicy = require('./har-policy.js');
// The multipart part splitter, reused for harvest fields (#197) rather than copied.
const { replaceMultipartSecretFields, splitSetCookie } = require('./har-secrets.js');
// Which kind a field name denotes -- the scrub's own matcher, not a copy (#195).
const { fieldTypeFor } = require('./pii-fields.js');
const piiFields = require('./pii-fields.js');
// Google's `<token>:<ms>` session tokens (#292) -- one rule, shared with the scrub.
const msSessionTokens = require('./ms-session-tokens.js');

// The fake values emitted by sanitize-har.js (jwt) start with `eyJ` followed
// by 18 hex chars + `.` + 40 hex + `.` + 43 hex. Real JWTs contain base64url
// segments with mixed case and `_`/`-` and are longer. Detect anything that
// is JWT-shaped AND not the deterministic fake-shape.
const LEAK_PATTERNS = [
    {
        name: 'jwt',
        class: 'secret',
        re: /eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}/g,
        // Fake JWTs from sanitize-har.js are entirely lowercase-hex after `eyJ`.
        isFake: (m) => /^eyJ[0-9a-f]{18}\.[0-9a-f]{40}\.[0-9a-f]{43}$/.test(m)
    },
    {
        name: 'hex64',
        class: 'secret',
        re: /\b[0-9a-fA-F]{64}\b/g,
        // Fake hex64 values produced by sanitize-har.js start with the `f00ded`
        // sentinel (issue #85). Real source values do not.
        isFake: (m) => /^f00ded[0-9a-f]{58}$/.test(m)
    },
    {
        name: 'hex32',
        class: 'secret',
        re: /\b[0-9a-fA-F]{32}\b/g,
        // Fake hex32 values start with the `deaf00` sentinel.
        isFake: (m) => /^deaf00[0-9a-f]{26}$/.test(m)
    },
    {
        name: 'bearer',
        class: 'secret',
        re: /Bearer\s+(?!redacted-)[A-Za-z0-9._=+/-]{20,}/g,
        // Fake bearer values are `Bearer <40 lowercase hex>` produced by sanitize-har.js.
        isFake: (m) => /^Bearer [0-9a-f]{40}$/.test(m)
    },
    {
        // A client-side password envelope: `#PWD_<LABEL>:<v>:<unix>:<base64>`
        // (issue #395). Unlike every other pattern here, this one is not
        // detected by entropy or length -- it is SELF-IDENTIFYING. It announces
        // the credential format in its own first token, which is stronger
        // evidence than any amount of base64 and is why a ~120-character value
        // that is not JWT-shaped, not long hex and not bearer-shaped still
        // belongs in this table.
        //
        // Why it is here at all when `secretFields` already names
        // `enc_password` and `sensitive_string_value` (issue #378): the two
        // controls fail differently. The name control loses the value the
        // moment a provider renames the field, the envelope travels as a bare
        // form parameter, or another product adopts the format under a name
        // nobody listed. The value is still unmistakably a password envelope in
        // all three, and this is the control that does not care what it is
        // called.
        //
        // The LABEL is the product, not the format: Facebook web sends
        // `#PWD_BROWSER`, Instagram `#PWD_INSTAGRAM_BROWSER`, Messenger
        // `#PWD_MSGR`. Pinning one spelling would miss its sibling on the next
        // capture, so the label is matched as a token and the STRUCTURE behind
        // it -- version, timestamp, ciphertext -- is what carries the
        // precision. A bare `#PWD_BROWSER` in prose, a `#pwd-reset` anchor and
        // a `#ff8800` colour all fail it.
        //
        // The ciphertext bound is deliberately low. #378 measured surviving
        // envelopes at 120, 39 and ELEVEN characters, so a rule demanding a
        // long tail misses two of the three it was written for; the prefix is
        // doing the work, not the length.
        // CASE-SENSITIVE, like every other pattern in this table. The `i` flag
        // would apply to the literal `PWD_` token as well as the label and so
        // would double the token's spelling space -- which weakens the one
        // argument this rule rests on ("no benign value begins with that
        // token") in exchange for catching a spelling no capture has ever
        // shown. A lowercase specimen would be evidence; until one exists,
        // matching one is speculation. Case 4 pins the refusal.
        name: 'pwd-envelope',
        class: 'secret',
        re: /#PWD_[A-Z0-9_]{1,40}:\d{1,4}:\d{1,14}:[A-Za-z0-9+/_=-]{4,}/g,
        // The scrubber's own fake for this kind, exempted so the gate does not
        // re-report the redaction it just made -- the failure the `jwt` and
        // `hex64` sentinels exist to prevent. `sanitize-har.js` shape-scrubs
        // this kind (issue #407) with a FORMAT-PRESERVING replacement, so the
        // fake matches the pattern above and an exemption is mandatory.
        //
        // What carries the exemption is the LABEL. `REDACTED` is not a product,
        // and the label is the product -- Facebook `BROWSER`, Instagram
        // `INSTAGRAM_BROWSER`, Messenger `MSGR`. Version and epoch are
        // supporting evidence and NOT safe discriminators on their own: this
        // file's own fixtures include a real-shaped envelope at version `0`,
        // because #378 measured one. `0:0` is implausible as a PAIR beside a
        // `REDACTED` label, not because either number is unreachable.
        //
        // Anchored, and with an exact-length lowercase-hex tail, so the
        // exemption covers OUR output and not a value that merely opens with
        // the same token. A live credential would have to be spelled
        // `#PWD_REDACTED:0:0:<24 lowercase hex>` in full to reach it.
        //
        // Kept character-identical to `PWD_ENVELOPE_FAKE_PREFIX` and the
        // 24-char slice in sanitize-har.js's `fakeFor`. If the two ever
        // disagree, the scrubber emits a value this gate reports forever, and
        // no scrubbed capture carrying an envelope can ever pass.
        isFake: (m) => /^#PWD_REDACTED:0:0:[0-9a-f]{24}$/.test(m)
    },
    {
        // Google's `<20+ base64url>:<13-digit ms>` session tokens (issue
        // #292): Maps list-write tokens in `APP_OPTIONS` and `pb` `!9s`-style
        // fields, the directions token in `!50s`. The shape needs a token
        // POSITION -- a pb string field or a whole quoted string -- because an
        // id followed by a timestamp alone is no evidence. The rule and the
        // fake's exemption live once, in ms-session-tokens.js, and the
        // scrubber's shape pass uses the SAME RegExp object.
        name: msSessionTokens.KIND,
        class: 'secret',
        re: msSessionTokens.MS_SESSION_TOKEN_RE,
        isFake: (m) => msSessionTokens.isMsSessionTokenFake(m)
    },
    {
        name: 'email',
        class: 'identity',
        // Bounded to stay linear over long non-matching runs (see pii.js).
        re: /[A-Za-z0-9._%+-]{1,64}@[A-Za-z0-9.-]{1,255}\.[A-Za-z]{2,}/g,
        // Fake emails always use the @example.invalid domain.
        isFake: (m) => /@example\.invalid$/i.test(m)
    },
    {
        // E.164-shaped phone numbers (issue #46). Fakes use the 555 area code.
        name: 'phone',
        class: 'identity',
        re: /\+\d{10,15}\b/g,
        isFake: (m) => /^\+1555\d{7}$/.test(m)
    },
    {
        // US SSN. Fakes use the 9XX prefix that the SSA never issues.
        name: 'ssn',
        class: 'identity',
        re: /\b\d{3}-\d{2}-\d{4}\b/g,
        isFake: (m) => /^9\d{2}-/.test(m)
    },
    {
        // An IBAN carries a mod-97 checksum, so shape plus arithmetic is real
        // evidence -- unlike a bare digit run. `ZZ` is unassigned and marks the
        // scrubber's own fake.
        name: 'iban',
        class: 'identity',
        re: /\b[A-Z]{2}\d{2}[A-Z0-9]{11,30}\b/g,
        isFake: (m) => /^ZZ00/i.test(m),
        precheck: (m) => ibanChecksumOk(m)
    },
    {
        // Six hex pairs with a consistent separator. The separator is
        // load-bearing: an unpunctuated 12-hex run is a hex12, not a MAC.
        // Fakes use the arbitrary `06:F0:0D` locally administered prefix --
        // NOT `02:00:00`, which real tools emit.
        name: 'mac-address',
        class: 'identity',
        // Match the MAXIMAL delimited run and let the count decide. A TLS
        // thumbprint and an SSH host-key fingerprint are hex pairs too, so a
        // bare six-pair pattern carves "MAC addresses" out of them; and
        // anchoring that with a hex-character lookbehind instead breaks
        // `device:AA:BB:...`, because `a`-`f` are ordinary letters and two
        // characters of context cannot tell the end of an English word from
        // the second digit of a hex pair. Six-pairs-exactly is the concept.
        //
        // Kept character-identical to `RE.mac` in pii.js: the scrubber removes
        // what this gate fails on, and if the two disagreed about what a MAC is,
        // one of them would be wrong on every capture.
        re: /\b[0-9A-Fa-f]{2}(?::[0-9A-Fa-f]{2})+\b|\b[0-9A-Fa-f]{2}(?:-[0-9A-Fa-f]{2})+\b/g,
        isFake: (m) => /^06[:-]F0[:-]0D[:-]/i.test(m),
        precheck: (m) => m.split(/[:-]/).length === 6
    },
    {
        // Credit-card numbers. Fakes are Luhn-valid too (so we can't use
        // validity as the fake marker); instead, fakes always start with the
        // 4242 IIN test prefix.
        // The lookarounds keep a digit run that is part of a DECIMAL NUMBER
        // out of the card slot. `.` is a non-word character, so a bare
        // /\b\d{13,19}\b/ matches between the decimal point and the first
        // fractional digit -- and a HAR's own timing values routinely carry 14
        // fractional digits of IEEE-754 noise ("time":168.01500000000001),
        // ~10% of which are Luhn-valid by chance. That rejected real captures
        // outright and told the operator they had leaked a card (issue #292).
        //
        //   (?<!\d\.)  drops a fractional part:      168.[01500000000001]
        //   (?!\.\d)   drops a float's integer part: [1234567890123].45
        //
        // A genuine card followed by sentence punctuation is still caught: the
        // lookahead requires a DIGIT after the dot, not merely a dot.
        name: 'credit-card',
        class: 'identity',
        re: /(?<!\d\.)\b\d{13,19}\b(?!\.\d)/g,
        isFake: (m) => /^4242/.test(m),
        precheck: (m, policy) => hasAssignedIin(m, policy) && luhnValid(m)
    },
    {
        // A Google ACCOUNT avatar's token (issue #251). Google's positional
        // JSON (`)]}'`-guarded keyless arrays) carries a list owner and every
        // review author as `[name, avatar URL, account id]`, with no key name
        // for the name or harvest controls to read -- so the avatar has to be
        // recognised by what it looks like, and the URL is precise evidence:
        // `lh<digit>.googleusercontent.com/a/<token>`, `/a-/<token>` and
        // `/ogw/<token>` are ACCOUNT pictures -- `/ogw/` is the One Google
        // bar's picture of the signed-in owner, measured beside the owner's
        // name in a real capture. Place and user-content photos on the same
        // hosts (`/gps-cs-s/`, `/gpms-cs-s/`, `/grass-cs/`, `/grass-proxy/`,
        // ...) are not people and are never matched -- the `/a/`, `/a-/` or
        // `/ogw/` segment is the whole test.
        //
        // The match is the TOKEN alone (the lookbehind carries the host), so
        // the scrub's literal replacement leaves the host, the path and any
        // size suffix (`=s64-c`, `=s120-c-rp-mo-br100`) in place and the URL
        // stays a URL. Both slash spellings are matched: a guarded body is
        // scanned as raw text, where JSON may write `/` as `\/`. A slash
        // written as a backslash-u `\u002f` escape is NOT matched by this raw-text
        // pattern; the scrub still reaches it wherever it reads the parsed
        // string.
        //
        // `identifierFieldExempt`: the account URL is the evidence, so an
        // avatar under an `*id` key (`photoId`) is still a person's picture
        // and the `identifierFields` downgrade (#360) does not apply to it.
        //
        // Consumed, not copied, by pii.js (`gateSlot('account-avatar')`).
        name: 'account-avatar',
        class: 'identity',
        re: /(?<=\blh\d\.googleusercontent\.com(?:\/|\\\/)(?:a-?|ogw)(?:\/|\\\/))[A-Za-z0-9_-]{20,}/g,
        identifierFieldExempt: true,
        // The scrubber's fake: `fakeavatar-` and 24 lowercase hex. Anchored and
        // exact, so a real token would have to be spelled that way in full to
        // fall into the exemption.
        isFake: (m) => /^fakeavatar-[0-9a-f]{24}$/.test(m)
    },
    {
        // A Google account (Gaia) id (issue #251): 21 decimal digits starting
        // with `1`, as measured in every 21-digit run of the real captures.
        // 20-digit runs (feature ids, uint64s) and 19-digit place ids are other
        // things and are excluded by the exact width.
        //
        // The lookarounds are the credit-card slot's, for the card's reason
        // (#292): a run that is part of a DECIMAL NUMBER is not an id.
        //   (?<!\d\.)  drops a fractional part:      123.[100000000000000000001]
        //   (?!\.\d)   drops a float's integer part: [100000000000000000001].5
        // `\b` on both sides keeps it off a longer digit run.
        //
        // `identifierFieldExempt`: an `*id` key (`authorId`, `author.id`) is
        // CORROBORATION that this is an account id, not evidence that it is an
        // object id, so the `identifierFields` downgrade (#360) does not apply.
        // Without it the scrub kept a keyed id and, because that decision is
        // per value over the run, declined the same id everywhere else too.
        //
        // Consumed, not copied, by pii.js (`gateSlot('google-account-id')`).
        name: 'google-account-id',
        class: 'identity',
        re: /(?<!\d\.)\b1\d{20}\b(?!\.\d)/g,
        identifierFieldExempt: true,
        // The scrubber's fake is 21 digits beginning `9` -- the same width, so a
        // JSON string keeps its length, but outside this pattern, so it is
        // never matched and needs no exemption a real id could fall into. The
        // marker is still stated exactly, so a reader (and codegen's
        // `carriesScrubberFake`) can recognise the fake by its own shape.
        isFake: (m) => /^9\d{20}$/.test(m)
    }
];

/**
 * Kinds the gate reports on FIELD NAME plus a value check, never on shape
 * alone (issue #195).
 *
 * A booking reference -- an airline record locator, a PNR -- identifies one
 * reservation, and with a surname it lets anyone view or change the booking.
 * Its shape is six or so uppercase letters and digits, which is also a seat
 * code, a fare basis, a promo code and half the short tokens in any API, so
 * shape alone is no evidence and a `LEAK_PATTERNS` entry for it would report
 * every one of them. The FIELD NAME is the evidence: `recordLocatorId`,
 * `pnrNbr`, `confirmationCode`, from the policy's `piiFields` -- read through
 * `pii-fields.js`, the same matcher the scrub uses.
 *
 * `valueOk` is the value check, and the scrub CONSUMES it from here rather
 * than keeping a copy (see `fieldRule` in pii.js). It is deliberately narrow:
 * 5-8 uppercase letters and digits, at least one letter. The scrub replaces
 * what this accepts at every echo in the capture, so on that path a value it
 * refuses is a MISS, never a corruption -- an all-digit `confirmationNumber`
 * is an order number or a count far more often than a locator, and a bare
 * JSON number never reaches it at all. A value shaped like a number in
 * exponent form (`6E1234`) is refused for the same reason: written into a
 * script body its fake would change what the text means.
 *
 * `contradictable` names the values whose evidence can be OUTWEIGHED (review
 * of #195). An all-letter code at a booking field may be a word -- a status,
 * a cabin: `{"confirmationNumber": "PENDING"}` -- and enrolling one rewrote
 * every `PENDING` in the capture. So an all-letter value that ALSO stands as a
 * whole JSON string under a non-booking field anywhere in the capture is
 * evidence against, and on the REPLACE path evidence against wins: the scrub
 * declines it run-wide (`planPiiReplacements`), so a word is never rewritten.
 * The GATE still BLOCKS it, marked `contradicted`: the same spelling may be a
 * real locator the API also echoes whole as an `id` or a `ref`, and a value
 * neither engine acted on must not ship silently. The operator settles it --
 * a fingerprint waiver for a word, a fix for a locator. A code with a digit in
 * it is not a word, and is never contradicted.
 *
 * There is no `isFake`. The scrubber's fake (`PNR-` and six lowercase hex
 * digits) FAILS `valueOk` -- it holds a hyphen and lowercase letters -- so it
 * is never reported and never enrolled again, with no exemption that a real
 * value could fall into.
 */
const BOOKING_REFERENCE_VALUE = /^(?=[A-Z0-9]*[A-Z])(?!\d+E\d+$)[A-Z0-9]{5,8}$/;
/**
 * A key path with every segment that could be a value masked as `<key>`.
 * A key can be data -- a map keyed by locator, `byLocator.QZXWVB.ref` -- and
 * the place of the evidence against points, by definition, at a non-booking
 * location where the scrub left the value in place (#468 review). A segment
 * that passes a field rule's value check prints as `<key>`; array positions
 * and ordinary lower-case names are kept.
 */
function maskDataKeys(keyPath, value) {
    if (typeof keyPath !== 'string' || keyPath === '') return null;
    // A segment that CONTAINS the value -- `QZXWVB-receipt`, `trip_QZXWVB`,
    // `x[QZXWVB]` -- is masked whole, before the dot split can matter.
    const needle = typeof value === 'string' && value !== '' ? value.toLowerCase() : null;
    return keyPath.split('.').map((seg) => {
        if (needle && seg.toLowerCase().includes(needle)) return '<key>';
        const m = /^([^[]*)(\[.*)?$/.exec(seg);
        const name = m ? m[1] : seg;
        const rest = m && m[2] ? m[2] : '';
        return FIELD_LEAK_RULES.some((rule) => rule.valueOk(name)) ? `<key>${rest}` : seg;
    }).join('.');
}

const FIELD_LEAK_RULES = [
    {
        name: 'booking-reference',
        class: 'identity',
        valueOk: (v) => typeof v === 'string' && BOOKING_REFERENCE_VALUE.test(v),
        contradictable: (v) => /^[A-Z]+$/.test(v),
    },
];

/**
 * The HARVEST control's gate half (issue #197).
 *
 * A key the policy lists in `harvestFields` -- a birth date, a passport or
 * ticket number, a card's last four, a voucher code -- holds personal data
 * that looks like nothing, so no shape can find it. The scrub replaces every
 * scalar leaf beneath such a key (`har-harvest.js`); the gate BLOCKS any leaf
 * there that is not one of its fakes. It needs no originals: it reads the
 * output's own shape, so it stays a linear check over the scrubbed capture.
 *
 * The fake shapes are OWNED HERE, because recognising them is the gate's job,
 * and the scrub writes exactly these:
 *
 *   string  `hv-` and twelve letters from a..p. No digit, so it can never
 *           complete a card, a phone number or a hex run; no shape fires on it.
 *   number  the same digit count, starting `99` (`0` for one digit), with a
 *           sign and decimal point kept where they stood. `99` is no card
 *           issuer's prefix, and the count keeps the JSON type and width.
 *
 * The number scheme is the weak half, and that is accepted rather than hidden:
 * a REAL number under a harvest key that happens to start `99`, or a real
 * single digit `0`, passes this check. The gate has no originals to compare
 * against, so a reserved shape is the only evidence it can read; the scrub
 * replaces such a value regardless, so this costs a missed REPORT, never a
 * missed replacement.
 *
 * `true`, `false`, `null` and the empty string carry nothing, and pass.
 */
const HARVEST_KIND = 'harvest-field';
const HARVEST_STRING_FAKE_PREFIX = 'hv-';
const HARVEST_STRING_FAKE_RE = /^hv-[a-p]{12}$/;
const HARVEST_NUMBER_RE = /^-?\d+(?:\.\d+)?$/;

function isHarvestFake(value) {
    if (typeof value !== 'string') return false;
    if (HARVEST_STRING_FAKE_RE.test(value)) return true;
    if (!HARVEST_NUMBER_RE.test(value)) return false;
    const digits = value.replace(/[-.]/g, '');
    return digits === '0' || (digits.length >= 2 && digits.startsWith('99'));
}

/**
 * The advisory finding for a body too large to walk that names a harvest key.
 * Its fingerprint is of the KEY NAME, never of a value: none was read.
 */
function unwalkedHarvestLeak(key, policy) { return unwalkedLeak(HARVEST_KIND, key, policy); }

function unwalkedLeak(kind, key, policy) {
    const leak = classifiedLeak(kind, 'identity', `unwalked:${key}`, policy);
    const setting = leak.setting === 'off' ? 'off' : 'advise';
    return Object.assign(leak, { setting, gating: false, unwalked: true });
}

/**
 * UNNAMED TEXT (#546). A service that answers with plain lists --
 * `[["Quarterly planning", "Springfield", ["Jane Doe"]]]` -- gives a title, a
 * place, a name or a line of speech neither a shape nor a field name, so no
 * other control can see it. So a string at a place with NO NAME OF ITS OWN
 * that reads as WORDS is private until the policy's `publicLists` says the
 * list is public. The scrub replaces it with the harvest's string fake; the
 * gate blocks one that is not a fake. `scanJsonSource` decides which places
 * are unnamed; this decides what reads as words.
 *
 * Codes stay, because they document the protocol: `USD`, `en-US`, `wrb.fr`,
 * an id, a number, a URL. So a lone word is text only in ordinary writing: small
 * letters after at most one capital (`McDonald` and `O'Brien` included), five or
 * more capitals, or a script that has no case. A lone token of letters AND digits reads as an id
 * and passes, and so does `camelCase` or `snake_case`: a known miss.
 */
const UNNAMED_KIND = 'unnamed-text';
const HAS_WORD_RE = /[\p{L}\p{M}]{2}/u;
// Every repeat starts with a character the one before it cannot end with, so
// there is one way to read any value and nothing to backtrack over.
const LOWER = '[\\p{Ll}\\p{M}]';
const EDGE = '[^\\p{L}\\p{N}\\p{M}\\s]{0,3}';
const LONE_WORD_RE = new RegExp(`^${EDGE}(?:`
    + `(?:\\p{Lu}['\\u2019])?\\p{Lu}${LOWER}+(?:['\\u2019-]?\\p{Lu}${LOWER}{2,}|['\\u2019-]${LOWER}+)*`
    + `|\\p{Lu}['\\u2019]${LOWER}+`
    + `|${LOWER}{2,}(?:['\\u2019-]${LOWER}+)*`
    + `)${EDGE}$`, 'u');
const UNCASED_WORD_RE = /\p{Lo}[\p{Lo}\p{Lm}\p{M}]/u;
const SENTINEL_RE = /^<[A-Za-z][\w:.-]{0,80}>$/;
const LONE_CAPITALS_RE = /^\p{Lu}{5,}[.,!?;:]?$/u;
const LOCALE_RE = /^[a-z]{2,3}(?:-[A-Za-z]{2,4})?$/;
// Words of the wire, not of a person: Google's batchexecute frame names, HTTP
// methods, and what the other controls write in place of a value.
const WIRE_WORDS = new Set(['generic', 'true', 'false', 'null', 'undefined', 'none', 'POST', 'PATCH', 'DELETE', 'OPTIONS', 'REDACTED']);

function isUnnamedText(value) {
    if (typeof value !== 'string' || value.length < 2 || isHarvestFake(value)) return false;
    // What the literal pass writes, such as `<OperatorName>`.
    if (SENTINEL_RE.test(value)) return false;
    if (/\s/.test(value.trim())) return HAS_WORD_RE.test(value);
    // Chinese, Japanese and Thai put no space between words, and no code is
    // written in them.
    if (UNCASED_WORD_RE.test(value) && !/^https?:\/\//i.test(value)) return true;
    const word = value.trim();
    // Longer than any word: a token, and the bound on the pattern below.
    if (word.length > 64 || WIRE_WORDS.has(word) || LOCALE_RE.test(word)) return false;
    return LONE_WORD_RE.test(word) || LONE_CAPITALS_RE.test(word);
}

/**
 * Does `text`, from `from` on, hold unnamed text the walk did not reach? Read
 * from the raw source: a string that opens a list or follows a comma, is not a
 * key, and reads as words. A loop and not a pattern: a pattern overflowed the
 * stack on one string of several million characters.
 */
function unnamedTextInRawText(text, from, level = 0) {
    const blank = (c) => c === ' ' || c === '\n' || c === '\r' || c === '\t';
    for (let i = text.indexOf('"', from || 0); i >= 0; i = text.indexOf('"', i)) {
        let before = i - 1;
        while (before >= 0 && blank(text[before])) before--;
        let end = i + 1;
        while (end < text.length && text[end] !== '"') end += text[end] === '\\' ? 2 : 1;
        let after = end + 1;
        while (after < text.length && blank(text[after])) after++;
        if (before >= 0 && (text[before] === '[' || text[before] === ',') && text[after] !== ':') {
            const raw = text.slice(i + 1, end);
            let value = raw;
            if (raw.includes('\\')) try { value = JSON.parse(`"${raw}"`); } catch { /* read as written */ }
            // A document in the string, as a streamed answer carries its payload.
            // Each level is unescaped, so shorter: a few levels, as the walk reads.
            const nested = /^\s*[[{]/.test(value) && value !== raw && level < STRUCTURAL_LIMITS.maxNestedDocs;
            if (nested ? unnamedTextInRawText(value, 0, level + 1) : isUnnamedText(value)) return true;
        }
        i = end + 1;
    }
    return false;
}

/** Did a walk that ended with `status` leave unnamed text unread: past its budget, or past the place it stopped? */
function unreadUnnamedText(text, status) {
    if (status.unwalked) return unnamedTextInRawText(text);
    return status.cutAt !== undefined && unnamedTextInRawText(text, status.cutAt);
}

/** Does "no field name" make text private in `entry`? Not where the class is off, nor on a list the project marked public. */
function readsUnnamedText(entry, policy) {
    if (!policy || settingFor(policy, 'identity', UNNAMED_KIND) === 'off') return false;
    return !harPolicy.isPublicList(policy, entry && entry.request && entry.request.url);
}

/** True when a leaf under a harvest key still carries data that is not a fake. */
function harvestLeafLeaks(value, isString) {
    if (typeof value !== 'string' || value === '') return false;
    if (!isString && (value === 'true' || value === 'false' || value === 'null')) return false;
    return !isHarvestFake(value);
}

/**
 * What one scalar leaf says to the field rules: a finding, evidence against
 * one, or nothing.
 *
 * The VALUE check runs first and the field name is resolved only for a leaf
 * that passes it (review of #195): resolving a name for every scalar made the
 * gate ~17x slower on a large body, and the name work grows with the key.
 * `field` is a thunk for that reason. Returns `{ leak }`, `{ against }` (a
 * `kind:fingerprint` key), or null.
 */
function fieldRuleVerdict(field, value, policy) {
    if (typeof value !== 'string') return null;
    for (const rule of FIELD_LEAK_RULES) {
        if (!rule.valueOk(value)) continue;
        const name = field();
        const type = typeof name === 'string' && name !== '' ? fieldTypeFor(name, policy) : null;
        if (type === rule.name) return { leak: classifiedLeak(rule.name, rule.class, value, policy) };
        if (rule.contradictable(value)) return { against: `${rule.name}:${fingerprint(value)}` };
    }
    return null;
}

/**
 * The field-named finding for `value` held DIRECTLY by `field`, or null.
 * Classified exactly as `findLeaks` classifies a shape finding.
 */
function findFieldLeak(field, value, policy) {
    const verdict = fieldRuleVerdict(() => field, value, policy);
    return verdict && verdict.leak ? verdict.leak : null;
}

/**
 * Issuer identification numbers, as DATA.
 *
 * `Luhn-valid 13-19 digit run` is not the predicate "credit card number" --
 * ~10% of ALL digit runs are Luhn-valid by chance, so a real JSON API's own
 * numeric identifiers (13-19 digits, everywhere, by the hundred) were reported
 * as leaked cards and the gate deleted its own output (issue #295). A card
 * number also carries an ASSIGNED issuer identifier at a LENGTH that issuer
 * actually mints; a trip id or a Unix-ms timestamp does not.
 *
 * `prefixes` are numeric ranges over the leading digits, matched at the width
 * of the range's own bounds, so `[51, 55]` is "the first two digits are 51-55"
 * and `[2221, 2720]` is "the first four are 2221-2720". Both bounds inclusive;
 * a single value is written as an equal pair.
 *
 * This is deliberately a table and not a chain of `if`s: the rules change when
 * the card networks change them, and a table is edited without re-reading any
 * control flow.
 *
 * It stays in CODE rather than in `har-policy.default.json` because it is a
 * public payment-network standard, not anybody's project concept -- an
 * editorial decision, not a technical constraint. Nothing prevents the move:
 * `har-shapes.js` requires `har-policy.js` one-way, `har-policy.js` requires
 * nothing back, and a JSON data file requires nothing at all. Said plainly so
 * a maintainer does not go looking for an obstacle that is not there. What IS a
 * project concept is which markets a consumer operates in, so the merged
 * policy's `cardIssuers` appends further ranges to this table -- Maestro and
 * RuPay being the obvious ones. Maestro is deliberately absent from the shipped
 * table: its range (50, 56-69) at lengths 12-19 overlaps Discover and UnionPay
 * and would reopen the false-positive surface #295 closed, so a repo that needs
 * it declares it and owns the consequence.
 */
const CARD_ISSUERS = [
    { brand: 'visa',       prefixes: [[4, 4]],                                   lengths: [13, 16, 19] },
    { brand: 'mastercard', prefixes: [[51, 55], [2221, 2720]],                   lengths: [16] },
    { brand: 'amex',       prefixes: [[34, 34], [37, 37]],                       lengths: [15] },
    { brand: 'discover',   prefixes: [[6011, 6011], [644, 649], [65, 65]],       lengths: [16, 19] },
    { brand: 'jcb',        prefixes: [[3528, 3589]],                             lengths: [16, 17, 18, 19] },
    { brand: 'unionpay',   prefixes: [[62, 62]],                                 lengths: [16, 17, 18, 19] },
    { brand: 'diners',     prefixes: [[300, 305], [3095, 3095], [36, 36], [38, 39]], lengths: [14, 15, 16, 17, 18, 19] }
];

/**
 * True when `s` begins with an assigned issuer identification number AND is a
 * length that issuer mints. Both halves are required: `4` at 17 digits is no
 * more a Visa than `98` at 16 digits is anything at all.
 *
 * `policy` may add ranges and can never remove one, so an absent policy is the
 * shipped standard and nothing weaker -- the same rule the loader applies to the
 * secret classes, for the same reason: a missing policy file must never be the
 * thing that quietly downgrades a detector.
 */
function hasAssignedIin(s, policy) {
    const issuers = policy && Array.isArray(policy.cardIssuers) && policy.cardIssuers.length
        ? [...CARD_ISSUERS, ...policy.cardIssuers]
        : CARD_ISSUERS;
    for (const issuer of issuers) {
        if (!issuer.lengths.includes(s.length)) continue;
        for (const [low, high] of issuer.prefixes) {
            // Range bounds are written at their own digit width, and that
            // width is how many leading digits the comparison consumes.
            const width = String(high).length;
            const head = Number(s.slice(0, width));
            if (head >= low && head <= high) return true;
        }
    }
    return false;
}

/**
 * ISO 13616 mod-97. Shared definition with pii.js by intent: the scrubber
 * removes an IBAN and this gate fails a reference that still has one, and if
 * the two disagreed about what an IBAN is, one of them would be wrong on every
 * capture.
 *
 * There is deliberately NO `device-id` pattern here. IDFA and GAID are plain
 * UUIDs, and a UUID is the most common identifier shape in any API -- request
 * ids, trace ids, idempotency keys. Gating on that shape would report every
 * one of them. `pii.js` scrubs advertising ids by FIELD NAME, which is the only
 * evidence that exists for them.
 */
function ibanChecksumOk(value) {
    const s = String(value).toUpperCase();
    if (s.length < 15 || s.length > 34) return false;
    const rearranged = s.slice(4) + s.slice(0, 4);
    let remainder = 0;
    for (const ch of rearranged) {
        const code = ch.charCodeAt(0);
        let part;
        if (code >= 48 && code <= 57) part = String(code - 48);
        else if (code >= 65 && code <= 90) part = String(code - 55);
        else return false;
        for (const digit of part) remainder = (remainder * 10 + (digit.charCodeAt(0) - 48)) % 97;
    }
    return remainder === 1;
}

function luhnValid(s) {
    let sum = 0, alt = false;
    for (let i = s.length - 1; i >= 0; i--) {
        let d = s.charCodeAt(i) - 48;
        if (d < 0 || d > 9) return false;
        if (alt) { d *= 2; if (d > 9) d -= 9; }
        sum += d; alt = !alt;
    }
    return sum % 10 === 0;
}

/**
 * What a policy says about one class of finding: `gate`, `advise` or `off`.
 *
 * An ABSENT policy means `gate`, for every kind. Both verifiers call in
 * without one today, and the strictest reading is the only safe default: a
 * missing policy file must never be the thing that quietly downgrades a gate.
 * The same applies to a kind the policy does not name -- a pattern nobody
 * classified is not thereby exempt. (`har-shapes-class.test.js` case 2 stops
 * that going unnoticed: every pattern must be named by the default policy.)
 */
function settingFor(policy, cls, kind) {
    if (!policy || !policy.classes || !policy.classes[cls]) return 'gate';
    const setting = policy.classes[cls][kind];
    return setting === undefined ? 'gate' : setting;
}

/**
 * Scan `text` for leaked values, classified.
 *
 * A finding carries `{ kind, class, setting, gating, waived, fingerprint,
 * length }` and never the value. `gating` is the single field a caller needs
 * in order to decide whether to fail; `setting` and `waived` are what it needs
 * in order to REPORT, which matters just as much:
 *
 *   * A `secret` gates unconditionally -- the policy loader refuses to let a
 *     project lower a secret class, so this needs no special case here.
 *   * An `identity` gates only where the consumer asked for it. Shape carries
 *     no provenance: a Luhn-valid 16-digit run is a card, a trip id, or ~10%
 *     of digit runs by chance, and gating on that deleted 1413 trip ids and
 *     the artifact with them.
 *   * A waived or disabled finding is still RETURNED, marked. It has left the
 *     gate, not the report. A finding that vanished outright would be an
 *     invisible loosening -- the same failure the policy loader's
 *     `loosenedSecretNames` exists to prevent, and the reason a lapsing waiver
 *     is worth anything at all.
 */
function findLeaks(text, policy, bareHost) {
    const leaks = [];
    let hosts;
    for (const p of LEAK_PATTERNS) {
        p.re.lastIndex = 0;
        for (const match of text.matchAll(p.re)) {
            const m = match[0];
            if (p.precheck && !p.precheck(m, policy)) continue;
            if (p.isFake(m)) continue;
            if (HOST_LABEL_KINDS.has(p.name)) {
                if (hosts === undefined) hosts = hostSpans(text, bareHost);
                if (isHostLabel(hosts, text, match.index, m.length)) continue;
            }
            leaks.push(classifiedLeak(p.name, p.class, m, policy));
        }
    }
    return leaks;
}

// --- Host names are structure (#78) -------------------------------------------
//
// A host whose label is 32 hex characters (a CDN bucket, a tenant id) is the
// NAME of a machine, not a value a request carries: replacing it leaves a URL
// that parses and points nowhere. SKILL.md: "an authority is structure, not
// payload", which #77 made true for the PII pass. These are the hosts, read by
// grammar and shared by the scrub's shape patterns and this gate, so the two
// agree on exactly which matches are a host's label:
//
//   * the host of a URL written anywhere in a string -- `scheme://host` or
//     `scheme:\/\/host` (JSON-escaped), or `//host` at the start of a token --
//     after any userinfo (`user:pass@`, which IS a credential) and before any
//     `:port`;
//   * the whole value of a `Host` or `:authority` header that is a host name,
//     `label.label[:port]` with an alphabetic last label -- only there, by the
//     header's NAME (`bareHost`): elsewhere `<hex32>.pdf` is a file, not a host.
//
// A URL's host is exempt only on the web schemes (`http`, `https`, `ws`, `wss`,
// or a scheme-less `//host`) and only when it is a DNS name with an alphabetic
// last label: `myapp://<token>` and `x-cb://<token>.json` are custom-scheme deep
// links whose "host" is often a capability token (review of #78).
//
// Only a WHOLE label is exempt -- the match must run from one `.` (or the
// host's edge) to the next -- so a host never hides a longer value.
const HOST_LABEL_KINDS = new Set(['hex32', 'hex64', 'uuid']);
const HOST_HEADERS = new Set(['host', ':authority']);
/** True for a header whose whole value is a host name (`Host`, `:authority`). */
function isHostHeader(name) { return typeof name === 'string' && HOST_HEADERS.has(name.toLowerCase()); }
const BARE_HOST = /^[A-Za-z0-9-]{1,63}(?:\.[A-Za-z0-9-]{1,63})*\.[A-Za-z]{2,63}\.?(?::\d{1,5})?$/;
const URL_HOST = /(?:[A-Za-z][A-Za-z0-9+.-]{0,31}:)?(?:\/\/|\\\/\\\/)([^\s/\\?#"'<>()[\]{},;|^`]{1,512})/g;
const HOST_TOKEN_START = /["'=(<,\s]/;
const WEB_SCHEMES = new Set(['http', 'https', 'ws', 'wss']);
const DNS_NAME = /^[A-Za-z0-9-]{1,63}(?:\.[A-Za-z0-9-]{1,63})*\.[A-Za-z]{2,63}\.?$/;

/** The `[from, to)` spans of `text` that are a host name; `bareHost` for a Host header's value. */
function hostSpans(text, bareHost) {
    const spans = [];
    if (bareHost && BARE_HOST.test(text)) {
        const colon = text.lastIndexOf(':');
        spans.push([0, colon > 0 && /^:\d+$/.test(text.slice(colon)) ? colon : text.length]);
        return spans;
    }
    if (text.indexOf('//') < 0 && text.indexOf('\\/\\/') < 0) return spans;
    URL_HOST.lastIndex = 0;
    let m;
    while ((m = URL_HOST.exec(text)) !== null) {
        const slashes = m[0].length - m[1].length;
        const at = m.index;
        // `//host` with no scheme only at the start of a token, so a `// note`
        // in a script, or a path's `a//b`, is not a host.
        const schemeLess = m[0].startsWith('//') || m[0].startsWith('\\/');
        if (schemeLess && at > 0 && !HOST_TOKEN_START.test(text[at - 1])) continue;
        if (!schemeLess && !WEB_SCHEMES.has(m[0].slice(0, m[0].indexOf(':')).toLowerCase())) continue;
        let from = at + slashes;
        let to = from + m[1].length;
        const userinfo = m[1].lastIndexOf('@');
        if (userinfo >= 0) from += userinfo + 1;
        const port = /:\d{0,5}$/.exec(text.slice(from, to));
        if (port) to -= port[0].length;
        if (to > from && DNS_NAME.test(text.slice(from, to))) spans.push([from, to]);
    }
    return spans;
}

/** True when `keyPath` is the value of an entry's `Host` or `:authority` header. */
function isHostHeaderPath(entry, keyPath) {
    const m = /^(request|response)\.headers\[(\d+)\]\.value$/.exec(keyPath || '');
    if (!m) return false;
    const h = entry && entry[m[1]] && Array.isArray(entry[m[1]].headers) && entry[m[1]].headers[Number(m[2])];
    return Boolean(h && isHostHeader(h.name));
}

/** True when `[at, at+length)` is one whole label of a host span. */
function isHostLabel(spans, text, at, length) {
    const end = at + length;
    for (const [from, to] of spans) {
        if (at < from || end > to) continue;
        return (at === from || text[at - 1] === '.') && (end === to || text[end] === '.');
    }
    return false;
}

/** One finding for value `m` of `kind`: setting, waiver and fingerprint, never the value. */
function classifiedLeak(kind, cls, m, policy) {
    const print = fingerprint(m);
    const setting = settingFor(policy, cls, kind);
    const waived = policy ? harPolicy.isWaived(policy, kind, print) : false;
    return {
        kind,
        class: cls,
        setting,
        waived,
        gating: !waived && setting === 'gate',
        fingerprint: print,
        length: m.length,
    };
}


// Percent-decode every escape sequence in place, so a secret nested inside an
// encoded parameter is scanned by the same patterns as one on the wire. Two
// passes, because a value inside an already-encoded parameter is encoded twice.
function decodedShadow(text) {
    let out = text;
    for (let pass = 0; pass < 2; pass++) {
        out = out.replace(/(?:%[0-9A-Fa-f]{2})+/g, (m) => {
            try { return decodeURIComponent(m); } catch { return m; }
        });
    }
    return out;
}

/**
 * Scan `text` AND a percent-decoded view of it.
 *
 * An email inside a `variables=<percent-encoded JSON>` blob is spelled
 * `%40`, so a scan of the wire text alone never sees it. Both verifiers use
 * this, so the gate on the committed reference is not weaker than the gate on
 * the intermediate it came from.
 */
function findLeaksDeep(text, policy) {
    const leaks = findLeaks(text, policy);
    const shadow = decodedShadow(text);
    if (shadow === text) return leaks;

    const seen = new Set(leaks.map((l) => `${l.kind}:${l.fingerprint}`));
    for (const l of findLeaks(shadow, policy)) {
        if (!seen.has(`${l.kind}:${l.fingerprint}`)) leaks.push(l);
    }
    return leaks;
}

/**
 * A short, non-reversible tag for a matched value: enough to distinguish two
 * findings and to confirm one is gone, without ever printing the value.
 */
function fingerprint(value) {
    // 12 hex characters, not 8: findings are deduplicated by this tag, and a
    // 32-bit prefix is small enough to make an accidental merge of two
    // genuinely different secrets conceivable.
    return crypto.createHash('sha256').update(value).digest('hex').slice(0, 12);
}

/**
 * Render a finding for a human, with no part of the value in it.
 *
 * The location is the part that makes a finding actionable. What this
 * replaced read `credit-card (fingerprint 4f2a..., 13 chars)` -- repeated 1413
 * times, with the file already deleted, which is a report that tells its
 * reader nothing except that the tool is angry.
 */
const CONTRADICTED_WHY = "value kept at its booking field because it also appears under a non-booking field; if it is a status word, waive it by fingerprint; if it is a real booking reference, it is leaking";

function describeLeak(leak) {
    // Why it is not blocking matters as much as that it is not. A waived
    // secret is not "advisory" -- somebody signed for it, with a reason and an
    // expiry -- and a disabled class is not either: the project turned it off.
    // Collapsing all three into one word is how a report stops meaning
    // anything, which is the disease this whole issue treats.
    const parts = [`${leak.kind}`];
    if (leak.class) {
        let why = '';
        if (leak.waived) why = ' waived';
        else if (leak.identifierField) why = ' identifier-shaped';
        else if (leak.contradicted) why = ' contradicted';
        else if (leak.unwalked) why = ' body not walked';
        else if (leak.setting === 'off') why = ' class disabled';
        else if (leak.gating === false) why = ' advisory';
        parts.push(`[${leak.class}${why}]`);
    }
    if (leak.entryIndex !== undefined) {
        parts.push(`at entry ${leak.entryIndex} ${leak.keyPath || `(inside encoded ${leak.enclosing})`}`);
    }
    const counted = leak.count > 1 ? `, x${leak.count}` : '';
    const waived = leak.waived ? ', WAIVED' : '';
    parts.push(`(fingerprint ${leak.fingerprint}, ${leak.length} chars${counted}${waived})`);
    // A contradicted finding that still blocks carries its reason on the line:
    // the scrub left the value in place on purpose, and only the operator can
    // say which it is (#195).
    if (leak.contradicted && !leak.waived && leak.setting !== 'off') {
        if (leak.againstAt) parts.push(`(evidence against at entry ${leak.againstEntry} ${leak.againstAt})`);
        parts.push(`-- ${CONTRADICTED_WHY}`);
    }
    return parts.join(' ');
}

/**
 * HAR-spec fields inside an entry that WE wrote, skipped by the entry walk.
 *
 * The scoping fix is about provenance, not about a list of interesting nodes.
 * The whole-document sweep reported our own annotations -- `log.comment`,
 * `log.creator`, a fingerprint the scrubber had itself recorded -- as leaks in
 * the file it had just scrubbed. Walking `log.entries[]` removes the envelope;
 * this removes the handful of our-own fields that live inside an entry.
 *
 * Everything else in an entry IS scanned, including fields no spec mentions. A
 * capture tool that adds one is adding wire data, and an allowlist of the
 * nodes somebody thought of is how a secret in an unanticipated field walks
 * straight through a gate that reports itself clean.
 *
 * This skip applies ONLY to the entry's own structure. It is never applied
 * inside a parsed body: `comment` is our field on an entry and somebody's
 * actual content in a response, and confusing the two would hide real data.
 */
const ENTRY_OWN_FIELDS = new Set(['comment', 'timings', 'cache']);

function collectEntryStrings(entry, emit) {
    for (const key of Object.keys(entry)) {
        if (ENTRY_OWN_FIELDS.has(key)) continue;
        walkJsonStrings(entry[key], key, emit, 0);
    }
}

/**
 * Walk a parsed JSON value, reporting each string with its key path appended
 * to `base`, so a finding in a response body says WHICH field held it.
 */
function walkJsonStrings(value, base, emit, depth) {
    if (depth > 40) return;
    if (typeof value === 'string') { emit(base, value); return; }
    // A scalar that is not a string is still a value somebody sent, and it is
    // emitted here so it gets a precise key path rather than only being caught
    // by the raw-text pass at body level.
    //
    // But ONLY when the parser's copy is faithful. An integer past 2^53 comes
    // back rounded, and rounding is wrong in both directions: it drops real
    // cards longer than 16 digits, and it invents them -- `4560847124165743100`
    // is not a card, yet it parses to `4560847124165743000`, which carries an
    // assigned issuer identifier and passes Luhn. Reporting that would hand the
    // operator a fingerprint matching no bytes in the file: unfindable,
    // unverifiable, and not even waivable, since a waiver keys on a value that
    // was never there. Lossy numbers are left to the raw-text pass, which reads
    // what was actually on the wire.
    if (typeof value === 'number' || typeof value === 'boolean' || typeof value === 'bigint') {
        if (typeof value === 'number' && Number.isInteger(value) && !Number.isSafeInteger(value)) return;
        emit(base, String(value));
        return;
    }
    if (Array.isArray(value)) {
        value.forEach((v, i) => walkJsonStrings(v, `${base}[${i}]`, emit, depth + 1));
        return;
    }
    if (value !== null && typeof value === 'object') {
        for (const key of Object.keys(value)) {
            walkJsonStrings(value[key], `${base}.${key}`, emit, depth + 1);
        }
    }
}

/**
 * Budgets for the structural walk over a body's SOURCE TEXT.
 *
 * The walk runs over multi-hundred-megabyte bodies in the field, so every
 * dimension that can grow without bound has a ceiling. Exceeding one costs
 * PRECISION and never COVERAGE: the raw-text pass runs regardless, so an
 * over-budget body still gates, it just reports at the body node instead of at
 * a key path -- which is exactly today's behaviour.
 */
const STRUCTURAL_LIMITS = Object.freeze({
    // Above this the structural walk is skipped outright. A single linear pass
    // is cheap per character, but "cheap per character" is not a bound.
    maxChars: 32 * 1024 * 1024,
    // Scalars emitted. A body can be small and still describe a million leaves.
    maxNodes: 500000,
    // Nesting. Also what keeps a recursive descent off the JS stack limit: a
    // 20k-deep array of arrays is a two-line body and a stack overflow.
    maxDepth: 60,
    // How many times a JSON document may be found serialised inside a JSON
    // string. Providers ship one such layer routinely; three is generous.
    maxNestedDocs: 3,
    // Shortest value any pattern can match (an email, `a@b.co`). Below it the
    // patterns cannot fire, so running eight regexes over the scalar is pure
    // cost -- and most leaves in a real payload are shorter than this.
    minScalarChars: 6,
    // How far in to look for the opening brace of a body behind an
    // anti-hijacking prefix (`for (;;);`, `)]}'`).
    prefixScanChars: 16,
    // Structural key paths remembered per distinct value. A value echoed a
    // thousand times must not cost a thousand strings; past the cap the extra
    // occurrences report at the body node, which is where they used to report.
    maxPathsPerValue: 64,
});

const LITERAL_END = new Set([',', '}', ']', ' ', '\t', '\n', '\r']);
const LITERAL_RE = /^(-?(0|[1-9]\d*)(\.\d+)?([eE][-+]?\d+)?|true|false|null)$/;

/** Thrown when a budget is exhausted; caught with the syntax errors. */
class ScanBudgetError extends Error {}

/**
 * Walk a JSON document as SOURCE TEXT, emitting `(keyPath, scalarText)`.
 *
 * Not `JSON.parse`. The parser is not a faithful copy of the wire: an integer
 * past 2^53 comes back rounded, which is every provider object id above 16
 * digits -- and those ids are precisely the values being located. Reading them
 * through the parser meant the walk had to skip them (a rounded value's
 * fingerprint matches no bytes in the file), so they never got a key path, and
 * 135 of 176 field findings reported only `response.content.text`. A scan over
 * the source text emits the digits that are actually there.
 *
 * It also never materialises the document, which is what makes a
 * hundred-megabyte body a linear scan rather than a heap allocation.
 *
 * Returns true when the document was consumed end to end.
 */
function scanJsonSource(text, start, base, emit, budget, nestDepth, inherited, edits) {
    let i = start;
    const n = text.length;

    const fail = () => { throw new SyntaxError('not json'); };

    function ws() {
        while (i < n) {
            const c = text.charCodeAt(i);
            if (c === 32 || c === 9 || c === 10 || c === 13) i++; else break;
        }
    }

    function readString() {
        const from = i;
        i++;
        while (i < n) {
            const c = text.charCodeAt(i);
            if (c === 92) { i += 2; continue; }          // escape: skip the pair
            if (c === 34) {
                i++;
                try { return JSON.parse(text.slice(from, i)); } catch { return fail(); }
            }
            if (c < 0x20) fail();                         // control char: not a JSON string
            i++;
        }
        return fail();
    }

    // `under` is true when this leaf or any ancestor key is a harvest field
    // (#197). The REWRITE half runs only for the scrub (`rewriteJsonBody`):
    // a leaf under such a key is recorded as an edit over the source offsets
    // [from, to). `rewrite` is asked for its replacement only once the walk is
    // believed (`applyEdits`): asked here, it enrolled -- and then swept from
    // the capture -- words of a script that a rejected guess had begun to read.
    // `unnamed` is true at a place with no field name of its own (#546).
    function emitScalar(keyPath, value, under, isString, from, to, unnamed) {
        if (++budget.nodes > STRUCTURAL_LIMITS.maxNodes) { budget.exceeded = true; throw new ScanBudgetError('nodes'); }
        const text = budget.unnamedText && unnamed && !under && isString && isUnnamedText(value);
        emit(keyPath, value, under, isString, text);
        if (edits && (under || text)) edits.push({ from, to, leaf: [value, isString, keyPath, text] });
    }

    // A string that is itself a JSON document is walked as one, so a
    // double-encoded payload names its own fields instead of reporting the
    // blob that carries it. The nested walk must succeed COMPLETELY before its
    // paths are believed -- a half-parsed guess would attach confident key
    // paths to a string that merely starts with a brace.
    function emitStringValue(keyPath, value, under, from, to, unnamed) {
        if (nestDepth < STRUCTURAL_LIMITS.maxNestedDocs
            && value.length <= STRUCTURAL_LIMITS.maxChars
            && /^\s*[[{]/.test(value)) {
            const buffered = [];
            const inner = edits ? [] : null;
            const nested = scanJsonSource(value, 0, keyPath, (p, v, u, s, t) => buffered.push([p, v, u, s, t]),
                budget, nestDepth + 1, under, inner);
            if (nested) {
                for (const [p, v, u, s, t] of buffered) emit(p, v, u, s, t);
                if (inner && inner.length) edits.push({ from, to, nested: { value, edits: inner } });
                return;
            }
        }
        emitScalar(keyPath, value, under, true, from, to, unnamed);
    }

    function value(keyPath, depth, under, unnamed) {
        if (depth > STRUCTURAL_LIMITS.maxDepth) { budget.exceeded = true; throw new ScanBudgetError('depth'); }
        ws();
        if (i >= n) fail();
        const c = text[i];
        if (c === '{') return object(keyPath, depth, under);
        if (c === '[') return array(keyPath, depth, under, unnamed);
        if (c === '"') {
            const from = i;
            const s = readString();
            return emitStringValue(keyPath, s, under, from, i, unnamed);
        }
        const from = i;
        while (i < n && !LITERAL_END.has(text[i])) i++;
        const raw = text.slice(from, i);
        // A number is emitted as the DIGITS THAT ARE THERE, not as a reparsed
        // double -- see the header. `true`/`false`/`null` come through as
        // themselves and match nothing, which is correct and costs nothing.
        if (!LITERAL_RE.test(raw)) fail();
        return emitScalar(keyPath, raw, under, false, from, i);
    }

    function object(keyPath, depth, under) {
        i++;
        ws();
        if (text[i] === '}') { i++; return; }
        for (;;) {
            ws();
            if (text[i] !== '"') fail();
            const key = readString();
            ws();
            if (text[i] !== ':') fail();
            i++;
            if (budget.onKey) budget.onKey(key);
            // A harvest key covers its WHOLE subtree (#197): once true, `under`
            // stays true below. One memoised test per key, never per leaf.
            value(`${keyPath}.${key}`, depth + 1,
                under || (budget.harvestKey !== null && budget.harvestKey(key)),
                // A number is a position, not a name: `{"7": "Jane Doe"}` (#546).
                /^\d+$/.test(key));
            ws();
            if (text[i] === ',') { i++; continue; }
            if (text[i] === '}') { i++; return; }
            fail();
        }
    }

    // A list held directly by a named key lends its elements that name:
    // `"tags": ["a b"]`. Any other list, one inside it included, does not (#546).
    function array(keyPath, depth, under, unnamed) {
        i++;
        ws();
        if (text[i] === ']') { i++; return; }
        for (let index = 0; ; index++) {
            ws();
            // An item left out, `[1,,"x"]`: Google writes a null this way.
            if (text[i] === ',') { i++; continue; }
            if (text[i] === ']') { i++; return; }
            value(`${keyPath}[${index}]`, depth + 1, under, unnamed || text[i] === '[');
            ws();
            if (text[i] === ',') { i++; continue; }
            if (text[i] === ']') { i++; return; }
            fail();
        }
    }

    try {
        value(base, 0, inherited === true, true);
        ws();
        // Where this document ENDED, so a caller can walk the next one of a
        // concatenated or line-delimited body (#197). Nested scans write it
        // too, but the outer document writes last.
        budget.lastEnd = i;
        return i >= n;
    } catch {
        budget.lastEnd = -1;
        budget.cutAt = i;
        // Malformed, truncated, or over budget. Whatever was emitted before
        // this point came from well-formed input, so the caller keeps it: HAR
        // bodies are truncated in the field, and the paths resolved before the
        // cut are the ones an operator would otherwise have to find by hand.
        return false;
    }
}

// The anti-hijacking prefixes that announce JSON, whole: `)]}'`, `)]}',`,
// `for (;;);`, `while(1);`, `{}&&`. Bounded, and matched at the start only.
const JSON_GUARD_RE = /^(?:\)\]\}'?,?|(?:for\s?\(\s?;\s?;\s?\)|while\s?\(\s?1\s?\))\s?;|\{\}\s?&&)/;
// One frame of a streamed answer: its length on a line, then its JSON. Google
// writes `)]}'`, then `1758\n[[...]]\n25\n[[...]]` (#546).
const FRAME_LENGTH_RE = /\d{1,12}[ \t]*\r?\n\s*/y;

/** Where the JSON document at or after `pos` begins, past white space and a frame length, or -1. */
function documentStart(text, pos) {
    let i = pos;
    while (i < text.length && ' \t\n\r'.includes(text[i])) i++;
    FRAME_LENGTH_RE.lastIndex = i;
    const frame = FRAME_LENGTH_RE.exec(text);
    if (frame) i += frame[0].length;
    return text[i] === '{' || text[i] === '[' ? i : -1;
}

/**
 * Walk `text` as a JSON body if it is one, emitting `(keyPath, scalarText)`.
 *
 * Returns true when a structural walk ran at all -- which is not the same as
 * having parsed cleanly. A caller uses this only for PRECISION; the raw-text
 * pass is what decides whether anything is reported.
 */
function walkJsonBody(text, base, emit, options) {
    if (typeof text !== 'string' || text.length === 0) return false;
    const opts = options || {};

    let start = 0;
    while (start < text.length && ' \t\n\r'.includes(text[start])) start++;
    if (start >= text.length) return false;
    // A KNOWN guard is no guess: what follows it is anchored JSON, in one
    // document or in several with their lengths between them (#546). The guess
    // below needs ONE document that parses to the end of the body, so it read
    // nothing in a streamed answer, nor in a list with an object early in it.
    const guard = JSON_GUARD_RE.exec(text.slice(start, start + 64));
    const guarded = guard ? documentStart(text, start + guard[0].length) : -1;
    if (guarded >= 0) start = guarded;
    if (text.length > STRUCTURAL_LIMITS.maxChars) {
        // Not walked at all. A caller that needs to know -- the harvest, which
        // must not fail open silently (#197) -- is told when it looked like JSON.
        if (opts.status && (text[start] === '{' || text[start] === '[')) opts.status.unwalked = true;
        return false;
    }

    // `harvestKey` marks the leaves under a harvest field (#197); `edits`
    // collects them for the scrub to replace; `onKey` sees every
    // object key. All optional: a caller passing none gets the walk it always had.
    const budget = { nodes: 0, harvestKey: opts.harvestKey || null, onKey: opts.onKey || null,
        unnamedText: opts.unnamedText === true, exceeded: false, lastEnd: -1, cutAt: -1 };
    const edits = opts.edits || null;
    if (text[start] === '{' || text[start] === '[') {
        // Anchored: what was emitted before a cut is kept, and so are its edits.
        // A body of SEVERAL documents -- NDJSON, or JSON values written back to
        // back -- is walked document by document (#197): the walk used to stop
        // after the first and leave the rest unread by both engines.
        let pos = start;
        for (;;) {
            scanJsonSource(text, pos, base, emit, budget, 0, false, edits);
            const end = budget.lastEnd;
            pos = end < 0 ? -1 : documentStart(text, end);
            if (pos >= 0) continue;
            // Stopped before the end of the body: a syntax error, a frame that
            // is not JSON, a truncated capture. A caller that asks learns where.
            const cutAt = end < 0 ? budget.cutAt : end;
            if (opts.status && cutAt < text.length) opts.status.cutAt = cutAt;
            break;
        }
        if (opts.status && budget.exceeded) opts.status.unwalked = true;
        return true;
    }

    // A body behind some OTHER prefix is not JSON at offset zero, so a walk
    // anchored there resolves nothing for every response the provider sends.
    // Starting further in is a GUESS, though, so unlike the anchored
    // case it must parse end to end before its paths are believed: applied to
    // prose or markup that merely contains a brace, a partial parse would
    // attach confident-looking key paths to nothing.
    const guess = text.indexOf('{', start) >= 0 && text.indexOf('{', start) < STRUCTURAL_LIMITS.prefixScanChars
        ? text.indexOf('{', start)
        : (text.indexOf('[', start) >= 0 && text.indexOf('[', start) < STRUCTURAL_LIMITS.prefixScanChars
            ? text.indexOf('[', start) : -1);
    if (guess < 0) return false;

    const buffered = [];
    const guessed = edits ? [] : null;
    if (!scanJsonSource(text, guess, base, (p, v, u, s, t) => buffered.push([p, v, u, s, t]), budget, 0, false, guessed)) {
        if (opts.status && budget.exceeded) opts.status.unwalked = true;
        return false;
    }
    for (const [p, v, u, s, t] of buffered) emit(p, v, u, s, t);
    if (guessed) for (const e of guessed) edits.push(e);
    return true;
}

/**
 * `text` with each edit's replacement spliced in. Edits ascend and never
 * overlap. A nested document is written back as ONE string token, and only
 * when something in it changed, so an untouched string keeps its escapes.
 */
function applyEdits(text, edits, rewrite) {
    let out = '';
    let pos = 0;
    for (const e of edits) {
        let token = null;
        if (e.leaf) token = rewrite(...e.leaf);
        else {
            const inner = applyEdits(e.nested.value, e.nested.edits, rewrite);
            if (inner !== e.nested.value) token = JSON.stringify(inner);
        }
        if (typeof token !== 'string') continue;
        out += text.slice(pos, e.from) + token;
        pos = e.to;
    }
    return out + text.slice(pos);
}

/**
 * The scrub half of the harvest control (#197): `text` with every scalar leaf
 * under a harvest key rewritten by `rewrite(value, isString)`, which returns
 * the replacement TOKEN (JSON-encoded for a string) or null to leave it.
 *
 * The SAME walk the gate runs -- same grammar, same nested-document rule, same
 * budgets, same keep-what-parsed-before-a-cut rule -- so the scrub reaches
 * exactly the leaves the gate then checks. Bytes outside the rewritten tokens
 * are untouched, and an unchanged text comes back as the same string.
 */
function rewriteJsonBody(text, harvestKey, rewrite, extra) {
    if (!(harvestKey || (extra && extra.unnamedText)) || typeof text !== 'string') return text;
    const edits = [];
    walkJsonBody(text, '', () => {}, Object.assign({ harvestKey, edits }, extra || {}));
    return edits.length ? applyEdits(text, edits, rewrite) : text;
}

// A JSON key in raw text, quoted or escape-quoted (`"k":` or `\"k\":`).
// Bounded, so the scan stays linear over a body of any size.
const RAW_KEY_RE = /\\?"([A-Za-z0-9_$.-]{1,128})\\?"\s*:/g;

/**
 * The first harvest key named anywhere in `text`, read as RAW TEXT, or null.
 *
 * For a body the structural walk could not finish (past its size, leaf or
 * depth budget): neither engine knows which leaves sit under the key, so the
 * scrub cannot replace them and the gate cannot check them. Saying so is the
 * difference between a known miss and a silent one (#197).
 */
function harvestKeyInRawText(text, harvestKey) {
    if (!harvestKey || typeof text !== 'string') return null;
    RAW_KEY_RE.lastIndex = 0;
    let m;
    while ((m = RAW_KEY_RE.exec(text)) !== null) {
        if (harvestKey(m[1])) return m[1];
    }
    return null;
}

/**
 * Scan one string, structurally where it can be and as text where it cannot.
 *
 * A body that parses as JSON is walked so every finding carries a real key
 * path. A body that does not -- HTML, a minified JS asset, a multipart blob --
 * is still scanned as text, because those carry reverse-engineerable protocol
 * constants and skipping them by content type is the "scrub by size, not
 * sensitivity" mistake the issue calls out.
 */
function scanString(text, keyPath, policy, push, against, harvestKey, bareHost, unnamedText) {
    if (typeof text !== 'string' || text === '') return;

    // Three passes over one string, each seeing something the others cannot.
    // The hard part is counting: the passes overlap, so a naive "report each
    // fingerprint once" collapses two GENUINE occurrences of a value as
    // readily as it collapses one occurrence seen twice. The count is what an
    // operator reads to judge blast radius -- one stray echo versus the same
    // value in fifty places -- so it has to come from one authoritative pass
    // rather than from whatever the passes happen to agree on.
    //
    // The raw text is that authority: it is the actual bytes, and every
    // occurrence in it is a real occurrence. The structural pass contributes
    // PRECISION, not counts.

    // 1. Structural, for location. Records the key path of the first leaf
    //    carrying each value; pushes nothing yet.
    //
    //    Every path is recorded, not merely the first. The same value at two
    //    different keys is two occurrences and the two keys may not agree:
    //    `{"media_id": X, "billing": {"card_number": X}}` is downgraded by the
    //    first and must not be by the second, and keeping only the first key
    //    would decide the whole finding on whichever the serialiser happened
    //    to write earlier. The list is capped, because a value echoed a
    //    thousand times must not cost a thousand strings.
    const pathFor = new Map();
    const walkStatus = { unwalked: false };
    walkJsonBody(text, keyPath, (p, s, under, isString, unnamed) => {
        // Text no field name describes (#546), pushed with no field as a harvest leaf is.
        if (unnamed) push(classifiedLeak(UNNAMED_KIND, 'identity', s, policy), p, null, null);
        // A HARVEST leaf (#197) that is not one of the scrub's fakes. Like a
        // booking reference, its evidence is the key, so it is pushed with no
        // field: the identifier-field rule cannot downgrade it.
        if (under && harvestLeafLeaks(s, isString)) {
            push(classifiedLeak(HARVEST_KIND, 'identity', s, policy), p, null, null);
        }
        // A FIELD-NAMED finding (#195) exists only here: its evidence is the
        // key the structural walk resolved, which the raw-text pass never
        // sees, so it is pushed as found, once per occurrence. Asked before the
        // length floor, which is a floor for SHAPE patterns -- a five-character
        // locator is still a locator. Its field is passed as null, so the
        // identifier-field rule cannot downgrade it: `recordLocatorId` matches
        // `*id`, and the name that says "booking reference" is the evidence,
        // not a reason to doubt it.
        //
        // The value check runs FIRST; the key is resolved only for a leaf that
        // passes it (see `fieldRuleVerdict`). A leaf that passes under a
        // NON-booking key is evidence AGAINST, handed to `against`.
        const verdict = fieldRuleVerdict(() => capturedFieldName(p, keyPath), s, policy);
        if (verdict && verdict.leak) push(verdict.leak, p, null, null);
        else if (verdict && verdict.against && against
            && !piiFields.heldByBookingReference(p, policy)) against(verdict.against, p, s);
        if (s.length < STRUCTURAL_LIMITS.minScalarChars) return;
        for (const l of findLeaks(s, policy)) {
            const key = `${l.kind}:${l.fingerprint}`;
            const found = pathFor.get(key);
            if (!found) { pathFor.set(key, { paths: [p], leak: l }); continue; }
            if (found.paths.length < STRUCTURAL_LIMITS.maxPathsPerValue) found.paths.push(p);
        }
    }, harvestKey || unnamedText ? { harvestKey, unnamedText, status: walkStatus } : undefined);

    // A body the walk could not finish, that names a harvest key: the leaves
    // under it went unchecked. ADVISORY -- reported and exit 4, never blocking,
    // because which leaves those are is exactly what is unknown (#197).
    // What the walk did not reach, when it holds such text (#546).
    if (unnamedText && unreadUnnamedText(text, walkStatus)) {
        push(unwalkedLeak(UNNAMED_KIND, 'lists', policy), keyPath, null, null);
    }
    if (walkStatus.unwalked) {
        const key = harvestKeyInRawText(text, harvestKey);
        if (key) push(unwalkedHarvestLeak(key, policy), keyPath, null, null);
    }

    // 2. The RAW TEXT, always -- never gated on whether the structural pass
    //    ran. Reading a body only through `JSON.parse` trusts the parser to be
    //    a faithful copy of the wire, and it is not: a numeric literal past
    //    2^53 comes back with its tail rounded off, which is every card length
    //    above 16 digits, and the rounded value fails Luhn. Quoting, escaping
    //    and numeric precision are all invisible to a regex over the original
    //    bytes, which is why the sweep this replaced saw these and why it
    //    still runs. Every match here is one occurrence.
    //
    //    The structural pass walks the same bytes left to right, so its k-th
    //    sighting of a value is the k-th occurrence here; the paths are handed
    //    out in that order. Past the end of the list -- or with no structural
    //    pass at all -- the occurrence falls back to the body node, which is
    //    what this reported for every finding before key paths existed.
    const rawSeen = new Set();
    const taken = new Map();
    for (const l of findLeaks(text, policy, bareHost)) {
        const key = `${l.kind}:${l.fingerprint}`;
        rawSeen.add(key);
        const located = pathFor.get(key);
        const nth = taken.get(key) || 0;
        taken.set(key, nth + 1);
        const at = located && nth < located.paths.length ? located.paths[nth] : keyPath;
        push(l, at, null, capturedFieldName(at, keyPath));
    }

    // 3. Anything the structural pass found that the raw bytes did not -- a
    //    value spelled with JSON escapes, say, which is one occurrence the
    //    regex over the source text cannot match.
    for (const [key, { paths, leak }] of pathFor) {
        if (!rawSeen.has(key)) for (const at of paths) push(leak, at, null, capturedFieldName(at, keyPath));
    }

    // 4. The percent-decoded view. A secret inside `variables=<encoded JSON>`
    //    is spelled `%22` and `%40` on the wire, so no pattern reaches it
    //    otherwise -- this is the layer the real `fb_dtsg` leak hid in. The
    //    decoded offset sits inside a string rather than at a JSON key, so it
    //    has no structural path of its own; the enclosing node is named
    //    instead. Only values the plain passes missed: the decoded view is a
    //    second reading of the SAME bytes, not a second occurrence.
    const shadow = decodedShadow(text);
    if (shadow !== text) {
        for (const l of findLeaks(shadow, policy)) {
            const key = `${l.kind}:${l.fingerprint}`;
            if (rawSeen.has(key) || pathFor.has(key)) continue;
            rawSeen.add(key);
            push(l, null, keyPath, null);
        }
    }
}

/**
 * The field name that DIRECTLY holds a value, from its key path.
 *
 * Array subscripts are stripped, so `media_ids[4]` is held by `media_ids` --
 * an element has no key of its own and the field holding it is the array.
 * Returns null when the path names no field.
 */
function enclosingFieldName(keyPath) {
    if (typeof keyPath !== 'string' || keyPath === '') return null;
    const withoutIndices = keyPath.replace(/(\[\d+\])+$/, '');
    const dot = withoutIndices.lastIndexOf('.');
    const name = dot === -1 ? withoutIndices : withoutIndices.slice(dot + 1);
    return name === '' ? null : name;
}

/**
 * The name of the CAPTURED-DATA field holding a value, or null when there is
 * none.
 *
 * `base` is the node the string came from in the HAR ENVELOPE --
 * `request.url`, `request.headers[3].value`, `response.content.text`. Anything
 * `walkJsonBody` resolved beneath it is a key the captured document actually
 * carried; `base` itself is a property of the HAR file format.
 *
 * The distinction matters because the two are spelled the same way once they
 * are a path. `request.headers[0].value` ends in `value` and
 * `response.content.text.value` ends in `value`, and only the second is a
 * field name somebody's API chose. A policy declaring `*value` is reasoning
 * about its own payloads; letting it also match HAR's envelope silently
 * switches off reporting for every header, cookie and query parameter.
 *
 * A denylist of envelope names would be a predicate approximating this, and it
 * would miss the next envelope property. The walk already KNOWS, so the answer
 * is taken from the walk: only a path that descends INTO a parsed body names a
 * captured field.
 *
 * An ARRAY ELEMENT gets null wherever the array sits: `[V]` under
 * `response.content.text` resolves to `response.content.text[0]`, and an
 * element has no key of its own. Reading `text` there is exactly the confusion
 * this exists to prevent.
 *
 * But an element is not a dead end. A TOP-LEVEL ARRAY OF OBJECTS is what a
 * list endpoint returns -- one of the most ordinary response shapes there is
 * -- and `response.content.text[0].media_id` names a key the document chose
 * just as plainly as `response.content.text.media_id` does. So the subscript
 * is skipped, not treated as a wall: what matters is whether a KEY appears
 * anywhere below the envelope node, not whether one appears immediately.
 *
 * The suffix must still begin at a structural boundary -- `.` or `[` -- so a
 * sibling node whose name merely starts with the base (`…text` against
 * `…textual.value`) is refused rather than mined for a field name.
 */
function capturedFieldName(keyPath, base) {
    if (typeof keyPath !== 'string' || typeof base !== 'string') return null;
    if (keyPath === base || !keyPath.startsWith(base)) return null;
    const suffix = keyPath.slice(base.length);
    if (!suffix.startsWith('.') && !suffix.startsWith('[')) return null;
    // No key anywhere below the envelope node -- the suffix is subscripts all
    // the way down -- so the captured document named nothing here.
    //
    // Trailing subscripts are NOT stripped first. `enclosingFieldName` already
    // owns that rule (`media_ids[4]` is held by `media_ids`), and stripping
    // here as well changes no answer: a suffix that is only subscripts has no
    // dot either way. A second copy of a rule that cannot disagree with the
    // first is a line no test can kill, which is how a redundant check gets
    // mistaken for a working one.
    if (suffix.lastIndexOf('.') === -1) return null;
    return enclosingFieldName(suffix);
}

/**
 * Every NAME/VALUE pair of an entry whose name is a harvest field (#197), in
 * every place HAR or the wire keeps one outside a JSON body:
 *
 *   request/response headers        the whole value
 *   the Cookie header               each `name=value` pair
 *   the Set-Cookie header           each joined cookie's one pair
 *   request/response cookies[]      by name
 *   request.queryString[]           by name, value read form-decoded
 *   request.url's own query         each pair, form-decoded
 *   request.postData.params[]       by name, form-decoded
 *   a form-encoded postData.text    each pair, form-decoded
 *   a multipart postData.text       each part named by a harvest field
 *
 * ONE definition, used by the scrub to rewrite and by the gate to check, so
 * the two reach the same pairs. `visit(value, keyPath, name)` gets the value
 * as read (decoded where the wire encodes it) and returns its replacement, or
 * null to leave it; a replacement is written back in the place's own spelling
 * (percent-encoded in a URL or form body, re-quoted in a quoted cookie). The
 * URL and its `queryString[]` twin are read the same way, so a scrub that
 * replaces one by value replaces the other with the same fake.
 *
 * `onName(name)`, when given, sees EVERY pair name, matching or not.
 */
function formDecode(raw) {
    try { return decodeURIComponent(String(raw).replace(/\+/g, ' ')); } catch { return String(raw); }
}

function isFormBody(post) {
    if (!post || typeof post.text !== 'string' || post.text === '') return false;
    if (/application\/x-www-form-urlencoded/i.test(String(post.mimeType || ''))) return true;
    return /^[^=&\s{["]+=\S*$/.test(post.text);
}

// `a=b&c=d` (or `; `-separated cookie pairs), each matching pair rewritten.
function rewritePairText(text, sep, decode, encode, firstOnly, keyPath, harvestKey, visit, onName) {
    const parts = text.split(sep);
    let changed = false;
    const last = firstOnly ? Math.min(1, parts.length) : parts.length;
    for (let i = 0; i < last; i++) {
        const part = parts[i];
        const eq = part.indexOf('=');
        if (eq <= 0) continue;
        const rawName = part.slice(0, eq);
        const name = decode(rawName.trim());
        if (onName) onName(name);
        if (!harvestKey(name)) continue;
        let rawValue = part.slice(eq + 1);
        const lead = /^\s*/.exec(rawValue)[0];
        const trail = /\s*$/.exec(rawValue.slice(lead.length))[0];
        rawValue = rawValue.slice(lead.length, rawValue.length - trail.length);
        const quoted = rawValue.length >= 2 && rawValue.startsWith('"') && rawValue.endsWith('"');
        const inner = quoted ? rawValue.slice(1, -1) : rawValue;
        const next = visit(decode(inner), keyPath, name);
        if (typeof next !== 'string') continue;
        const written = quoted ? `"${encode(next)}"` : encode(next);
        parts[i] = `${rawName}=${lead}${written}${trail}`;
        changed = true;
    }
    return changed ? parts.join(sep) : text;
}

function harvestPairs(entry, harvestKey, visit, onName) {
    if (!harvestKey || !entry || typeof entry !== 'object') return;
    const identity = (v) => v;
    const pairList = (list, at, decode) => {
        if (!Array.isArray(list)) return;
        list.forEach((pair, i) => {
            if (!pair || typeof pair.name !== 'string' || typeof pair.value !== 'string') return;
            if (onName) onName(pair.name);
            if (!harvestKey(pair.name) || pair.value === '') return;
            const next = visit(decode(pair.value), `${at}[${i}].value`, pair.name);
            if (typeof next === 'string') pair.value = next;
        });
    };
    for (const side of ['request', 'response']) {
        const node = entry[side];
        if (!node || typeof node !== 'object') continue;
        if (Array.isArray(node.headers)) {
            node.headers.forEach((h, i) => {
                if (!h || typeof h.name !== 'string' || typeof h.value !== 'string') return;
                const at = `${side}.headers[${i}].value`;
                const lname = h.name.toLowerCase();
                if (onName) onName(h.name);
                if (harvestKey(h.name)) {
                    if (h.value === '') return;
                    const next = visit(h.value, at, h.name);
                    if (typeof next === 'string') h.value = next;
                } else if (lname === 'cookie') {
                    h.value = rewritePairText(h.value, ';', identity, identity, false,
                        at, harvestKey, visit, onName);
                } else if (lname === 'set-cookie') {
                    // One pair per JOINED cookie, as the secret scrub reads it (#178).
                    h.value = splitSetCookie(h.value)
                        .map((piece, k) => (k % 2 === 0
                            ? rewritePairText(piece, ';', identity, identity, true, at, harvestKey, visit, onName)
                            : piece))
                        .join('');
                }
            });
        }
        pairList(node.cookies, `${side}.cookies`, identity);
    }
    const req = entry.request;
    if (!req || typeof req !== 'object') return;
    pairList(req.queryString, 'request.queryString', formDecode);
    if (typeof req.url === 'string') {
        const q = req.url.indexOf('?');
        if (q >= 0) {
            const hash = req.url.indexOf('#', q);
            const end = hash === -1 ? req.url.length : hash;
            const query = req.url.slice(q + 1, end);
            const next = rewritePairText(query, '&', formDecode, encodeURIComponent, false,
                'request.url', harvestKey, visit, onName);
            if (next !== query) req.url = req.url.slice(0, q + 1) + next + req.url.slice(end);
        }
    }
    const post = req.postData;
    if (post && typeof post === 'object') {
        pairList(post.params, 'request.postData.params', formDecode);
        if (isFormBody(post)) {
            post.text = rewritePairText(post.text, '&', formDecode, encodeURIComponent, false,
                'request.postData.text', harvestKey, visit, onName);
        } else if (typeof post.text === 'string' && post.text.includes('Content-Disposition')) {
            // A multipart body: the part's NAME is in its headers and its value
            // on its own lines, so neither pair grammar above sees it.
            post.text = replaceMultipartSecretFields(post.text,
                (name, value) => visit(value, 'request.postData.text', name), null,
                { fieldTest: (name) => { if (onName) onName(name); return harvestKey(name); } });
        }
    }
}

/**
 * Every query and form value that is JSON once decoded, given to
 * `visit(text, keyPath)`; a string it returns is written back (#546),
 * percent-encoded in the URL and in a form body. `queryString[]` and `params[]` hold it decoded or not,
 * so they are read here too: the entry walk sees only a decoded one.
 */
function encodedJsonValues(entry, visit) {
    harvestPairs(entry, () => true, (value, keyPath) => {
        if (!/^request\.(?:url|queryString|postData)/.test(keyPath) || !/^\s*[[{]/.test(value)) return null;
        const next = visit(value, keyPath);
        return typeof next === 'string' && next !== value ? next : null;
    });
}

/**
 * Is this finding an identity value sitting in a field declared to hold ids?
 *
 * THE SCOPE OF THIS IS THE WHOLE POINT, so it is stated once, here, rather
 * than left to each caller:
 *
 *   * IDENTITY class only. A card-shaped digit run at `media_id` is a card in
 *     the same sense that ~10% of all digit runs are.
 *   * SECRET class never. A high-entropy token under a field called
 *     `session_id` is a session token, and suppressing it because the key ends
 *     in `_id` would be a false negative of exactly the kind this gate exists
 *     to prevent. Entropy is evidence of secret-ness; a field name does not
 *     argue it away.
 *   * A CAPTURED FIELD NAME only. `field` must be the key the captured
 *     document itself carried -- never a HAR envelope property, and never a
 *     key path. A percent-decoded finding has no structural path and a header
 *     value has no key at all; both arrive as null and are refused.
 *
 *     THIS FUNCTION DOES NOT ENFORCE THAT, and an earlier version of this
 *     comment claimed it did. `field` is passed straight to
 *     `harPolicy.isIdentifierField`, which tokenises whatever string it is
 *     given: hand it `request.headers[0].value` directly and a policy
 *     declaring `*value` matches, returning true. The restriction lives
 *     ENTIRELY IN THE CALL SITES, which resolve the name through
 *     `capturedFieldName` first -- an envelope node is passed as its own base
 *     and so yields null. Both current callers do this, and the scrub side
 *     (`pii.js`) never derives a name from a path at all: it hands over the
 *     bare JSON key the walk is already holding.
 *
 *     So this is a CALLER CONTRACT, not a language restriction, and a new
 *     consumer that resolves the name some other way can defeat it. Saying so
 *     plainly matters more than the comment reading well: the difference is
 *     whether the next caller thinks it has to do anything.
 */
// The kinds whose shape is evidence of a PERSON whatever key holds them
// (#251), read from the patterns' own `identifierFieldExempt` mark. Both
// engines ask `isIdentifierShaped`, so this one set governs the gate's
// downgrade and the scrub's decline alike.
const IDENTIFIER_FIELD_EXEMPT = new Set(
    LEAK_PATTERNS.filter((p) => p.identifierFieldExempt).map((p) => p.name));

function isIdentifierShaped(leak, field, policy) {
    if (!policy || leak.class !== 'identity') return false;
    if (IDENTIFIER_FIELD_EXEMPT.has(leak.kind)) return false;
    return typeof field === 'string' && field !== ''
        && harPolicy.isIdentifierField(policy, field);
}

/**
 * Does a finding FAIL the run?
 *
 * One definition, because both verifiers ask the question and two copies of it
 * is how the gate on the committed reference ends up weaker than the gate on
 * the intermediate it came from.
 *
 *   gate       yes -- the whole point.
 *   advise     yes, FOR NOW; the design's end state pairs a non-zero exit with
 *              a surviving artifact, and the quarantine that makes that safe
 *              has not landed.
 *   off        no -- the project disabled the class.
 *   waived     no -- a waiver that did not stop the failure would be decoration.
 *   identifier no -- the field is declared to hold ids. Identity class only.
 *
 * None of these REMOVE the finding. A loosening that made findings disappear
 * would be an invisible one, and invisible loosenings are how this gate lost
 * its authority in the first place.
 */
function blocksLeak(leak) {
    if (leak.waived) return false;
    if (leak.setting === 'off') return false;
    if (leak.identifierField) return false;
    return true;
}

/**
 * Find leaks in a PARSED HAR, with a location on every finding.
 *
 * Returns one finding per (kind, fingerprint) -- 1413 identical findings is
 * not 1413 problems, and a wall of them is what taught readers to ignore the
 * gate. Each carries the FIRST place it was seen plus an occurrence `count`.
 *
 * A location is not a secret. Only the value is, and none is ever included.
 */
function findLeaksInHar(har, policy) {
    const entries = har && har.log && Array.isArray(har.log.entries) ? har.log.entries : [];
    const collector = createLeakCollector(policy);
    entries.forEach((entry, entryIndex) => collector.addEntry(entry, entryIndex));
    return collector.results();
}

/**
 * `findLeaksInHar`, one entry at a time: the grouping by (kind, fingerprint)
 * is the only state, and it is small. The streaming gate (issue #34) feeds it
 * entries as it reads them rather than holding the document.
 */
function createLeakCollector(policy) {
    const grouped = new Map();
    // `kind:fingerprint` of every contradictable value seen whole under a
    // non-booking key (#195). Applied at the END, because the evidence against
    // may arrive in an entry after the finding -- order must not decide.
    // key -> the place of the FIRST evidence against: entry and key path,
    // never a value, so the operator can settle the finding without reading
    // the capture (#468).
    const contradicted = new Map();
    let currentEntry = null;
    const noteAgainst = (key, keyPath, value) => {
        if (!contradicted.has(key)) contradicted.set(key, { entryIndex: currentEntry, keyPath: maskDataKeys(keyPath, value) });
    };
    // The harvest key test, compiled once (#197); null when the policy lists none.
    const harvestKey = harPolicy.harvestKeyTest(policy);
    function addEntry(entry, entryIndex) {
        if (!entry || typeof entry !== 'object') return;
        currentEntry = entryIndex;
        const unnamedText = readsUnnamedText(entry, policy);
        const push = (leak, keyPath, enclosing, field) => {
            const key = `${leak.kind}:${leak.fingerprint}`;
            const identifierField = isIdentifierShaped(leak, field, policy);
            const existing = grouped.get(key);
            if (existing) {
                existing.count++;
                // One occurrence at an id field does not make the VALUE an id.
                // The same digits echoed at `card_number` are evidence the
                // field-name downgrade was wrong, so the finding is promoted
                // back and re-located to the occurrence that earned it.
                if (existing.identifierField && !identifierField) {
                    existing.identifierField = false;
                    existing.gating = !existing.waived && existing.setting === 'gate';
                    existing.entryIndex = entryIndex;
                    existing.keyPath = keyPath;
                    existing.enclosing = enclosing;
                }
                return;
            }
            grouped.set(key, Object.assign({}, leak, {
                entryIndex,
                keyPath,
                enclosing,
                identifierField,
                gating: leak.gating && !identifierField,
                count: 1,
            }));
        };
        collectEntryStrings(entry, (keyPath, text) => scanString(text, keyPath, policy, push, noteAgainst, harvestKey,
            isHostHeaderPath(entry, keyPath), unnamedText));
        // A HEADER named by a harvest field (#197) is harvested whole by the
        // scrub; a value there that is not a fake is a leak.
        // So is a name/value pair outside JSON -- a query or form parameter, a
        // cookie -- whose name is a harvest field. Read-only: `visit` returns null.
        if (harvestKey) {
            harvestPairs(entry, harvestKey, (value, keyPath) => {
                if (harvestLeafLeaks(value, true)) {
                    push(classifiedLeak(HARVEST_KIND, 'identity', value, policy), keyPath, null, null);
                }
                return null;
            });
        }
        // JSON lists in a form field or a query value, percent-encoded on the
        // wire: `f.req=[...]` (#546).
        if (unnamedText) {
            encodedJsonValues(entry, (text, keyPath) => {
                const status = {};
                walkJsonBody(text, keyPath, (p, s, under, isString, unnamed) => {
                    if (unnamed) push(classifiedLeak(UNNAMED_KIND, 'identity', s, policy), p, null, null);
                }, { unnamedText, status });
                if (unreadUnnamedText(text, status)) push(unwalkedLeak(UNNAMED_KIND, 'lists', policy), keyPath, null, null);
                return null;
            });
        }
    }
    function results() {
        return [...grouped.values()].map((leak) => {
            const at = contradicted.get(`${leak.kind}:${leak.fingerprint}`);
            if (!at) return leak;
            return Object.assign(leak, { contradicted: true, againstEntry: at.entryIndex, againstAt: at.keyPath });
        });
    }
    return { addEntry, results };
}

module.exports = {
    LEAK_PATTERNS,
    HOST_LABEL_KINDS,
    hostSpans,
    isHostHeader,
    isHostLabel,
    FIELD_LEAK_RULES,
    findFieldLeak,
    STRUCTURAL_LIMITS,
    ibanChecksumOk,
    findLeaksInHar,
    createLeakCollector,
    blocksLeak,
    walkJsonBody,
    rewriteJsonBody,
    harvestKeyInRawText,
    HARVEST_KIND,
    HARVEST_STRING_FAKE_PREFIX,
    isHarvestFake,
    UNNAMED_KIND,
    isUnnamedText,
    readsUnnamedText,
    unnamedTextInRawText,
    unreadUnnamedText,
    encodedJsonValues,
    harvestLeafLeaks,
    harvestPairs,
    enclosingFieldName,
    capturedFieldName,
    isIdentifierShaped,
    settingFor,
    findLeaks,
    findLeaksDeep,
    decodedShadow,
    fingerprint,
    describeLeak,
    CONTRADICTED_WHY,
    ENTRY_OWN_FIELDS,
    luhnValid,
    CARD_ISSUERS,
    hasAssignedIin,
};
