#!/usr/bin/env node
// Behavior test: planning the typed-PII replacements for a capture with very
// many detections must not overflow the stack (#377).
//
// A 453 MB Google Photos capture (1300+ API calls) failed its scrub with
// "RangeError: Maximum call stack size exceeded" inside planPiiReplacements:
// the plan copied its survivors back with `push(...survivors)`, which passes
// every item as a function argument. The engine's argument limit is far below
// the number of PII values a large capture carries, so the scrub died and the
// capture could not be processed at all.
//
// Zero-dep, runs with `node pii-large-plan.test.js`.

'use strict';

const assert = require('assert');
const path = require('path');
const pii = require(path.join(__dirname, 'pii.js'));

// Enough unique values to exceed the argument limit of a spread call on every
// engine we run on (V8 overflows at roughly 120k-ish arguments).
const COUNT = 250000;

function harWithEmails(n) {
    const lines = [];
    for (let i = 0; i < n; i++) lines.push(`user${i}@example.org`);
    return {
        log: {
            version: '1.2',
            entries: [{
                startedDateTime: '2026-12-09T00:00:00.000Z',
                request: { method: 'GET', url: 'https://example.test/list', headers: [], queryString: [] },
                response: {
                    status: 200, headers: [],
                    content: { mimeType: 'text/plain', text: lines.join('\n') },
                },
            }],
        },
    };
}

const detections = pii.detectPii(harWithEmails(COUNT));
assert.ok(detections.length >= COUNT,
    `expected at least ${COUNT} detections to make the test meaningful, got ${detections.length}`);

let plan;
assert.doesNotThrow(() => { plan = pii.planPiiReplacements(detections); },
    'planning replacements for a capture-sized detection list overflowed');
assert.ok(plan.replacements.length >= COUNT,
    `expected a replacement for every unique value, got ${plan.replacements.length}`);

console.log('All pii-large-plan tests passed');
