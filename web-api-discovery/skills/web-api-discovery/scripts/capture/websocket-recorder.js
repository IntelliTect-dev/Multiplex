'use strict';
/**
 * websocket-recorder.js -- WebSocket traffic, as HAR entries (issue #262).
 *
 * WHY THIS EXISTS. The incremental recorder listens to `requestfinished` and
 * `requestfailed`, and a WebSocket is neither: after its handshake it carries
 * frames, which no request event reports. So the assembled `raw.har` -- the
 * only one a native or attached browser gets, and the fallback after an abrupt
 * ending -- had no trace of a site that talks over a socket, and some do
 * exactly the part worth documenting that way (a grammar checker sends the
 * text and receives its suggestions as frames).
 *
 * WHAT IS WRITTEN is the Chrome DevTools convention, which Playwright's own
 * `recordHar` also follows: one entry per socket, `_resourceType: "websocket"`,
 * the handshake as its request and response, and every frame in
 * `_webSocketMessages` as `{ type: "send"|"receive", time, opcode, data }`.
 * `time` is wall-clock SECONDS, as DevTools writes it. (Playwright's
 * `recordHar` writes milliseconds in the same field, so a reader must not
 * assume a unit; nothing in this skill reads it as one.) A text frame (opcode
 * 1) keeps its text; a binary frame (opcode 2) keeps the base64 CDP gives.
 *
 * WHERE THE EVENTS COME FROM: the DevTools protocol, one session per page,
 * because Playwright's `page.on('websocket')` reports neither the handshake
 * headers -- the cookie a socket authenticates with -- nor opcodes nor
 * timestamps. A socket opened by an out-of-process iframe or a worker belongs
 * to another DevTools target and is not seen here.
 *
 * WHEN AN ENTRY IS WRITTEN: when the socket closes, and for a socket still
 * open, when its tab closes or the recorder stops. Each socket is written once.
 * Until then its frames are held in memory, so a process killed outright loses
 * the frames of a socket still open at that moment (the HTTP entries recorded
 * before it are unaffected), and a socket already open before its page was
 * watched -- in a tab of an attached browser, say -- is not seen at all.
 */

/** The CDP events the tracker reads; the adapter subscribes to exactly these. */
const CDP_EVENTS = [
    'Network.webSocketCreated',
    'Network.webSocketWillSendHandshakeRequest',
    'Network.webSocketHandshakeResponseReceived',
    'Network.webSocketFrameSent',
    'Network.webSocketFrameReceived',
    'Network.webSocketFrameError',
    'Network.webSocketClosed'
];

/**
 * A state machine fed CDP WebSocket events, handing one finished HAR entry per
 * socket to `add`.
 *
 * `buildEntry` is the recorder's own (capture-har.js), so a handshake is
 * written with exactly the header, cookie and query-string rules every other
 * entry gets. `admit()` is asked as each socket opens: one it declines is never
 * held at all -- in an attached browser that is another tab's traffic, which
 * has no business in this process's memory. `nowMs` is for tests.
 */
function createWebSocketTracker({ buildEntry, add, admit = () => true, nowMs = () => Date.now() }) {
    const sockets = new Map();

    // CDP's frame timestamps are MONOTONIC seconds. The handshake carries a
    // wall time beside its monotonic one, which fixes the offset for every
    // later frame. A socket whose handshake was not seen has no such pair, so
    // the moment the event reached us stands in.
    function wallSeconds(s, timestamp) {
        if (s.offset !== null && typeof timestamp === 'number') return timestamp + s.offset;
        return nowMs() / 1000;
    }

    function finish(id, openAtEnd) {
        const s = sockets.get(id);
        if (!s) return;
        sockets.delete(id);
        const entry = buildEntry({
            startedDateTime: new Date(s.startedMs).toISOString(),
            request: { method: 'GET', url: s.url, headers: s.requestHeaders, httpVersion: 'HTTP/1.1' },
            response: s.response
                ? { status: s.response.status, statusText: s.response.statusText || '',
                    headers: s.response.headers, httpVersion: 'HTTP/1.1' }
                : null,
            failure: s.response ? null : { errorText: s.error || 'no handshake response was seen' },
            timing: null,
            body: null,
            bodyAvailable: false
        });
        entry._resourceType = 'websocket';
        entry._webSocketMessages = s.messages;
        if (s.messages.length) {
            const first = s.messages[0].time;
            const last = s.messages[s.messages.length - 1].time;
            entry.time = Math.max(0, Math.round((last - first) * 1000));
        }
        if (s.error) entry._failure = s.error;
        if (openAtEnd) entry._webSocketOpenAtEnd = true;
        add(entry);
    }

    function frame(id, type, params) {
        const s = sockets.get(id);
        if (!s || !params.response) return;
        const payload = params.response.payloadData;
        s.messages.push({
            type,
            time: wallSeconds(s, params.timestamp),
            opcode: params.response.opcode,
            data: payload === undefined || payload === null ? '' : String(payload)
        });
    }

    function handle(method, params) {
        if (!params || !params.requestId) return;
        const id = params.requestId;
        const s = sockets.get(id);
        switch (method) {
            case 'Network.webSocketCreated':
                if (s || !params.url || !admit()) return;
                sockets.set(id, {
                    url: params.url, startedMs: nowMs(), offset: null,
                    requestHeaders: {}, response: null, error: null, messages: []
                });
                return;
            case 'Network.webSocketWillSendHandshakeRequest':
                if (!s) return;
                if (typeof params.wallTime === 'number' && typeof params.timestamp === 'number') {
                    s.offset = params.wallTime - params.timestamp;
                    s.startedMs = Math.round(params.wallTime * 1000);
                }
                s.requestHeaders = (params.request && params.request.headers) || {};
                return;
            case 'Network.webSocketHandshakeResponseReceived':
                if (!s || !params.response) return;
                s.response = {
                    status: params.response.status,
                    statusText: params.response.statusText,
                    headers: params.response.headers || {}
                };
                // The headers Chrome ACTUALLY sent can arrive only here -- the
                // cookie the will-send event lacks among them.
                if (params.response.requestHeaders && Object.keys(params.response.requestHeaders).length) {
                    s.requestHeaders = params.response.requestHeaders;
                }
                return;
            case 'Network.webSocketFrameSent':
                frame(id, 'send', params);
                return;
            case 'Network.webSocketFrameReceived':
                frame(id, 'receive', params);
                return;
            case 'Network.webSocketFrameError':
                if (s) s.error = params.errorMessage || 'WebSocket frame error';
                return;
            case 'Network.webSocketClosed':
                finish(id, false);
                return;
            default:
                return;
        }
    }

    return {
        handle,
        /**
         * Write every socket still open, once: as the recorder stops (open at
         * the end), or as the tab that held them closes (`openAtEnd` false --
         * a closed tab's sockets closed with it, and no close event follows).
         */
        flushOpen(openAtEnd = true) {
            for (const id of [...sockets.keys()]) finish(id, openAtEnd);
        },
        get openCount() { return sockets.size; }
    };
}

module.exports = { CDP_EVENTS, createWebSocketTracker };
