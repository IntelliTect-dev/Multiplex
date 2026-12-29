#!/usr/bin/env node
// Behavior tests for issue #251 -- a Google account owner's identity walked
// through the scrub and the gate.
//
// Google Maps answers `GET /maps/preview/entitylist/getlist` with guarded,
// POSITIONAL JSON: `)]}'`, a newline, then keyless arrays. At `[0][3]` sits the
// list owner as `["<First> <Last>", "https://lh3.googleusercontent.com/a-/<token>",
// "<21-digit id>"]`, and the same avatar and id shapes recur by the thousand for
// review authors elsewhere in a capture. There are no key names, so neither the
// name nor the harvest control can reach them, and no shape rule recognised
// them: the scrub left both and the gate passed them.
//
// WHAT IS PINNED:
//
//   1. End to end through sanitize-har: a guarded owner tuple loses its avatar
//      token and its account id; the body keeps its guard line and still
//      parses; the avatar keeps its host and size suffix; one original maps to
//      one fake across entries; the gate passes the output.
//   2. The gate reports both kinds on an UNscrubbed capture, and never prints
//      the value it found.
//   3. Negatives: place-photo URLs on the same host, 19/20/22-digit runs, a
//      21-digit run not starting with `1`, and a 21-digit run that is part of
//      a decimal number are all left alone and never reported.
//   4. Idempotence: scrubbing the scrubbed output changes nothing.
//
// Every value here is invented.

'use strict';

const assert = require('assert');
const fs = require('fs');
const path = require('path');
const { spawnSync } = require('child_process');
const { makeTempRepo } = require(path.join(__dirname, 'har-test-repo.test-support.js'));
const shapes = require(path.join(__dirname, 'har-shapes.js'));
const pii = require(path.join(__dirname, 'pii.js'));

const SANITIZE = path.join(__dirname, 'sanitize-har.js');
const VERIFY = path.join(__dirname, 'verify-scrub.js');
const SALT = 'scrub-google-account-identity-salt';

// Invented values, shaped like the measured ones.
const OWNER_NAME = 'Testy McFixture';
const TOKEN_DASH = 'ALV-UjInventedOwnerAvatarToken0123456789abcdefGHIJKLmnopqrstuv9wx8yz';
const TOKEN_PLAIN = 'ACg8ocInventedReviewerAvatar9876543210ZyXwVuTsRqPoNmLk';
const ACCOUNT_ID = '112233445566778899001';
const ACCOUNT_ID_2 = '109876543210987654321';
const AVATAR_DASH = `https://lh3.googleusercontent.com/a-/${TOKEN_DASH}=s64-c`;
const AVATAR_PLAIN = `https://lh5.googleusercontent.com/a/${TOKEN_PLAIN}=s120-c-rp-mo-br100`;

// Things that look close and must NOT be touched.
const PLACE_PHOTO_1 = 'https://lh3.googleusercontent.com/gps-cs-s/AHVAweInventedPlacePhotoToken0123456789abcdef=w408-h306-k-no';
const PLACE_PHOTO_2 = 'https://lh5.googleusercontent.com/grass-cs/ANxoTnInventedPlacePhotoToken9876543210fedcba=w120';
const DIGITS_20 = '13579246801357924680';
const DIGITS_19 = '1357924680135792468';
const DIGITS_21_NOT_1 = '212233445566778899001';
const DIGITS_22 = `${ACCOUNT_ID}1`; // begins with a real id's digits
const DECIMAL_FRACTION = '123.100000000000000000001';
const DECIMAL_INTEGER = '100000000000000000001.5';

let passed = 0;
function test(name, fn) {
    try { fn(); passed++; console.log(`ok - ${name}`); } catch (e) {
        console.error(`not ok - ${name}\n${e.stack}`);
        process.exitCode = 1;
    }
}

const parses = (t) => { try { JSON.parse(t); return true; } catch { return false; } };

// The getlist shape: guard, newline, positional arrays. The owner tuple sits
// at [0][3]; the negatives ride along in the same body. The two decimals are
// bare JSON numbers, written as text so no serializer rounds them.
function ownerBody() {
    const tuple = JSON.stringify([OWNER_NAME, AVATAR_DASH, ACCOUNT_ID]);
    const reviewer = JSON.stringify(['Other Person', AVATAR_PLAIN, ACCOUNT_ID_2]);
    const near = JSON.stringify([PLACE_PHOTO_1, PLACE_PHOTO_2, DIGITS_20, DIGITS_19, DIGITS_21_NOT_1, DIGITS_22]);
    return `)]}'\n[[null,"list-x",2,${tuple},${near},${DECIMAL_FRACTION},${DECIMAL_INTEGER}],[[${reviewer}]]]`;
}

// The same identity as JSON-escaped text: `\/` slashes and a `=` before
// the size suffix, as a JSON serializer that escapes them writes it.
function escapedBody() {
    const url = AVATAR_DASH.replace(/\//g, '\\/').replace('=', '\\u003d');
    return `)]}'\n[["${url}","${ACCOUNT_ID}"]]`;
}

function entry(resText, url) {
    return {
        startedDateTime: '2026-01-01T00:00:00.000Z', time: 1,
        request: { method: 'GET', url: url || 'https://maps.example.test/maps/preview/entitylist/getlist', httpVersion: 'HTTP/1.1', headers: [],
            queryString: [], cookies: [], headersSize: -1, bodySize: 0 },
        response: { status: 200, statusText: 'OK', httpVersion: 'HTTP/1.1', headers: [], cookies: [],
            content: { size: resText.length, mimeType: 'application/json; charset=UTF-8', text: resText },
            redirectURL: '', headersSize: -1, bodySize: -1 },
        cache: {}, timings: { send: 0, wait: 1, receive: 0 },
    };
}

function harOf(entries) {
    return { log: { version: '1.2', creator: { name: 't', version: '1' }, entries } };
}

// Runs sanitize-har over `har` (and again over its own output when `twice`),
// and the gate over each output. Returns the texts, never printing them.
function scrub(har, twice) {
    const tmp = makeTempRepo('scrub-google-id-');
    try {
        const dir = path.join(tmp, '.har-captures', 'c');
        fs.mkdirSync(dir, { recursive: true });
        const profile = path.join(tmp, '.har-profile.json');
        fs.writeFileSync(profile, JSON.stringify({ salt: SALT, literals: {} }));
        const runOnce = (inFile, outFile, tag) => {
            const r = spawnSync(process.execPath, [SANITIZE, '--in', inFile, '--out', outFile,
                '--subs', path.join(dir, `subs-${tag}.json`), '--pii-subs', path.join(dir, `pii-subs-${tag}.json`),
                '--profile', profile, '--fixed-time', '2026-01-01T00:00:00.000Z'], { encoding: 'utf8' });
            const result = { status: r.status, stderr: r.stderr, written: fs.existsSync(outFile) };
            if (result.written) {
                result.text = fs.readFileSync(outFile, 'utf8');
                result.entries = JSON.parse(result.text).log.entries;
                const v = spawnSync(process.execPath, [VERIFY, '--in', outFile, '--profile', profile], { encoding: 'utf8' });
                result.verify = { status: v.status, stdout: v.stdout, stderr: v.stderr };
            }
            return result;
        };
        const raw = path.join(dir, 'raw.har');
        fs.writeFileSync(raw, JSON.stringify(har));
        const first = runOnce(raw, path.join(dir, 'scrubbed.har'), 'a');
        if (!twice || !first.written) return { first };
        const second = runOnce(path.join(dir, 'scrubbed.har'), path.join(dir, 'rescrubbed.har'), 'b');
        return { first, second };
    } finally {
        fs.rmSync(tmp, { recursive: true, force: true });
    }
}

// A gate run on an UNscrubbed capture, to see what it reports.
function verifyRaw(har) {
    const tmp = makeTempRepo('verify-google-id-');
    try {
        const profile = path.join(tmp, '.har-profile.json');
        fs.writeFileSync(profile, JSON.stringify({ salt: SALT, literals: {} }));
        const file = path.join(tmp, 'capture.har');
        fs.writeFileSync(file, JSON.stringify(har));
        const v = spawnSync(process.execPath, [VERIFY, '--in', file, '--profile', profile], { encoding: 'utf8' });
        return { status: v.status, out: `${v.stdout}\n${v.stderr}` };
    } finally {
        fs.rmSync(tmp, { recursive: true, force: true });
    }
}

const kindsIn = (text) => new Set(shapes.findLeaksDeep(text).map((l) => l.kind));
const NEGATIVES = [PLACE_PHOTO_1, PLACE_PHOTO_2, DIGITS_20, DIGITS_19, DIGITS_21_NOT_1, DIGITS_22,
    DECIMAL_FRACTION, DECIMAL_INTEGER];

// --- 1. End to end -----------------------------------------------------------
const run = scrub(harOf([entry(ownerBody()), entry(ownerBody(), 'https://maps.example.test/again'), entry(escapedBody())]), true);
const first = run.first;

test('the scrub runs clean over a guarded owner tuple', () => {
    assert.strictEqual(first.status, 0, `sanitize-har exited ${first.status}: ${(first.stderr || '').split('\n').filter((l) => /REFUS|parity|leak/i.test(l)).join(' | ')}`);
});

test('the avatar token and the account id are gone from every entry', () => {
    assert.ok(first.written, 'no scrubbed output');
    // The ids are checked as whole JSON strings: the 22-digit near miss
    // deliberately BEGINS with ACCOUNT_ID's digits, and must survive intact.
    for (const value of [TOKEN_DASH, TOKEN_PLAIN, `\\"${ACCOUNT_ID}\\"`, `\\"${ACCOUNT_ID_2}\\"`]) {
        assert.ok(!first.text.includes(value), `an original identity value survived the scrub (length ${value.length})`);
    }
});

test('the guarded body keeps its guard line and its JSON still parses', () => {
    for (const e of first.entries) {
        const lines = e.response.content.text.split('\n');
        assert.strictEqual(lines.length, 2, 'the body lost its line structure');
        assert.strictEqual(lines[0], ")]}'", 'the guard line changed');
        assert.ok(parses(lines[1]), 'the JSON line no longer parses');
    }
});

test('the avatar keeps its host and size suffix, and the id keeps its width', () => {
    const doc = JSON.parse(first.entries[0].response.content.text.split('\n')[1]);
    const [name, avatar, id] = doc[0][3];
    // A name with no field name is replaced as unnamed text (#546).
    assert.ok(/^hv-[a-p]{12}$/.test(name), 'the tuple moved, or the owner name survived');
    assert.ok(avatar.startsWith('https://lh3.googleusercontent.com/a-/'), 'the avatar lost its host or path');
    assert.ok(avatar.endsWith('=s64-c'), 'the avatar lost its size suffix');
    assert.ok(/^\d{21}$/.test(id), 'the account id fake is not 21 digits');
    assert.ok(!id.startsWith('1'), 'the account id fake would be re-detected as an id');
    const reviewer = doc[1][0][0][1];
    assert.ok(reviewer.startsWith('https://lh5.googleusercontent.com/a/') && reviewer.endsWith('=s120-c-rp-mo-br100'),
        'the /a/ avatar lost its host, path or size suffix');
});

test('the escaped spelling is reached too', () => {
    const text = first.entries[2].response.content.text;
    assert.ok(!text.includes(TOKEN_DASH) && !text.includes(`"${ACCOUNT_ID}"`), 'the JSON-escaped spelling survived');
    assert.ok(text.includes('lh3.googleusercontent.com\\/a-\\/') && text.includes('\\u003ds64-c'),
        'the escaped URL lost its structure');
});

test('one original maps to one fake across entries', () => {
    const a = JSON.parse(first.entries[0].response.content.text.split('\n')[1])[0][3];
    const b = JSON.parse(first.entries[1].response.content.text.split('\n')[1])[0][3];
    assert.deepStrictEqual(a, b, 'the same owner tuple scrubbed to two different fakes');
    assert.notStrictEqual(a[1], AVATAR_DASH);
});

test('the gate passes the scrubbed output', () => {
    assert.ok(first.verify, 'no gate run');
    assert.strictEqual(first.verify.status, 0, `the gate refused the scrubbed output: ${first.verify.stdout}${first.verify.stderr}`);
});

test('the near-miss values are left byte for byte', () => {
    const text = first.entries[0].response.content.text;
    for (const value of NEGATIVES) {
        assert.ok(text.includes(value), `a value that is not an identity was rewritten: ${value}`);
    }
});

// --- 2. The gate reports both kinds on an unscrubbed capture -----------------
test('the shape table reports an avatar token and an account id', () => {
    const kinds = kindsIn(ownerBody());
    assert.ok(kinds.has('account-avatar'), 'the avatar token was not reported');
    assert.ok(kinds.has('google-account-id'), 'the account id was not reported');
    const escaped = kindsIn(escapedBody());
    assert.ok(escaped.has('account-avatar') && escaped.has('google-account-id'), 'the escaped spelling was not reported');
});

// A bare JSON number is never faked (a number is left as it is), so an id
// written as one must still not ship: the blunting floor takes it.
test('an account id written as a bare JSON number does not survive', () => {
    const r = scrub(harOf([entry(`)]}'\n[[1,${ACCOUNT_ID}]]`), entry(`{"a":[${ACCOUNT_ID}]}`)])).first;
    assert.strictEqual(r.status, 0, `sanitize-har exited ${r.status}`);
    for (const e of r.entries) {
        assert.ok(!e.response.content.text.includes(ACCOUNT_ID), 'a bare-number account id survived');
    }
    assert.strictEqual(r.verify.status, 0, 'the gate refused the output');
});

test('a finding never carries the value', () => {
    for (const leak of shapes.findLeaksDeep(ownerBody())) {
        const s = JSON.stringify(leak);
        for (const value of [TOKEN_DASH, TOKEN_PLAIN, ACCOUNT_ID, ACCOUNT_ID_2]) {
            assert.ok(!s.includes(value), `a ${leak.kind} finding carries the value`);
        }
    }
});

test('verify-scrub refuses an unscrubbed capture, naming both kinds and printing neither value', () => {
    const v = verifyRaw(harOf([entry(ownerBody())]));
    assert.notStrictEqual(v.status, 0, 'the gate passed an unscrubbed owner tuple');
    assert.ok(/account-avatar/.test(v.out), 'the gate did not name the avatar kind');
    assert.ok(/google-account-id/.test(v.out), 'the gate did not name the account id kind');
    for (const value of [TOKEN_DASH, TOKEN_PLAIN, ACCOUNT_ID, ACCOUNT_ID_2]) {
        assert.ok(!v.out.includes(value), 'the gate printed an identity value');
    }
});

// --- 3. Negatives --------------------------------------------------------------
test('place photos and other digit runs are never reported', () => {
    const neg = `[${JSON.stringify([PLACE_PHOTO_1, PLACE_PHOTO_2, DIGITS_20, DIGITS_19, DIGITS_21_NOT_1, DIGITS_22])},${DECIMAL_FRACTION},${DECIMAL_INTEGER}]`;
    const kinds = kindsIn(neg);
    assert.ok(!kinds.has('account-avatar'), 'a place photo was reported as an account avatar');
    assert.ok(!kinds.has('google-account-id'), 'a digit run that is not an account id was reported');
    const detected = pii.detectPii(harOf([entry(neg)])).filter((d) => d.type === 'account-avatar' || d.type === 'google-account-id');
    assert.strictEqual(detected.length, 0, 'the scrub detected a near-miss value');
});

// --- 4. Idempotence ------------------------------------------------------------
test('scrubbing the scrubbed output changes nothing', () => {
    assert.ok(run.second && run.second.written, 'the second scrub wrote nothing');
    assert.strictEqual(run.second.status, 0, `the second scrub exited ${run.second.status}`);
    run.first.entries.forEach((e, i) => {
        assert.strictEqual(run.second.entries[i].response.content.text, e.response.content.text,
            `entry ${i} churned on a re-scrub`);
    });
});

test('the fakes are recognised as fakes and deterministic', () => {
    for (const [type, original] of [['account-avatar', TOKEN_DASH], ['google-account-id', ACCOUNT_ID]]) {
        const fake = pii.fakeFor(type, original);
        assert.strictEqual(fake, pii.fakeFor(type, original), `${type} fake is not deterministic`);
        assert.notStrictEqual(fake, pii.fakeFor(type, original + 'x'), `${type} fake ignores its input`);
    }
    const avatarFake = `https://lh3.googleusercontent.com/a-/${pii.fakeFor('account-avatar', TOKEN_DASH)}=s64-c`;
    assert.ok(!kindsIn(avatarFake).has('account-avatar'), 'the gate reports the scrubber\'s own avatar fake');
    assert.ok(!kindsIn(`"${pii.fakeFor('google-account-id', ACCOUNT_ID)}"`).has('google-account-id'),
        'the gate reports the scrubber\'s own account id fake');
});

// --- 5. A field name is corroboration, not counter-evidence (review of #251) --
// `identifierFields` (#360) downgrades an identity value at an `*id` key as an
// object id. An account id or avatar at `authorId` is still a person, so both
// kinds opt out of that rule, on the scrub and the gate alike.
const KEYED_ID = '104455667788990011223';
const KEYED_ID_2 = '118877665544332211009';
const KEYED_ID_3 = '120000111122223333444';
const MIXED_ID = '131313131313131313131';
const OGW_TOKEN = 'AInventedOneGoogleBarOwnerToken0123456789abcdefXYZ';
const OGW_AVATAR = `https://lh3.googleusercontent.com/ogw/${OGW_TOKEN}=s32-c-mo`;
const KEYED_AVATAR_TOKEN = 'ACg8ocKeyedAvatarTokenInvented1357924680abcdEFGH';
const keyedBody = () => JSON.stringify({ id: KEYED_ID, authorId: KEYED_ID_2, author: { id: KEYED_ID_3 },
    photoId: `https://lh3.googleusercontent.com/a/${KEYED_AVATAR_TOKEN}=s64-c`, ogw: OGW_AVATAR });
const keyedRun = scrub(harOf([
    entry(keyedBody()),
    entry(`)]}'\n[["${MIXED_ID}"]]`),
    entry(JSON.stringify({ userId: MIXED_ID })),
])).first;

test('an account id or avatar at an *id key is faked, not kept as an object id', () => {
    assert.strictEqual(keyedRun.status, 0, `sanitize-har exited ${keyedRun.status}`);
    const body = JSON.parse(keyedRun.entries[0].response.content.text);
    for (const [label, v] of [['id', body.id], ['authorId', body.authorId], ['author.id', body.author.id]]) {
        assert.ok(/^9\d{20}$/.test(v), `the account id at ${label} was not faked`);
    }
    assert.ok(body.photoId.startsWith('https://lh3.googleusercontent.com/a/fakeavatar-') && body.photoId.endsWith('=s64-c'),
        'the avatar at photoId was not faked in place');
    assert.ok(!keyedRun.text.includes(KEYED_AVATAR_TOKEN), 'the keyed avatar token survived');
    assert.strictEqual(keyedRun.verify.status, 0, 'the gate refused the scrubbed output');
});

test('the same id positionally and keyed is faked in both places, not blunted', () => {
    const positional = JSON.parse(keyedRun.entries[1].response.content.text.split('\n')[1])[0][0];
    const keyed = JSON.parse(keyedRun.entries[2].response.content.text).userId;
    assert.ok(/^9\d{20}$/.test(positional), 'the positional copy was not faked');
    assert.strictEqual(keyed, positional, 'the keyed copy did not get the same fake');
    assert.ok(!keyedRun.text.includes('BLUNTED'), 'an account id fell through to the blunting floor');
});

test('an unscrubbed keyed account id or avatar blocks the gate', () => {
    const id = verifyRaw(harOf([entry(JSON.stringify({ authorId: KEYED_ID_2 }))]));
    assert.notStrictEqual(id.status, 0, 'the gate passed an account id at authorId');
    assert.ok(/google-account-id/.test(id.out) && !/identifier-shaped/.test(id.out),
        'the keyed account id was downgraded as identifier-shaped');
    const avatar = verifyRaw(harOf([entry(JSON.stringify({ photoId: `https://lh3.googleusercontent.com/a/${KEYED_AVATAR_TOKEN}=s64-c` }))]));
    assert.notStrictEqual(avatar.status, 0, 'the gate passed an avatar at photoId');
});

// The signed-in owner's own picture in the One Google bar is an /ogw/ URL.
test('an /ogw/ account avatar is reported and faked with its suffix kept', () => {
    assert.ok(kindsIn(JSON.stringify([OGW_AVATAR])).has('account-avatar'), 'the gate missed an /ogw/ avatar');
    assert.ok(kindsIn(OGW_AVATAR.replace(/\//g, '\\/')).has('account-avatar'), 'the gate missed an escaped /ogw/ avatar');
    const v = JSON.parse(keyedRun.entries[0].response.content.text).ogw;
    assert.ok(v.startsWith('https://lh3.googleusercontent.com/ogw/fakeavatar-') && v.endsWith('=s32-c-mo'),
        'the /ogw/ avatar was not faked in place');
    assert.ok(!keyedRun.text.includes(OGW_TOKEN), 'the /ogw/ token survived');
});

console.log(`scrub-google-account-identity.test.js: ${passed} passed${process.exitCode ? ', some FAILED' : ''}`);
