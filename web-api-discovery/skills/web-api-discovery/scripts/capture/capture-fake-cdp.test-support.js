'use strict';

/**
 * capture-fake-cdp.test-support.js -- A BROWSER THAT IS NOT THERE, for tests
 * only (#176).
 *
 * Some of `start` can only be reached with Claude in Chrome running in the
 * capture browser: the recorder reads the extension's device ID from its
 * service worker, and only then decides who loads the start page. No test can
 * install the extension in a Chrome it launches, so this file stands in for the
 * whole browser instead -- and no browser is launched at all.
 *
 * PRELOADED (`node -r`) into the recorder, it points the recorder's driver
 * lookup (lib/node-dependency.js, the one place capture-har.js asks) at THIS
 * file, which then answers as `playwright`: `chromium.connectOverCDP` returns a
 * browser with one context holding one blank tab, and a Claude in Chrome
 * service worker whose `chrome.storage.local` holds HAR_FAKE_CDP_DEVICE_ID.
 * Every `goto` on a tab is appended to HAR_FAKE_CDP_LOG, so a test can count
 * the recorder's own navigations. Nothing else happens in it: no request is
 * ever made, so nothing is recorded.
 *
 * The CDP endpoint's `/json/version` is the test's own small HTTP server; the
 * run is `--attach`ed to it, so nothing is launched.
 *
 * Not a test file: the Node runner sweeps `*.test.js`, and this is loaded by
 * the suites that need it.
 */

const fs = require('fs');
const path = require('path');
const { EventEmitter } = require('events');

const CLAUDE_EXTENSION_ID = 'fcoeoabgfenejglbffodgkkbkcdhcgfn';

function note(line) {
    const file = process.env.HAR_FAKE_CDP_LOG;
    if (file) fs.appendFileSync(file, line + '\n', 'utf8');
}

function fakePage(context) {
    const page = new EventEmitter();
    let url = 'about:blank';
    let closed = false;
    const frame = { page: () => page, parentFrame: () => null, url: () => url };
    Object.assign(page, {
        url: () => url,
        isClosed: () => closed,
        mainFrame: () => frame,
        opener: async () => null,
        context: () => context,
        async goto(to) { note(`goto ${to}`); url = String(to); return null; },
        async title() { return ''; },
        async evaluate() { return null; },
        async waitForLoadState() {},
        async waitForTimeout() {},
        async bringToFront() {},
        locator() {
            const loc = { first: () => loc, count: async () => 0 };
            return loc;
        },
        async close() { closed = true; page.emit('close'); }
    });
    return page;
}

function fakeContext() {
    const context = new EventEmitter();
    const pages = [];
    const worker = {
        url: () => `chrome-extension://${CLAUDE_EXTENSION_ID}/service-worker-loader.js`,
        async evaluate() { return process.env.HAR_FAKE_CDP_DEVICE_ID || undefined; }
    };
    Object.assign(context, {
        pages: () => pages.filter((p) => !p.isClosed()),
        async newPage() { const p = fakePage(context); pages.push(p); context.emit('page', p); return p; },
        serviceWorkers: () => [worker],
        async waitForEvent() { return worker; },
        async newCDPSession() { return { send: async () => ({}), detach: async () => {}, on() {}, off() {} }; },
        async route() {},
        async unroute() {},
        async cookies() { return []; },
        async storageState() { return { cookies: [], origins: [] }; },
        async close() { context.emit('close'); }
    });
    pages.push(fakePage(context));
    return context;
}

const chromium = {
    async connectOverCDP(endpoint) {
        note(`connect ${endpoint}`);
        const browser = new EventEmitter();
        const context = fakeContext();
        Object.assign(browser, {
            contexts: () => [context],
            async close() { note('detach'); }
        });
        return browser;
    },
    async launchPersistentContext() { throw new Error('fake playwright: a browser launch was attempted'); }
};

module.exports = { chromium, CLAUDE_EXTENSION_ID };

// THE RECORDER'S DRIVER LOOKUP, pointed here. capture-har.js calls it through
// the module object, so replacing the property is all it takes.
const nodeDep = require(path.join(__dirname, '..', 'lib', 'node-dependency.js'));
nodeDep.resolvePlaywright = () => ({ found: true, path: __filename, location: 'fake-cdp (test support)' });
