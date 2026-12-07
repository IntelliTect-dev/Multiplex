#!/usr/bin/env node
// Behavior tests for issue #150 -- three scrub defects seen in one recording of
// a chat site:
//
//   1. A cookie whose value is only the captured site's own address (a sign-in
//      callback cookie holding `https%3A%2F%2F<site>`) was replaced as a token,
//      and its decoded spelling then entered the substitution sweep, which
//      blanked the site's own address in every URL and body of the capture.
//   2. Per-request anti-bot tokens (`openai-sentinel-*` headers, `x-conduit-token`,
//      and the `token` / `prepare_token` / `conduit_token` fields that carry them
//      in JSON bodies) and the account's `user-<24>` id were left in.
//   3. The display name of an app the session created, under `display_name`, was replaced with a made-up person's name.
//
// Zero-dep, runs with `node scrub-site-values.test.js`. All values are synthetic.

'use strict';

const assert = require('assert');
const fs = require('fs');
const path = require('path');
const { spawnSync } = require('child_process');
const { makeTempRepo } = require(path.join(__dirname, 'har-test-repo.test-support.js'));

const SANITIZE = path.join(__dirname, 'sanitize-har.js');

let passed = 0;
function test(name, fn) {
    try { fn(); passed++; console.log(`ok - ${name}`); } catch (e) {
        console.error(`not ok - ${name}\n${e.stack}`);
        process.exitCode = 1;
    }
}

function entry(url, { method = 'GET', headers = [], cookies = [], resHeaders = [], postData, resText = '{}', mimeType = 'application/json' } = {}) {
    return {
        startedDateTime: '2026-01-01T00:00:00.000Z', time: 1,
        request: { method, url, httpVersion: 'HTTP/1.1', headers, queryString: [], cookies,
            headersSize: -1, bodySize: 0, ...(postData ? { postData } : {}) },
        response: { status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: resHeaders, cookies: [],
            content: { size: resText.length, mimeType, text: resText },
            redirectURL: '', headersSize: -1, bodySize: -1 },
        cache: {}, timings: { send: 0, wait: 1, receive: 0 },
    };
}

function scrub(entries) {
    const tmp = makeTempRepo('site-values-');
    try {
        const dir = path.join(tmp, '.har-captures', 'c');
        fs.mkdirSync(dir, { recursive: true });
        const profile = path.join(tmp, '.har-profile.json');
        fs.writeFileSync(profile, JSON.stringify({ salt: 'site-values-salt', literals: {} }));
        const raw = path.join(dir, 'raw.har');
        fs.writeFileSync(raw, JSON.stringify({ log: { version: '1.2', creator: { name: 't', version: '1' }, entries } }));
        const out = path.join(dir, 'scrubbed.har');
        const r = spawnSync(process.execPath, [SANITIZE, '--in', raw, '--out', out,
            '--profile', profile, '--fixed-time', '2026-01-01T00:00:00.000Z'], { encoding: 'utf8' });
        const text = fs.existsSync(out) ? fs.readFileSync(out, 'utf8') : null;
        return { code: r.status, stderr: r.stderr, text, entries: text ? JSON.parse(text).log.entries : null };
    } finally {
        fs.rmSync(tmp, { recursive: true, force: true });
    }
}

const SITE = 'https://chat.example.test';
const SITE_ENC = encodeURIComponent(SITE);
const CALLBACK = '__Secure-next-auth.callback-url';
const cookieHeader = (pairs) => ({ name: 'Cookie', value: pairs.map(([n, v]) => `${n}=${v}`).join('; ') });
const cookieOf = (e, name) => e.request.cookies.find((c) => c.name === name).value;

// The OAuth-style body that carried the site's address in the recording.
const linkBody = JSON.stringify({
    connector_id: 'asdk_app_synth',
    callback_url: `${SITE}/connector_platform_oauth_redirect`,
    post_auth_url: `${SITE}/apps`,
});
const redirect = `https://mcp.example.test/oauth/authorize?redirect_uri=${SITE_ENC}%2Fconnector_platform_oauth_redirect&x=1`;

function siteCookieCapture(cookieValue, requestUrl = `${SITE}/backend-api/aip/connectors/links/oauth`) {
    return [
        entry(requestUrl, {
            method: 'POST',
            headers: [cookieHeader([[CALLBACK, cookieValue]])],
            cookies: [{ name: CALLBACK, value: cookieValue }],
            postData: { mimeType: 'application/json', text: linkBody },
            resText: JSON.stringify({ redirect_url: redirect }),
        }),
    ];
}

test('a cookie holding only the site\'s own address is left alone, and the address survives everywhere', () => {
    const r = scrub(siteCookieCapture(SITE_ENC));
    assert.strictEqual(r.code, 0, r.stderr);
    const e = r.entries[0];
    assert.strictEqual(cookieOf(e, CALLBACK), SITE_ENC, 'the callback cookie keeps its value');
    assert.match(e.request.headers[0].value, new RegExp(`${CALLBACK.replace(/[.]/g, '\\.')}=${SITE_ENC}`));
    assert.strictEqual(JSON.parse(e.request.postData.text).callback_url, `${SITE}/connector_platform_oauth_redirect`);
    assert.strictEqual(JSON.parse(e.request.postData.text).post_auth_url, `${SITE}/apps`);
    assert.strictEqual(JSON.parse(e.response.content.text).redirect_url, redirect, 'the encoded spelling in a URL survives');
    assert.ok(e.request.url.startsWith(SITE), 'the request URL keeps the site');
});

test('the same cookie with a trailing slash, sent to a subdomain of the site, is left alone too', () => {
    const value = encodeURIComponent(`${SITE}/`);
    const r = scrub(siteCookieCapture(value, 'https://ab.chat.example.test/collect'));
    assert.strictEqual(r.code, 0, r.stderr);
    assert.strictEqual(cookieOf(r.entries[0], CALLBACK), value);
});

test('the site\'s address never enters the sweep, even from a cookie that IS replaced (another site\'s cookie)', () => {
    // A long cookie on a different host whose value is the site's address:
    // that cookie is not on its own site, so it is replaced as before, but its
    // decoded spelling must not blank the site's address elsewhere.
    const r = scrub([
        entry('https://auth.other.test/login', {
            headers: [cookieHeader([['return_to', SITE_ENC]])],
            cookies: [{ name: 'return_to', value: SITE_ENC }],
        }),
        entry(`${SITE}/backend-api/me`, { resText: JSON.stringify({ home: SITE, link: `${SITE}/apps` }) }),
    ]);
    assert.strictEqual(r.code, 0, r.stderr);
    const body = JSON.parse(r.entries[1].response.content.text);
    assert.strictEqual(body.home, SITE);
    assert.strictEqual(body.link, `${SITE}/apps`);
    assert.ok(r.entries[1].request.url.startsWith(SITE));
});

test('regression guard: a long opaque cookie on the site is still replaced', () => {
    const token = 'SynthSessionCookieValue0123456789abcdef';
    const r = scrub(siteCookieCapture(token));
    assert.strictEqual(r.code, 0, r.stderr);
    assert.notStrictEqual(cookieOf(r.entries[0], CALLBACK), token);
    assert.ok(!r.text.includes(token));
});

test('regression guard: a cookie holding a site URL WITH a path is still replaced', () => {
    const value = encodeURIComponent(`${SITE}/c/SynthConversation0001`);
    const r = scrub(siteCookieCapture(value));
    assert.strictEqual(r.code, 0, r.stderr);
    assert.notStrictEqual(cookieOf(r.entries[0], CALLBACK), value);
    assert.ok(!r.text.includes('SynthConversation0001'));
    assert.strictEqual(JSON.parse(r.entries[0].request.postData.text).post_auth_url, `${SITE}/apps`,
        'replacing the path URL does not blank the bare site address');
});

// --- 2. anti-bot tokens and the account's user id ---

const REQ_TOKEN = 'gAAAAABSynthRequirementsToken_0123456789abcdefghijkl';
const PREP_TOKEN = 'gAAAAABSynthPrepareToken_0123456789abcdefghijklmnop';
const PROOF = 'gAAAAABSynthProofToken~S0123456789abcdefghij';
const TURNSTILE = 'TSynthTurnstileAnswer0123456789abcdefghijklmn';
const CONDUIT = 'SynthConduitToken.0123456789abcdefghijklmnop';
const USER_ID = 'user-AbCdEfGhIjKlMnOpQrStUvWx';

test('openai-sentinel-* and x-conduit-token header values are replaced', () => {
    const r = scrub([entry(`${SITE}/backend-api/f/conversation`, {
        method: 'POST',
        headers: [
            { name: 'openai-sentinel-chat-requirements-token', value: REQ_TOKEN },
            { name: 'openai-sentinel-proof-token', value: PROOF },
            { name: 'openai-sentinel-turnstile-token', value: TURNSTILE },
            { name: 'x-conduit-token', value: CONDUIT },
        ],
        postData: { mimeType: 'application/json', text: '{"action":"next"}' },
    })]);
    assert.strictEqual(r.code, 0, r.stderr);
    for (const v of [REQ_TOKEN, PROOF, TURNSTILE, CONDUIT]) {
        assert.ok(!r.text.includes(v), `a header value survived (${v.length} chars)`);
    }
});

test('the token fields in the anti-bot prepare/finalize bodies are replaced', () => {
    const r = scrub([
        entry(`${SITE}/backend-api/sentinel/chat-requirements/prepare`, {
            method: 'POST', postData: { mimeType: 'application/json', text: '{"p":"x"}' },
            resText: JSON.stringify({ prepare_token: PREP_TOKEN }),
        }),
        entry(`${SITE}/backend-api/sentinel/chat-requirements/finalize`, {
            method: 'POST', postData: { mimeType: 'application/json', text: JSON.stringify({ prepare_token: PREP_TOKEN }) },
            resText: JSON.stringify({ token: REQ_TOKEN, expire_after: 540 }),
        }),
        entry(`${SITE}/backend-api/f/conversation/prepare`, {
            method: 'POST', postData: { mimeType: 'application/json', text: '{"action":"next"}' },
            resText: JSON.stringify({ conduit_token: CONDUIT }),
        }),
    ]);
    assert.strictEqual(r.code, 0, r.stderr);
    for (const v of [PREP_TOKEN, REQ_TOKEN, CONDUIT]) {
        assert.ok(!r.text.includes(v), `a body token survived (${v.length} chars)`);
    }
    assert.strictEqual(JSON.parse(r.entries[1].response.content.text).expire_after, 540, 'neighbouring fields are untouched');
});

test('the account\'s user-<24> id is replaced wherever it appears, including an HTML page', () => {
    const html = `<html><script>window.__ctx={"user":{"id":"${USER_ID}"}}</script></html>`;
    const r = scrub([
        entry(`${SITE}/`, { resText: html, mimeType: 'text/html' }),
        entry(`${SITE}/backend-api/me`, { resText: JSON.stringify({ id: USER_ID, plan: 'pro' }) }),
    ]);
    assert.strictEqual(r.code, 0, r.stderr);
    assert.ok(!r.text.includes(USER_ID), 'the user id survived');
    assert.match(r.entries[0].response.content.text, /window\.__ctx/, 'the page around it is kept');
    const fake = JSON.parse(r.entries[1].response.content.text).id;
    assert.ok(r.entries[0].response.content.text.includes(fake), 'both spellings share one fake');
});

// --- 3. an app's display name is not a person ---

test('an app name with brackets under a `display_name` field is not replaced with a person\'s name', () => {
    const appName = 'Amazon (Multiplex) capture test';
    const r = scrub([entry(`${SITE}/backend-api/aip/connectors/mcp`, {
        method: 'POST',
        postData: { mimeType: 'application/json', text: JSON.stringify({ display_name: appName, description: 'd' }) },
        resText: JSON.stringify({ id: 'asdk_app_synth', display_name: appName }),
    })]);
    assert.strictEqual(r.code, 0, r.stderr);
    assert.strictEqual(JSON.parse(r.entries[0].request.postData.text).display_name, appName);
    assert.strictEqual(JSON.parse(r.entries[0].response.content.text).display_name, appName);
});

test('regression guard: a person\'s name under a `display_name` field is still replaced', () => {
    const person = 'Quillon Varnsby';
    const r = scrub([entry(`${SITE}/backend-api/me`, { resText: JSON.stringify({ display_name: person }) })]);
    assert.strictEqual(r.code, 0, r.stderr);
    assert.ok(!r.text.includes(person), 'the person\'s name survived');
});

// --- review findings (#150): leaks the first version opened or left ---

test('the person-name veto leaves every person-ish field and name shape replaced', () => {
    const people = {
        username: 'jdoe42', first_name: 'Zorblat3', user_name: 'mark_michaelis', nickname: 'xX_Quillon_Xx',
        customer_name: 'William (Bill) Gatesby', full_name: 'John & Jane Smith',
        contact_name: 'Varnsby, Quillon; Varnsby, Mira', display_name: 'Jane Doe (she/her)',
    };
    const r = scrub([entry(`${SITE}/backend-api/me`, { resText: JSON.stringify(people) })]);
    assert.strictEqual(r.code, 0, r.stderr);
    for (const [field, value] of Object.entries(people)) {
        assert.ok(!r.text.includes(value), `${field} survived`);
    }
});

test('a user id glued to other id parts, or after a JSON-in-HTML quote escape, is still replaced', () => {
    const uuid = '0f8fad5b-d9cb-469f-a165-70867728950e';
    const html = `<script>window.__ctx=JSON.parse("{\\u0022user\\u0022:\\u0022${USER_ID}\\u0022}")</script>`;
    const r = scrub([
        entry(`${SITE}/`, { resText: html, mimeType: 'text/html' }),
        entry(`${SITE}/backend-api/me`, { resText: JSON.stringify({ a: `${USER_ID}__${uuid}`, b: `acct_${USER_ID}`, c: `${USER_ID}_x` }) }),
    ]);
    assert.strictEqual(r.code, 0, r.stderr);
    assert.ok(!r.text.includes(USER_ID), 'the user id survived');
});

test('the other openai-sentinel-* headers and a Fernet-shaped token in a body are replaced', () => {
    const fernet = 'gAAAAABSynthFernetToken0123456789abcdefghijklmnopqrstuvwxyzABCD=';
    const r = scrub([entry(`${SITE}/backend-api/sentinel/chat-requirements/prepare`, {
        method: 'POST',
        headers: [
            { name: 'openai-sentinel-token', value: TURNSTILE },
            { name: 'openai-sentinel-arkose-token', value: PROOF },
            { name: 'openai-sentinel-so-token', value: CONDUIT },
        ],
        postData: { mimeType: 'application/json', text: JSON.stringify({ p: fernet }) },
    })]);
    assert.strictEqual(r.code, 0, r.stderr);
    for (const v of [TURNSTILE, PROOF, CONDUIT, fernet]) assert.ok(!r.text.includes(v), `survived (${v.length} chars)`);
});

test('a site address written with its default port is still the site address and is never swept', () => {
    const r = scrub([
        entry('https://auth.other.test/login', {
            headers: [cookieHeader([['return_to', encodeURIComponent(`${SITE}:443`)]])],
            cookies: [{ name: 'return_to', value: encodeURIComponent(`${SITE}:443`) }],
        }),
        entry(`${SITE}/backend-api/me`, { resText: JSON.stringify({ link: `${SITE}:443/apps` }) }),
    ]);
    assert.strictEqual(r.code, 0, r.stderr);
    assert.strictEqual(JSON.parse(r.entries[1].response.content.text).link, `${SITE}:443/apps`);
});

if (process.exitCode) process.exit(process.exitCode);
console.log(`All scrub-site-values tests passed (${passed})`);
