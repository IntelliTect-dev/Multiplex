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

// A SIGN-IN FORM, on request (#176 review I3): when HAR_FAKE_CDP_SIGN_IN_TRIGGER
// names a file and that file appears -- the stub agent writes it as its "one
// navigation" -- the recorder's tab is on HAR_FAKE_CDP_SIGN_IN_URL showing a
// username and password form, and says it loaded. Pressing Enter in it takes
// the tab to a page with no form. Each fill is noted, and takes a moment, as
// typing does.
const SIGN_IN_TRIGGER = process.env.HAR_FAKE_CDP_SIGN_IN_TRIGGER;
const FILL_MS = 800;

function fakePage(context) {
    const page = new EventEmitter();
    let url = 'about:blank';
    let closed = false;
    let form = false;
    const showsField = (selector) => form &&
        (/type=password/.test(selector) || /autocomplete~=username\]:visible, /.test(selector));
    const loaded = (to, withForm) => {
        url = to;
        form = withForm;
        note(`page ${to}${withForm ? ' (sign-in form)' : ''}`);
        setTimeout(() => page.emit('load'), 20);
    };
    page.showSignIn = () => loaded(process.env.HAR_FAKE_CDP_SIGN_IN_URL, true);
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
        locator(selector) {
            const field = /type=password/.test(selector) ? 'password' : 'username';
            const loc = {
                first: () => loc,
                count: async () => (showsField(selector) ? 1 : 0),
                inputValue: async () => '',
                async fill() {
                    note(`fill ${field} started`);
                    await new Promise((r) => setTimeout(r, FILL_MS));
                    note(`fill ${field} done`);
                },
                async press(key) {
                    note(`press ${key}`);
                    if (key === 'Enter' && form) loaded(new URL('/home', url).href, false);
                }
            };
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
    const first = fakePage(context);
    pages.push(first);
    if (SIGN_IN_TRIGGER) {
        const poll = setInterval(() => {
            if (!fs.existsSync(SIGN_IN_TRIGGER)) return;
            clearInterval(poll);
            // THE CAPTURE'S OWN TAB: the newest one -- under --attach the
            // recorder opens a tab of its own and claims it. A tab only a
            // request could admit (scope rule 3) is out of reach of a fake
            // that makes no requests, so the form is shown there.
            pages[pages.length - 1].showSignIn();
        }, 100);
        poll.unref();
    }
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

// TEST CREDENTIALS for that form, from the recorder's own credential lookup --
// so no vault and no prompt is ever reached (sign-in.js is called through its
// module object, as the driver lookup is).
if (SIGN_IN_TRIGGER) {
    const signIn = require(path.join(__dirname, 'sign-in.js'));
    signIn.createBitwarden = () => ({});
    signIn.resolveCredentials = async (host) => ({
        source: 'prompt', username: 'fixture-user@example.test', password: 'fixture-password-176', hosts: [host]
    });
}
