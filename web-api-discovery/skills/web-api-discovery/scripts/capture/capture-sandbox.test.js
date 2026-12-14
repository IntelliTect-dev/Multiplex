#!/usr/bin/env node
// Behavior tests for issue #418 -- the Chrome "--no-sandbox" banner.
// Zero-dep; runs with `node capture-sandbox.test.js`.
//
// Playwright adds `--no-sandbox` to every Chromium launch unless the caller
// passes `chromiumSandbox: true`. Chrome then shows "You are using an
// unsupported command-line flag: --no-sandbox. Stability and security will
// suffer." on every default-mode capture. On Windows and macOS the sandbox
// works, so the recorder asks for it there. On Linux a root user or a
// container often cannot start Chrome with the sandbox, so Playwright's
// default stays.
//
//   S1  Windows: the launch asks for the sandbox
//   S2  macOS: the launch asks for the sandbox
//   S3  Linux: the launch leaves Playwright's default (no sandbox)
//   S4  the rest of the launch options are unchanged by the platform
//   S5  native mode never passes --no-sandbox
'use strict';

const assert = require('assert');
const path = require('path');

const capture = require(path.join(__dirname, 'capture-har.js'));

const queued = [];
function test(name, fn) { queued.push({ name, fn }); }

const BASE = { harPath: 'C:\\captures\\raw.har', port: 9333, isolated: false, storageState: null };
const opts = (platform) => capture.persistentLaunchOptions(Object.assign({}, BASE, { platform }));

test('S1: on Windows the launch asks Playwright for the Chrome sandbox', () => {
    assert.strictEqual(opts('win32').chromiumSandbox, true,
        'without chromiumSandbox: true Playwright adds --no-sandbox and Chrome shows the banner');
});

test('S2: on macOS the launch asks Playwright for the Chrome sandbox', () => {
    assert.strictEqual(opts('darwin').chromiumSandbox, true);
});

test('S3: on Linux the launch keeps Playwright\'s default, which works as root and in containers', () => {
    assert.notStrictEqual(opts('linux').chromiumSandbox, true);
});

test('S4: the platform changes only the sandbox option', () => {
    const win = opts('win32');
    const lin = opts('linux');
    delete win.chromiumSandbox;
    delete lin.chromiumSandbox;
    assert.deepStrictEqual(win, lin);
    assert.strictEqual(win.channel, 'chrome');
    assert.strictEqual(win.headless, false);
    assert.deepStrictEqual(win.args, ['--remote-debugging-port=9333']);
    assert.deepStrictEqual(win.recordHar, { path: BASE.harPath, mode: 'full', content: 'embed' });
    const isolated = capture.persistentLaunchOptions(Object.assign({}, BASE, { platform: 'win32', isolated: true, storageState: 's.json' }));
    assert.strictEqual(isolated.channel, undefined);
    assert.strictEqual(isolated.storageState, 's.json');
});

test('S5: native mode never passes --no-sandbox', () => {
    const { args } = capture.launchNativeChrome({
        executable: 'chrome.exe', profileDir: 'C:\\p', port: 9222,
        spawn: () => ({ unref() {} })
    });
    assert.ok(!args.includes('--no-sandbox'), args.join(' '));
});

(async () => {
    let passed = 0;
    const failures = [];
    for (const { name, fn } of queued) {
        try { await fn(); passed++; } catch (e) {
            failures.push(name);
            process.stderr.write(`FAIL: ${name}\n  ${e.message}\n`);
        }
    }
    if (failures.length) {
        process.stderr.write(`\n${failures.length} of ${queued.length} capture-sandbox tests FAILED:\n` +
            failures.map((f) => `  - ${f}\n`).join(''));
        process.exit(1);
    }
    console.log(`All capture-sandbox tests passed (${passed})`);
})();
