#!/usr/bin/env node
// Behavior tests for issue #419 -- a recording keeps the capture profile's
// extensions. Zero-dep; runs with `node capture-extensions.test.js`.
//
// The operator installs a password manager and Claude in Chrome in the capture
// profile once. Playwright's launch adds `--disable-extensions` and
// `--disable-component-extensions-with-background-pages` to Chrome's command
// line by default, so a standard recording opened the profile with both
// extensions missing. Only `--browser native` and `--attach` showed them.
//
//   E1  a launch on the persistent capture profile asks Playwright to leave out
//       both switches, so installed extensions load
//   E2  it still records the HAR, on system Chrome, with the debugging port
//   E3  an --isolated launch is unchanged: a throwaway profile has no
//       extensions to keep, and it stays a plain test-automation launch
'use strict';

const assert = require('assert');
const path = require('path');

const capture = require(path.join(__dirname, 'capture-har.js'));

const EXTENSION_SWITCHES = ['--disable-extensions', '--disable-component-extensions-with-background-pages'];
const harPath = path.join('x', 'raw.har');

let failures = 0;
function test(name, fn) {
    try { fn(); console.log(`  ok   ${name}`); } catch (e) { failures++; console.log(`  FAIL ${name}\n       ${e.message}`); }
}

test('E1 the capture profile launch keeps installed extensions', () => {
    const options = capture.persistentLaunchOptions({ harPath, port: 9333, isolated: false });
    assert.ok(Array.isArray(options.ignoreDefaultArgs), 'ignoreDefaultArgs is a list of switches');
    for (const sw of EXTENSION_SWITCHES) {
        assert.ok(options.ignoreDefaultArgs.includes(sw), `Playwright is told to leave out ${sw}`);
    }
    assert.ok(!options.args.some((a) => EXTENSION_SWITCHES.includes(a)), 'no switch turns extensions off');
});

test('E2 the capture profile launch still records, on system Chrome', () => {
    const options = capture.persistentLaunchOptions({ harPath, port: 9333, isolated: false, storageState: 's.json' });
    assert.strictEqual(options.channel, 'chrome');
    assert.strictEqual(options.headless, false);
    assert.deepStrictEqual(options.recordHar, { path: harPath, mode: 'full', content: 'embed' });
    assert.ok(options.args.includes('--remote-debugging-port=9333'));
    assert.strictEqual(options.storageState, 's.json');
});

test('E3 an isolated launch is unchanged', () => {
    const options = capture.persistentLaunchOptions({ harPath, port: 9333, isolated: true });
    assert.strictEqual(options.ignoreDefaultArgs, undefined, 'Playwright keeps its own switches');
    assert.strictEqual(options.channel, undefined, 'bundled Chromium, not system Chrome');
});

if (failures) { console.log(`${failures} capture-extensions test(s) failed`); process.exit(1); }
console.log('All capture-extensions tests passed');
