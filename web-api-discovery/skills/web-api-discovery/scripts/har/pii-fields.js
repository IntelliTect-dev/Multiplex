#!/usr/bin/env node
/**
 * pii-fields.js -- which identity kind a FIELD NAME denotes, read from the
 * policy's `piiFields` dictionaries.
 *
 * ONE matcher, consumed by both engines. The scrub (`pii.js`) asks it which
 * values to REPLACE; the gate (`har-shapes.js`) asks it which values to
 * REPORT for the kinds whose evidence is the field name -- a booking reference
 * (issue #195). It lived inside `pii.js`, and `pii.js` requires
 * `har-shapes.js`, so the gate could only have reached it through a require
 * cycle or a second copy. A second copy of a field-name matcher is how the two
 * engines come to disagree about which field holds what.
 *
 * Requires only `har-policy.js`, so either engine may load it.
 */

'use strict';

const harPolicy = require('./har-policy.js');

const DEFAULT_PII_POLICY = harPolicy.loadDefaultPolicy();

function compileDictionaries(policy) {
    const source = (policy && policy.piiFields) || DEFAULT_PII_POLICY.piiFields;
    return Object.keys(source).map((type) => {
        const d = source[type];
        return [type, {
            exact: new Set((d.exact || []).map((n) => n.toLowerCase())),
            tail: new Set((d.tail || []).map((n) => n.toLowerCase())),
            qualifiers: d.qualifiers === 'any' ? 'any'
                : new Set((d.qualifiers || []).map((n) => n.toLowerCase())),
        }];
    });
}

const DEFAULT_DICTIONARIES = compileDictionaries(null);
// Compiled once per policy object, not once per call. The gate asks this for
// leaves of a body by the thousand (#195), and recompiling every name list
// into fresh Sets per question was most of what it cost.
const COMPILED = new WeakMap();
function piiDictionaries(policy) {
    if (!policy || !policy.piiFields) return DEFAULT_DICTIONARIES;
    let compiled = COMPILED.get(policy);
    if (!compiled) {
        compiled = compileDictionaries(policy);
        COMPILED.set(policy, compiled);
    }
    return compiled;
}

/**
 * Split a JSON key into its words.
 *
 * `first_name`, `first-name`, `firstName`, `FirstName` and `billing.city` are
 * the same field wearing five conventions, and snake_case is dominant in the
 * APIs this targets -- which is why an exact-match lookup missed almost all of
 * them. A trailing ordinal is dropped: `address_line_1` and `phone_2` are how
 * an API spells repetition, not part of the field's name.
 */
function keyWords(key) {
    if (typeof key !== 'string') return [];
    const words = key
        .replace(/([a-z0-9])([A-Z])/g, '$1 $2')
        .replace(/([A-Z]+)([A-Z][a-z])/g, '$1 $2')
        .split(/[^A-Za-z0-9]+/)
        .filter(Boolean)
        .map((w) => w.toLowerCase());
    while (words.length > 1 && /^\d+$/.test(words[words.length - 1])) words.pop();
    // ...and an ordinal fused onto the last word, which is the same repetition
    // spelled without a separator: `addr1`, `addr2`, `address2`, `phone2`.
    // Only the trailing digits go, and only when letters remain, so `sha256`
    // becomes `sha` -- a word no dictionary lists -- rather than anything.
    if (words.length > 0) {
        const fused = /^([a-z]+)\d+$/.exec(words[words.length - 1]);
        if (fused) words[words.length - 1] = fused[1];
    }
    return words;
}

/**
 * Which PII type a JSON key denotes, or null.
 *
 * Three rules, in order of confidence:
 *
 *   1. The whole key, words joined, is a name the policy lists exactly.
 *   2. A trailing run of words joins to a listed `tail` token, and the type
 *      accepts any qualifier before it.
 *   3. Same, but the type qualifies its tail, and the immediately preceding
 *      word is on that type's allowlist.
 *
 * Why rule 3 exists, and why the allowlist runs that way round: this function
 * does not report a value, it REPLACES it. A key ending in the word `name` is
 * overwhelmingly not a person -- `file_name`, `event_name`, `column_name`,
 * `bucket_name` -- and scrubbing those writes `Avery Brooks` over a filename,
 * corrupting the payload the reference exists to document, undetectably, after
 * the fact. `address` is sharper still: `ip_address` and `email_address` are
 * not streets.
 *
 * A DENYLIST of non-person qualifiers would fail open -- every convention
 * nobody anticipated becomes a corrupted field, silently, in the artifact
 * itself. The allowlist fails toward a MISS instead.
 *
 * BE HONEST ABOUT WHAT A MISS COSTS. It is tempting to say the literal pass
 * catches it, and for the operator's own identifiers it does -- but
 * `.har-profile.json` holds *the operator's* account id, display name and
 * email, by design and by enforcement. It knows nothing about the third
 * parties who make up most of the PII in a real capture: a friend list, a
 * search result, an order recipient. `email`, `phone`, `ssn` and `credit-card`
 * have shape detectors that catch those regardless of field name; `person-name`,
 * `street-address`, `city` and `region` DO NOT, because no shape distinguishes
 * a person's name from any other short string.
 *
 * So a missed name field is a real residual risk, not a covered one. The
 * allowlist is still the right trade -- a corrupted reference is undetectable
 * after the fact and destroys the artifact's whole purpose, while a miss is
 * visible to anyone who reads the capture and fixable by adding a qualifier --
 * but it is a trade, not a free lunch, and the qualifier list is meant to grow
 * as real field names turn up.
 */
function fieldTypeFor(key, policy) {
    // A key longer than this is not a field name, so there is nothing to
    // decide -- the same cap `isIdentifierField` applies, for the same reason:
    // the names come from CAPTURED bodies, and the tail search below grows with
    // the square of a key's word count (#195).
    if (typeof key === 'string' && key.length > harPolicy.IDENTIFIER_LIMITS.maxFieldNameChars) return null;
    const words = keyWords(key);
    if (words.length === 0) return null;
    const dictionaries = piiDictionaries(policy);
    const joined = words.join('');

    for (const [type, dict] of dictionaries) {
        if (dict.exact.has(joined)) return type;
    }

    // Longest tail first, so `dateofbirth` wins over a bare `birth` and
    // `postalcode` over `code`.
    for (let start = 0; start < words.length; start++) {
        const tail = words.slice(start).join('');
        for (const [type, dict] of dictionaries) {
            if (!dict.tail.has(tail)) continue;
            if (dict.qualifiers === 'any') return type;
            // No bare-word shortcut here. Returning a match merely because the
            // tail began at word zero skipped the allowlist entirely -- which
            // stayed invisible only because every tail token also happened to
            // be an `exact` name, a coincidence nothing enforces and the merge
            // explicitly allows a project to break. A legitimate bare-word
            // match is rule 1's job.
            if (start > 0 && dict.qualifiers.has(words[start - 1])) return type;
        }
    }
    return null;
}

/**
 * Whether a JSON path ends at a GENERIC key (`id`, `code`, `value`, ...) held
 * by a booking-reference field or an element of a collection of them:
 * `bookingReferences[1].id`, `recordLocator.code` (#468, S9). Such a leaf is
 * the booking reference itself, not a word, so it must never count as
 * evidence AGAINST one. It is not evidence FOR one either -- plural keys
 * still never enrol a value.
 */
const GENERIC_HELD_KEYS = new Set(['id', 'code', 'value', 'number', 'ref', 'reference', 'locator']);
function heldByBookingReference(jsonPath, policy) {
    if (typeof jsonPath !== 'string' || jsonPath === '') return false;
    const segments = jsonPath.replace(/(\[\d+\])+$/, '').split('.');
    if (segments.length < 2) return false;
    if (!GENERIC_HELD_KEYS.has(segments[segments.length - 1].toLowerCase())) return false;
    const container = segments[segments.length - 2].replace(/(\[\d+\])+$/, '');
    if (container === '') return false;
    if (fieldTypeFor(container, policy) === 'booking-reference') return true;
    return /s$/i.test(container) && fieldTypeFor(container.slice(0, -1), policy) === 'booking-reference';
}

module.exports = { compileDictionaries, piiDictionaries, DEFAULT_DICTIONARIES, keyWords, fieldTypeFor, heldByBookingReference };
