#!/usr/bin/env node
// Behavior tests for issue #292: Google's `<token>:<ms>` session tokens
// survived the scrub and the leak gates.
//
// The Maps page carries per-session list-write tokens in its `APP_OPTIONS`
// array, and the client sends them back in `entitylist/*` `pb` parameters as
// `!9s` / `!6s` / `!4s` / `!3s` fields; the directions endpoint sends one as
// `!50s`. Each is `<20+ base64url chars>` + `:` (`%3A` on the wire) + a
// 13-digit millisecond timestamp. No rule matched that shape, so the scrub
// shipped them and both gates (verify-scrub.js, verify-har-reference.js)
// passed the file.
//
// Zero-dep, runs with `node scrub-ms-session-tokens.test.js`. Every value is
// synthetic, and no assertion message prints a detected value.

'use strict';

const assert = require('assert');
const fs = require('fs');
const path = require('path');
const { execFileSync } = require('child_process');

const { makeTempRepo } = require(path.join(__dirname, 'har-test-repo.test-support.js'));

const sanitize = path.join(__dirname, 'sanitize-har.js');
const verify = path.join(__dirname, 'verify-scrub.js');
const verifyRef = path.join(__dirname, 'verify-har-reference.js');

const tmp = makeTempRepo('scrub-ms-session-tokens-');

// Shaped like the real tokens: <34 base64url chars>:<13-digit ms>.
const TOK_A = 'AFakeListWriteTokenA_synthetic-0123:1733400000000';
const TOK_B = 'AFakeListWriteTokenB_synthetic-4567:1733400000001';
const TOK_DIR = 'AFakeDirectionsToken_synthetic-89ab:1733400000002';
const wire = (t) => t.replace(':', '%3A');
const TOKEN_SHAPE = /^[A-Za-z0-9_-]{20,}(?:%3A|:)\d{13}$/;

// The negatives: values near the shape that are NOT session tokens.
const BARE_MS = '1733400000009';
const SHORT_ID_MS = 'abc123:1733400000009';
const LONG_ID_14 = 'LongIdentifierValue0123456789:17334000000091';
const PROSE_TOKEN = 'ProseIdentifierValue_0123456789:1733400000008';

const HTML = '<!DOCTYPE html><html><head><script>' +
    `window.APP_OPTIONS=[null,"en",[1,2],"${BARE_MS}","${SHORT_ID_MS}",["${TOK_A}","${TOK_B}"]];` +
    '</script></head><body>maps</body></html>';
const LIST_URL = 'https://example.test/maps/preview/entitylist/getlist?authuser=0' +
    `&pb=!1m4!1sListIdSynthetic!2e1!9s${wire(TOK_A)}!6s${wire(TOK_B)}!4m1!1i1`;
const DIR_URL = 'https://example.test/maps/preview/directions?authuser=0' +
    `&pb=!1m2!1sSomewhere!50s${wire(TOK_DIR)}!2b1`;
// The token echoed in prose, where no position marks it: only the sweep of
// a value already replaced at a token position reaches it. It has a field name,
// so it is not replaced whole as unnamed text (#546).
const ECHO_TEXT = `)]}'\n[[null,{"note":"saved with ${TOK_A} ok"}]]`;
// A 13-digit run that does not start with `1` is not a millisecond time
// between 2001 and 2286 (#296 review M4).
const NOT_MS = 'LongIdentifierValue_0123456789:2733400000000';
// A token-shaped run that more id characters follow, inside a pb field.
const PB_RUN_ON = 'LongIdentifierValue_0123456789:1733400000009abc';
const NEG_URL = `https://example.test/maps/timeline?start=${BARE_MS}&id=${encodeURIComponent(SHORT_ID_MS)}` +
    `&k=${wire(NOT_MS)}&pb=!1m1!9s${wire(SHORT_ID_MS)}!3s${wire(PB_RUN_ON)}!2i5`;
const NEG_TEXT = JSON.stringify({
    t: BARE_MS, s: SHORT_ID_MS, w: LONG_ID_14, p: `note ${PROSE_TOKEN} here`, m: NOT_MS,
});

function runNode(script, args, cwd) {
    try {
        const out = execFileSync(process.execPath, [script, ...args], {
            encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'], cwd: cwd || tmp,
        });
        return { code: 0, stdout: out, stderr: '' };
    } catch (e) {
        return { code: e.status ?? 1, stdout: e.stdout?.toString() ?? '', stderr: e.stderr?.toString() ?? '' };
    }
}

function entry(url, mimeType, text) {
    return {
        startedDateTime: '2026-01-01T00:00:00.000Z',
        time: 1,
        request: {
            method: 'GET', url, httpVersion: 'HTTP/1.1',
            // Decoded, as a browser's HAR writes it: the pb here spells `:`.
            headers: [], cookies: [], headersSize: -1, bodySize: 0,
            queryString: [...new URL(url).searchParams].map(([name, value]) => ({ name, value })),
        },
        response: {
            status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: [], cookies: [],
            content: { size: text.length, mimeType, text },
            redirectURL: '', headersSize: -1, bodySize: text.length,
        },
        cache: {}, timings: { send: 0, wait: 1, receive: 0 },
    };
}

function makeHar(entries) {
    return { log: { version: '1.2', creator: { name: 'test', version: '1' }, entries } };
}

function mapsHar() {
    return makeHar([
        entry('https://example.test/maps?hl=en', 'text/html', HTML),
        entry(LIST_URL, 'application/json', ")]}'\n[]"),
        entry(DIR_URL, 'application/json', ")]}'\n[]"),
        entry('https://example.test/maps/preview/echo', 'application/json', ECHO_TEXT),
    ]);
}

function negativesHar() {
    return makeHar([entry(NEG_URL, 'application/json', NEG_TEXT)]);
}

function writeHar(dir, name, content) {
    fs.mkdirSync(dir, { recursive: true });
    const p = path.join(dir, `${name}.har`);
    fs.writeFileSync(p, JSON.stringify(content, null, 2));
    return p;
}

function writeProfile() {
    const p = path.join(tmp, '.har-profile.json');
    fs.writeFileSync(p, JSON.stringify({ salt: 'test-salt', literals: {} }, null, 2));
    return p;
}

function scrub(name, har) {
    const harIn = writeHar(path.join(tmp, 'raw', name), name, har);
    const outDir = path.join(tmp, 'scrubbed', name);
    fs.mkdirSync(outDir, { recursive: true });
    const harOut = path.join(outDir, `${name}.har`);
    const s = runNode(sanitize, ['--in', harIn, '--out', harOut, '--subs', path.join(tmp, `${name}.subs.json`),
        '--profile', writeProfile(), '--fixed-time', '2026-01-01T00:00:00.000Z']);
    assert.strictEqual(s.code, 0, `${name}: sanitize-har failed: ${s.stderr || s.stdout}`);
    const text = fs.readFileSync(harOut, 'utf8');
    return { text, har: JSON.parse(text), rawPath: harIn, output: harOut, outDir };
}

/** The value of `!<n>s` in a pb parameter of `url`, or null. */
function pbField(url, n) {
    const m = new RegExp(`!${n}s([^!&]*)`).exec(url);
    return m ? m[1] : null;
}

let failures = 0;
function test(name, fn) {
    try { fn(); console.log(`ok - ${name}`); } catch (e) {
        failures++;
        console.log(`not ok - ${name}\n  ${e.message.split('\n').join('\n  ')}`);
    }
}

const maps = scrub('maps', mapsHar());
const [htmlEntry, listEntry, dirEntry, echoEntry] = maps.har.log.entries;
const appOptions = (() => {
    const m = /window\.APP_OPTIONS=(\[.*?\]);<\/script>/.exec(htmlEntry.response.content.text);
    return m ? JSON.parse(m[1]) : null;
})();

test('no session token survives the scrub, in either spelling', () => {
    for (const t of [TOK_A, TOK_B, TOK_DIR]) {
        assert.ok(!maps.text.includes(t), 'a session token survived in its decoded spelling');
        assert.ok(!maps.text.includes(wire(t)), 'a session token survived in its wire spelling');
        assert.ok(!maps.text.includes(t.split(':')[0]), 'the token part of a session token survived');
    }
});

test('the APP_OPTIONS tokens are replaced by same-shape fakes', () => {
    assert.ok(appOptions, 'the APP_OPTIONS array no longer parses');
    const [fakeA, fakeB] = appOptions[5];
    for (const [fake, orig] of [[fakeA, TOK_A], [fakeB, TOK_B]]) {
        assert.notStrictEqual(fake, orig, 'an APP_OPTIONS token was left in place');
        assert.ok(TOKEN_SHAPE.test(fake), 'an APP_OPTIONS fake does not keep the token shape');
        assert.strictEqual(fake.length, orig.length, 'an APP_OPTIONS fake changed length');
    }
    assert.notStrictEqual(fakeA, fakeB, 'two different tokens were given the same fake');
});

test('the entitylist pb carries the SAME fakes the page does, so the link survives', () => {
    const [fakeA, fakeB] = appOptions[5];
    assert.notStrictEqual(pbField(listEntry.request.url, 9), wire(TOK_A), 'the !9s token was left in place');
    assert.notStrictEqual(pbField(listEntry.request.url, 6), wire(TOK_B), 'the !6s token was left in place');
    assert.strictEqual(pbField(listEntry.request.url, 9), wire(fakeA), '!9s is not the page token\'s fake');
    assert.strictEqual(pbField(listEntry.request.url, 6), wire(fakeB), '!6s is not the page token\'s fake');
    const pb = listEntry.request.queryString.find((q) => q.name === 'pb').value;
    assert.strictEqual(pbField(pb, 9), fakeA, 'the decoded queryString pb !9s is not the page token\'s fake');
    assert.strictEqual(pbField(pb, 6), fakeB, 'the decoded queryString pb !6s is not the page token\'s fake');
    assert.ok(listEntry.request.url.includes('!1sListIdSynthetic!2e1!9s'), 'the pb around the token was damaged');
    assert.ok(listEntry.request.url.endsWith('!4m1!1i1'), 'the pb after the token was damaged');
});

test('the directions !50s token is replaced by a same-shape fake', () => {
    const fake = pbField(dirEntry.request.url, 50);
    assert.ok(fake, 'the !50s field was dropped');
    assert.notStrictEqual(fake, wire(TOK_DIR), 'the !50s token was left in place');
    assert.ok(TOKEN_SHAPE.test(fake), 'the !50s fake does not keep the token shape');
    assert.ok(dirEntry.request.url.endsWith('!2b1'), 'the pb after the token was damaged');
});

test('an echo of a replaced token elsewhere is swept to the same fake', () => {
    const [fakeA] = appOptions[5];
    assert.ok(!echoEntry.response.content.text.includes(TOK_A), 'the echoed token survived');
    assert.ok(echoEntry.response.content.text.includes(`saved with ${fakeA} ok`),
        'the echoed token was not replaced with the fake its token position got');
});

test('values near the shape that are not session tokens are left alone', () => {
    const { har } = scrub('negatives', negativesHar());
    const e = har.log.entries[0];
    assert.strictEqual(e.request.url, NEG_URL, 'a bare ms timestamp or a short id + timestamp in a URL was rewritten');
    assert.deepStrictEqual(e.request.queryString, negativesHar().log.entries[0].request.queryString,
        'a decoded query value near the shape was rewritten');
    assert.deepStrictEqual(JSON.parse(e.response.content.text), JSON.parse(NEG_TEXT),
        'a bare ms, a short id + ms, a 14-digit suffix or an unpositioned token in prose was rewritten');
});

test('the scrub and the gate read ONE token rule', () => {
    const shapes = require(path.join(__dirname, 'har-shapes.js'));
    const scrubber = require(path.join(__dirname, 'sanitize-har.js'));
    const gate = shapes.LEAK_PATTERNS.find((p) => { p.re.lastIndex = 0; return p.class === 'secret' && p.re.test(`"${TOK_A}"`); });
    assert.ok(gate, 'no secret gate pattern matches a quoted session token');
    const kind = scrubber.PATTERNS.find((p) => p.kind === gate.name);
    assert.ok(kind, `the scrubber has no shape rule for the gate's '${gate.name}'`);
    assert.strictEqual(kind.re, gate.re, 'the scrubber and the gate carry two copies of the token rule');
});

test('the token rule reads a huge quoted run without overflowing', () => {
    const shapes = require(path.join(__dirname, 'har-shapes.js'));
    const gate = shapes.LEAK_PATTERNS.find((p) => { p.re.lastIndex = 0; return p.class === 'secret' && p.re.test(`"${TOK_A}"`); });
    assert.ok(gate, 'no secret gate pattern matches a quoted session token');
    const body = JSON.stringify({ blob: 'q'.repeat(24 * 1024 * 1024) });
    gate.re.lastIndex = 0;
    let n;
    assert.doesNotThrow(() => { n = [...body.matchAll(gate.re)].length; },
        'a 24 MB quoted run overflowed the token rule');
    assert.strictEqual(n, 0);
});

// --- #296 review: more token positions (I1, M1, M3, M5) ---------------------
//
// Each probe carries its own invented token. The scrub must leave no part of
// it, and the gate's own walk (`findLeaksInHar`, what both verifiers call)
// must report it in the raw capture.
const BS = '\\';
const probeToken = (i) => `SynthProbeToken${String(i).padStart(2, '0')}_abcdefghijKLMNOP:17334000000${String(i).padStart(2, '0')}`;
const lower = (t) => t.replace(':', '%3a');
function withRequest(url, mutate) {
    const e = entry(url, 'application/json', '[]');
    if (mutate) mutate(e);
    return e;
}
const PROBES = {
    'a header value that is exactly a token': (t) => withRequest('https://example.test/h',
        (e) => { e.request.headers.push({ name: 'x-goog-thing', value: t }); }),
    'a ?name= query value, in the URL and the decoded queryString': (t) =>
        withRequest(`https://example.test/q?tk=${wire(t)}&z=1`),
    'a urlencoded form value, in the body text and params': (t) => withRequest('https://example.test/f', (e) => {
        e.request.method = 'POST';
        e.request.postData = { mimeType: 'application/x-www-form-urlencoded', text: `a=1&tk=${wire(t)}`,
            params: [{ name: 'a', value: '1' }, { name: 'tk', value: t }] };
    }),
    'a pb !50s token followed by a comma in JSON': (t) => entry('https://example.test/j', 'application/json',
        JSON.stringify({ u: `/maps?pb=!1m2!50s${wire(t)},next` })),
    'a pb !50s token followed by ) in HTML': (t) => entry('https://example.test/p', 'text/html',
        `<script>f(/maps?pb=!1m2!50s${wire(t)});</script>`),
    'a pb !50s token followed by %23frag': (t) => withRequest(`https://example.test/u?u=x&pb=!1m2!50s${wire(t)}%23frag`),
    'a *-delimited data= pb token': (t) => withRequest(`https://example.test/maps/place/x/data=!4m2!3m1*50s${wire(t)}*2b1`),
    'a pb token with a lowercase %3a separator': (t) => withRequest(`https://example.test/l?pb=!1m2!50s${lower(t)}!2b1`),
    'a pb double-encoded inside another parameter': (t) => withRequest('https://example.test/c?continue=' +
        encodeURIComponent(`https://e.test/?pb=!1m2!50s${wire(t)}!2b1`)),
    'a token quoted with &quot;': (t) => entry('https://example.test/a', 'text/html',
        `<div data-o="[&quot;${t}&quot;]"></div>`),
    'a token quoted with \\x22': (t) => entry('https://example.test/x', 'text/html',
        `<script>var s='[${BS}x22${t}${BS}x22]';</script>`),
    'a token quoted with \\u0022': (t) => entry('https://example.test/w', 'text/html',
        `<script>var s="[${BS}u0022${t}${BS}u0022]";</script>`),
    'a token in a backtick string': (t) => entry('https://example.test/b', 'text/html',
        `<script>var o=\`${t}\`;</script>`),
};
const probeEntries = Object.values(PROBES).map((mk, i) => mk(probeToken(i + 1)));
let probesRun;
const probes = () => (probesRun = probesRun || scrub('probes', makeHar(probeEntries)));

Object.keys(PROBES).forEach((name, i) => {
    const t = probeToken(i + 1);
    const part = t.split(':')[0];
    test(`I1/M1/M3/M5: ${name} is replaced by the scrub`, () => {
        assert.ok(!probes().text.includes(part), 'the token survived the scrub');
    });
    test(`I1/M1/M3/M5: ${name} is reported by the gate`, () => {
        const shapes = require(path.join(__dirname, 'har-shapes.js'));
        const leaks = shapes.findLeaksInHar(makeHar([PROBES[name](t)]), null)
            .filter((l) => l.class === 'secret' && l.gating);
        assert.ok(leaks.length > 0, 'the gate passed a raw capture carrying the token');
    });
});

test('verify-scrub passes the scrubbed probes', () => {
    const r = runNode(verify, ['--in', probes().output]);
    assert.strictEqual(r.code, 0, `verify-scrub flagged the scrubber's own fakes: ${r.stderr || r.stdout}`);
});

// --- #296 review M2: echoes in every spelling, and the token part alone ------
test('M2: echoes in %3a, %253A, \\u003a and the bare token part are swept to the same fake', () => {
    const T = 'SynthEchoTokenAA_abcdefghijKLMNOP';
    const MS = '1733400000042';
    const echoes = {
        lowerSep: `x ${T}%3a${MS} y`,
        doubleSep: `x ${T}%253A${MS} y`,
        tokenPart: `x ${T} y`,
    };
    const har = makeHar([
        entry('https://example.test/p', 'text/html', `<script>o=["${T}:${MS}"]</script>`),
        entry('https://example.test/e', 'application/json', JSON.stringify(echoes)),
        entry('https://example.test/u', 'application/json', `{"a":"x ${T}${BS}u003a${MS} y"}`),
    ]);
    const { text, har: out } = scrub('echoes', har);
    assert.ok(!text.includes(T), 'an echo of the token part survived');
    const fake = /o=\["([A-Za-z0-9_-]+):\d{13}"\]/.exec(out.log.entries[0].response.content.text)[1];
    const swept = JSON.parse(out.log.entries[1].response.content.text);
    // An encoded run is decoded, replaced and re-encoded whole by the nested
    // descent, which writes its escapes upper-case; either case is the fake.
    assert.match(swept.lowerSep, new RegExp(`^x ${fake}%3[Aa]${MS} y$`), 'the %3a echo got a different fake');
    assert.match(swept.doubleSep, new RegExp(`^x ${fake}%253[Aa]${MS} y$`), 'the %253A echo got a different fake');
    assert.strictEqual(swept.tokenPart, `x ${fake} y`, 'the bare token part got a different fake');
    assert.ok(out.log.entries[2].response.content.text.includes(`x ${fake}${BS}u003a${MS} y`),
        'the \\u003a echo got a different fake');
});

// --- #296 review M5: the fake is recognised in every spelling --------------
test('M5: isMsSessionTokenFake recognises the fake in every separator spelling, and no live token', () => {
    const m = require(path.join(__dirname, 'ms-session-tokens.js'));
    const fake = m.msSessionTokenFake(TOK_A, 'unit-salt');
    const [ft, ms] = fake.split(':');
    for (const sep of [':', '%3A', '%3a', '%253A', '%253a']) {
        assert.strictEqual(m.isMsSessionTokenFake(`${ft}${sep}${ms}`), true, `the fake spelled with ${sep} is not recognised`);
        assert.strictEqual(m.isMsSessionTokenFake(`${TOK_A.split(':')[0]}${sep}${ms}`), false,
            `a live token spelled with ${sep} was taken for a fake`);
    }
    assert.strictEqual(m.msSessionTokenFake(wire(TOK_A), 'unit-salt'), `${ft}%3A${ms}`,
        'the wire spelling got a different fake from the page spelling');
    assert.strictEqual(m.msSessionTokenFake(lower(TOK_A), 'unit-salt'), `${ft}%3a${ms}`,
        'the lowercase wire spelling got a different fake');
});

test('verify-scrub fails on an unscrubbed session token, without printing it, and passes the scrubbed file', () => {
    for (const har of [mapsHar(), makeHar([entry(DIR_URL, 'application/json', '[]')])]) {
        const rawPath = writeHar(path.join(tmp, 'gate-raw'), `g${Math.random().toString(36).slice(2)}`, har);
        const bad = runNode(verify, ['--in', rawPath]);
        assert.notStrictEqual(bad.code, 0, 'verify-scrub passed a capture carrying a live session token');
        const report = `${bad.stdout}${bad.stderr}`;
        for (const t of [TOK_A, TOK_B, TOK_DIR]) {
            assert.ok(!report.includes(t.split(':')[0]), 'the gate printed the token');
        }
    }
    const good = runNode(verify, ['--in', maps.output]);
    assert.strictEqual(good.code, 0, `verify-scrub flagged the scrubber's own fake: ${good.stderr || good.stdout}`);
});

test('verify-scrub passes the negatives', () => {
    const rawPath = writeHar(path.join(tmp, 'gate-neg'), 'neg', negativesHar());
    const r = runNode(verify, ['--in', rawPath]);
    assert.strictEqual(r.code, 0, `verify-scrub flagged a value that is not a session token: ${r.stderr || r.stdout}`);
});

test('verify-har-reference fails on an unscrubbed session token and passes the scrubbed reference', () => {
    const bad = runNode(verifyRef, ['--dir', path.dirname(maps.rawPath)], path.dirname(maps.rawPath));
    assert.strictEqual(bad.code, 3, `verify-har-reference did not fail on a raw session token: ${bad.stderr || bad.stdout}`);
    const report = `${bad.stdout}${bad.stderr}`;
    assert.ok(!report.includes(TOK_A.split(':')[0]), 'the gate printed the token');
    const good = runNode(verifyRef, ['--dir', maps.outDir], maps.outDir);
    assert.strictEqual(good.code, 0, `verify-har-reference flagged the scrubber's fake: ${good.stderr || good.stdout}`);
});

if (failures > 0) {
    console.log(`\n${failures} test(s) failed`);
    process.exit(1);
}
console.log('\nall tests passed');
