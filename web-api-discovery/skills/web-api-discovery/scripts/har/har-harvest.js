'use strict';

/**
 * har-harvest.js -- the scrub half of the HARVEST control (issue #197).
 *
 * WHAT IT IS FOR. Some personal data looks like nothing: a birth date split
 * into `{day, month, year}`, a passport or known-traveler number, a ticket
 * number, a card's last four digits, a voucher code, a loyalty number, a phone
 * area code. No shape finds them and the typed-PII dictionaries do not name
 * them, so a capture carried them through the scrub and the gate alike. Their
 * only evidence is the KEY they sit under -- and that is enough: a value under
 * `birthDate` is a birth date whatever it looks like.
 *
 * So the policy lists those keys (`harvestFields`, segment patterns, see
 * har-policy.js) and this module, per entry:
 *
 *   1. replaces every scalar leaf under a matching key STRUCTURALLY, at its own
 *      key path, whatever its length -- a matching key harvests its whole
 *      subtree -- and every header whose NAME matches;
 *   2. records each value it replaced, so the run can
 *   3. SWEEP the distinctive ones from the rest of the capture in every
 *      spelling the literal pass knows (`har-literals.js` `encodedForms`: raw,
 *      JSON-escaped, percent-encoded, base64 at three byte offsets), in any
 *      letter case, and refuse the run (exit 5) when one survives.
 *
 * ONE WALK, NOT TWO. The structural rewrite is `har-shapes.js`
 * `rewriteJsonBody` -- the gate's own scanner, with the gate's own grammar,
 * nesting rule and budgets -- and headers are chosen by the gate's own
 * `harvestPairs` (headers, cookies, query and form parameters, the URL's own
 * query). The gate then BLOCKS any leaf there that is not a
 * fake. Both read `harPolicy.harvestKeyTest`, so they cannot disagree about
 * which keys are covered, and the scrub reaches exactly the leaves the gate
 * checks.
 *
 * THE FAKES (shapes owned by har-shapes.js, which recognises them):
 *
 *   a value that reads as a number (`-?digits(.digits)?`, under 32 digits)
 *       the same digit count, starting `99` (`0` for one digit), sign and
 *       decimal point where they stood -- so a JSON number stays a number of
 *       the same width, a digit string stays a digit string, and an echo inside
 *       a longer number token still parses;
 *   anything else
 *       `hv-` and twelve letters from a..p.
 *
 * Deterministic per VALUE under the profile salt, keyed on the value's text,
 * so one value maps to one fake everywhere -- the JSON number `1234567` and
 * the string `"1234567"` included. A number in exponent form, or one of 32
 * digits or more (a hex32 shape the shape pass would rewrite again), becomes
 * the quoted string fake: its type changes, its value does not survive.
 *
 * WHY ONLY DISTINCTIVE VALUES ARE SWEPT. A value of 6+ characters holding a
 * digit, or of 12+ characters, is distinctive enough that an echo of it
 * elsewhere is the same datum. A shorter or word-like value -- a day `15`, a
 * gender `M`, a last-four `1234` -- is replaced at its own key only: sweeping
 * it rewrote unrelated text when this was prototyped (a cookie value that was
 * a word also named an endpoint). Fail toward a miss on a replace path.
 */

const crypto = require('crypto');
const path = require('path');

const harPolicy = require(path.join(__dirname, 'har-policy.js'));
const harShapes = require(path.join(__dirname, 'har-shapes.js'));
const harLiterals = require(path.join(__dirname, 'har-literals.js'));
const subsSurvivors = require(path.join(__dirname, 'subs-survivors.js'));

const KIND = harShapes.HARVEST_KIND;

// A value that reads as a number keeps a numeric fake. Under 32 digits only:
// a run of 32 is hex32-shaped, and the shape pass would rewrite the fake again.
const NUMERIC_RE = /^-?\d+(?:\.\d+)?$/;
const MAX_NUMERIC_FAKE_DIGITS = 31;

// A sweep needle shorter than either bound is not distinctive (see header).
const SWEEP_MIN_WITH_DIGIT = 6;
const SWEEP_MIN_ANY = 12;

// The entry walk's depth bound -- the gate's `walkJsonStrings` stops at 40.
const MAX_WALK_DEPTH = 40;

// Alternatives per compiled matcher, as in subs-survivors.js.
const MATCHER_CHUNK_SIZE = 2000;

// Unnamed values (#546) swept from the rest of a capture. The sweep's matcher
// holds every spelling of every value, and a list can hold a hundred thousand
// texts or a whole transcript: unbounded, it exhausts the memory. So a bound on
// how many, on how long one is, and on the bytes of all of them together.
// Every text is still replaced where it stands, and the scrub says how many it
// did not sweep.
const MAX_UNNAMED_SWEPT = 5000;
const MAX_UNNAMED_SWEPT_CHARS = 200;
const MAX_UNNAMED_SWEPT_TOTAL = 200000;

/** A test that says, value by value, whether an unnamed text still fits the sweep. */
function unnamedSweepBudget() {
    let count = 0;
    let total = 0;
    return (value) => {
        if (value.length > MAX_UNNAMED_SWEPT_CHARS || count >= MAX_UNNAMED_SWEPT) return false;
        const size = Buffer.byteLength(value);
        if (total + size > MAX_UNNAMED_SWEPT_TOTAL) return false;
        count++;
        total += size;
        return true;
    };
}

function requireSalt(salt) {
    if (typeof salt !== 'string' || salt === '') {
        throw new Error('har-harvest: a salt is required -- a fake without one would be a reversible digest');
    }
}

function digest(value, salt, counter) {
    return crypto.createHmac('sha256', salt).update(`${KIND}\0${counter}\0${value}`).digest();
}

function digitsFor(value, salt, n) {
    let out = '';
    for (let counter = 0; out.length < n; counter++) {
        for (const byte of digest(value, salt, counter)) {
            if (out.length >= n) break;
            out += String(byte % 10);
        }
    }
    return out;
}

/** Is `text` a value that keeps a numeric fake? */
function readsAsNumber(text) {
    if (!NUMERIC_RE.test(text)) return false;
    return text.replace(/[-.]/g, '').length <= MAX_NUMERIC_FAKE_DIGITS;
}

/**
 * The fake for one harvested value, by its TEXT -- a string's content or a
 * number's token as written.
 */
function fakeFor(text, salt) {
    requireSalt(salt);
    const value = String(text);
    if (readsAsNumber(value)) {
        const n = value.replace(/[-.]/g, '').length;
        const digits = n === 1 ? '0' : `99${digitsFor(value, salt, n - 2)}`;
        let k = 0;
        let out = '';
        for (const c of value) out += c >= '0' && c <= '9' ? digits[k++] : c;
        return out;
    }
    const bytes = digest(value, salt, 'string');
    let tag = '';
    for (let i = 0; i < 6; i++) {
        tag += String.fromCharCode(97 + (bytes[i] >> 4)) + String.fromCharCode(97 + (bytes[i] & 15));
    }
    return `${harShapes.HARVEST_STRING_FAKE_PREFIX}${tag}`;
}

/** Is a harvested value distinctive enough to sweep from the rest of the capture? */
function isDistinctive(text) {
    const value = String(text);
    return (value.length >= SWEEP_MIN_WITH_DIGIT && /\d/.test(value)) || value.length >= SWEEP_MIN_ANY;
}

/**
 * One run's harvest: the policy's key test, the salt, and every value replaced
 * so far (original -> fake), plus the fakes themselves for the identity tests
 * the other passes make.
 *
 * `harvestEntry` rewrites one entry in place. It is a pure function of the
 * entry, the policy and the salt, so the scrub's two walks reach the same
 * answer for the same entry.
 */
function createHarvest(policy, salt, options) {
    const harvestKey = harPolicy.harvestKeyTest(policy);
    const off = !policy || harShapes.settingFor(policy, 'identity', KIND) === 'off';
    // Text no field name describes (#546) is replaced by the same walk, under
    // its own policy class: either control works with the other one off.
    const unnamedOff = !policy || harShapes.settingFor(policy, 'identity', harShapes.UNNAMED_KIND) === 'off';
    const named = harvestKey && !off ? harvestKey : null;
    if (harvestKey || !unnamedOff) requireSalt(salt);
    const run = {
        active: Boolean(named) || !unnamedOff,
        values: new Map(),
        // The scrub passes ITS identity set, so every other pass sees a harvest
        // fake as already substituted and never rewrites it (a quoted cookie
        // fake is 17 characters, which the cookie control would take as a token).
        produced: (options && options.produced) || new Set(),
        leaves: 0,
        // Of those, the ones replaced for having no field name (#546).
        unnamed: 0,
        unnamedValues: new Set(),
        // Bodies the structural walk could not finish that NAME a harvest key:
        // their leaves were not replaced, and the run says so (#197).
        unwalked: 0,
        // Every JSON key and pair NAME seen, lower-cased, at sweepable length:
        // a harvested value that equals one is never swept, or the sweep would
        // rename that key across the capture (#197 review I3).
        keyNames: new Set(),
        harvestEntry,
        harvestUnnamed,
    };
    const noteName = (name) => {
        if (typeof name === 'string' && name.length >= SWEEP_MIN_WITH_DIGIT && name.length <= 128) {
            run.keyNames.add(name.toLowerCase());
        }
    };

    // A value an earlier capture remembered keeps the fake it got then (#207),
    // across a salt change too -- when that fake has the shape a fresh one
    // would: a numeric fake for a number, the string fake otherwise. Anything
    // else (a credential's or a literal's replacement) is not a harvest fake,
    // and the gate would block it under a harvest key.
    // `remembered` is har-remembered.js `lookup`: any letter case of a
    // remembered spelling finds its entry's one replacement.
    const remembered = (options && options.remembered) || null;
    const rememberedFake = (value) => {
        const r = remembered && remembered(value);
        if (!r || !harShapes.isHarvestFake(r)) return null;
        return readsAsNumber(value) === NUMERIC_RE.test(r) ? r : null;
    };

    // Every field NAME each value was found under, for the store (#207).
    run.fields = new Map();
    const record = (value, field) => {
        let fake = run.values.get(value);
        if (fake === undefined) {
            fake = rememberedFake(value) || fakeFor(value, salt);
            run.values.set(value, fake);
            run.produced.add(fake);
        }
        if (field) {
            if (!run.fields.has(value)) run.fields.set(value, new Set());
            run.fields.get(value).add(field);
        }
        run.leaves++;
        return fake;
    };

    // The replacement TOKEN for one leaf the scanner found under a harvest key.
    const rewrite = (value, isString, keyPath, unnamed) => {
        if (value === '') return null;
        if (unnamed) {
            run.unnamed++;
            run.unnamedValues.add(value);
            return JSON.stringify(record(value, null));
        }
        if (!isString && (value === 'true' || value === 'false' || value === 'null')) return null;
        const fake = record(value, fieldOf(keyPath));
        if (isString) return JSON.stringify(fake);
        return readsAsNumber(fake) ? fake : JSON.stringify(fake);
    };

    const walk = (node, depth, set, unnamedText, key = named) => {
        if (depth > MAX_WALK_DEPTH || node === null || node === undefined) return;
        if (typeof node === 'string') {
            const status = { unwalked: false };
            const next = harShapes.rewriteJsonBody(node, key, rewrite, { onKey: noteName, status, unnamedText });
            if ((unnamedText && harShapes.unreadUnnamedText(node, status))
                || (status.unwalked && harShapes.harvestKeyInRawText(node, named))) run.unwalked++;
            if (next !== node) set(next);
            return;
        }
        if (Array.isArray(node)) {
            for (let i = 0; i < node.length; i++) walk(node[i], depth + 1, (v) => { node[i] = v; }, unnamedText, key);
            return;
        }
        if (typeof node === 'object') {
            for (const k of Object.keys(node)) walk(node[k], depth + 1, (v) => { node[k] = v; }, unnamedText, key);
        }
    };

    function harvestEntry(entry) {
        if (!run.active || !entry || typeof entry !== 'object') return;
        // Name/value pairs outside JSON first -- headers, cookies, query and
        // form parameters -- so the walk below sees a fake and leaves it.
        if (named) harShapes.harvestPairs(entry, named, (value, _at, name) => (value === '' ? null : record(value, name)), noteName);
        walkEntry(entry, named);
    }

    /**
     * Unnamed text once more, after the passes that write a fake where a value
     * is ECHOED. One of those fakes reads as words -- a made-up city -- so in a
     * plain list the gate could not tell it from a real one, and the floor
     * blunted the whole body over it (#546).
     */
    function harvestUnnamed(entry) {
        if (unnamedOff || !entry || typeof entry !== 'object') return;
        const { unwalked } = run;
        walkEntry(entry, null);
        run.unwalked = unwalked;    // counted by the first pass
    }

    function walkEntry(entry, key) {
        const unnamedText = harShapes.readsUnnamedText(entry, policy);
        if (!key && !unnamedText) return;
        if (unnamedText) {
            harShapes.encodedJsonValues(entry, (text) => {
                const status = {};
                const next = harShapes.rewriteJsonBody(text, null, rewrite, { onKey: noteName, unnamedText, status });
                if (harShapes.unreadUnnamedText(text, status)) run.unwalked++;
                return next;
            });
        }
        // Every string of the entry but the few WE wrote, as the gate walks it.
        for (const k of Object.keys(entry)) {
            if (harShapes.ENTRY_OWN_FIELDS.has(k)) continue;
            walk(entry[k], 0, (v) => { entry[k] = v; }, unnamedText, key);
        }
    }

    return run;
}

// The field a JSON leaf sits under: the last segment of its key path, without
// an array index (`trip.tickets[0].number` -> `number`).
function fieldOf(keyPath) {
    if (typeof keyPath !== 'string' || keyPath === '') return null;
    const last = keyPath.replace(/\[\d+\]/g, '').split('.').filter(Boolean).pop();
    return last || null;
}

function escapeRegExp(s) {
    return s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

function chunked(needles, flags) {
    const regexes = [];
    for (let i = 0; i < needles.length; i += MATCHER_CHUNK_SIZE) {
        const source = needles.slice(i, i + MATCHER_CHUNK_SIZE).map(escapeRegExp).join('|');
        try {
            regexes.push(new RegExp(source, flags));
        } catch {
            // The engine's own message quotes the pattern, which is the values.
            throw new Error(`har-harvest: a matcher of ${source.length} characters for the values to sweep was refused as too large`);
        }
    }
    return regexes;
}

/**
 * The sweep and its survivor guard for one run's distinctive harvested values,
 * compiled once and applied entry by entry -- the shape `subs-survivors.js`
 * gives the substitution sweep, over the same string leaves.
 *
 * Needles are the literal pass's spellings of each value. The TEXT spellings
 * (raw, JSON-escaped, percent-encoded) match in any letter case; the base64
 * spellings match exactly, for the value and its upper- and lower-case forms,
 * because a case-folded base64 run is a different byte string.
 *
 * `exclude` is an identity set: a value this run wrote as a fake is never
 * swept. Returns null when there is nothing to sweep.
 */
const ALNUM_RE = /[A-Za-z0-9]/;
const HEX_RE = /[0-9A-Fa-f]/;

/**
 * Is the text before `i` a TOKEN EDGE (#197 review I3)? A text spelling is
 * swept only where it stands as its own token: a harvested `123456` must not
 * rewrite the middle of `1712345678` or `a123456b`. A letter or digit before
 * the match is the middle of a token -- unless it closes an escape that is
 * itself a delimiter: a percent escape `%3D`, a JSON escape `\u0022` or `\n`.
 */
function edgeBefore(text, i) {
    if (i === 0 || !ALNUM_RE.test(text[i - 1])) return true;
    if (i >= 3 && text[i - 3] === '%' && HEX_RE.test(text[i - 2]) && HEX_RE.test(text[i - 1])) return true;
    if (i >= 2 && text[i - 2] === '\\') return true;
    if (i >= 6 && text[i - 6] === '\\' && text[i - 5] === 'u'
        && HEX_RE.test(text[i - 4]) && HEX_RE.test(text[i - 3]) && HEX_RE.test(text[i - 2]) && HEX_RE.test(text[i - 1])) return true;
    return false;
}

function edgeAfter(text, end) {
    return end >= text.length || !ALNUM_RE.test(text[end]);
}

/**
 * A value distinctive enough that a match glued to letters or digits is still
 * the same datum (#197 review round 2, N1): 8+ characters holding BOTH a
 * letter and a digit. `ref=ABC123456x` echoes `ABC123456`; a coincidental
 * mid-token match of such a value is implausible. All-digit and all-letter
 * values keep the token-edge rule, because that is where a sweep corrupted
 * unrelated text (`123456` inside `1712345678`).
 */
const UNBOUNDED_MIN = 8;
function sweepsWithoutEdges(value) {
    return value.length >= UNBOUNDED_MIN && /[A-Za-z]/.test(value) && /\d/.test(value);
}

function compileSweeper(values, exclude, keyNames) {
    let excludedAsName = 0;
    const originals = [...values.keys()]
        .filter((v) => {
            if (!isDistinctive(v) || (exclude && exclude.has(v))) return false;
            // A value that is also a KEY NAME stays structural only: sweeping
            // it would rename that key everywhere (#197 review I3). Counted,
            // so its echoes elsewhere are a reported miss, not a silent one.
            if (keyNames && keyNames.has(v.toLowerCase())) { excludedAsName++; return false; }
            return true;
        })
        .sort((a, b) => b.length - a.length || (a < b ? -1 : a > b ? 1 : 0));
    if (originals.length === 0) {
        return excludedAsName ? { counts: { values: 0, occurrences: 0, leaves: 0, edgeRefused: 0, excludedAsName },
            sweepEntry: () => {}, sweepEnvelope: () => {}, survivorsInEntry: () => {}, survivorsInEnvelope: () => {} } : null;
    }

    // lower-cased text spelling -> [[exact spelling, target], ...]. Two values
    // that differ only in case each keep their own fake where their exact
    // spelling matches; any other casing takes the first (review M1).
    const folded = new Map();
    const exact = new Map();    // base64 spelling -> target
    for (const original of originals) {
        const target = { original, fake: values.get(original), unbounded: sweepsWithoutEdges(original) };
        const base64 = new Set();
        for (const variant of new Set([original, original.toUpperCase(), original.toLowerCase()])) {
            for (const form of harLiterals.base64Forms(variant)) base64.add(form);
        }
        const own = new Set(harLiterals.base64Forms(original));
        for (const form of harLiterals.encodedForms(original)) {
            if (own.has(form)) continue;
            const key = form.toLowerCase();
            if (!folded.has(key)) folded.set(key, []);
            folded.get(key).push([form, target]);
        }
        for (const form of base64) if (!exact.has(form)) exact.set(form, target);
    }
    const byLength = (m) => [...m.keys()].sort((a, b) => b.length - a.length);
    const foldedLookup = (m) => {
        const options = folded.get(m.toLowerCase());
        const same = options.find(([form]) => form === m);
        return (same || options[0])[1];
    };
    // A text spelling must stand at a token edge on each side where its own
    // first or last character is a letter or digit; a base64 core is mid-run
    // by nature (and at least 8 characters, offset-specific), so it is not.
    const bounded = (m, index, text, target) => target.unbounded
        || ((!ALNUM_RE.test(m[0]) || edgeBefore(text, index))
            && (!ALNUM_RE.test(m[m.length - 1]) || edgeAfter(text, index + m.length)));
    const scanners = [
        ...chunked(byLength(folded), 'gi').map((re) => ({ re, lookup: foldedLookup, accept: bounded })),
        ...chunked(byLength(exact), 'g').map((re) => ({ re, lookup: (m) => exact.get(m), accept: null })),
    ];

    // Earliest wins, and at one index the longest -- as subs-survivors.js
    // merges its scanners, for the same reason: a later scanner must never
    // match inside a replacement an earlier one inserted.
    const findMatches = (text, refused) => {
        const hits = [];
        for (const { re, lookup, accept } of scanners) {
            re.lastIndex = 0;
            let m;
            while ((m = re.exec(text)) !== null) {
                const target = lookup(m[0]);
                if (accept && !accept(m[0], m.index, text, target)) {
                    // Not at a token edge: try again one character on, so a
                    // later edge-standing occurrence is still found -- and
                    // count the refusal, so the miss is never silent (N1).
                    if (refused) refused.count++;
                    re.lastIndex = m.index + 1;
                    continue;
                }
                hits.push({ index: m.index, length: m[0].length, target });
                if (m[0].length === 0) re.lastIndex++;
            }
        }
        if (hits.length < 2) return hits;
        hits.sort((a, b) => a.index - b.index || b.length - a.length);
        const merged = [];
        let end = -1;
        for (const h of hits) {
            if (h.index < end) continue;
            merged.push(h);
            end = h.index + h.length;
        }
        return merged;
    };

    const counts = { values: originals.length, occurrences: 0, leaves: 0, edgeRefused: 0, excludedAsName };
    const refused = { count: 0 };
    const sweepVisit = (text) => {
        if (typeof text !== 'string' || text === '') return undefined;
        const hits = findMatches(text, refused);
        counts.edgeRefused = refused.count;
        if (hits.length === 0) return undefined;
        counts.occurrences += hits.length;
        counts.leaves++;
        let out = '';
        let pos = 0;
        for (const h of hits) {
            out += text.slice(pos, h.index) + h.target.fake;
            pos = h.index + h.length;
        }
        return out + text.slice(pos);
    };
    // Places and counts, never a value -- `subsSurvivors.describeSurvivor`
    // renders these.
    const survivorVisit = (findings) => (text, keyPath, entryIndex) => {
        if (typeof text !== 'string' || text === '') return undefined;
        const perOriginal = new Map();
        for (const h of findMatches(text)) {
            perOriginal.set(h.target.original, (perOriginal.get(h.target.original) || 0) + 1);
        }
        for (const [original, count] of perOriginal) {
            findings.push({
                kind: 'substitution-survivor',
                substitutionKind: KIND,
                namespace: KIND,
                entryIndex,
                keyPath,
                length: original.length,
                count,
            });
        }
        return undefined;
    };

    return {
        counts,
        sweepEntry: (entry, i) => subsSurvivors.walkEntryStrings(entry, i, sweepVisit),
        sweepEnvelope: (har) => subsSurvivors.walkEnvelopeStrings(har, sweepVisit),
        survivorsInEntry: (entry, i, findings) => subsSurvivors.walkEntryStrings(entry, i, survivorVisit(findings)),
        survivorsInEnvelope: (har, findings) => subsSurvivors.walkEnvelopeStrings(har, survivorVisit(findings)),
    };
}

module.exports = {
    KIND,
    SWEEP_MIN_WITH_DIGIT,
    SWEEP_MIN_ANY,
    MAX_UNNAMED_SWEPT,
    MAX_UNNAMED_SWEPT_CHARS,
    unnamedSweepBudget,
    fakeFor,
    isDistinctive,
    createHarvest,
    compileSweeper,
};
