#!/usr/bin/env node
// Behavior tests for coverage.js -- the coverage pass after every capture
// (#306). Zero-dep; runs with `node coverage.test.js`.
//
// EVERY FIXTURE IS INVENTED. No byte here comes from a real capture: the site
// is flights.example.test, the parameters and the page are made up to have the
// shapes a real flight search has.
//
// FALSIFIERS:
//   G1  observed request parameters become "deepen" items, with the values seen
//       and -- where the page offers the same control -- the options NOT seen
//   G2  a feature in the page's navigation with no row in either catalogue is
//       listed as "other"; one with a row in this run's catalogue, or in the
//       host's committed catalogue, is not; boilerplate links are not
//   G3  noise and credential-named parameters are never listed, and a value
//       that is an id is never shown -- only its parameter's name
//   G4  raw.har, raw.ndjson and agent-stream.jsonl are never opened
//   G5  with no browser, the pass works from the catalogues and parameters
//       alone and SAYS so; "other" is not looked for
//   G6  the lists are numbered as one sequence, deepen first
//   P1  picks parse: ranges, owners, numbers alone mean ai, and what cannot be
//       read is refused with the reason
//   P2  an unreadable pick is asked again, and the good one recorded
//   N1  stdin not a terminal: nothing is asked, gaps.json is written, exit 0
//   N2  CI set: nothing is asked even at a terminal
//   N3  at a terminal: the pick is recorded in gaps.json, with each item's title
//   N4  as a process, stdin redirected: exit 0, gaps.json, lists on stderr, no
//       prompt, one line of JSON on stdout
//   N5  not a capture: exit 3, nothing written
//   B1  a real (headless) Chrome: the pages on the capture's site are read --
//       controls and navigation -- with no click, no typed value read, and the
//       tab left open after the pass detaches. Skips without a browser; in CI
//       a missing browser FAILS.

'use strict';

const assert = require('assert');
const fs = require('fs');
const http = require('http');
const os = require('os');
const path = require('path');
const { PassThrough } = require('stream');
const { execFileSync, spawn, spawnSync } = require('child_process');

const coverage = require(path.join(__dirname, 'coverage.js'));
const coverageJs = path.join(__dirname, 'coverage.js');

const queued = [];
function test(name, fn) { queued.push({ name, fn }); }
const skipped = [];

function real(p) {
    try { return fs.realpathSync.native(p); } catch (e) { void e; return fs.realpathSync(p); }
}
const tmpRoot = real(fs.mkdtempSync(path.join(os.tmpdir(), 'coverage-')));
let seq = 0;
function scratch(name) {
    const dir = path.join(tmpRoot, `${name}-${seq++}`);
    fs.mkdirSync(dir, { recursive: true });
    return dir;
}

function git(cwd, args) {
    return execFileSync('git', args, { cwd, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true }).trim();
}

const SITE_HOST = 'www.flights.example.test';

function entry(method, url, opts = {}) {
    return {
        startedDateTime: '2026-01-02T10:00:00.000Z',
        time: 10,
        _resourceType: opts.kind || 'xhr',
        request: {
            method, url, headers: [], queryString: [],
            postData: opts.body === undefined ? undefined
                : { mimeType: opts.mime || 'application/json', text: typeof opts.body === 'string' ? opts.body : JSON.stringify(opts.body) }
        },
        response: { status: 200, headers: [], content: { mimeType: opts.responseMime || 'application/json', text: '{}' } }
    };
}

function writeHar(file, entries) {
    fs.writeFileSync(file, JSON.stringify({ log: { version: '1.2', creator: { name: 'fixture', version: '1' }, entries } }, null, 2));
}

/**
 * An invented repository holding one capture of an invented flight site, and
 * the host's committed catalogue. Returns { repo, dir }.
 */
function fixtureCapture(name, opts = {}) {
    const repo = scratch(name);
    git(repo, ['init', '--quiet', '-b', 'main']);
    fs.writeFileSync(path.join(repo, '.gitignore'), '.har-captures/\n');
    const dir = path.join(repo, '.har-captures', SITE_HOST, '2026-01-02-100000');
    fs.mkdirSync(dir, { recursive: true });
    fs.writeFileSync(path.join(dir, 'session.json'), JSON.stringify({
        uri: `https://${SITE_HOST}/`,
        describe: 'search one one-way flight',
        sessionDir: dir,
        startedUtc: '2026-01-02T10:00:00.000Z',
        endedUtc: '2026-01-02T10:05:00.000Z',
        captureId: 'fixture-capture',
        cdpEndpoint: opts.cdpEndpoint === undefined ? 'http://127.0.0.1:1' : opts.cdpEndpoint,
        postProcess: {}
    }, null, 2));
    if (opts.scrubbed !== false) {
        writeHar(path.join(dir, 'scrubbed.har'), [
            entry('GET', `https://${SITE_HOST}/api/search?tripType=ONE_WAY&cabin=ECONOMY&adults=1&utm_source=newsletter&_=1700000000`),
            entry('POST', `https://${SITE_HOST}/api/offers`, {
                body: {
                    tripType: 'ONE_WAY', passengers: { adults: 1, children: 0 }, flexibleDates: false,
                    offerId: 'a8f3c2d19e7b4f60', csrfToken: 'scrubbed-token-value', sessionId: 'abc'
                }
            }),
            entry('GET', `https://${SITE_HOST}/static/app.js?v=3&build=ALPHA`, { kind: 'script', responseMime: 'text/javascript' }),
            entry('GET', 'https://cdn.elsewhere.test/api/pixel?campaign=SPRING')
        ]);
    }
    // THE RAW CAPTURE: present, and carrying a parameter only it has. Nothing
    // the pass reports may come from here.
    writeHar(path.join(dir, 'raw.har'), [entry('GET', `https://${SITE_HOST}/api/search?rawOnlyParam=LEAKED`)]);
    fs.writeFileSync(path.join(dir, 'raw.ndjson'), '{"rawOnly":true}\n');
    fs.writeFileSync(path.join(dir, 'catalogue.json'), JSON.stringify([
        { Action: 'get-api-search', Description: 'Search flights', Methods: ['GET'], Endpoints: [`${SITE_HOST}/api/search`], Status: 'Observed' },
        { Action: 'post-api-offers', Description: null, Methods: ['POST'], Endpoints: [`${SITE_HOST}/api/offers`], Status: 'Observed' }
    ], null, 2));
    const hostDir = path.join(repo, 'docs', 'har-reference', SITE_HOST);
    fs.mkdirSync(hostDir, { recursive: true });
    fs.writeFileSync(path.join(hostDir, 'catalogue.json'), JSON.stringify([
        { Action: 'get-trip-status', Description: 'Look up the status of a booked trip', Methods: ['GET'], Endpoints: [`${SITE_HOST}/api/trips/{id}/status`], Status: 'Exercised' }
    ], null, 2));
    return { repo, dir };
}

/** What reading the open browser would return for the invented site. */
const PAGE_FIXTURE = {
    path: '/flights',
    title: 'Find flights',
    controls: [
        { kind: 'select', name: 'tripType', label: 'Trip type', options: [
            { label: 'One way', value: 'ONE_WAY' }, { label: 'Round trip', value: 'ROUND_TRIP' }, { label: 'Multi-city', value: 'MULTI_CITY' }] },
        { kind: 'select', name: 'sort', label: 'Sort by', options: [
            { label: 'Price', value: 'price' }, { label: 'Duration', value: 'duration' }] },
        { kind: 'date', name: 'departDate', label: 'Depart', options: [] }
    ],
    nav: [
        { label: 'Flight search', host: SITE_HOST, path: '/search' },
        { label: 'Trip status', host: SITE_HOST, path: '/trips/status' },
        { label: 'Price alerts', host: SITE_HOST, path: '/alerts' },
        { label: 'Seat maps', host: SITE_HOST, path: '/seatmaps' },
        { label: 'Privacy policy', host: SITE_HOST, path: '/privacy' },
        { label: 'Car rental', host: 'partner.elsewhere.test', path: '/cars' }
    ]
};

const withPage = async (endpoint) => ({ read: true, endpoint, pages: [PAGE_FIXTURE], note: 'fixture' });
const noBrowser = async (endpoint) => ({ read: false, endpoint, pages: [], note: `no browser is answering at ${endpoint}` });

function ttyStream(text) {
    const s = new PassThrough();
    s.isTTY = true;
    if (text !== undefined) s.end(text);
    return s;
}
function pipeStream(text) {
    const s = new PassThrough();
    s.isTTY = false;
    s.end(text || '');
    return s;
}
function sink() {
    const s = new PassThrough();
    let text = '';
    s.on('data', (d) => { text += d; });
    s.text = () => text;
    return s;
}

// ---------------------------------------------------------------------------

test('G1: observed parameters become deepen items, with what the page offers and nobody chose', async () => {
    const { repo, dir } = fixtureCapture('g1');
    const { gaps } = await coverage.runCoverage(dir, { cwd: repo, readPages: withPage });
    const byParam = (n) => gaps.deepen.find((i) => i.parameter && i.parameter.toLowerCase() === n.toLowerCase());

    const trip = byParam('tripType');
    assert.ok(trip, `tripType must be a deepen item: ${JSON.stringify(gaps.deepen.map((i) => i.title))}`);
    assert.deepStrictEqual(trip.observed, ['ONE_WAY']);
    assert.deepStrictEqual(trip.options, ['ROUND_TRIP', 'MULTI_CITY'], 'the options the page offers that the capture never sent');
    assert.match(trip.title, /Every option of tripType/);

    const cabin = byParam('cabin');
    assert.ok(cabin && cabin.observed.includes('ECONOMY'), 'cabin, seen ECONOMY, is a deepen item');
    assert.match(cabin.title, /Other values of cabin/);
    const adults = byParam('adults');
    assert.ok(adults, 'adults (query and body) is a deepen item');
    assert.match(adults.title, /Other counts for adults/);
    const flex = byParam('flexibleDates');
    assert.ok(flex, 'a flag in the body is a deepen item');
    assert.match(flex.title, /flexibleDates on and off/);

    // A control on the page that no request carried is a deepen item too.
    const sort = gaps.deepen.find((i) => i.basis === 'control' && /Sort by/.test(i.title));
    assert.ok(sort, 'the page\'s Sort by control is a deepen item');
    assert.deepStrictEqual(sort.options, ['Price', 'Duration']);
    assert.ok(gaps.deepen.some((i) => i.basis === 'control' && /Different dates for "Depart"/.test(i.title)));

    // The checklist's standing items close the list.
    for (const t of ['Error cases', 'Filters, sorting and paging of the results', 'Detail and breakdown pages']) {
        assert.ok(gaps.deepen.some((i) => i.basis === 'checklist' && i.title === t), `checklist item "${t}"`);
    }
    // Off-site and static requests contribute nothing.
    assert.ok(!byParam('campaign'), 'an off-site request is not this site\'s API');
    assert.ok(!byParam('build'), 'a static asset is not an API request');
});

test('G2: a navigation feature with no catalogue row is "other"; one with a row, in either catalogue, is not', async () => {
    const { repo, dir } = fixtureCapture('g2');
    const { gaps } = await coverage.runCoverage(dir, { cwd: repo, readPages: withPage });
    const titles = gaps.other.map((i) => i.title);
    assert.deepStrictEqual(titles, ['Price alerts', 'Seat maps'], `other: ${JSON.stringify(titles)}`);
    assert.strictEqual(gaps.other[0].path, '/alerts');
    assert.ok(gaps.sources.hostCatalogue && gaps.sources.hostCatalogue.endsWith(path.join(SITE_HOST, 'catalogue.json')),
        'the host\'s committed catalogue was found and consulted');

    // Ablation of the host catalogue: without it, Trip status is a gap.
    fs.rmSync(path.join(repo, 'docs'), { recursive: true, force: true });
    const again = await coverage.runCoverage(dir, { cwd: repo, readPages: withPage });
    assert.ok(again.gaps.other.some((i) => i.title === 'Trip status'),
        'with no host catalogue, a feature only it covers is listed');
    assert.strictEqual(again.gaps.sources.hostCatalogue, null);
});

test('G3: noise and credential-named parameters are never listed; an id value is never shown', async () => {
    const { repo, dir } = fixtureCapture('g3');
    const { gaps } = await coverage.runCoverage(dir, { cwd: repo, readPages: noBrowser });
    const names = gaps.deepen.filter((i) => i.parameter).map((i) => i.parameter.toLowerCase());
    for (const banned of ['utm_source', '_', 'csrftoken', 'sessionid']) {
        assert.ok(!names.includes(banned), `${banned} must not be listed: ${names.join(', ')}`);
    }
    const offer = gaps.deepen.find((i) => i.parameter === 'offerId');
    assert.ok(offer, 'offerId is a parameter worth varying');
    assert.deepStrictEqual(offer.observed, [], 'its id value is never kept');
    const text = fs.readFileSync(path.join(dir, coverage.GAPS_FILE), 'utf8');
    for (const value of ['a8f3c2d19e7b4f60', 'scrubbed-token-value', 'newsletter', '1700000000']) {
        assert.ok(!text.includes(value), `gaps.json must not carry ${value}`);
    }
    assert.strictEqual(coverage.choiceValue('ONE_WAY'), 'ONE_WAY');
    assert.strictEqual(coverage.choiceValue('a8f3c2d19e7b4f60'), null);
    assert.strictEqual(coverage.choiceValue(2), '2');
    assert.strictEqual(coverage.choiceValue(1234), null);
});

test('G4: raw.har, raw.ndjson and agent-stream.jsonl are never opened', async () => {
    const { repo, dir } = fixtureCapture('g4');
    fs.writeFileSync(path.join(dir, 'agent-stream.jsonl'), '{"live":true}\n');
    const forbidden = new Set(['raw.har', 'raw.ndjson', 'agent-stream.jsonl']);
    const opened = [];
    const wrap = (name) => {
        const original = fs[name];
        fs[name] = function (p, ...rest) {
            if (typeof p === 'string' || p instanceof URL) opened.push(String(p));
            return original.call(this, p, ...rest);
        };
        return () => { fs[name] = original; };
    };
    const restore = ['openSync', 'readFileSync', 'createReadStream', 'readSync'].filter((n) => n !== 'readSync').map(wrap);
    let gaps;
    try {
        ({ gaps } = await coverage.runCoverage(dir, { cwd: repo, readPages: withPage }));
    } finally { restore.forEach((r) => r()); }
    const touched = opened.filter((p) => forbidden.has(path.basename(p)));
    assert.deepStrictEqual(touched, [], `opened: ${touched.join(', ')}`);
    assert.ok(opened.some((p) => path.basename(p) === 'scrubbed.har'), 'the scrubbed capture was the one read');
    assert.ok(!JSON.stringify(gaps).includes('rawOnlyParam'), 'nothing only the raw capture holds is reported');
});

test('G5: with no browser, the lists come from the catalogues and parameters alone, and it says so', async () => {
    const { repo, dir } = fixtureCapture('g5');
    const { gaps } = await coverage.runCoverage(dir, { cwd: repo, readPages: noBrowser });
    assert.strictEqual(gaps.sources.browser.read, false);
    assert.match(gaps.sources.browser.note, /no browser is answering/);
    assert.deepStrictEqual(gaps.other, []);
    assert.ok(gaps.deepen.some((i) => i.parameter === 'tripType'), 'the parameters still yield deepen items');
    const printed = coverage.formatLists(gaps).join('\n');
    assert.match(printed, /not looked for -- the site itself could not be read/);

    // The real reader, pointed at nothing, says the same thing and throws nothing.
    const result = await coverage.readSitePages('http://127.0.0.1:1', 'flights.example.test');
    assert.strictEqual(result.read, false);
    assert.match(result.note, /no browser is answering at http:\/\/127\.0\.0\.1:1/);
    const none = await coverage.readSitePages(null, 'flights.example.test');
    assert.match(none.note, /no browser endpoint/);
});

test('G6: one numbered sequence, deepen first, then other', async () => {
    const { repo, dir } = fixtureCapture('g6');
    const { gaps } = await coverage.runCoverage(dir, { cwd: repo, readPages: withPage });
    const numbers = [...gaps.deepen, ...gaps.other].map((i) => i.n);
    assert.deepStrictEqual(numbers, numbers.map((_, k) => k + 1));
    const printed = coverage.formatLists(gaps).join('\n');
    assert.match(printed, /^Deepen what you did \(search one one-way flight\):/);
    assert.match(printed, new RegExp(`\\n\\s*${gaps.other[0].n}\\. Price alerts`));
});

test('G7: live page data that is not a choice -- saved cards, a greeting, an id value -- never reaches the lists', () => {
    const page = {
        path: '/checkout',
        controls: [
            { kind: 'select', name: 'tripType', label: 'Trip type', options: [
                { label: 'One way', value: 'ONE_WAY' }, { label: 'Round trip', value: 'ROUND_TRIP' }, { label: 'Visa ending 4242', value: 'pm_8f3k2j1h9g7f6d5s' },
                { label: 'jo@example.test', value: 'x' }] }
        ],
        nav: [
            { label: 'Hi, Jo', host: SITE_HOST, path: '/account' },
            { label: "Jo's trips", host: SITE_HOST, path: '/trips' },
            { label: 'Price alerts', host: SITE_HOST, path: '/alerts' }
        ]
    };
    const gaps = coverage.buildGaps({ site: 'flights.example.test', params: [], pages: [page] });
    const text = JSON.stringify(gaps);
    for (const value of ['4242', 'pm_8f3k2j1h9g7f6d5s', 'jo@example.test', 'Hi, Jo', "Jo's trips"]) {
        assert.ok(!text.includes(value), `the lists must not carry ${value}`);
    }
    const trip = gaps.deepen.find((i) => i.basis === 'control');
    assert.deepStrictEqual(trip.options, ['One way', 'Round trip'], 'the choices survive; the account data does not');
    assert.deepStrictEqual(gaps.other.map((i) => i.title), ['Price alerts']);
});

test('G8: a re-run keeps the picks a person made earlier', async () => {
    const { repo, dir } = fixtureCapture('g8');
    await coverage.main([dir], { stdin: ttyStream('1 me\n'), stderr: sink(), stdout: sink(), env: {}, cwd: repo, readPages: withPage });
    const picked = JSON.parse(fs.readFileSync(path.join(dir, 'gaps.json'), 'utf8'));
    await coverage.main([dir], { stdin: pipeStream(), stderr: sink(), stdout: sink(), env: {}, cwd: repo, readPages: noBrowser });
    const again = JSON.parse(fs.readFileSync(path.join(dir, 'gaps.json'), 'utf8'));
    assert.strictEqual(again.picks, null);
    assert.strictEqual(again.earlierPicks.length, 1);
    assert.deepStrictEqual(again.earlierPicks[0].me, picked.picks.me);
    assert.strictEqual(again.earlierPicks[0].listGeneratedUtc, picked.generatedUtc);
});

test('G9: a browser endpoint that is not on this machine is never contacted', async () => {
    const result = await coverage.readSitePages('http://192.0.2.10:9333', 'flights.example.test');
    assert.strictEqual(result.read, false);
    assert.match(result.note, /not a browser on this machine/);
});

test('P1: picks parse -- ranges, owners, numbers alone mean ai; what cannot be read is refused', () => {
    assert.deepStrictEqual(coverage.parsePicks('1-8 ai  10 me', 12),
        { ai: [1, 2, 3, 4, 5, 6, 7, 8], me: [10], errors: [] });
    assert.deepStrictEqual(coverage.parsePicks('3, 5', 6), { ai: [3, 5], me: [], errors: [] });
    assert.deepStrictEqual(coverage.parsePicks('2 me 4', 6), { ai: [4], me: [2], errors: [] });
    assert.match(coverage.parsePicks('99', 10).errors.join(), /99 is not on the list \(1-10\)/);
    assert.match(coverage.parsePicks('two', 10).errors.join(), /"two" is not a number/);
    assert.match(coverage.parsePicks('1 ai 1 me', 10).errors.join(), /1 is listed twice/);
    assert.match(coverage.parsePicks('5-3', 10).errors.join(), /runs backwards/);
});

test('P2: an unreadable pick is asked again, and the good one recorded', async () => {
    const out = sink();
    const picks = await coverage.askForPicks(5, ttyStream('seven\n1-2 me\n'), out);
    assert.deepStrictEqual(picks, { raw: '1-2 me', ai: [], me: [1, 2] });
    assert.match(out.text(), /"seven" is not a number/);
    assert.strictEqual((out.text().match(/Pick \(e\.g\./g) || []).length, 2);
    assert.strictEqual(await coverage.askForPicks(5, ttyStream('\n'), sink()), null, 'Enter skips');
});

test('N1: stdin not a terminal -- nothing asked, gaps.json written, exit 0', async () => {
    const { repo, dir } = fixtureCapture('n1');
    const err = sink();
    const out = sink();
    const code = await coverage.main([dir], { stdin: pipeStream('1 ai\n'), stderr: err, stdout: out, env: {}, cwd: repo, readPages: withPage });
    assert.strictEqual(code, 0);
    assert.ok(!/Pick \(e\.g\./.test(err.text()), 'no prompt');
    const gaps = JSON.parse(fs.readFileSync(path.join(dir, 'gaps.json'), 'utf8'));
    assert.strictEqual(gaps.prompted, false);
    assert.strictEqual(gaps.picks, null);
    assert.strictEqual(gaps.notPromptedBecause, 'stdin is not a terminal');
    assert.match(err.text(), /Deepen what you did/);
    assert.match(err.text(), /Not asking for picks \(stdin is not a terminal\)/);
});

test('N2: CI set -- nothing asked, even at a terminal', async () => {
    const { repo, dir } = fixtureCapture('n2');
    const err = sink();
    const code = await coverage.main([dir], { stdin: ttyStream(), stderr: err, stdout: sink(), env: { CI: 'true' }, cwd: repo, readPages: noBrowser });
    assert.strictEqual(code, 0);
    assert.ok(!/Pick \(e\.g\./.test(err.text()));
    assert.strictEqual(JSON.parse(fs.readFileSync(path.join(dir, 'gaps.json'), 'utf8')).notPromptedBecause, 'CI is set');
    assert.strictEqual(coverage.whyNotInteractive({ isTTY: true }, { CI: 'false' }), null, 'CI=false is off');
});

test('N3: at a terminal, the pick is recorded in gaps.json with each item\'s title', async () => {
    const { repo, dir } = fixtureCapture('n3');
    const err = sink();
    const out = sink();
    const code = await coverage.main([dir], { stdin: ttyStream('1-2 ai 3 me\n'), stderr: err, stdout: out, env: {}, cwd: repo, readPages: withPage });
    assert.strictEqual(code, 0);
    const gaps = JSON.parse(fs.readFileSync(path.join(dir, 'gaps.json'), 'utf8'));
    assert.strictEqual(gaps.prompted, true);
    assert.strictEqual(gaps.picks.raw, '1-2 ai 3 me');
    assert.deepStrictEqual(gaps.picks.ai.map((p) => p.n), [1, 2]);
    assert.deepStrictEqual(gaps.picks.me, [{ n: 3, title: gaps.deepen[2].title }]);
    assert.strictEqual(gaps.picks.ai[0].title, gaps.deepen[0].title);
    const report = JSON.parse(out.text().trim());
    assert.strictEqual(report.prompted, true);
});

test('N4: as a process with stdin redirected -- exit 0, gaps.json, lists on stderr, no prompt', () => {
    const { repo, dir } = fixtureCapture('n4');
    const env = Object.assign({}, process.env);
    delete env.CI;
    const r = spawnSync(process.execPath, [coverageJs, dir], { cwd: repo, input: '1 ai\n', encoding: 'utf8', env, windowsHide: true });
    assert.strictEqual(r.status, 0, r.stderr);
    assert.ok(fs.existsSync(path.join(dir, 'gaps.json')));
    assert.match(r.stderr, /Deepen what you did/);
    assert.match(r.stderr, /The site was not read: no browser is answering/);
    assert.ok(!/Pick \(e\.g\./.test(r.stderr), 'no prompt');
    const report = JSON.parse(r.stdout.trim());
    assert.strictEqual(report.gapsPath, path.join(dir, 'gaps.json'));
    assert.strictEqual(report.prompted, false);
});

test('N5: not a capture -- exit 3, nothing written', async () => {
    const dir = scratch('n5');
    const err = sink();
    const code = await coverage.main([dir], { stdin: pipeStream(), stderr: err, stdout: sink(), env: {}, readPages: noBrowser });
    assert.strictEqual(code, 3);
    assert.match(err.text(), /no readable session\.json/);
    assert.ok(!fs.existsSync(path.join(dir, 'gaps.json')));
    assert.strictEqual(await coverage.main([], { stderr: sink(), stdout: sink() }), 2);
});

// ---------------------------------------------------------------------------
// B1 -- a real browser
// ---------------------------------------------------------------------------

function integrationRequired(ciValue) {
    if (ciValue === undefined || ciValue === null) return false;
    const value = String(ciValue).trim();
    if (!value) return false;
    return !/^(false|0)$/i.test(value);
}

function driverEnv() {
    const extra = process.env.HAR_CAPTURE_TEST_NODE_PATH;
    if (!extra) return process.env;
    const parts = [extra, process.env.NODE_PATH].filter(Boolean);
    return Object.assign({}, process.env, { NODE_PATH: parts.join(path.delimiter) });
}

const PAGE_HTML = `<!doctype html><html><head><title>Find flights</title></head><body>
<header><nav>
  <a href="/search">Flight search</a> <a href="/alerts">Price alerts</a>
  <a href="/privacy">Privacy policy</a> <a href="https://partner.elsewhere.test/cars">Car rental</a>
</nav></header>
<form>
  <label for="trip">Trip type</label>
  <select id="trip" name="tripType"><option value="ONE_WAY">One way</option><option value="ROUND_TRIP">Round trip</option></select>
  <fieldset><legend>Cabin</legend>
    <label><input type="radio" name="cabin" value="ECONOMY" checked> Economy</label>
    <label><input type="radio" name="cabin" value="BUSINESS"> Business</label>
  </fieldset>
  <label for="from">From</label><input id="from" name="from" type="text">
  <label for="email">Email</label><input id="email" name="email" type="email">
  <button type="button" onclick="window.__clicked = true">Search</button>
</form>
<script>
  document.getElementById('from').value = 'TYPEDVALUE';
  document.getElementById('email').value = 'person@example.test';
</script>
</body></html>`;

test('B1: a real browser -- the site is read with no click, no typed value, and the tab left open', async () => {
    const capture = require(path.join(__dirname, 'capture-har.js'));
    const env = driverEnv();
    const resolved = capture.resolvePlaywright({ env });
    const chrome = capture.findChromeExecutable();
    const blocker = !resolved.found ? 'the playwright module is not installed'
        : !chrome.path ? 'Google Chrome is not installed' : null;
    if (blocker) {
        if (integrationRequired(process.env.CI)) throw new Error(`B1 needs a browser in CI: ${blocker}`);
        skipped.push(`B1 (${blocker})`);
        return;
    }
    const playwright = require(resolved.path);

    const server = http.createServer((req, res) => {
        res.writeHead(200, { 'content-type': 'text/html' });
        res.end(PAGE_HTML);
    });
    await new Promise((r) => server.listen(0, '127.0.0.1', r));
    const site = '127.0.0.1';
    const pageUrl = `http://127.0.0.1:${server.address().port}/flights?ref=TOKENINQUERY`;

    const profileDir = scratch('b1-profile');
    const port = await capture.findFreePort(9600);
    const endpoint = `http://127.0.0.1:${port}`;
    const { child } = capture.launchNativeChrome({
        executable: chrome.path, profileDir, port,
        spawn: (exe, argv, opts) => spawn(exe, argv.filter((a) => a !== 'about:blank').concat(['--headless=new', 'about:blank']), opts)
    });
    try {
        let gone = false;
        child.once('exit', () => { gone = true; });
        const version = await capture.waitForCdp(endpoint, 60000, { stillStarting: () => !gone });
        assert.ok(version, `the fixture browser never opened ${endpoint}`);

        // The operator's tab, on the capture's site.
        const driver = await playwright.chromium.connectOverCDP(endpoint);
        const page = await driver.contexts()[0].newPage();
        await page.goto(pageUrl);

        // A generous attach bound: a cold CI runner is slower than the product's 10 s.
        const result = await coverage.readSitePages(endpoint, site, { playwright, connectTimeoutMs: 60000 });
        assert.strictEqual(result.read, true, result.note);
        assert.strictEqual(result.pages.length, 1);
        const shape = result.pages[0];
        assert.strictEqual(shape.path, '/flights', 'the path only -- never the query');
        const trip = shape.controls.find((c) => c.name === 'tripType');
        assert.ok(trip && trip.label === 'Trip type', JSON.stringify(shape.controls));
        assert.deepStrictEqual(trip.options.map((o) => o.value), ['ONE_WAY', 'ROUND_TRIP']);
        const cabin = shape.controls.find((c) => c.kind === 'choice' && c.name === 'cabin');
        assert.ok(cabin && cabin.label === 'Cabin');
        assert.deepStrictEqual(cabin.options.map((o) => o.value), ['ECONOMY', 'BUSINESS']);
        assert.ok(shape.controls.some((c) => c.kind === 'text' && c.name === 'from'), 'a free-text field is listed by its label');
        assert.ok(!shape.controls.some((c) => c.name === 'email'), 'a personal-data field is not listed');
        assert.ok(shape.nav.some((l) => l.label === 'Price alerts' && l.path === '/alerts'));

        const text = JSON.stringify(result);
        for (const value of ['TYPEDVALUE', 'person@example.test', 'TOKENINQUERY']) {
            assert.ok(!text.includes(value), `the read must not carry ${value}`);
        }

        // Read-only, and the pass detached: the operator's tab is still there,
        // untouched.
        assert.strictEqual(await page.evaluate(() => window.__clicked === true), false, 'nothing was clicked');
        assert.strictEqual(await page.evaluate(() => document.getElementById('from').value), 'TYPEDVALUE');
        assert.ok(driver.contexts()[0].pages().includes(page), 'the tab is still open');
        await driver.close();

        // And the whole pass over it: the navigation gap is reported.
        const gaps = coverage.buildGaps({ site, params: [], pages: result.pages, runRows: [
            { Action: 'get-api-search', Description: 'Search flights', Endpoints: ['127.0.0.1/api/search'] }] });
        assert.deepStrictEqual(gaps.other.map((i) => i.title), ['Price alerts']);
    } finally {
        child.kill();
        server.close();
    }
});

// ---------------------------------------------------------------------------

(async () => {
    let failed = 0;
    for (const { name, fn } of queued) {
        try {
            await fn();
            if (!skipped.some((s) => s.startsWith(name.split(':')[0]))) console.log(`ok   ${name}`);
        } catch (e) {
            failed++;
            console.log(`FAIL ${name}\n     ${e && e.stack || e}`);
        }
    }
    try { fs.rmSync(tmpRoot, { recursive: true, force: true }); } catch (e) { void e; }
    if (skipped.length) console.log(`skipped: ${skipped.join('; ')}`);
    console.log(failed ? `${failed} of ${queued.length} failed` : `all ${queued.length - skipped.length} passed`);
    process.exit(failed ? 1 : 0);
})();
