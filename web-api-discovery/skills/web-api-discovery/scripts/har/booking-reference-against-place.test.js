'use strict';
// #468 (S9 case): the gate blocks a booking reference it marks `contradicted`
// -- the same all-letter value also stands whole under a non-booking field --
// and says the operator must settle it: a waiver for a word, a fix for a real
// locator. It did not say WHERE the evidence against was, so nobody could
// settle it without reading the capture. The finding now carries the place of
// the first evidence against: a key path, never a value.
const test = require('node:test');
const assert = require('node:assert');
const path = require('path');
const harShapes = require(path.join(__dirname, 'har-shapes.js'));
const harPolicy = require(path.join(__dirname, 'har-policy.js'));

function har(body) {
    return { log: { entries: [{
        request: { method: 'GET', url: 'https://example.test/o', headers: [], queryString: [], cookies: [] },
        response: { status: 200, headers: [], cookies: [], content: { mimeType: 'application/json', text: JSON.stringify(body) } },
    }] } };
}

test('a contradicted booking reference names where the evidence against stands', () => {
    const policy = harPolicy.loadPolicy({ startDir: __dirname });
    const leaks = harShapes.findLeaksInHar(har({
        orders: [{ bookingReference: [{ recordLocatorId: 'QZXWVB' }] }],
        meta: { relatedThing: 'QZXWVB' },
    }), policy);
    const leak = leaks.find((l) => l.kind === 'booking-reference');
    assert.ok(leak, 'no booking-reference finding');
    assert.strictEqual(leak.contradicted, true);
    assert.match(leak.againstAt || '', /meta\.relatedThing$/);
    const line = harShapes.describeLeak(leak);
    assert.match(line, /evidence against at entry 0 \S*meta\.relatedThing/);
    assert.ok(!line.includes('QZXWVB'), 'the value is printed');
});

// The S9 evidence against stood at a seat map's `deepLinkRecordLocator`: a key
// that names a record locator, which the field list did not know. With `link`
// a qualifier, it is a booking field, so it is evidence FOR, not against.
test('a deep-link record locator key is a booking field', () => {
    const policy = harPolicy.loadPolicy({ startDir: __dirname });
    const { fieldTypeFor } = require(path.join(__dirname, 'pii-fields.js'));
    assert.strictEqual(fieldTypeFor('deepLinkRecordLocator', policy), 'booking-reference');
    const leaks = harShapes.findLeaksInHar(har({
        orders: [{ bookingReference: [{ recordLocatorId: 'QZXWVB' }] }],
        seatMap: { meta: { deepLinkRecordLocator: 'QZXWVB' } },
    }), policy);
    const leak = leaks.find((l) => l.kind === 'booking-reference');
    assert.ok(leak, 'no booking-reference finding');
    assert.ok(!leak.contradicted, 'the deep-link locator still counts as evidence against');
});

// Review of #468: a key can be data. A map keyed by the locator would print the
// locator in the place, so a segment that is the value -- or passes the
// booking-reference value check -- prints as `<key>`.
test('the place never prints the value when a key is data', () => {
    const policy = harPolicy.loadPolicy({ startDir: __dirname });
    const leaks = harShapes.findLeaksInHar(har({
        orders: [{ bookingReference: [{ recordLocatorId: 'QZXWVB' }] }],
        byLocator: { QZXWVB: { ref: 'QZXWVB' }, HJKLMN: { ref: 'QZXWVB' } },
    }), policy);
    const leak = leaks.find((l) => l.kind === 'booking-reference');
    assert.ok(leak && leak.contradicted, 'not contradicted');
    assert.ok(!leak.againstAt.includes('QZXWVB'), `the value is in the place: ${leak.againstAt}`);
    assert.match(leak.againstAt, /byLocator\.<key>\.ref$/);
});

test('the findings file records the place of the evidence against', () => {
    const fs = require('fs');
    const src = fs.readFileSync(path.join(__dirname, 'verify-scrub.js'), 'utf8');
    const keys = /const REPORT_KEYS = \[([^\]]*)\]/.exec(src)[1];
    assert.match(keys, /'againstAt'/);
    assert.match(keys, /'againstEntry'/);
});

test('the one-word deeplink spelling is a booking field too', () => {
    const policy = harPolicy.loadPolicy({ startDir: __dirname });
    const { fieldTypeFor } = require(path.join(__dirname, 'pii-fields.js'));
    assert.strictEqual(fieldTypeFor('deeplinkRecordLocator', policy), 'booking-reference');
});

test('a key that only contains the value is masked whole', () => {
    const policy = harPolicy.loadPolicy({ startDir: __dirname });
    for (const key of ['QZXWVB-receipt', 'trip_QZXWVB', 'DOE/QZXWVB', 'x[QZXWVB]', 'qzxwvb.pdf']) {
        const leaks = harShapes.findLeaksInHar(har({
            orders: [{ bookingReference: [{ recordLocatorId: 'QZXWVB' }] }],
            m: { [key]: { id: 'QZXWVB' } },
        }), policy);
        const leak = leaks.find((l) => l.kind === 'booking-reference');
        assert.ok(leak && leak.contradicted, `not contradicted for ${key}`);
        assert.ok(!leak.againstAt.toLowerCase().includes('qzxwvb'), `the value is in the place: ${leak.againstAt}`);
    }
});

// The S9 second place: `bookingReferences[1].id`. A generic `id` held by an
// element of a booking-reference collection is not a word -- it is the
// booking reference itself -- so it is not evidence against, for the gate or
// the scrub. It is not evidence FOR either: plural keys still never enrol.
test('an id inside a booking-reference collection is not evidence against', () => {
    const policy = harPolicy.loadPolicy({ startDir: __dirname });
    const body = {
        orders: [{ bookingReference: [{ recordLocatorId: 'QZXWVB' }] }],
        travelReservations: [{ reservation: { bookingReferences: [{ id: 'QZXWVB' }] } }],
    };
    const leaks = harShapes.findLeaksInHar(har(body), policy);
    const leak = leaks.find((l) => l.kind === 'booking-reference');
    assert.ok(leak, 'no booking-reference finding');
    assert.ok(!leak.contradicted, `still contradicted at ${leak.againstAt}`);

    const pii = require(path.join(__dirname, 'pii.js'));
    const scrubbed = har(body);
    pii.scrubPii(scrubbed, policy);
    assert.ok(!scrubbed.log.entries[0].response.content.text.includes('QZXWVB'), 'the scrub kept the code');
});

test('an id under an unrelated collection is still evidence against', () => {
    const policy = harPolicy.loadPolicy({ startDir: __dirname });
    const leaks = harShapes.findLeaksInHar(har({
        orders: [{ bookingReference: [{ recordLocatorId: 'QZXWVB' }] }],
        statuses: [{ id: 'QZXWVB' }],
    }), policy);
    const leak = leaks.find((l) => l.kind === 'booking-reference');
    assert.ok(leak && leak.contradicted, 'an unrelated id stopped counting against');
});
