#!/usr/bin/env node
// Behavior tests for issue #203: a field-only value that holds a digit is not
// written over every digit run in the capture.
//
// Zero-dep, runs with `node pii-field-only-digit-edge.test.js`. Exits non-zero
// on any failure.
//
// THE DEFECT. A field-only kind (person name, street address, city, region,
// postal code, country) has no shape, so its value is enrolled by field name
// alone and then replaced as TEXT wherever it appears. Only a purely
// alphabetic value took a word boundary. On a real capture a country field held
// the single character `9`, and its fake `ZZ` was written over every `9` in
// every string the text pass reached -- ids, dates held as strings, and the
// harvest's own numeric fakes (#197), which the gate then read as live values.
//
// THE RULES PINNED.
//  1. A field-only value containing a digit is replaced only where no letter or
//     digit touches it (the booking-reference edge, `CODE_EDGE`).
//  2. A field-only value of ONE character is replaced at its own field only,
//     never as text elsewhere: no edge makes a lone character evidence.
//
// No real captured data appears here. Every value is synthetic.

'use strict';

const assert = require('assert');
const path = require('path');
const pii = require(path.join(__dirname, 'pii.js'));

let failures = 0;
function check(name, fn) {
    try {
        fn();
        console.log(`  ok - ${name}`);
    } catch (err) {
        failures++;
        console.error(`  FAIL - ${name}\n    ${err && err.message}`);
    }
}

function entry(resBody, url = 'https://api.example.test/v1/x') {
    return {
        request: { method: 'GET', url, headers: [], queryString: [], cookies: [] },
        response: {
            status: 200, headers: [], cookies: [], redirectURL: '',
            content: { mimeType: 'application/json', text: JSON.stringify(resBody) },
        },
    };
}

function scrubbed(bodies) {
    const har = { log: { entries: bodies.map((b) => entry(b)) } };
    pii.scrubPii(har);
    return har.log.entries.map((e) => JSON.parse(e.response.content.text));
}

check('premise: country and postalCode are field-only kinds', () => {
    assert.strictEqual(pii.fieldTypeFor('country'), 'country');
    assert.strictEqual(pii.fieldTypeFor('postalCode'), 'postal-code');
});

// --- rule 2: a one-character field-only value stays at its own field -------
check('a one-character country value is replaced at its field and nowhere else', () => {
    const [out] = scrubbed([{
        address: { country: '9' },
        orderId: 'A1990092',
        issued: '2019-09-29',
        fake: '99417730551',
        whole: '9',
    }]);
    assert.notStrictEqual(out.address.country, '9', 'the field itself is still replaced');
    assert.strictEqual(out.orderId, 'A1990092', 'a 9 inside an id is not rewritten');
    assert.strictEqual(out.issued, '2019-09-29', 'a 9 inside a date is not rewritten');
    assert.strictEqual(out.fake, '99417730551', 'a 9 inside a digit run is not rewritten');
    assert.strictEqual(out.whole, '9', 'a lone 9 under an unrelated key is not evidence');
});

// --- rule 1: a digit-holding field-only value needs a clean edge -----------
check('a digit-only postal code is not replaced inside a longer digit or letter run', () => {
    const [out] = scrubbed([{
        shipping: { postalCode: '98101' },
        invoice: 'INV981012',
        ts: '1698101234',
        tracking: 'Z98101',
    }]);
    assert.notStrictEqual(out.shipping.postalCode, '98101', 'the field itself is still replaced');
    assert.strictEqual(out.invoice, 'INV981012');
    assert.strictEqual(out.ts, '1698101234');
    assert.strictEqual(out.tracking, 'Z98101');
});

check('a digit-holding postal code standing whole elsewhere is still replaced (reach kept)', () => {
    const [out] = scrubbed([{
        shipping: { postalCode: '98101' },
        note: 'deliver to 98101 before noon',
        label: '98101',
        file: 'label_98101-front.png',
    }]);
    const fake = out.shipping.postalCode;
    assert.notStrictEqual(fake, '98101');
    assert.ok(!out.note.includes('98101'), 'the echo in prose is replaced');
    assert.ok(out.note.includes(fake), 'with the same fake');
    assert.ok(!out.label.includes('98101'), 'the echo standing whole is replaced');
    assert.ok(!out.file.includes('98101'), '_ and - are edges, as for a booking reference');
});

check('a street address starting with a digit is not replaced inside a longer number', () => {
    const [out] = scrubbed([{
        contact: { streetAddress: '12 Elm' },
        sku: '512 Elm',
        note: 'ship to 12 Elm today',
    }]);
    assert.notStrictEqual(out.contact.streetAddress, '12 Elm');
    assert.strictEqual(out.sku, '512 Elm', 'a digit before the value is not an edge');
    assert.ok(!out.note.includes('12 Elm'), 'the echo at a clean edge is replaced');
});

check('the accepted miss: a one-character value nested in a string or in a URL query is left', () => {
    // Pinned so the trade is visible: a lone character carries too little to
    // be worth a text needle, and only a direct JSON field consults its field.
    const [out] = scrubbed([{
        country: '9',
        blob: JSON.stringify({ country: '9' }),
        link: 'https://b.test/p?country=9&n=1',
    }]);
    assert.notStrictEqual(out.country, '9', 'the direct field is replaced');
    assert.strictEqual(JSON.parse(out.blob).country, '9', 'nested: the accepted miss');
    assert.strictEqual(out.link, 'https://b.test/p?country=9&n=1', 'query value: the accepted miss');
});

// --- review I2: a percent-escape before the value is an edge -----------------
check('a postal code after a percent-escape is replaced in headers and cookies', () => {
    const e = entry({ shipping: { postalCode: '98101' } });
    e.request.headers = [
        { name: 'Referer', value: 'https://a.test/s?q=Seattle%2098101' },
        { name: 'X-A', value: 'q=Seattle%2C98101' },
        { name: 'X-B', value: 'Seattle%0A98101' },
    ];
    e.request.cookies = [{ name: 'loc', value: 'Seattle%2098101' }];
    e.request.headers.push({ name: 'X-C', value: 'ref=AB98101' });
    const har = { log: { entries: [e] } };
    pii.scrubPii(har);
    const [referer, xa, xb, xc] = e.request.headers.map((h) => h.value);
    for (const [name, v] of [['Referer', referer], ['X-A', xa], ['X-B', xb], ['cookie', e.request.cookies[0].value]]) {
        assert.ok(!v.includes('98101'), `${name}: the value after an escape survived`);
    }
    assert.strictEqual(xc, 'ref=AB98101', 'a letter before the value is still not an edge');
});

check('the booking-reference edge is unchanged: an escaped-underscore rule stays its own', () => {
    // FIELD_EDGE accepts any `%XX`; the code edge keeps only `_5F` / `%5F`.
    const [out] = scrubbed([{ shipping: { postalCode: '98101' }, a: 'Z_5F98101' }]);
    assert.strictEqual(out.a, 'Z_5F98101', '`_5F` is no percent-escape: F is a letter neighbour');
});

// --- neighbours: the all-letter rule is unchanged ---------------------------
check('an all-letter field-only value keeps its word boundary', () => {
    const [out] = scrubbed([{
        address: { city: 'Leeds' },
        note: 'office in Leeds and Leedsford',
    }]);
    const fake = out.address.city;
    assert.notStrictEqual(fake, 'Leeds');
    assert.ok(out.note.includes('Leedsford'), 'not inside a longer word');
    assert.ok(out.note.includes(`in ${fake} and`), 'the word itself is replaced');
});

if (failures) {
    console.error(`\n${failures} test(s) failed`);
    process.exit(1);
}
console.log('\nall tests passed');
