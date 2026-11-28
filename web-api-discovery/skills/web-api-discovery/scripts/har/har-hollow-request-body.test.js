#!/usr/bin/env node
// Behavior tests for gate 7 -- a request body PRESENT but replaced by a
// placeholder (issue #358).
//
// Zero-dep, runs with `node har-hollow-request-body.test.js`.
//
// The measured defect, from the issue: 4 entries across 3 committed reference
// files carried a 29-character placeholder where a form body used to be. Gate 1
// catches a body that was SHORTENED (a truncation marker); audit-scrub-drift
// reads `request.postData.text` only to scan for fake values, never to judge
// whether the body is still a body. The two checks bracket the case without
// covering it, so those files passed every gate and were catalogued as
// documenting request-side behaviour they contain none of.
//
// Everything here drives the real `verify-har-reference.js` over real files on
// disk, so a finding proves the shipped gate bites -- not that a helper
// function returns true.
//
// A NOTE ON HOW THIS SUITE COULD LIE, since the issue calls out the class: in
// the consuming project the equivalent guard degraded twice while being
// written, and both times a regex that failed to compile surfaced through the
// runner as a FAILING ASSERTION -- visually identical to the guard having found
// a real defect. Here the gate's patterns are regex LITERALS in
// verify-har-reference.js, so a pattern that cannot compile is a SyntaxError
// for the whole file: `node --check` fails, the script exits non-zero before
// reading anything, and test 1 below (a structured body must PASS, exit 0)
// fails in the opposite direction from a real finding. The wrapper runs
// `node --check` on both files for the same reason.

'use strict';

const assert = require('assert');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { spawnSync } = require('child_process');

const verifyRef = path.join(__dirname, 'verify-har-reference.js');
const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'har-hollow-body-'));

// spawnSync, not execFileSync -- and NOT because the suite needs it today.
// Every finding this gate makes goes through `report()`, which pushes a
// violation and therefore forces a non-zero exit, so the one state
// execFileSync cannot see -- output on stderr alongside a SUCCESS exit --
// does not arise here. A reviewer checked exactly that, swapping a faithful
// execFileSync back in, and all assertions still passed.
//
// It stays because "a finding implies a non-zero exit" is a fact about this
// gate's current design and not about the script's interface: the first
// ADVISORY finding added to it (gate 5 already emits some) would make an
// execFileSync harness silently blind, and the test that noticed would be the
// one asserting a clean reference is clean. spawnSync reads both streams
// unconditionally and costs nothing.
function runNode(script, args, cwd) {
    const r = spawnSync(process.execPath, [script, ...args], {
        encoding: 'utf8', cwd, stdio: ['ignore', 'pipe', 'pipe'],
    });
    return { code: r.status ?? 1, stdout: r.stdout ?? '', stderr: r.stderr ?? '' };
}

function project(name) {
    const dir = path.join(tmp, name);
    fs.mkdirSync(dir, { recursive: true });
    fs.writeFileSync(path.join(dir, '.har-profile.json'), JSON.stringify({
        salt: 'hollow-body-test-salt', literals: {},
    }, null, 2));
    return dir;
}

// A request entry. Bodies below are deliberately scrub-INERT -- no field name
// any PII dictionary claims, no value any shape detector matches -- so a
// finding in this suite can only have come from gate 7. A fixture two gates
// both touch cannot isolate either.
function entry(postData) {
    const request = {
        method: postData ? 'POST' : 'GET',
        url: 'https://example.invalid/api/thing',
        httpVersion: 'HTTP/1.1',
        headers: [], queryString: [], cookies: [], headersSize: -1, bodySize: 0,
    };
    if (postData) request.postData = postData;
    return {
        startedDateTime: '2026-08-31T00:00:00.000Z', time: 1,
        request,
        response: {
            status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: [], cookies: [],
            content: { size: 2, mimeType: 'application/json', text: '{}' },
            redirectURL: '', headersSize: -1, bodySize: 2,
        },
        cache: {}, timings: { send: 0, wait: 1, receive: 0 },
    };
}

const body = (text, mimeType) => ({
    mimeType: mimeType || 'application/x-www-form-urlencoded', text,
});

// The wire shape of every RPC Google's web client sends (`batchexecute`,
// `FlightsFrontendService`): ONE `f.req` field carrying a percent-encoded JSON
// envelope, then a trailing `&`. These bytes are that envelope's real prefix
// from a scrubbed Google Flights capture, closed off short. All 26 POST bodies
// in that reference have this shape, and gate 7 reported every one of them.
const GOOGLE_RPC_BODY =
    'f.req=%5Bnull%2C%22%5Bnull%2C%5Bnull%2Cnull%2C2%2Cnull%2C%5B%5D%2C1%2C%5B1%2C0%2C0%2C0%5D%5D%5D%22%5D&';

// A multipart body, assembled rather than pasted, so the preamble and the
// leading-CRLF variants differ from the plain one in exactly one way each.
const multipartBody = ({ boundary = "b1", preamble = "", leadingCrlf = false } = {}) =>
    (leadingCrlf ? '\r\n' : '') + preamble
    + `--${boundary}\r\nContent-Disposition: form-data; name="alpha"\r\n\r\none\r\n`
    + `--${boundary}\r\nContent-Disposition: form-data; name="beta"\r\n\r\ntwo\r\n`
    + `--${boundary}--\r\n`;

// --- Base64 text (#166), built here from synthetic content, never pasted. ---
//
// A feature-flag SDK POSTs its request as `text/plain` base64 text: the
// base64 of its JSON document, with the CHARACTERS OF THE BASE64 REVERSED.
// Measured over every capture on the dev box (counts only): 15 of 15 raw
// request bodies the grammar rule rejected were base64-alphabet text of 836 to
// 1064 characters -- 12 that SDK's, 3 another endpoint's binary payload.
// 2 of the 12 carry their padding at the FRONT, which is what reversal does to
// an encoder's trailing `=`.
const b64 = (bytes) => Buffer.from(bytes).toString('base64');
const reversed = (s) => s.split('').reverse().join('');

// A synthetic JSON document whose UTF-8 length leaves `rem` bytes over a
// multiple of three, so its base64 ends in no `=` (0), `==` (1) or `=` (2).
// Long enough (well past 96 bytes) that its base64 clears the length floor.
function syntheticDoc(rem, seed = 1) {
    const events = Array.from({ length: 4 }, (_, i) => ({
        name: ['page_view', 'click', 'scroll', 'exposure'][i], seq: seed + i, value: `v${seed * 7 + i}`,
    }));
    for (let filler = '';; filler += 'z') {
        const text = JSON.stringify({ user: { tier: 'free' }, events, note: filler });
        if (Buffer.byteLength(text) % 3 === rem) return text;
    }
}

// Deterministic, aperiodic bytes -- the shape of an encrypted or binary payload.
function syntheticBytes(n, seed) {
    let s = seed;
    return Buffer.from(Array.from({ length: n }, () => ((s = (Math.imul(s, 1103515245) + 12345) & 0x7fffffff) >>> 16) & 0xff));
}

// Base64 whose last quantum carries a non-zero PAD BIT: decodable by a lenient
// decoder, but never what an encoder writes (RFC 4648 section 3.5).
function nonCanonical(encoded) {
    const ALPHA = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/';
    const at = encoded.indexOf('=') - 1;
    return encoded.slice(0, at) + ALPHA[ALPHA.indexOf(encoded[at]) | 1] + encoded.slice(at + 1);
}

const TEXT_PLAIN = 'text/plain;charset=UTF-8';

// Pad text with spaces until its UTF-8 length leaves `rem` over a multiple of
// three: 0 encodes with no `=`, 1 with `==`, 2 with `=`.
function padTo(text, rem) {
    let s = text;
    while (Buffer.byteLength(s) % 3 !== rem) s += ' ';
    return s;
}

// A JSON document of exactly `n` bytes, its filler varied so its base64 has no
// long run at either end.
function docOfBytes(n) {
    const filler = 'abcdefghijklmnopqrstuvwxyz'.repeat(Math.ceil(n / 26)).slice(0, n - 8);
    return JSON.stringify({ k: filler });
}

// Bodies that ENCODE something no text gate can read (review round 3): each was
// cleared by gate 7 at c8c1b00 and scanned by no engine, and each was reported
// on main. `u32be` is a big-endian length, the framing gRPC-web uses.
const u32be = (n) => { const b = Buffer.alloc(4); b.writeUInt32BE(n); return b; };
const readable = syntheticDoc(0);
const zlib = require('zlib');
// Base64 with NO `=`: the bytes are filled to a multiple of three first. A
// forward-padded fixture would be cleared by the FORM grammar (`QQ==` is a
// field) before base64 is consulted, and pass for the wrong reason.
const unpaddedB64 = (bytes, fill = 0x20) => {
    let buf = Buffer.from(bytes);
    while (buf.length % 3) buf = Buffer.concat([buf, Buffer.from([fill])]);
    return buf.toString('base64');
};

function writeHar(dir, name, entries) {
    fs.writeFileSync(path.join(dir, name), JSON.stringify({
        log: { version: '1.2', creator: { name: 't', version: '1' }, entries },
    }, null, 2));
}

// Gate 7's findings, by entry index. Identified by the gate's own words, so a
// truncation finding on the same entry is not miscounted as this gate's.
const GATE7_FINDING = /entry (\d+): request body is present but carries NO payload structure/g;

function hollowIndexes(output) {
    const found = [];
    let m;
    GATE7_FINDING.lastIndex = 0;
    while ((m = GATE7_FINDING.exec(output)) !== null) found.push(Number(m[1]));
    return found.sort((a, b) => a - b);
}

function verify(dir) {
    const r = runNode(verifyRef, ['--dir', dir], dir);
    return { ...r, out: r.stdout + r.stderr };
}

// The shapes, and the verdict each must get.
//
// A case list covers the inputs somebody imagined; these are the shapes ONE
// STEP SIDEWAYS from the placeholder that prompted the gate, which is where
// the gaps in this subsystem have always been. Putting them in one HAR means
// the assertion is on the exact SET of entry indexes reported -- so a shape
// wrongly cleared and a shape wrongly reported both fail, and the entry index
// itself is under test rather than assumed.
//
// `[1,2]` earns its place: it contains none of `=`, `&`, `{`, `:` -- the four
// characters the issue text names -- so a gate built from that list alone would
// have called a JSON array a placeholder.
const SHAPES = [
    // --- structured: must PASS ---
    { label: 'json object', hollow: false, post: body('{"alpha":"one","beta":"two"}') },
    { label: 'empty json object', hollow: false, post: body('{}') },
    { label: 'empty json array', hollow: false, post: body('[]') },
    { label: 'json array of numbers', hollow: false, post: body('[1,2]') },
    { label: 'minimal form body', hollow: false, post: body('a=1') },
    { label: 'form body', hollow: false, post: body('alpha=one&beta=two') },
    // VERDICT CHANGED, deliberately. `alpha: one` is character-for-character
    // the same shape as `REDACTED: form body`, which must fail -- one word, a
    // colon, more words. Nothing structural tells them apart, so they cannot
    // get opposite verdicts, and `alpha: one` is not a member of any wire
    // grammar a capture carries. It goes on the reported side.
    { label: 'one word, a colon, more words', hollow: true, post: body('alpha: one') },
    { label: 'multipart, boundary declared in mimeType', hollow: false,
        post: body(multipartBody({ boundary: 'xYz123' }),
            'multipart/form-data; boundary=xYz123') },
    // A MIME preamble before the first delimiter is legal. A check keyed to
    // the first line is blind to the whole body, not just the preamble.
    { label: 'multipart with a preamble', hollow: false,
        post: body(multipartBody({ preamble: 'this preamble is legal and ignored\r\n' })) },
    { label: 'multipart with a leading CRLF', hollow: false,
        post: body(multipartBody({ leadingCrlf: true })) },
    // No mimeType at all: a hand-edited reference may have lost it, and the
    // body still declares its own delimiter.
    { label: 'multipart with no declared mimeType', hollow: false,
        post: { text: multipartBody({ boundary: 'noMime' }) } },
    // THE PRICE OF RECOGNISING XML, pinned rather than hidden. A placeholder
    // written as a well-formed element belongs to the markup grammar and is
    // cleared. No structural test separates it from a real one-element body,
    // because there is no structural difference -- the same trade
    // `body=redacted` makes against the form grammar. This fixture asserts the
    // CURRENT behaviour, so anyone who later tightens the recogniser finds out
    // here rather than in a consumer's capture.
    { label: 'placeholder written as a well-formed element', hollow: false,
        post: body('<REDACTED>body was removed</REDACTED>') },
    // The self-closing root, the other side of the same limit: not recognised,
    // so it IS reported.
    { label: 'self-closing root element', hollow: true, post: body('<redacted/>') },
    // KNOWN, ACCEPTED LIMITS -- false positives, pinned so a later tightening
    // finds them here rather than in a consumer's capture. Both are rare
    // shapes for a REQUEST body and cost one glance on a report path.
    { label: 'doctype before the root element', hollow: true, post: body('<!DOCTYPE a><a>1</a>') },
    { label: 'comment after the root element', hollow: true, post: body('<a>1</a><!--c-->') },
    // X4 -- a document must START with its root. Without the `^` anchor an
    // element found ANYWHERE would clear the body, so a note that happens to
    // mention markup would pass. Found by mutation: nothing else in the suite
    // pinned the anchor.
    { label: 'prose that happens to contain an element', hollow: true,
        post: body('body removed, see <note>docs</note>') },
    // M6 -- recognised ONLY through the declared boundary. A legal MIME
    // epilogue after the closing delimiter defeats derivation from the body,
    // so a gate that ignored the mimeType would report this real body.
    { label: 'multipart with an epilogue, boundary only in mimeType', hollow: false,
        post: body(multipartBody({ boundary: 'epi7' }) + 'epilogue after the close\r\n',
            'multipart/form-data; boundary=epi7') },
    // KNOWN, ACCEPTED LIMITS -- false negatives, pinned as current behaviour.
    //
    // The recogniser checks delimiter STRUCTURE and never checks that any
    // content sits BETWEEN the delimiters. That is a real, stated limit of the
    // grammar test rather than an oversight: a body that is nothing but an
    // opening and a closing delimiter satisfies the grammar while carrying no
    // payload at all, and no structural test of the delimiters can tell that
    // apart from a genuine empty part.
    //
    // Not chased, because writing either of these by hand means writing MIME
    // boundary syntax deliberately -- far less natural than the bracket-and-
    // colon placeholders that defeated rounds 1 and 2, which is where the real
    // risk lives.
    { label: 'zero-content multipart shell', hollow: false, post: body('--REDACTED\r\n--REDACTED--') },
    // Clears only because the closing delimiter is now found ANYWHERE rather
    // than at end-of-string -- the epilogue widening, seen from its cost side.
    { label: 'zero-content multipart shell with an epilogue', hollow: false,
        post: body('--B\r\n--B--\r\ntrailing epilogue text', 'multipart/form-data; boundary=B') },
    {
        label: 'multipart body', hollow: false,
        post: body('--b\r\nContent-Disposition: form-data; name="alpha"\r\n\r\none\r\n--b--'),
    },
    // A single form field with an EMPTY value. The `=` lands at the last
    // position, so a rule reading only INTERIOR punctuation calls this a
    // placeholder. It is a real minimal form body and the form grammar clears
    // it -- this is the false positive the review measured at entry 9.
    { label: 'form pair with an empty value', hollow: false, post: body('token=') },
    // A REAL bracketed field name. Without this the bracket rule could quietly
    // become a flat ban on brackets and every test would still pass.
    { label: 'form pair with a bracketed name', hollow: false, post: body('user[name]=x&user[id]=2') },
    // ONE FIELD AND A TRAILING `&`. It splits to `['f.req=...', '']`, and while
    // an EMPTY segment counted as a non-pair this was one pair of two parts --
    // the same verdict as `REDACTED&token=` -- so a correctly scrubbed
    // reference failed gate 7 on every entry. An empty segment is serializer
    // output, not content; the scrubber's own form parser already says so.
    { label: 'one field and a trailing ampersand (Google RPC shape)', hollow: false,
        post: body(GOOGLE_RPC_BODY, 'application/x-www-form-urlencoded;charset=utf-8') },
    { label: 'a leading ampersand', hollow: false, post: body('&alpha=one') },
    { label: 'a doubled ampersand between fields', hollow: false, post: body('alpha=one&&beta=two') },
    // XML is a recognised grammar. It occurred ZERO times in 755 sampled
    // bodies, and that is a fact about the three JSON-era providers sampled
    // rather than about XML: this template ships to consumers nobody sampled,
    // and one wrapping a SOAP API would meet a gate firing on 100% of its
    // traffic. The root element must be CLOSED, which is the whole of the
    // test -- see the negatives below.
    { label: 'markup with a closing tag', hollow: false, post: body('<root><a>1</a></root>') },
    { label: 'xml with a declaration', hollow: false,
        post: body('<?xml version="1.0" encoding="utf-8"?><a>one</a>') },
    { label: 'namespaced soap envelope', hollow: false,
        post: body('<soap:Envelope xmlns:soap="http://example.invalid/e">'
            + '<soap:Body><op>one</op></soap:Body></soap:Envelope>') },
    // RAW GraphQL source stays on the reported side, and it looks like a
    // bigger gap than it is: GraphQL over HTTP is conventionally POSTed as
    // `{"query": "..."}`, which is composite JSON and already cleared by
    // recogniser 1. A raw body like this one needs `application/graphql`,
    // which is genuinely uncommon -- so this is a rare accepted residual, not
    // an oversight.
    { label: 'raw graphql source body', hollow: true, post: body('query { me { id } }') },
    { label: 'newline-delimited json', hollow: false, post: body('{"a":1}\n{"b":2}') },
    // BASE64 TEXT (#166). RFC 4648 section 4: the standard alphabet, padded
    // to a multiple of four with `=` only at the end, pad bits zero -- what an
    // encoder writes -- and at least 128 characters long. Never gated on the
    // mimeType: the measured bodies declared `text/plain` and
    // `application/octet-stream`.
    { label: 'base64 of a json document, no padding', hollow: false,
        post: body(b64(syntheticDoc(0)), TEXT_PLAIN) },
    // Cleared before AND after #166: the form grammar reads a trailing `=` as
    // a field separator (see the negatives below). Pinned so the verdict holds
    // whichever recogniser gives it.
    { label: 'base64 of a json document, one pad', hollow: false,
        post: body(b64(syntheticDoc(2)), TEXT_PLAIN) },
    { label: 'base64 of a json document, two pads', hollow: false,
        post: body(b64(syntheticDoc(1)), TEXT_PLAIN) },
    // The measured SDK shape: the encoder's output READ BACKWARDS, so its
    // padding sits at the front. Without the backwards reading, 2 of that
    // SDK's 12 measured bodies stay reported.
    { label: 'base64 read backwards, one pad at the front', hollow: false,
        post: body(reversed(b64(syntheticDoc(2))), TEXT_PLAIN) },
    { label: 'base64 read backwards, two pads at the front', hollow: false,
        post: body(reversed(b64(syntheticDoc(1))), TEXT_PLAIN) },
    // THE FLOOR, pinned at both sides. Every alphanumeric string whose length
    // is a multiple of four IS well-formed base64 -- `SCRUBBED` above is --
    // so length is the only thing separating a short sentinel from an
    // encoding. 96 bytes encode to 128 characters; 93 encode to 124. Both are
    // JSON, so the floor is the only thing that can tell them apart.
    { label: 'base64 at the 128-character floor', hollow: false,
        post: body(b64(docOfBytes(96)), TEXT_PLAIN) },
    // RECOGNISED ONLY WHEN IT DECODES TO A BODY (review round 3): the base64 of
    // a document in one of the other five grammars, so the decoded body is one
    // the gate already knows how to read. Each grammar, once.
    { label: 'base64 of a form body', hollow: false,
        post: body(b64(padTo(`alpha=one&beta=two&gamma=${'x'.repeat(100)}`, 0)), TEXT_PLAIN) },
    // What the real-value rule must NOT refuse: an empty field beside a valued
    // one, and a field whose value is itself a padded token -- base64 inside a
    // form field, which a plain form body carries the same way.
    { label: 'base64 of a form body with an empty field', hollow: false,
        post: body(b64(padTo(`alpha=&beta=${'y'.repeat(110)}`, 0)), TEXT_PLAIN) },
    { label: 'base64 of a form body whose value is a padded token', hollow: false,
        post: body(b64(padTo(`sig=${b64(padTo(readable, 1))}&v=1`, 0)), TEXT_PLAIN) },
    // KNOWN LIMIT, ONE LAYER (review round 5) -- pinned as CURRENT behaviour,
    // not as correct. A padded encoding with a second field beside it is a
    // form body with a real value, so its base64 is recognised and the inner
    // encoding is not read -- exactly one layer is decoded, the same exposure
    // as the plain `sig=<b64>&v=1`. Its outer encoding is unpadded, so main's
    // gate 7 reported it. Whoever closes this limit should find this fixture
    // and flip it on purpose.
    { label: 'KNOWN LIMIT: base64 of a padded encoding beside a second field', hollow: false,
        post: body(b64(padTo(`${b64(padTo(readable, 1))}&b=1`, 0)), TEXT_PLAIN) },
    { label: 'base64 of ndjson', hollow: false,
        post: body(b64(padTo(`${syntheticDoc(0, 3)}\n${syntheticDoc(0, 4)}`, 0)), TEXT_PLAIN) },
    { label: 'base64 of an xml document', hollow: false,
        post: body(b64(padTo(`<root><a>${'y'.repeat(100)}</a></root>`, 0)), TEXT_PLAIN) },
    { label: 'base64 of a multipart body', hollow: false,
        post: body(b64(padTo(multipartBody({ boundary: 'b64mp' }), 0)), TEXT_PLAIN) },

    // --- not a body at all: must PASS ---
    { label: 'GET, no postData', hollow: false, post: null },
    { label: 'postData present, text empty', hollow: false, post: body('') },
    { label: 'postData present, text whitespace only', hollow: false, post: body('   ') },
    {
        label: 'postData present, no text key, params only', hollow: false,
        post: { mimeType: 'application/x-www-form-urlencoded', params: [{ name: 'alpha', value: 'one' }] },
    },

    // --- hollow: must FAIL ---
    { label: 'the sentinel from the issue', hollow: true, post: body('REDACTED_FORM_URLENCODED_BODY') },
    { label: 'bare token', hollow: true, post: body('SCRUBBED') },
    { label: 'bare token with hyphens', hollow: true, post: body('redacted-request-body') },
    { label: 'bare token with underscores', hollow: true, post: body('redacted_request_body') },
    { label: 'bracket-wrapped token', hollow: true, post: body('[REDACTED]') },
    { label: 'angle-wrapped token', hollow: true, post: body('<redacted>') },
    { label: 'brace-wrapped token', hollow: true, post: body('{SCRUBBED}') },
    { label: 'asterisks', hollow: true, post: body('***') },
    { label: 'one json string literal', hollow: true, post: body('"REDACTED"') },
    { label: 'prose placeholder', hollow: true, post: body('body removed by operator') },
    // The four the review measured against the first predicate. Every one is
    // ONE STEP SIDEWAYS from a shape the first fixture list covered, and every
    // one is a MORE natural thing for a hand to write than the bare token:
    // a single colon, or a single apostrophe, defeated the gate.
    { label: 'wrapped token with an interior colon', hollow: true, post: body('[REDACTED: form body]') },
    { label: 'angle-wrapped token with a colon', hollow: true, post: body('<redacted:body>') },
    { label: 'prose with an apostrophe', hollow: true, post: body("it's been redacted for privacy") },
    { label: 'token then a dash then prose', hollow: true, post: body('REDACTED - see notes') },
    // The six the round-2 review measured. The first four each carry TWO
    // punctuation marks, which is exactly what a hand-written note reaches:
    // a colon introducing the reason, then a comma or semicolon inside it.
    // They are why counting marks was abandoned rather than retuned.
    { label: 'wrapped note, colon and comma', hollow: true, post: body('[REDACTED: form body, unused]') },
    { label: 'prose, apostrophe and comma', hollow: true, post: body("it's, redacted") },
    { label: 'note, colon and semicolon', hollow: true, post: body('redacted: value; omitted') },
    { label: 'note, colon and parentheses', hollow: true, post: body('body: (removed)') },
    // The other two cleared the FORM recogniser: `[redacted` really does
    // read as a field name until you ask whether its bracket ever closes.
    { label: 'bracket-wrapped pseudo-pair', hollow: true, post: body('[redacted=x]') },
    { label: 'angle-wrapped pseudo-pair', hollow: true, post: body('<redacted=x>') },
    // A bare `null` body. It is the reason the composite check needs no null
    // clause -- the leading-character gate excludes it -- and this fixture is
    // what makes that gate load-bearing rather than merely present, since
    // `typeof null === "object"` would otherwise clear it.
    { label: 'bare json null', hollow: true, post: body('null') },
    { label: 'bare json number', hollow: true, post: body('42') },
    // One lone real pair beside a placeholder is not a form body; 26 real
    // pairs beside one valueless flag IS one, and that case is generated in
    // property B1 rather than pinned here.
    { label: 'lone delimiter that nominates itself', hollow: true, post: body('--redacted--') },
    // --- the five mutants that SURVIVED the previous ablation matrix ---
    //
    // Each of these was added because a mutation of the shipped code changed
    // no verdict in the suite. A rule nothing pins is a rule that can be
    // deleted by accident, so the gap is the finding, not the mutation.
    //
    // F5 -- a name whose brackets do not balance is not the `user[name]=x`
    // shape, in either direction: one that opens and never closes, and one
    // that closes without opening.
    { label: 'form name with an unclosed bracket', hollow: true, post: body('user[name=x') },
    { label: 'form name with a stray closing bracket', hollow: true, post: body('redacted]=x') },
    // M4 -- delimiters but no closing delimiter at all. A multipart body that
    // stops mid-stream is not a multipart body.
    //
    // The mimeType MUST declare the boundary here, and that is the whole point
    // of the fixture. With no declared boundary the gate derives one FROM the
    // closing delimiter, so a body without one is rejected before the closing
    // check is ever consulted -- the first version of this fixture omitted the
    // mimeType and so exercised a branch it never entered, which is why
    // deleting the closing check changed nothing and that mutation SURVIVED.
    { label: 'multipart with no closing delimiter', hollow: true,
        post: body('--b9\r\nContent-Disposition: form-data; name="alpha"\r\n\r\none\r\n--b9\r\n',
            'multipart/form-data; boundary=b9') },
    // N3 -- two non-empty lines that are not JSON. Without this, NDJSON
    // degrades to "has more than one line", which every prose note satisfies.
    { label: 'two lines of prose', hollow: true, post: body('body removed\nsee notes') },
    // The NDJSON `.every()` -- LOAD-BEARING, and this is what pins it.
    //
    // Not to be confused with the inert `>= 2` line count documented in the
    // gate: that clause cannot change a verdict, whereas this one decides
    // these two entries today. Weaken `.every` to `.some` and both clear,
    // because one valid JSON line would vouch for every other line beside it.
    // A placeholder line sitting next to a real JSON line is a plausible hand
    // edit -- exactly the shape this issue exists to catch -- so the rule that
    // stops it gets a fixture rather than a comment.
    { label: 'placeholder line beside a json line', hollow: true, post: body('REDACTED\n{}') },
    { label: 'prose line beside a json object', hollow: true,
        post: body('body removed by operator\n{"a":1}') },
    // The per-line COMPOSITE requirement, likewise load-bearing and found
    // unpinned by mutation: relax it to "any valid JSON per line" and a body
    // of bare scalars becomes a document. A stream of quoted strings is not
    // NDJSON, and `"REDACTED"` on its own line is the single-line placeholder
    // this gate already rejects -- stacking two of them must not launder it.
    { label: 'two json string scalars, one per line', hollow: true,
        post: body(`${JSON.stringify('x')}\n${JSON.stringify('y')}`) },
    { label: 'two json number scalars, one per line', hollow: true, post: body('1\n2') },
    // The two below exist because an ablation SURVIVED without them: the form
    // recogniser could be loosened in two ways and nothing failed. Both are
    // about how much a body has to look like a form before it counts as one.
    //
    // A form name never carries a raw space -- it percent-encodes it -- so the
    // space is what stops a hand-written note with an equals sign in it from
    // passing itself off as a field.
    { label: 'a note containing an equals sign', hollow: true, post: body('body = redacted') },
    // EVERY `&`-part must be a pair, not merely one of them: a single real
    // field does not make the rest of a half-scrubbed body into a payload.
    { label: 'one real field beside a bare token', hollow: true, post: body('REDACTED&token=') },
    // The shapes one step sideways from ignoring EMPTY segments. An empty
    // segment carries nothing, so it must not move a verdict in EITHER
    // direction: it is not a pair that helps a lone field reach two, and it is
    // not a non-pair that sinks a real body. And a body made of nothing but
    // delimiters has no field in it at all -- dropping the empties must not
    // leave an empty list that "every part is a pair" vacuously clears.
    { label: 'one real field beside a bare token, trailing ampersand', hollow: true,
        post: body('REDACTED&token=&') },
    { label: 'a bare token and a trailing ampersand', hollow: true, post: body('REDACTED&') },
    { label: 'a lone ampersand', hollow: true, post: body('&') },
    { label: 'nothing but ampersands', hollow: true, post: body('&&&') },
    // --- base64 text (#166): the shapes one step sideways, all REPORTED ---
    //
    // Short sentinels made only of the base64 alphabet, at a length that is a
    // multiple of four, so every one of them is well-formed base64. The floor
    // is what reports them, and the longest is the scrubber's own 64-character
    // hex fake.
    { label: 'all-letter sentinel, 8 characters', hollow: true, post: body('REDACTED', TEXT_PLAIN) },
    { label: 'all-letter sentinel, 12 characters', hollow: true, post: body('REDACTEDBODY', TEXT_PLAIN) },
    { label: 'alphanumeric sentinel, 20 characters', hollow: true, post: body('redactedrequestbody0', TEXT_PLAIN) },
    { label: 'hex64-fake-shaped body, 64 characters', hollow: true,
        post: body('f00ded' + 'a1b2c3d4e5'.repeat(5) + '0123456a', TEXT_PLAIN) },
    { label: 'real base64 one quantum below the floor', hollow: true,
        post: body(b64(docOfBytes(93)), TEXT_PLAIN) },
    // A length-preserving MASK: one unit repeated. Well-formed base64 above
    // the floor, and it encodes one repeated value -- a fill, not a payload.
    { label: 'a mask of one repeated character', hollow: true, post: body('X'.repeat(256), TEXT_PLAIN) },
    { label: 'a mask of one repeated word', hollow: true, post: body('REDACTED'.repeat(32), TEXT_PLAIN) },
    { label: 'a mask whose last unit is cut short', hollow: true,
        post: body('REDACTEDBODY'.repeat(20).slice(0, 236), TEXT_PLAIN) },
    // A mask that keeps something of what it replaced -- the original's last
    // quantum, its padding, a short label in front -- is not a PURE repeat,
    // and an independent review cleared all of these past a pure-period check.
    // What makes each a mask is that one repeated unit reaches almost all of
    // the text from one end.
    { label: 'a mask with a differing last quantum', hollow: true,
        post: body('REDACTED'.repeat(20) + 'BODY', TEXT_PLAIN) },
    { label: 'a two-character mask with a differing last pair', hollow: true,
        post: body('AB'.repeat(63) + 'AC', TEXT_PLAIN) },
    { label: 'a mask that keeps the original last quantum', hollow: true,
        post: body('X'.repeat(252) + 'Qk9E', TEXT_PLAIN) },
    { label: 'a mask behind a short label', hollow: true,
        post: body('REDACTED' + 'X'.repeat(248), TEXT_PLAIN) },
    // Its padding kept, so it opens with `=` and is read backwards. Written
    // FORWARDS (`AAAA...A==`) the same mask is a form pair and the form
    // grammar clears it first -- pinned on the recogniser's own terms in 9.
    { label: 'a mask that keeps its padding, read backwards', hollow: true,
        post: body('==' + 'A'.repeat(130), TEXT_PLAIN) },
    // Not what an encoder writes, so not RFC 4648 base64 in either reading.
    //
    // All three OPEN with `=`, and that is the whole point of the spelling.
    // Base64 with an `=` anywhere after its first character is already a
    // FORM PAIR to the form grammar (`QQ==` is a field `QQ` with the value
    // `=`), so a forward non-canonical or interior-padded string is cleared
    // before the base64 recogniser is ever consulted -- the form grammar's
    // existing price, not this one's. A string that opens with `=` has an empty
    // field name, the form grammar rejects it, and these fixtures reach the
    // base64 recogniser's own checks through the backwards reading.
    { label: 'base64 read backwards, with a non-zero pad bit', hollow: true,
        post: body(reversed(nonCanonical(b64(syntheticDoc(2)))), TEXT_PLAIN) },
    { label: 'base64 read backwards, with padding in the interior', hollow: true,
        post: body(reversed(b64(syntheticDoc(2)) + b64(syntheticDoc(2, 9))), TEXT_PLAIN) },
    // Reading backwards moves the padding from one end to the other; it does
    // not make padding legal at both.
    { label: 'base64 with padding at both ends', hollow: true,
        post: body('=' + b64(syntheticDoc(1)).slice(0, -1), TEXT_PLAIN) },
    // KNOWN, ACCEPTED LIMITS -- false positives, pinned so a later widening is
    // a decision rather than an accident. Neither occurred once in the
    // measured bodies. Line-wrapped (MIME, RFC 2045) base64 and the URL-safe
    // alphabet (RFC 4648 section 5) are not recognised; the URL-safe alphabet
    // adds `-` and `_`, which are exactly the separators a hand-written
    // sentinel is spelled with.
    { label: 'base64 wrapped at 76 columns', hollow: true,
        post: body(b64(syntheticBytes(300, 13)).replace(/.{76}/g, '$&\r\n'), TEXT_PLAIN) },
    { label: 'url-safe base64', hollow: true,
        post: body(syntheticBytes(300, 7).toString('base64url'), TEXT_PLAIN) },
    // --- base64 that ENCODES something no text gate can read: REPORTED ---
    //
    // Review round 3. At c8c1b00 every one of these was cleared by gate 7 and
    // scanned by no engine -- the third member of one set, "base64 the gate
    // accepts but cannot read" -- and every one was reported on main. The set
    // is closed by restricting the language rather than by a fourth special
    // case: base64 is a body only when it decodes to strict UTF-8 that is a
    // body under the other five grammars. Binary is the measured case (3 of 15).
    { label: 'base64 of binary bytes', hollow: true,
        post: body(b64(syntheticBytes(300, 7)), 'application/octet-stream') },
    { label: 'base64 of a length-prefixed frame (gRPC-web-text style)', hollow: true,
        post: body(unpaddedB64(Buffer.concat([Buffer.from([0]), u32be(Buffer.byteLength(readable)),
            Buffer.from(readable)]), 0), 'application/grpc-web-text') },
    { label: 'base64 of a json document plus one control character', hollow: true,
        post: body(b64(padTo(readable + '\u0001', 0)), TEXT_PLAIN) },
    { label: 'base64 read backwards of a json document plus one control character', hollow: true,
        post: body(reversed(b64(padTo(readable + '\u0001', 1))), TEXT_PLAIN) },
    { label: 'base64 of a json document behind a 4-byte length', hollow: true,
        post: body(unpaddedB64(Buffer.concat([u32be(Buffer.byteLength(readable)), Buffer.from(readable)])),
            TEXT_PLAIN) },
    { label: 'base64 of utf-16 json', hollow: true,
        post: body(unpaddedB64(Buffer.from(readable, 'utf16le'), 0), TEXT_PLAIN) },
    // The one that makes the control-character rule load-bearing: UTF-16 of a
    // FORM body is valid UTF-8 -- letters with a NUL after each -- and still
    // parses as form pairs, while no engine can read `p\0a\0s\0s\0...`.
    { label: 'base64 of a utf-16 form body', hollow: true,
        post: body(unpaddedB64(Buffer.from(`alpha=one&beta=two&gamma=${'x'.repeat(60)}`, 'utf16le'), 0),
            TEXT_PLAIN) },
    // The accent sits INSIDE a JSON string, so a lenient decoder (one that
    // substitutes U+FFFD) would hand back valid JSON -- the strict one is what
    // reports this.
    { label: 'base64 of latin-1 json with one accented character', hollow: true,
        post: body(unpaddedB64(Buffer.from(JSON.stringify({ k: `caf\u00e9 ${'x'.repeat(120)}` }), 'latin1')),
            TEXT_PLAIN) },
    { label: 'base64 of gzip', hollow: true,
        post: body(unpaddedB64(zlib.gzipSync(readable + readable), 0), TEXT_PLAIN) },
    // NESTED: the decoded text is base64 again, so what the gates would read is
    // an encoding, not a body. UNPADDED, an inner layer is in none of the five
    // grammars. PADDED, it is a form body of NAMES ONLY -- `QQ==` is a field
    // `QQ` valued `=`, `QQ=` one valued nothing -- which is why a decoded form
    // body must carry at least one real value (review round 4).
    { label: 'base64 of base64', hollow: true, post: body(b64(padTo(b64(readable), 0)), TEXT_PLAIN) },
    { label: 'base64 of one-pad base64', hollow: true,
        post: body(b64(padTo(b64(padTo(readable, 2)), 0)), TEXT_PLAIN) },
    { label: 'base64 of two-pad base64', hollow: true,
        post: body(b64(padTo(b64(padTo(readable, 1)), 0)), TEXT_PLAIN) },
    { label: 'base64 of padded url-safe base64', hollow: true,
        post: body(b64(padTo(`${Buffer.from(padTo(readable, 1)).toString('base64url')}==`, 0)), TEXT_PLAIN) },
    { label: 'base64 of padded base64 of binary', hollow: true,
        post: body(b64(padTo(b64(syntheticBytes(202, 3)), 0)), TEXT_PLAIN) },
    { label: 'backwards padded base64 of padded base64', hollow: true,
        post: body(reversed(b64(padTo(b64(padTo(readable, 1)), 1))), TEXT_PLAIN) },
    { label: 'base64 of padded base64 of padded base64', hollow: true,
        post: body(b64(padTo(b64(padTo(b64(padTo(readable, 1)), 1)), 0)), TEXT_PLAIN) },
    { label: 'base64 of prefixed one-pad base64', hollow: true,
        post: body(b64(padTo(`v1:${b64(padTo(readable, 2))}`, 0)), TEXT_PLAIN) },
    { label: 'base64 of backwards base64', hollow: true,
        post: body(b64(padTo(reversed(b64(padTo(readable, 1))), 0)), TEXT_PLAIN) },
    { label: 'base64 of line-wrapped base64', hollow: true,
        post: body(b64(padTo(b64(readable).replace(/.{76}/g, '$&\n'), 0)), TEXT_PLAIN) },
    { label: 'base64 of url-safe base64', hollow: true,
        post: body(b64(padTo(syntheticBytes(120, 5).toString('base64url'), 0)), TEXT_PLAIN) },
    // Text, but in no grammar: what a plain body of the same text gets.
    { label: 'base64 of prose', hollow: true,
        post: body(b64(padTo('the request body was removed by the operator before this reference was '
            + 'committed, see the capture notes for what it held', 0)), TEXT_PLAIN) },
    { label: 'base64 of a json string literal', hollow: true,
        post: body(b64(padTo(JSON.stringify(readable), 0)), TEXT_PLAIN) },
    { label: 'base64 of prefixed json', hollow: true, post: body(b64(padTo(`v1:${readable}`, 0)), TEXT_PLAIN) },
    // THE MASK GUARD, now that the decode does most of the work: a fill of
    // `XXXX` or `REDACTED` decodes to binary and is reported for that, so the
    // guard is pinned by masks whose unit DECODES to a form fragment. `YT1i`
    // is `a=b`; repeated, it is one form field whose value is `ba=ba=b...`.
    { label: 'a mask whose unit decodes to a form fragment', hollow: true,
        post: body(b64('a=b'.repeat(43)), TEXT_PLAIN) },
    { label: 'that mask keeping a differing last quantum', hollow: true,
        post: body(b64('a=b'.repeat(42) + '&k='), TEXT_PLAIN) },
    { label: 'that mask behind a short label', hollow: true,
        post: body(b64('k=1&q=' + 'a=b'.repeat(40)), TEXT_PLAIN) },
    { label: 'that mask keeping its padding, read backwards', hollow: true,
        post: body(reversed(b64('a=b'.repeat(42) + 'z')), TEXT_PLAIN) },
];

// --- 1. The classification, over adjacent shapes, in ONE file. ---
{
    const dir = project('shapes');
    writeHar(dir, 'reference.har', SHAPES.map((s) => entry(s.post)));
    const r = verify(dir);

    const expected = SHAPES.map((s, i) => (s.hollow ? i : -1)).filter((i) => i >= 0);
    const actual = hollowIndexes(r.out);

    const missed = expected.filter((i) => !actual.includes(i));
    const spurious = actual.filter((i) => !expected.includes(i));
    assert.deepStrictEqual(missed, [],
        `1.a: gate 7 cleared a body with no payload structure: ` +
        `${missed.map((i) => `entry ${i} (${SHAPES[i].label})`).join(', ')}`);
    assert.deepStrictEqual(spurious, [],
        `1.b: gate 7 reported a body that DOES carry payload structure: ` +
        `${spurious.map((i) => `entry ${i} (${SHAPES[i] ? SHAPES[i].label : '?'})`).join(', ')}`);
    assert.strictEqual(r.code, 3,
        `1.c: a reference carrying ${expected.length} placeholder bodies exited ${r.code}, not 3`);
}

// --- 2. A clean reference still passes. ---
// The direction that catches a gate which fires on everything -- and the one a
// pattern that cannot compile fails, since the script would exit non-zero
// before reading a file.
{
    const dir = project('clean');
    writeHar(dir, 'reference.har',
        SHAPES.filter((s) => !s.hollow).map((s) => entry(s.post)));
    const r = verify(dir);
    assert.strictEqual(r.code, 0,
        `2.a: a reference of structured and absent bodies did not pass (exit ${r.code}): ${r.out}`);
    assert.deepStrictEqual(hollowIndexes(r.out), [],
        `2.b: gate 7 reported a finding against a clean reference: ${r.out}`);
}

// --- 3. A planted violation names the REAL file and the REAL entry index. ---
// The issue asks for this explicitly: plant one and watch it name the file and
// the entry before trusting the gate green. Two files, so a gate that reported
// the first file it opened -- or reported a relative path from the wrong root
// -- fails here rather than passing on a one-file fixture.
{
    const dir = project('planted');
    writeHar(dir, 'aaa-innocent.har', [entry(body('alpha=one')), entry(body('{"beta":"two"}'))]);
    writeHar(dir, 'zzz-guilty.har', [
        entry(body('alpha=one')),
        entry(null),
        entry(body('REDACTED_FORM_URLENCODED_BODY')),
        entry(body('{"gamma":"three"}')),
    ]);
    const r = verify(dir);

    assert.strictEqual(r.code, 3, `3.a: the planted placeholder did not fail the run (exit ${r.code})`);
    assert.ok(/zzz-guilty\.har: entry 2: request body is present but carries NO payload structure/.test(r.out),
        `3.b: the finding did not name the guilty file AND entry 2 together: ${r.out}`);
    assert.ok(!/aaa-innocent\.har: entry \d+: request body is present but carries NO/.test(r.out),
        `3.c: the gate reported the innocent file as well: ${r.out}`);
    assert.strictEqual(hollowIndexes(r.out).length, 1,
        `3.d: one planted placeholder produced ${hollowIndexes(r.out).length} findings: ${r.out}`);
}

// --- 4. The message says REPLACED, and does not send the reader after a
// truncation marker that is not there. ---
{
    const dir = project('message');
    writeHar(dir, 'reference.har', [entry(body('REDACTED_FORM_URLENCODED_BODY'))]);
    const out = verify(dir).out;
    assert.ok(/REPLACEMENT/.test(out),
        `4.a: the finding never says the body was replaced: ${out}`);
    assert.ok(/not a truncation|no truncation marker/i.test(out),
        `4.b: the finding does not tell the reader there is no truncation marker to find: ${out}`);
    assert.ok(/re-extract/i.test(out),
        `4.c: the finding names no repair: ${out}`);
}

// --- 5. The finding quotes NOTHING of the body. ---
// The standing rule for this whole pipeline: a report that echoes what it found
// relocates the leak into the log that reports it. The tension is specific here
// -- the message must name a file and an entry index without naming the body --
// so the fixture uses a placeholder AND a distinctive token that would only
// appear in output if the body were echoed.
{
    const dir = project('no-echo');
    const secretish = 'ZZQUOTEDBODYTOKENZZ';
    writeHar(dir, 'reference.har', [entry(body(secretish))]);
    const out = verify(dir).out;
    assert.ok(/carries NO payload structure/.test(out), '5.a: the fixture did not trip gate 7 at all');
    assert.ok(!out.includes(secretish),
        '5.b: the finding echoed the body content it matched');
}

// --- 6. A truncated request body stays gate 1's, and is not double-reported. ---
// Gate 1 already owns the shortened body. If gate 7 also fired on it the
// operator would get two contradictory repairs for one entry, and the second
// one would be wrong.
{
    const dir = project('truncated');
    writeHar(dir, 'reference.har', [
        entry({ mimeType: 'application/json', text: '[request body truncated]', truncated: true }),
    ]);
    const r = verify(dir);
    assert.strictEqual(r.code, 3, '6.a: a truncated request body stopped failing the run');
    assert.ok(/entry 0: request body is marked truncated/.test(r.out),
        `6.b: gate 1 no longer reports the truncated request body: ${r.out}`);
    assert.deepStrictEqual(hollowIndexes(r.out), [],
        `6.c: gate 7 double-reported an entry gate 1 already reported as truncated: ${r.out}`);
}

// --- 6b. An INLINE truncation marker in a REQUEST body is gate 1's too. ---
//
// This body has no structural `truncated` flag -- the consumer-side exporter
// writes the marker into the payload instead -- and it also has no payload
// structure, so gate 7 would happily claim it. It must not: gate 7's message
// says "there is no truncation marker to go looking for", and here the marker
// is sitting in the body. That is not a mislabel, it is an affirmatively false
// statement that sends an operator away with confidence in the wrong direction.
// Gate 1 already owns this spelling on the RESPONSE side; the request side is
// the same defect and takes the same finding.
{
    const dir = project('inline-request-marker');
    writeHar(dir, 'reference.har', [
        entry({ mimeType: 'application/json', text: '[request body truncated]' }),
    ]);
    const r = verify(dir);
    assert.strictEqual(r.code, 3, '6b.a: an inline-truncated request body did not fail the run');
    assert.ok(/entry 0: request body carries an INLINE truncation marker/.test(r.out),
        `6b.b: gate 1 does not claim the inline marker on the request side: ${r.out}`);
    assert.deepStrictEqual(hollowIndexes(r.out), [],
        `6b.c: gate 7 claimed an inline-truncated body and told the reader there is no marker: ${r.out}`);
    assert.ok(!/no truncation marker to go looking for/.test(r.out),
        `6b.d: the run still tells the reader there is no marker while one is in the body: ${r.out}`);
}

// --- 7. The property, over a generator, in both directions. ---
//
// A case list covers what its author imagined; a generator covers shapes
// nobody sat down and listed. But A GENERATOR IS A PREDICATE TOO, and this one
// has twice been wrong in the same direction as the code it was meant to
// falsify. First it paired a clean token with a wrapper and never put
// punctuation inside the wrapped text, so it could not express
// `[REDACTED: form body]`. Then it injected AT MOST ONE mark, so it could not
// express `[REDACTED: form body, unused]` -- and a two-mark rule shipped. A
// shape a generator cannot express is a shape it cannot falsify.
//
// It now injects UP TO THREE marks, which is not a third guess at the right
// number: the predicate no longer counts punctuation at all, so no quantity of
// marks should change a verdict. That is the property.
//
//   A.  A bare token under any wrapper a redaction sentinel is conventionally
//       written with, carrying ANY number of punctuation marks, is reported.
//   A2. One real field beside a bare token is reported, however many EMPTY
//       segments are spliced into it and wherever they go.
//   B1. A well-formed form-urlencoded body is never reported -- including a
//       single pair, a pair with an empty value, the measured real case of
//       one valueless flag segment among several real pairs, and one to three
//       real pairs with empty segments (leading, trailing or doubled `&`)
//       spliced in.
//   B2. A JSON composite is never reported, down to `{}` and `[]`.
//   B3. A multipart body is never reported -- with and without a declared
//       boundary, with and without a preamble, with and without a leading
//       CRLF. This is the false-positive guard most likely to break.
//   B4. An NDJSON body is never reported.
//
// B1-B4 are claims about real wire formats rather than restatements of the
// predicate: each names a grammar the sampled captures actually contained,
// and together they are 100% of 755 real request bodies.
//
// `=` is deliberately NOT among the marks injected in A. A token carrying an
// `=` may legitimately BE a form pair, so generating one under property A
// would assert a falsehood.
//
// Deterministic PRNG so a failure is reproducible rather than a rumour.
{
    let seed = 358;
    const rnd = () => ((seed = (seed * 1103515245 + 12345) & 0x7fffffff) / 0x7fffffff);
    const pick = (xs) => xs[Math.floor(rnd() * xs.length) % xs.length];

    const WORD_CHARS = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-.';
    const TOKEN_CHARS = WORD_CHARS + ' *';
    const draw = (alphabet, max) => {
        const n = 1 + Math.floor(rnd() * max);
        let s = '';
        for (let i = 0; i < n; i++) s += pick(alphabet.split(''));
        return s;
    };
    // A leading or trailing space would be trimmed away; keep the token the
    // thing under test rather than the trimmer.
    const token = () => draw(TOKEN_CHARS, 30).trim() || 'REDACTED';
    const word = () => draw(WORD_CHARS, 12);

    const WRAPPERS = [['', ''], ['[', ']'], ['<', '>'], ['{', '}'], ['(', ')'], ['"', '"'],
        ["'", "'"], ['*', '*'], ['**', '**'], ['--', '--']];
    const MARKS = [':', ';', ',', "'", '"', '<', '>', '(', ')', '{', '}', '[', ']', '&', '/', '|', '!', '?'];

    const hollowCases = [];
    for (let i = 0; i < 90; i++) {
        const [open, close] = pick(WRAPPERS);
        let inner = token();
        const marks = Math.floor(rnd() * 4);
        for (let m = 0; m < marks; m++) inner += pick(MARKS) + token();
        hollowCases.push(open + inner + close);
    }

    const dirA = project('property-hollow');
    writeHar(dirA, 'reference.har', hollowCases.map((t) => entry(body(t))));
    const gotA = hollowIndexes(verify(dirA).out);
    const missedA = hollowCases.map((_, i) => i).filter((i) => !gotA.includes(i));
    assert.deepStrictEqual(missedA, [],
        `7.a: a wrapped bare token went unreported at ${missedA.length} of ${hollowCases.length} `
        + 'generated shapes -- the gate is keyed to a spelling, or punctuation still buys a pass');

    // B1 -- form-urlencoded, the grammar `a=1` and `token=` both belong to.
    const formPosts = [];
    for (let i = 0; i < 40; i++) {
        const pairs = 1 + Math.floor(rnd() * 3);
        const parts = [];
        // Every third pair carries an empty value: `token=` is a real minimal
        // body and the gate must not call it a placeholder.
        for (let p = 0; p < pairs; p++) parts.push(word() + '=' + (p % 3 === 2 ? '' : word()));
        formPosts.push(body(parts.join('&')));
    }
    // The measured real case: one valueless flag segment among real pairs. 7 of
    // 755 sampled bodies look like this, so requiring EVERY part to be a pair
    // would report them.
    for (let i = 0; i < 10; i++) {
        const parts = [word() + '=' + word(), word(), word() + '=' + word(), word() + '=' + word()];
        formPosts.push(body(parts.join('&')));
    }
    // EMPTY segments -- leading, trailing, doubled -- spliced into well-formed
    // bodies at random positions, starting from ONE pair because that is
    // Google's whole RPC wire format (`f.req=...&`). An empty segment is
    // serializer output: no number of them, anywhere, makes a body a
    // placeholder.
    const withEmptySegments = (parts) => {
        const out = parts.slice();
        const empties = 1 + Math.floor(rnd() * 3);
        for (let e = 0; e < empties; e++) out.splice(Math.floor(rnd() * (out.length + 1)), 0, '');
        return out.join('&');
    };
    for (let i = 0; i < 30; i++) {
        const pairs = Array.from({ length: 1 + Math.floor(rnd() * 3) }, () => word() + '=' + word());
        formPosts.push(body(withEmptySegments(pairs)));
    }

    // A2 -- the other direction for the same injection. One real field beside
    // a bare token is a half-scrubbed body, not a payload, and empty segments
    // spliced in anywhere must not launder it: they count as neither a pair
    // nor a non-pair.
    const halfScrubbed = [];
    for (let i = 0; i < 30; i++) {
        const parts = [word() + '=' + (rnd() < 0.5 ? '' : word()), token()];
        if (rnd() < 0.5) parts.reverse();
        halfScrubbed.push(withEmptySegments(parts));
    }
    const dirA2 = project('property-half-scrubbed');
    writeHar(dirA2, 'reference.har', halfScrubbed.map((t) => entry(body(t))));
    const gotA2 = hollowIndexes(verify(dirA2).out);
    const missedA2 = halfScrubbed.map((_, i) => i).filter((i) => !gotA2.includes(i));
    assert.deepStrictEqual(missedA2, [],
        `7.a2: ${missedA2.length} of ${halfScrubbed.length} bodies of one real field beside a bare `
        + 'token cleared once empty segments were spliced in -- an empty segment is counting as a pair');

    // B2 -- JSON composites, including the two empty ones.
    const jsonPosts = [body('{}'), body('[]')];
    for (let i = 0; i < 38; i++) {
        const value = rnd() < 0.5
            ? Object.fromEntries(Array.from({ length: 1 + Math.floor(rnd() * 3) },
                () => [word(), word()]))
            : Array.from({ length: 1 + Math.floor(rnd() * 4) }, () => word());
        jsonPosts.push(body(JSON.stringify(value)));
    }

    // B3 -- multipart, across the four axes that break a first-line check.
    const multipartPosts = [];
    for (let i = 0; i < 32; i++) {
        const boundary = word() + word();
        const text = multipartBody({
            boundary,
            preamble: rnd() < 0.5 ? '' : `${token()}\r\n`,
            leadingCrlf: rnd() < 0.5,
        });
        multipartPosts.push(rnd() < 0.5
            ? body(text, `multipart/form-data; boundary=${boundary}`)
            : body(text));
    }

    // B4 -- NDJSON. 13 of the 14 sampled declared `text/plain`, so the
    // recogniser must not consult the mimeType; half of these declare it and
    // half do not.
    const ndjsonPosts = [];
    for (let i = 0; i < 20; i++) {
        const lines = 2 + Math.floor(rnd() * 4);
        const text = Array.from({ length: lines },
            () => JSON.stringify({ [word()]: word() })).join('\n');
        ndjsonPosts.push(rnd() < 0.5 ? body(text, 'text/plain') : body(text));
    }

    // B5 -- XML documents: with and without a declaration, with and without a
    // namespace prefix, with and without attributes. Never gated on the
    // mimeType, for the reason NDJSON already established.
    const xmlPosts = [];
    for (let i = 0; i < 24; i++) {
        const prefix = rnd() < 0.5 ? '' : `${draw('abcdefghijklmnopqrstuvwxyz', 5)}:`;
        const tag = prefix + draw('abcdefghijklmnopqrstuvwxyz', 8);
        const attr = rnd() < 0.5 ? ` id="${word()}"` : '';
        const decl = rnd() < 0.5 ? '<?xml version="1.0"?>' : '';
        const text = `${decl}<${tag}${attr}><item>${word()}</item></${tag}>`;
        xmlPosts.push(rnd() < 0.5 ? body(text, 'application/xml') : body(text));
    }

    for (const [label, posts, why] of [
        ['7.b', formPosts, 'well-formed form-urlencoded bodies -- it swallows real minimal payloads'],
        ['7.c', jsonPosts, 'JSON composites -- it swallows the commonest request body there is'],
        ['7.d', multipartPosts, 'multipart bodies -- 10.9% of real traffic, and the delimiter is not always on line one'],
        ['7.e', ndjsonPosts, 'NDJSON bodies -- and most of them do not declare a JSON mimeType'],
        ['7.f', xmlPosts, 'XML documents -- a consumer wrapping a SOAP API would meet a gate firing on all of its traffic'],
    ]) {
        const dir = project(`property-${label.replace('.', '-')}`);
        writeHar(dir, 'reference.har', posts.map((post) => entry(post)));
        const got = hollowIndexes(verify(dir).out);
        assert.deepStrictEqual(got, [],
            `${label}: the gate reported ${got.length} of ${posts.length} ${why}`);
    }
}

// --- 8. Base64 text (#166): the property, in both directions. ---
//
//   C1. The base64 of ANY JSON document of at least 96 bytes, read forwards
//       or backwards, with or without a mimeType, is never reported.
//   C2. ANY string over the base64 alphabet shorter than 128 characters is
//       reported -- including every one that is well-formed base64, which is
//       every alphanumeric string whose length is a multiple of four. This is
//       the short all-letter sentinel, generated rather than listed.
//   C3. A unit repeated to any length past the floor -- a length-preserving
//       mask -- is reported, however long the unit, whether or not its last
//       copy is cut short.
//   C4. The same mask is reported when it keeps something of what it
//       replaced: a differing tail of up to one quantum, a differing head of
//       up to 12 characters (a label), or the original's padding (written
//       first, so it is read backwards).
//   C5. The base64 of anything NO TEXT GATE CAN READ is reported (review
//       round 3): random bytes, and a JSON document with one control
//       character in it, forwards or backwards.
//   C6. A mask whose unit decodes to a FORM FRAGMENT (`x=y`, repeated) is
//       reported, pure or keeping a tail, a label or its padding. C3 and C4
//       masks decode to binary and are reported by the decode alone; C6 is
//       what pins the mask guard itself.
//
// C1 is a claim about a wire format, not a restatement of the predicate: it
// is the shape of 15 of 15 measured raw bodies the grammar rule used to
// reject. Deterministic PRNG, as in 7.
{
    let seed = 166;
    const rnd = () => ((seed = (Math.imul(seed, 1103515245) + 12345) & 0x7fffffff) / 0x7fffffff);
    const int = (lo, hi) => lo + Math.floor(rnd() * (hi - lo + 1));
    const STD = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/';
    const ALNUM = STD.slice(0, 62);
    const drawFrom = (alphabet, n) => Array.from({ length: n }, () => alphabet[int(0, alphabet.length - 1)]).join('');
    const word = () => drawFrom(ALNUM, int(1, 10));
    const MIMES = [TEXT_PLAIN, 'text/plain', 'application/octet-stream', undefined];
    const post = (text) => {
        const mimeType = MIMES[int(0, MIMES.length - 1)];
        return mimeType ? body(text, mimeType) : { text };
    };

    // A random JSON document of at least `minBytes`: nested objects, arrays,
    // numbers, strings with non-ASCII and escapes -- the base64 of it must
    // never depend on what is inside.
    const value = (depth) => {
        const r = rnd();
        if (depth > 2 || r < 0.3) return rnd() < 0.5 ? int(-1e6, 1e6) : `${word()} é中 "${word()}"`;
        if (r < 0.6) return Array.from({ length: int(0, 4) }, () => value(depth + 1));
        return Object.fromEntries(Array.from({ length: int(0, 4) }, () => [word(), value(depth + 1)]));
    };
    const randomDoc = (minBytes) => {
        const doc = { [word()]: value(0) };
        while (Buffer.byteLength(JSON.stringify(doc)) < minBytes) doc[word()] = value(0);
        return JSON.stringify(doc);
    };

    const encoded = [];
    for (let i = 0; i < 60; i++) {
        const raw = Buffer.from(randomDoc(96 + int(0, 900)), 'utf8');
        const text = b64(raw);
        encoded.push(post(rnd() < 0.5 ? text : reversed(text)));
    }
    const dirC1 = project('property-base64-bodies');
    writeHar(dirC1, 'reference.har', encoded.map((p) => entry(p)));
    const gotC1 = hollowIndexes(verify(dirC1).out);
    assert.deepStrictEqual(gotC1, [],
        `8.a: the gate reported ${gotC1.length} of ${encoded.length} base64-encoded JSON documents ` +
        '-- an SDK that base64-encodes its body is ordinary traffic');

    // Forward base64 that ENDS in `=` is left out, and only that: the form
    // grammar already clears it as a field whose value is `=` (see the
    // fixtures in 1), so it says nothing about this floor. Every other shape
    // is here -- unpadded real base64, a backwards reading that opens with its
    // padding, and plain alphanumeric and whole-alphabet sentinels.
    const short = [];
    // Real base64 of JSON under the floor -- the only shape here the decode
    // rule would clear on its own, so it is what pins the floor.
    for (let i = 0; i < 40; i++) short.push(b64(docOfBytes(3 * int(4, 31))));                    // real base64, short
    for (let i = 0; i < 20; i++) short.push(reversed(b64(padTo(docOfBytes(3 * int(4, 30)), 1))));  // ... backwards
    for (let i = 0; i < 40; i++) short.push(drawFrom(ALNUM, 4 * int(1, 31)));                    // all-letter sentinel
    for (let i = 0; i < 20; i++) short.push(drawFrom(STD, 4 * int(1, 31)));                      // whole alphabet
    for (let i = 0; i < 20; i++) short.push(reversed(b64(syntheticBytes(int(1, 93), 900 + i)))); // backwards
    assert.ok(short.every((s) => s.length < 128), 'C2 generator produced a string at or past the floor');
    const dirC2 = project('property-base64-short');
    writeHar(dirC2, 'reference.har', short.map((t) => entry(post(t))));
    const gotC2 = hollowIndexes(verify(dirC2).out);
    const missedC2 = short.map((_, i) => i).filter((i) => !gotC2.includes(i));
    assert.deepStrictEqual(missedC2, [],
        `8.b: ${missedC2.length} of ${short.length} base64-alphabet strings under 128 characters were ` +
        'cleared -- a short all-letter sentinel is well-formed base64, and only length tells them apart');

    const masks = [];
    for (let i = 0; i < 40; i++) {
        const unit = drawFrom(rnd() < 0.5 ? ALNUM : STD, int(1, 24));
        const length = 4 * int(32, 256);
        masks.push(unit.repeat(Math.ceil(length / unit.length)).slice(0, length));
    }
    const dirC3 = project('property-base64-masks');
    writeHar(dirC3, 'reference.har', masks.map((t) => entry(post(t))));
    const gotC3 = hollowIndexes(verify(dirC3).out);
    const missedC3 = masks.map((_, i) => i).filter((i) => !gotC3.includes(i));
    assert.deepStrictEqual(missedC3, [],
        `8.c: ${missedC3.length} of ${masks.length} repeated-unit masks past the floor were cleared -- ` +
        'a fill that preserves a body\'s length is not an encoding of one');

    // C4. `fill(unit, n)` is the unit repeated to exactly n characters.
    // `paddedQuantum` is a CANONICAL last quantum -- `xy==` with y's low four
    // bits zero, or `xyz=` with z's low two bits zero -- so the backwards
    // reading reaches the mask check rather than failing on its pad bits.
    const fill = (unit, n) => unit.repeat(Math.ceil(n / unit.length)).slice(0, n);
    const paddedQuantum = () => (rnd() < 0.5
        ? drawFrom(STD, 1) + 'AQgw'[int(0, 3)] + '=='
        : drawFrom(STD, 2) + STD[4 * int(0, 15)] + '=');
    const kept = [];
    for (let i = 0; i < 60; i++) {
        const unit = drawFrom(rnd() < 0.5 ? ALNUM : STD, int(1, 24));
        const length = 4 * int(32, 256);
        const shape = i % 3;
        if (shape === 0) {
            const t = int(1, 4);
            kept.push(fill(unit, length - t) + drawFrom(STD, t));
        } else if (shape === 1) {
            const h = int(1, 12);
            kept.push(drawFrom(STD, h) + fill(unit, length - h));
        } else {
            kept.push(reversed(fill(unit, length - 4) + paddedQuantum()));
        }
    }
    assert.ok(kept.every((s) => s.length >= 128 && s.length % 4 === 0), 'C4 generator produced an off-grammar length');
    const dirC4 = project('property-base64-kept-masks');
    writeHar(dirC4, 'reference.har', kept.map((t) => entry(post(t))));
    const gotC4 = hollowIndexes(verify(dirC4).out);
    const missedC4 = kept.map((_, i) => i).filter((i) => !gotC4.includes(i));
    assert.deepStrictEqual(missedC4, [],
        `8.d: ${missedC4.length} of ${kept.length} masks that kept a tail, a label or their padding were ` +
        `cleared (shapes ${[...new Set(missedC4.map((i) => ['tail', 'head', 'padding'][i % 3]))].join(', ')}) ` +
        '-- a mask need not be a PURE repeat to be one');

    // The same padding-kept masks written FORWARDS. The form grammar clears
    // these in the chain (a field named by the mask, valued `=` or `==`), so
    // they are asserted on the recogniser's own terms, as in 9.
    const { isBase64Body } = require(path.join(__dirname, 'har-body-grammar.js'));
    assert.strictEqual(typeof isBase64Body, 'function', '8.e: har-body-grammar.js exports no base64 recogniser');
    const forwards = Array.from({ length: 40 }, () =>
        fill(drawFrom(STD, int(1, 24)), 4 * int(32, 256) - 4) + paddedQuantum());
    const clearedFwd = forwards.filter((s) => isBase64Body(s));
    assert.strictEqual(clearedFwd.length, 0,
        `8.e: isBase64Body cleared ${clearedFwd.length} of ${forwards.length} masks that kept their padding`);

    // C5. Unreadable payloads, each unpadded or backwards so the form grammar
    // cannot clear it first.
    const CONTROLS = Array.from({ length: 32 }, (_, c) => String.fromCharCode(c))
        .filter((c) => !'\t\n\r\v\f'.includes(c));
    const unreadable = [];
    for (let i = 0; i < 30; i++) {
        const bytes = syntheticBytes(3 * int(32, 300), 700 + i);
        unreadable.push(rnd() < 0.5 ? bytes.toString('base64') : reversed(b64(Buffer.concat([bytes, Buffer.from([1])]))));
    }
    for (let i = 0; i < 30; i++) {
        const doc = randomDoc(96 + int(0, 600));
        const at = int(1, doc.length - 1);
        const withControl = doc.slice(0, at) + CONTROLS[int(0, CONTROLS.length - 1)] + doc.slice(at);
        unreadable.push(rnd() < 0.5 ? b64(padTo(withControl, 0)) : reversed(b64(padTo(withControl, 1))));
    }
    const dirC5 = project('property-base64-unreadable');
    writeHar(dirC5, 'reference.har', unreadable.map((t) => entry(post(t))));
    const gotC5 = hollowIndexes(verify(dirC5).out);
    const missedC5 = unreadable.map((_, i) => i).filter((i) => !gotC5.includes(i));
    assert.deepStrictEqual(missedC5, [],
        `8.f: ${missedC5.length} of ${unreadable.length} base64 bodies that decode to binary or to text with a ` +
        'control character were cleared -- the secret gates cannot read what is inside them');

    // C6. `x=y` repeated is one form field; its base64 is a 4-character unit
    // repeated. `&k=` (a field), `k=1&q=` (a two-field label) and a lone
    // trailing byte (padding, read backwards) are the things a mask keeps.
    const LOWER = 'abcdefghijklmnopqrstuvwxyz';
    const formMasks = [];
    for (let i = 0; i < 40; i++) {
        const unit = `${LOWER[int(0, 25)]}=${LOWER[int(0, 25)]}`;
        const copies = int(43, 300);
        const shape = i % 4;
        if (shape === 0) formMasks.push(b64(unit.repeat(copies)));
        else if (shape === 1) formMasks.push(b64(unit.repeat(copies) + '&k='));
        else if (shape === 2) formMasks.push(b64('k=1&q=' + unit.repeat(copies)));
        else formMasks.push(reversed(b64(unit.repeat(copies) + 'z')));
    }
    const dirC6 = project('property-base64-form-masks');
    writeHar(dirC6, 'reference.har', formMasks.map((t) => entry(post(t))));
    const gotC6 = hollowIndexes(verify(dirC6).out);
    const missedC6 = formMasks.map((_, i) => i).filter((i) => !gotC6.includes(i));
    assert.deepStrictEqual(missedC6, [],
        `8.g: ${missedC6.length} of ${formMasks.length} masks whose unit decodes to a form fragment were cleared`);

    // C7 (review round 4). Base64 of PADDED base64 -- one or two pads, the
    // inner layer standard or URL-safe, the outer forwards or backwards,
    // sometimes behind a short prefix -- is reported: to the form grammar the
    // inner layer is a body of names only.
    const nested = [];
    for (let i = 0; i < 40; i++) {
        const doc = randomDoc(96 + int(0, 400));
        const rem = rnd() < 0.5 ? 1 : 2;                       // 1 -> `==`, 2 -> `=`
        let inner = rnd() < 0.7 ? b64(padTo(doc, rem))
            : `${Buffer.from(padTo(doc, rem)).toString('base64url')}${rem === 1 ? '==' : '='}`;
        if (rnd() < 0.25) inner = `v${int(1, 9)}:${inner}`;
        nested.push(rnd() < 0.5 ? b64(padTo(inner, 0)) : reversed(b64(padTo(inner, 1))));
    }
    const dirC7 = project('property-base64-padded-nesting');
    writeHar(dirC7, 'reference.har', nested.map((t) => entry(post(t))));
    const gotC7 = hollowIndexes(verify(dirC7).out);
    const missedC7 = nested.map((_, i) => i).filter((i) => !gotC7.includes(i));
    assert.deepStrictEqual(missedC7, [],
        `8.h: ${missedC7.length} of ${nested.length} base64 bodies whose decoding is PADDED base64 were cleared`);
}

// --- 9. The base64 recogniser on its OWN terms (#166). ---
//
// The one departure from driving the CLI, and why: in the chain, the form
// grammar clears any base64 with an `=` after its first character (`QQ==` is a
// field named `QQ`), so forward-padded base64 never reaches this recogniser and
// nothing above can pin how it reads one. The function is exported, and a
// reordering of the chain would hand it exactly those inputs -- so its own
// definition is asserted here, the same way the NDJSON line count is judged on
// its own terms rather than on its position.
{
    const grammar = require(path.join(__dirname, 'har-body-grammar.js'));
    assert.strictEqual(typeof grammar.isBase64Body, 'function',
        '9.0: har-body-grammar.js exports no base64 recogniser');
    const { isBase64Body } = grammar;
    const doc1 = b64(syntheticDoc(1));   // ends `==`
    const doc2 = b64(syntheticDoc(2));   // ends `=`
    for (const [label, text, want] of [
        ['forwards, two pads', doc1, true],
        ['forwards, one pad', doc2, true],
        ['forwards, no pad', b64(syntheticDoc(0)), true],
        ['backwards, two pads', reversed(doc1), true],
        ['backwards, one pad', reversed(doc2), true],
        // An encoder never writes these; Node's lenient DECODER takes all four.
        ['forwards, a non-zero pad bit', nonCanonical(doc2), false],
        ['forwards, padding in the interior', doc2 + doc2, false],
        ['forwards, unpadded at a length not a multiple of four', doc1.replace(/=+$/, ''), false],
        ['forwards, line-wrapped', doc2.replace(/.{76}/g, '$&\n'), false],
        ['url-safe alphabet', syntheticBytes(300, 7).toString('base64url'), false],
        ['padding at both ends', '=' + doc1.slice(0, -1), false],
        ['forwards, one quantum below the floor', b64(docOfBytes(93)), false],
        // Review round 3: a body is recognised only when what it encodes is a
        // body the gates read -- not binary, not nested base64, not prose.
        ['base64 of binary bytes', b64(syntheticBytes(300, 7)), false],
        ['base64 of base64', b64(padTo(b64(readable), 0)), false],
        ['base64 of prose', b64(padTo('the body was removed by the operator before it was committed, '
            + 'see the notes for what it held at the time', 0)), false],
        ['base64 of a form body', b64(padTo(`alpha=one&beta=two&gamma=${'x'.repeat(100)}`, 0)), true],
        ['a mask past the floor', 'QUJD'.repeat(64), false],
        // The review's three probes, the first of them unreachable through the
        // chain because the form grammar clears it first.
        ['a mask that keeps its padding, forwards', 'A'.repeat(130) + '==', false],
        ['a mask with a differing last quantum', 'REDACTED'.repeat(20) + 'BODY', false],
        ['a two-character mask with a differing last pair', 'AB'.repeat(63) + 'AC', false],
        // THE 90% REACH, pinned on both sides at the floor, with masks that
        // DECODE TO A FORM BODY so the mask guard is the only thing deciding:
        // `YT1i` is `a=b`. A 12-character label leaves the run 116 of 128
        // (90.6%), a 16-character one 112 (87.5%) -- the known limit, cleared.
        ['a 12-character label and a 116-character run', b64('k=1&q=2&z') + 'YT1i'.repeat(29), false],
        ['a 16-character label and a 112-character run', b64('k=1&q=2&r=3&') + 'YT1i'.repeat(28), true],
        // A run of a repeated unit needs TWO WHOLE COPIES (smallest period at
        // most half its length), pinned on both sides because a mutation to
        // "at most a third" survived without them. One copy and a partial one
        // is not a run by this definition, and is cleared. Both decode to a
        // one-field form body (`a=...a=...`).
        ['exactly two copies of a 64-character unit',
            b64('a=' + 'abcdefghijklmnopqrstuvwxyz'.repeat(2).slice(0, 46)).repeat(2), false],
        ['one 68-character unit and 60 characters of a second copy',
            b64('a=' + 'abcdefghijklmnopqrstuvwxyz'.repeat(2).slice(0, 49)).repeat(2).slice(0, 128), true],
    ]) {
        assert.strictEqual(isBase64Body(text), want, `9: ${label} -- expected ${want}`);
    }

    // The DECODER the reference gate consumes (#166 review): the same reading
    // as the recogniser, the decoded text and its direction -- and null for
    // anything that is not a base64 body, and for a body that encodes binary,
    // which is opaque to every text gate and must add nothing to the report.
    assert.strictEqual(typeof grammar.decodeBase64Body, 'function',
        '9.d0: har-body-grammar.js exports no base64 decoder');
    const { decodeBase64Body } = grammar;
    const docText = syntheticDoc(1);
    assert.deepStrictEqual(decodeBase64Body(b64(docText)), { text: docText, reading: 'forwards' },
        '9.d1: forwards base64 of a document did not decode to it');
    assert.deepStrictEqual(decodeBase64Body(reversed(b64(docText))), { text: docText, reading: 'backwards' },
        '9.d2: backwards base64 of a document did not decode to it, read backwards');
    // Unpadded, it reads as base64 in BOTH directions; forwards it is binary,
    // so the decoder must take the other reading before calling it opaque.
    const unpadded = syntheticDoc(0);
    assert.deepStrictEqual(decodeBase64Body(reversed(b64(unpadded))), { text: unpadded, reading: 'backwards' },
        '9.d2b: unpadded backwards base64 of a document was not decoded backwards');
    assert.strictEqual(decodeBase64Body(b64(syntheticBytes(300, 7))), null,
        '9.d3: base64 of binary bytes decoded to text a gate would scan');
    // Invalid UTF-8 with NO control character in it -- lone continuation
    // bytes -- is binary too. Without a strict decoder it becomes a string of
    // replacement characters that every text gate would then scan.
    let s = 31;
    const continuation = Buffer.from(Array.from({ length: 300 },
        () => 0x80 | (((s = (Math.imul(s, 1103515245) + 12345) & 0x7fffffff) >>> 16) & 0x3f)));
    assert.strictEqual(decodeBase64Body(b64(continuation)), null,
        '9.d3b: base64 of invalid UTF-8 decoded as text');
    assert.strictEqual(decodeBase64Body(b64(`${docText}\u0001${docText}`)), null,
        '9.d4: base64 of text carrying a control character decoded as text');
    for (const notBody of ['REDACTED', 'X'.repeat(256), docText, nonCanonical(b64(docText))]) {
        assert.strictEqual(decodeBase64Body(notBody), null, '9.d5: decoded something that is not a base64 body');
    }

    // M1 (review round 4): when BOTH readings decode to text, the one that is a
    // body is the one recognised -- not merely the first. Built from 3-byte
    // chunks whose base64 quantum still decodes to printable text reversed
    // (second character in `QUY`, third in `H`-`Z`), so a form body spelled from
    // them reads as text forwards too -- text that is no body. Synthetic: the
    // chunks are searched for, the body is generated.
    {
        const printable = (b) => [...b].every((x) => x >= 0x20 && x <= 0x7e);
        const reversibleChunks = (first) => {
            const found = [];
            for (const c1 of 'QUY') for (const c2 of 'HIJKLMNOPQRSTUVWXYZ') {
                const q = Buffer.from(first + c1 + c2, 'latin1').toString('base64');
                const r = Buffer.from(q.split('').reverse().join(''), 'base64');
                // ... and whose forwards text carries none of the characters
                // any of the five grammars needs, so the forwards reading
                // cannot be a body by accident.
                if (r.length === 3 && printable(r) && !/[=&{}[\]<>-]/.test(r.toString('latin1'))) {
                    found.push(first + c1 + c2);
                }
            }
            return found;
        };
        let rs = 7;
        const rn = (n) => ((rs = (Math.imul(rs, 1103515245) + 12345) & 0x7fffffff) >>> 8) % n;
        const choose = (first) => { const c = reversibleChunks(first); return c[rn(c.length)]; };
        const LETTERS = 'abcdefghijklmnopqrstuvwxyz'.split('').filter((l) => reversibleChunks(l).length > 0);
        const letter = () => LETTERS[rn(LETTERS.length)];
        let form = '';
        for (let f = 0; f < 8; f++) {
            if (f) form += choose('&');
            form += choose(letter()) + choose('=') + choose(letter()) + choose(letter());
        }
        const bothWays = reversed(Buffer.from(form, 'latin1').toString('base64'));
        const readingsOf = grammar.base64TextReadings(bothWays).map((r) => r.reading);
        assert.deepStrictEqual(readingsOf, ['forwards', 'backwards'],
            '9.m0: the M1 fixture does not decode to text in both readings');
        assert.deepStrictEqual(decodeBase64Body(bothWays), { text: form, reading: 'backwards' },
            '9.m1: with two text readings, the recogniser did not pick the one that is a body');
    }

    // Padded inner layers on the recogniser's own terms (review round 4), and a
    // form body of names only is not a body the gates can read.
    for (const [label, text] of [
        ['one-pad inner', b64(padTo(b64(padTo(docText, 2)), 0))],
        ['two-pad inner', b64(padTo(b64(padTo(docText, 1)), 0))],
        ['url-safe padded inner', b64(padTo(`${Buffer.from(padTo(docText, 1)).toString('base64url')}==`, 0))],
        ['triple', b64(padTo(b64(padTo(b64(padTo(docText, 1)), 1)), 0))],
        ['names only', b64(padTo(`alpha=&beta=&${'gamma'.repeat(25)}=`, 0))],
    ]) {
        assert.strictEqual(isBase64Body(text), false, `9.n: ${label} -- recognised`);
    }

    // The SCAN decoder (review round 3, M3): every reading of a body that is
    // exactly encoder output and decodes to text, with NO floor and NO mask
    // check -- those decide what gate 7 recognises, not what the secret gates
    // read. A short login body padded with `=` is cleared by the FORM grammar
    // (pre-existing) and never reaches the recogniser; the secret gates must
    // read it all the same.
    assert.strictEqual(typeof grammar.base64TextReadings, 'function',
        '9.t0: har-body-grammar.js exports no scan decoder');
    const { base64TextReadings } = grammar;
    const login = padTo(JSON.stringify({ username: 'someone@example.invalid', password: 'synthetic-0' }), 1);
    assert.ok(b64(login).length < 128 && b64(login).endsWith('=='), '9.t1: the login fixture is not short and padded');
    assert.deepStrictEqual(base64TextReadings(b64(login)), [{ text: login, reading: 'forwards' }],
        '9.t1: a short padded base64 body was not decoded for the secret scan');
    assert.strictEqual(decodeBase64Body(b64(login)), null, '9.t2: the floor no longer decides recognition');
    assert.deepStrictEqual(base64TextReadings(b64(syntheticBytes(300, 7))), [],
        '9.t3: base64 of binary was handed to the secret scan');
    assert.deepStrictEqual(base64TextReadings(b64(continuation)), [],
        '9.t3b: base64 of invalid UTF-8 was handed to the secret scan');
    assert.deepStrictEqual(base64TextReadings(b64(padTo(`${docText}\u0001`, 0))), [],
        '9.t4: base64 of text with a control character was handed to the secret scan');
    // Whatever gate 7 recognises, the secret scan reads: the recogniser's
    // reading is always among the scan's readings.
    for (const text of [b64(syntheticDoc(0)), reversed(b64(syntheticDoc(0))), b64(syntheticDoc(1)),
        reversed(b64(syntheticDoc(2))), b64(padTo(`alpha=one&beta=two&gamma=${'x'.repeat(100)}`, 0))]) {
        const recognised = decodeBase64Body(text);
        assert.ok(recognised, '9.t5: a fixture expected to be recognised was not');
        assert.ok(base64TextReadings(text).some((r) => r.text === recognised.text && r.reading === recognised.reading),
            '9.t5: gate 7 recognised a reading the secret scan does not read');
    }
}

fs.rmSync(tmp, { recursive: true, force: true });
console.log('All har-hollow-request-body tests passed');
