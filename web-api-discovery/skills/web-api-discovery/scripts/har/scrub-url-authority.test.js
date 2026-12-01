#!/usr/bin/env node
// Behavior tests for issue #78, item 4 -- the secret pass rewrote host names.
//
// Zero-dep, runs with `node scrub-url-authority.test.js`.
//
// THE DEFECT. The shape patterns (hex32, hex64, uuid) ran over every string,
// so a CDN host whose first label is 32 hex characters -- and the `Host`
// header naming it -- came out with a fake label. The URL still parsed, but
// the host was not the host any more: SKILL.md says an authority is
// structure, not payload, and #77 already holds the PII pass to that.
//
// WHAT IS PINNED:
//
//   1. THE SCRUB. A hex or uuid label of a HOST -- a URL's authority, written
//      anywhere (request.url, Origin, Referer, a JSON string with `\/`, an
//      HTML attribute, a protocol-relative `//host`), or a value that is a
//      bare host name (`Host`, `:authority`) -- is left byte-identical.
//   2. Everything around it is still scrubbed: the same shapes in a URL's
//      PATH, QUERY and USERINFO, and the same value standing elsewhere.
//   3. THE GATE agrees: a hex label in a host does not fail verify-scrub, a
//      hex32 in a path still does.
//
// Every value here is synthetic, generated from a fixed seed.

'use strict';

const assert = require('assert');
const fs = require('fs');
const path = require('path');
const { spawnSync } = require('child_process');
const { makeTempRepo } = require(path.join(__dirname, 'har-test-repo.test-support.js'));

const SANITIZE = path.join(__dirname, 'sanitize-har.js');
const VERIFY = path.join(__dirname, 'verify-scrub.js');

let passed = 0;
function test(name, fn) {
    try { fn(); passed++; console.log(`ok - ${name}`); } catch (e) {
        console.error(`not ok - ${name}\n${e.stack}`);
        process.exitCode = 1;
    }
}

function mulberry32(seed) {
    let a = seed >>> 0;
    return () => {
        a = (a + 0x6D2B79F5) >>> 0;
        let t = a;
        t = Math.imul(t ^ (t >>> 15), t | 1);
        t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
        return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
    };
}
const rand = mulberry32(78);
const HEX = '0123456789abcdef';
const hex = (n) => {
    for (;;) {
        let s = '';
        while (s.length < n) s += HEX[Math.floor(rand() * 16)];
        // Not the scrubber's own fake prefixes, and not all digits.
        if (!/^(deaf00|f00ded)/.test(s) && /[a-f]/.test(s)) return s;
    }
};
const uuid = () => { const h = hex(32); return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`; };

function entry(url, { headers = [], resHeaders = [], queryString = [], resText = '{}', mimeType = 'application/json' } = {}) {
    return {
        startedDateTime: '2026-01-01T00:00:00.000Z', time: 1, cache: {}, timings: { send: 0, wait: 1, receive: 0 },
        request: { method: 'GET', url, httpVersion: 'HTTP/2', headers, queryString, cookies: [], headersSize: -1, bodySize: 0 },
        response: { status: 200, statusText: 'OK', httpVersion: 'HTTP/2', headers: resHeaders, cookies: [],
            content: { size: resText.length, mimeType, text: resText }, redirectURL: '', headersSize: -1, bodySize: -1 },
    };
}
const har = (entries) => JSON.stringify({ log: { version: '1.2', creator: { name: 't', version: '1' }, entries } });

function inRepo(fn) {
    const tmp = makeTempRepo('scrub-url-authority-');
    try {
        const dir = path.join(tmp, '.har-captures', 'c');
        fs.mkdirSync(dir, { recursive: true });
        const profile = path.join(tmp, '.har-profile.json');
        fs.writeFileSync(profile, JSON.stringify({ salt: 'scrub-url-authority-salt', literals: {} }));
        return fn(dir, profile);
    } finally {
        fs.rmSync(tmp, { recursive: true, force: true });
    }
}
const verify = (file, profile) => spawnSync(process.execPath, [VERIFY, '--in', file, '--profile', profile], { encoding: 'utf8' });

// --- The capture --------------------------------------------------------------
const hosts = [];      // values that must come back byte-identical
const payloads = [];   // values that must be gone
// A DNS label is at most 63 characters, so a host label is hex32 or a uuid.
const H = () => { const h = rand() < 0.3 ? uuid() : hex(32); hosts.push(h); return h; };
const P = () => { const r = rand(); const p = r < 0.25 ? uuid() : hex(r < 0.5 ? 64 : 32); payloads.push(p); return p; };

const entries = [];
for (let i = 0; i < 6; i++) {
    const h1 = H(); const h2 = H(); const h3 = H(); const h5 = H();
    // KNOWN LIMIT: `user:<secret>@<host>` reads as an email address, and the email
    // fake replaces the host with the secret. Not a host case this pins.
    const h4 = hex(32);
    const p1 = P(); const q1 = P(); const r1 = P(); const s1 = P(); const b1 = P();
    const host1 = `${h1}.cdn.a.test`;
    entries.push(entry(`https://${host1}/assets/${p1}/x.js?k=${q1}&v=1`, {
        headers: [
            { name: 'Host', value: host1 },
            { name: ':authority', value: `${host1}:443` },
            { name: 'Origin', value: `https://${h2}.a.test` },
            { name: 'Referer', value: `https://${h3}.a.test:8443/r/${r1}?x=1` },
        ],
        queryString: [{ name: 'k', value: q1 }, { name: 'v', value: '1' }],
        resHeaders: [{ name: 'Location', value: `https://u:${s1}@${h4}.a.test/next` }],
        resText: JSON.stringify({ next: `https://${h5}.img.a.test/i/${b1}.png`, id: 1 }).replace(/\//g, '\\/'),
    }));
    // ADJACENT, review round 1: a token standing where a host would be is
    // NOT a host. A custom-scheme deep link's single label, a protocol-relative
    // `//<token>` with no dot, and `<token>.pdf` outside a Host header.
    // Round 2: a custom scheme with a dotted "host", and a host whose last
    // label is not a name, are not hosts either.
    const d1 = P(); const d2 = P(); const d3 = P(); const d4 = P(); const d5 = P(); const d6 = P();
    entries.push(entry('https://app.a.test/open', {
        resText: JSON.stringify({ link: `myapp://${d1}?go=1`, rel: `//${d2}`, file: `${d3}.pdf`, cb: `x-cb://${d4}/done`,
            cb2: `x-cb://${d5}.json`, odd: `https://${d6}.${hex(32)}/x` }),
    }));
    const h6 = H(); const h7 = H(); const p2 = P();
    entries.push(entry('https://www.a.test/page', {
        mimeType: 'text/html',
        resText: `<img src="//${h6}.cdn.a.test/${p2}.png"><a href='http://${h7}.a.test'>x</a>`,
    }));
}

const result = inRepo((dir, profile) => {
    const raw = path.join(dir, 'raw.har');
    fs.writeFileSync(raw, har(entries));
    const out = path.join(dir, 'scrubbed.har');
    const r = spawnSync(process.execPath, [SANITIZE, '--in', raw, '--out', out,
        '--subs', path.join(dir, 'subs.json'), '--pii-subs', path.join(dir, 'pii-subs.json'),
        '--profile', profile, '--fixed-time', '2026-01-01T00:00:00.000Z'], { encoding: 'utf8' });
    assert.strictEqual(r.status, 0, `scrub failed:\n${r.stderr}`);
    return { text: fs.readFileSync(out, 'utf8'), verify: verify(out, profile) };
});

test('1. a hex or uuid label of a host is left byte-identical wherever the host is written', () => {
    for (const h of hosts) {
        const raw = (JSON.stringify(har(entries)).match(new RegExp(h, 'g')) || []).length;
        const out = (JSON.stringify(result.text).match(new RegExp(h, 'g')) || []).length;
        assert.ok(raw > 0, 'fixture');
        assert.strictEqual(out, raw, `a host label (${h.length} chars) was rewritten in ${raw - out} of ${raw} places`);
    }
});

test('2. the same shapes in a path, a query value and userinfo are still replaced', () => {
    for (const p of payloads) {
        assert.ok(!result.text.includes(p), `a ${p.length}-char payload value survived`);
    }
});

test('3. the scrubbed capture passes the gate', () => {
    assert.strictEqual(result.verify.status, 0, `${result.verify.stdout}\n${result.verify.stderr}`);
});

test('3. the gate passes a hex label in a host and still fails a hex32 in a path', () => {
    const label = hex(32);
    const secret = hex(32);
    inRepo((dir, profile) => {
        const file = path.join(dir, 'scrubbed.har');
        fs.writeFileSync(file, har([entry(`https://${label}.cdn.a.test/x`, { headers: [{ name: 'Host', value: `${label}.cdn.a.test` }] })]));
        const ok = verify(file, profile);
        assert.strictEqual(ok.status, 0, `the gate failed a host label:\n${ok.stdout}\n${ok.stderr}`);
        fs.writeFileSync(file, har([entry(`https://${label}.cdn.a.test/x/${secret}`)]));
        const bad = verify(file, profile);
        assert.notStrictEqual(bad.status, 0, 'the gate passed a live hex32 in a path');
        assert.ok(!`${bad.stdout}${bad.stderr}`.includes(secret), 'the report printed the value');
        for (const [where, text] of [['a deep link', `myapp://${secret}`], ['a file name', `${secret}.pdf`]]) {
            fs.writeFileSync(file, har([entry('https://a.test/x', { resText: JSON.stringify({ v: text }) })]));
            assert.notStrictEqual(verify(file, profile).status, 0, `the gate passed a live hex32 in ${where}`);
        }
    });
});

console.log(`\n${passed} passed`);
