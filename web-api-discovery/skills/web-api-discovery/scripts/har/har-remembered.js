'use strict';

/**
 * har-remembered.js -- the remembered-values store (issue #207).
 *
 * WHAT IT IS FOR. Each capture used to start from the operator's hand-written
 * literals alone. The harvest (#197) replaced personal values found under
 * known keys but remembered nothing, so the next capture leaked the same value
 * wherever it travelled under a key the list does not name, in free text, in a
 * URL, or in another letter case (#194). The store remembers every value a
 * scrub replaced, and the replacement it used, so every later scrub and gate
 * knows it -- with no prompt, and under whatever name it next turns up.
 *
 * WHERE. `.har-remembered.json`, beside the resolved `.har-profile.json`: one
 * store per machine (#207 D4), merged on load (D3). It holds the live values
 * themselves -- credentials included (D2) -- so it is written only where git
 * confirms it is ignored, the same test the substitution tables pass, and only
 * by a scrub of a capture under `.har-captures/`, so a test fixture scrubbed
 * elsewhere never writes one. Nothing here ever prints a value.
 *
 * SHAPE.
 *
 *   { "schemaVersion": 1,
 *     "entries": [ { "category": "identity" | "credential" | "literal",
 *                    "spellings": [ every spelling seen ],
 *                    "fields": [ every field NAME it was found under ],
 *                    "firstCapture": "<host>/<session>",
 *                    "replacement": "<the redaction value used>" } ] }
 *
 * ONE ENTRY PER VALUE. A spelling that differs only in letter case joins the
 * entry already holding it. Different forms of one datum (a full name and its
 * surname) join only when the operator merges the entries by hand: every
 * spelling of an entry maps to its ONE replacement (D1), so a merge is all it
 * takes.
 *
 * WHAT IS REMEMBERED. Values of `MIN_REMEMBERED_LENGTH` characters or more.
 * Under that a value is structural-only: replaced where it stands, never as
 * text elsewhere, so there is nothing worth remembering.
 */

const fs = require('fs');
const path = require('path');

const STORE_FILENAME = '.har-remembered.json';
const SCHEMA_VERSION = 1;
const CATEGORIES = ['identity', 'credential', 'literal'];
const MIN_REMEMBERED_LENGTH = 6;

// The gate has no token edges: it counts a literal wherever its text occurs.
// So it is handed only the spellings for which a match inside a longer token
// is not plausibly a coincidence -- 12+ characters, or 8+ holding a letter and
// a digit (har-harvest.js applies the same bound to its unbounded sweep).
// Shorter remembered values are still swept by the scrub, at token edges.
function isGateworthy(spelling) {
    return spelling.length >= 12
        || (spelling.length >= 8 && /[A-Za-z]/.test(spelling) && /\d/.test(spelling));
}

class StoreError extends Error {
    constructor(message) {
        super(message);
        this.name = 'StoreError';
    }
}

function storePathFor(profilePath) {
    return path.join(path.dirname(path.resolve(profilePath)), STORE_FILENAME);
}

const isStringArray = (v) => Array.isArray(v) && v.every((s) => typeof s === 'string');

/**
 * The entries of the store at `storePath`, or [] when there is none. A
 * malformed store throws a StoreError that names the SHAPE that is wrong,
 * never a value: the file is credentials.
 */
function loadStore(storePath) {
    if (!fs.existsSync(storePath)) return [];
    let parsed;
    try {
        parsed = JSON.parse(fs.readFileSync(storePath, 'utf8'));
    } catch (_) {
        // Never JSON.parse's own message: it quotes the text it failed on.
        throw new StoreError(`${storePath}: not valid JSON.`);
    }
    if (!parsed || typeof parsed !== 'object' || parsed.schemaVersion !== SCHEMA_VERSION
        || !Array.isArray(parsed.entries)) {
        throw new StoreError(`${storePath}: expected { "schemaVersion": ${SCHEMA_VERSION}, "entries": [...] }.`);
    }
    parsed.entries.forEach((e, i) => {
        const where = `${storePath}: entry ${i}`;
        if (!e || typeof e !== 'object' || Array.isArray(e)) throw new StoreError(`${where} is not an object.`);
        if (!CATEGORIES.includes(e.category)) {
            throw new StoreError(`${where}: "category" must be one of ${CATEGORIES.join(', ')}.`);
        }
        if (!isStringArray(e.spellings) || e.spellings.length === 0 || e.spellings.some((s) => s === '')) {
            throw new StoreError(`${where}: "spellings" must be a non-empty array of non-empty strings.`);
        }
        if (!isStringArray(e.fields)) throw new StoreError(`${where}: "fields" must be an array of strings.`);
        if (typeof e.firstCapture !== 'string') throw new StoreError(`${where}: "firstCapture" must be a string.`);
        if (typeof e.replacement !== 'string' || e.replacement === '') {
            throw new StoreError(`${where}: "replacement" must be a non-empty string.`);
        }
    });
    // A replacement that is itself a spelling -- of its own entry or another's
    // -- writes a remembered value back into the output (#207 review #3). Any
    // letter case: the sweep matches spellings in any case. Named by index,
    // never by value.
    const spellings = new Set();
    for (const e of parsed.entries) for (const s of e.spellings) spellings.add(s.toLowerCase());
    parsed.entries.forEach((e, i) => {
        if (spellings.has(e.replacement.toLowerCase())) {
            throw new StoreError(`${storePath}: entry ${i}: "replacement" equals a remembered spelling; ` +
                'it must be a redaction, never a value.');
        }
    });
    return parsed.entries;
}

/** spelling -> replacement, for every spelling of every entry. The first entry wins. */
function replacementMap(entries) {
    const map = new Map();
    for (const e of entries) {
        for (const s of e.spellings) if (!map.has(s)) map.set(s, e.replacement);
    }
    return map;
}

/**
 * The replacement for `value`: its exact spelling's, else the entry's that
 * holds it in another letter case (#207 review #1). One entry, one
 * replacement, whatever case the value arrives in -- the store already joins
 * a case spelling to its entry, so the output must use that entry's
 * replacement too, or the two disagree.
 */
function lookup(entries) {
    const exact = replacementMap(entries);
    const folded = new Map();
    for (const e of entries) {
        for (const s of e.spellings) {
            const k = s.toLowerCase();
            if (!folded.has(k)) folded.set(k, e.replacement);
        }
    }
    return (value) => {
        if (typeof value !== 'string') return undefined;
        const r = exact.get(value);
        return r !== undefined ? r : folded.get(value.toLowerCase());
    };
}

// The shapes this toolkit writes in place of a value (#207 review #2): a
// harvest string fake, a `redacted-...` fake, an angle-bracket sentinel. A
// scrub of an already-scrubbed capture meets them under the same keys, and
// remembering one would chain a fake to a fake. Required here, not at the top:
// har-policy requires har-profile, which requires this module.
function isFakeShaped(value) {
    const harShapes = require(path.join(__dirname, 'har-shapes.js'));
    const harSecrets = require(path.join(__dirname, 'har-secrets.js'));
    return harSecrets.isRedacted(value) || (harShapes.isHarvestFake(value) && !/^-?\d/.test(value));
}

const isHarvestStringFake = (v) => /^hv-[a-p]{12}$/.test(v);
const isHarvestNumberFake = (v) => /^-?\d+(?:\.\d+)?$/.test(v);

/** The spellings the gate checks as literals, in the profile's literal shape. */
function gateLiterals(entries) {
    const out = [];
    const seen = new Set();
    for (const e of entries) {
        for (const s of e.spellings) {
            if (seen.has(s) || !isGateworthy(s)) continue;
            seen.add(s);
            out.push({ literal: s, sentinel: e.replacement, remembered: true });
        }
    }
    return out;
}

/**
 * Fold `items` -- `{category, value, field?, replacement}` -- into `entries`.
 * Returns the new entry list and how many NEW entries each category gained;
 * `entries` itself is not modified.
 */
function remember(entries, items, firstCapture) {
    const out = entries.map((e) => ({ ...e, spellings: [...e.spellings], fields: [...e.fields] }));
    const byFolded = new Map();
    for (const e of out) {
        for (const s of e.spellings) {
            const k = s.toLowerCase();
            if (!byFolded.has(k)) byFolded.set(k, e);
        }
    }
    const added = { identity: 0, credential: 0, literal: 0 };
    let spellings = 0;
    let changed = 0;
    // Every replacement, stored or about to be: a value equal to one is a fake
    // this toolkit wrote, met again (#207 review #2).
    const replacements = new Set(out.map((e) => e.replacement.toLowerCase()));
    for (const item of items) if (typeof item.replacement === 'string') replacements.add(item.replacement.toLowerCase());
    for (const item of items) {
        const value = String(item.value);
        if (value.length < MIN_REMEMBERED_LENGTH || !CATEGORIES.includes(item.category)) continue;
        if (typeof item.replacement !== 'string' || item.replacement === '' || item.replacement === value) continue;
        const k = value.toLowerCase();
        if (replacements.has(k) || isFakeShaped(value)) continue;
        let e = byFolded.get(k);
        // The HARVEST fake is what the output carries wherever the value sits
        // under a harvest key, and the gate blocks anything else there; so an
        // entry first remembered with another kind of replacement follows it
        // (#207 review #6). The harvest never overrides a harvest fake: it
        // reused that one.
        if (e && item.category === 'identity' && isHarvestStringFake(item.replacement)
            && !isHarvestStringFake(e.replacement) && !isHarvestNumberFake(e.replacement)) {
            e.replacement = item.replacement;
            e.category = 'identity';
            changed++;
        }
        if (!e) {
            e = { category: item.category, spellings: [], fields: [], firstCapture, replacement: item.replacement };
            out.push(e);
            byFolded.set(k, e);
            added[item.category]++;
        }
        if (!e.spellings.includes(value)) {
            e.spellings.push(value);
            spellings++;
            changed++;
        }
        if (item.field && !e.fields.includes(item.field)) {
            e.fields.push(item.field);
            changed++;
        }
    }
    // `changed`: anything to write -- an entry, a spelling, a field, a replacement.
    return { entries: out, added, spellings, changed };
}

/** Write the store atomically: a temp file beside it, then a rename. */
function writeStore(storePath, entries) {
    const doc = JSON.stringify({ schemaVersion: SCHEMA_VERSION, entries }, null, 2) + '\n';
    const temp = `${storePath}.${process.pid}.tmp`;
    try {
        fs.writeFileSync(temp, doc, { encoding: 'utf8', mode: 0o600 });
        fs.renameSync(temp, storePath);
    } finally {
        // Gone after a rename; left behind -- live values -- after a failure.
        fs.rmSync(temp, { force: true });
    }
}

/**
 * `<host>/<session>` of a capture under `.har-captures/`, or null when the
 * input is not under one -- and so is not a capture this store remembers from.
 */
function captureLabel(inPath, capturesDir) {
    const segments = path.dirname(path.resolve(inPath)).split(path.sep);
    const at = segments.lastIndexOf(capturesDir);
    if (at < 0) return null;
    // extract-har-reference.js stages its selection in a `.har-reference-*`
    // folder inside the capture (#205): the capture is still the source.
    const rest = segments.slice(at + 1).filter((s) => !s.startsWith('.har-reference-'));
    return rest.length ? rest.slice(-2).join('/') : capturesDir;
}

module.exports = {
    STORE_FILENAME,
    SCHEMA_VERSION,
    CATEGORIES,
    MIN_REMEMBERED_LENGTH,
    StoreError,
    storePathFor,
    loadStore,
    replacementMap,
    lookup,
    isFakeShaped,
    gateLiterals,
    isGateworthy,
    remember,
    writeStore,
    captureLabel,
};
