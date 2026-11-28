'use strict';

/**
 * capture-hung-tab.test-support.js -- A TAB THAT DOES NOT ANSWER, for tests
 * only (review of #168).
 *
 * Preloaded (`node -r`) into the recorder, after the stub agent's preload: the
 * CDP session the phone view is handed never answers Page.bringToFront or
 * Page.startScreencast -- what a tab another debugging client holds (an
 * extension's chrome.debugger), or one that is stuck, can do. Everything else
 * on the session goes through. Nothing in the product loads this file.
 */

const path = require('path');

const mirror = require(path.join(__dirname, 'mirror.js'));

const UNANSWERED = new Set(['Page.bringToFront', 'Page.startScreencast']);
const realStart = mirror.startMirror;

mirror.startMirror = function startMirror(opts) {
    const cdp = opts.cdp;
    const hung = {
        send: (method, params) => (UNANSWERED.has(method) ? new Promise(() => {}) : cdp.send(method, params)),
        on: (event, fn) => cdp.on(event, fn),
        off: (event, fn) => cdp.off(event, fn),
        detach: () => cdp.detach()
    };
    return realStart.call(this, Object.assign({}, opts, { cdp: hung }));
};
