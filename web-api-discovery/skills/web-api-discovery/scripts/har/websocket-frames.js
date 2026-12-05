'use strict';
/**
 * websocket-frames.js -- which WebSocket frames of an entry are TEXT, defined
 * once (issue #262).
 *
 * A frame in `_webSocketMessages` is a body in every sense the scrub cares
 * about: what a person typed, what came back. The passes that read bodies by
 * place rather than walking every string -- typed PII by key (pii.js), the
 * bare-number rewrite (json-number-tokens.js) and parse parity (json-parity.js)
 * -- read frames through this one selector, so they cannot drift into
 * disagreeing about which frames they cover.
 *
 * A TEXT frame is opcode 1. A BINARY frame (opcode 2) is base64, and a site
 * that sends its JSON as an ArrayBuffer produces exactly that: read as opaque,
 * it passed through every pass and the gate untouched. So the scrub first
 * DECODES a binary frame whose bytes are valid UTF-8 (`decodeTextBinaryFrames`)
 * -- the rule the recorder applies to an HTTP body, which it keeps as text
 * whenever the bytes round-trip -- and marks it `_decodedBase64: true`. From
 * then on it is text to every pass, and the scrubbed output keeps it as text,
 * opcode 2 and the mark telling a reader what it was. A payload that is not
 * UTF-8 (protobuf, msgpack) stays base64 and opaque, as a base64 body does.
 */

const DECODED_MARK = '_decodedBase64';

function isUtf8(buf) {
    return Buffer.compare(Buffer.from(buf.toString('utf8'), 'utf8'), buf) === 0;
}

const BASE64 = /^[A-Za-z0-9+/]*={0,2}$/;

/** Decode, in place, every binary frame of `entry` whose payload is UTF-8 text. */
function decodeTextBinaryFrames(entry) {
    const messages = entry && entry._webSocketMessages;
    if (!Array.isArray(messages)) return 0;
    let decoded = 0;
    for (const m of messages) {
        if (!m || m.opcode !== 2 || m[DECODED_MARK] || typeof m.data !== 'string' || m.data === '') continue;
        if (m.data.length % 4 !== 0 || !BASE64.test(m.data)) continue;
        const buf = Buffer.from(m.data, 'base64');
        if (!buf.length || !isUtf8(buf)) continue;
        m.data = buf.toString('utf8');
        m[DECODED_MARK] = true;
        decoded++;
    }
    return decoded;
}

/** Is this message's `data` text, to be read as a body is read? */
function isTextFrame(m) {
    if (!m || typeof m.data !== 'string') return false;
    return m.opcode === undefined || m.opcode === 1 || m[DECODED_MARK] === true;
}

/** The text frames of `entry`: `{ message, index }`, in order. */
function textFrames(entry) {
    const messages = entry && entry._webSocketMessages;
    if (!Array.isArray(messages)) return [];
    const out = [];
    messages.forEach((message, index) => { if (isTextFrame(message)) out.push({ message, index }); });
    return out;
}

module.exports = { DECODED_MARK, decodeTextBinaryFrames, isTextFrame, textFrames };
