#!/usr/bin/env node
'use strict';

/**
 * coverage.js -- the coverage pass that runs after every capture (#306).
 *
 *     node coverage.js <capture directory>
 *
 * A capture records exactly what the operator did, and that is usually narrow:
 * "search one one-way flight to one city". Nothing after the catalogue said
 * what the capture MISSED, so gaps were found later, when a service built on
 * the capture could not do something. This pass says it at once, as two
 * numbered lists, and writes them to `gaps.json` in the capture's directory:
 *
 *   DEEPEN  variations of what was recorded -- the discovery checklist applied
 *           to every request parameter the capture observed and every form
 *           control on the pages the operator used: other values, other
 *           options, paging, error cases.
 *   OTHER   features of the site with no row in this run's catalogue or the
 *           host's committed one (docs/har-reference/<host>/catalogue.json).
 *
 * WHAT IT READS, AND WHAT IT NEVER READS. session.json (for the site, the
 * description and the browser endpoint), the catalogues, and the SCRUBBED
 * capture. Never raw.har, raw.ndjson or agent-stream.jsonl: those hold live
 * session cookies. Of the scrubbed capture only parameter NAMES and short,
 * enum-like values (`ONE_WAY`, `2`, `true`) are kept; anything longer -- an id,
 * a pseudonym, free text -- is reduced to the name.
 *
 * THE SITE ITSELF is read in the capture browser when it is still open
 * (-Browser Native and -Attach leave it running): the controls and the
 * navigation of every tab on the capture's site. READ-ONLY -- one evaluation
 * per tab that reads the DOM, no click, no navigation, no form input, and no
 * value anyone typed into a field. Then this process detaches, leaving the
 * browser and its tabs as they were. When no browser is answering, the pass
 * works from the catalogues and the observed parameters alone, and says so.
 *
 * ASKING. At a terminal the lists are followed by a prompt -- `1-8 ai 10 me`
 * -- and the picks are recorded in gaps.json for the follow-up capture to
 * consume. Without one (stdin redirected, CI set) nothing is asked: gaps.json
 * is written, the lists are printed, and the run exits 0.
 *
 * Human-facing lines go to stderr; stdout carries one line of JSON naming what
 * was written, for a front door to read.
 *
 * EXIT CODES: 0 written; 2 usage; 3 not a capture this pass can read.
 */

const fs = require('fs');
const path = require('path');
const readline = require('readline');
const { execFileSync } = require('child_process');

const { openHarDocument } = require(path.join(__dirname, '..', 'lib', 'har-stream.js'));
const nodeDep = require(path.join(__dirname, '..', 'lib', 'node-dependency.js'));
const store = require(path.join(__dirname, 'capture-store.js'));

const GAPS_FILE = 'gaps.json';
const GAPS_VERSION = 1;
const REFERENCE_DIR = path.join('docs', 'har-reference');

// How many of each the lists hold, so a busy site cannot bury the prompt.
const MAX_PARAMETER_ITEMS = 12;
const MAX_CONTROL_ITEMS = 12;
const MAX_OTHER_ITEMS = 20;
const MAX_VALUES_SHOWN = 6;

// How long the open browser gets, in all, before the pass goes on without it.
const PROBE_TIMEOUT_MS = 1500;
const CONNECT_TIMEOUT_MS = 10000;
const PAGE_READ_TIMEOUT_MS = 3000;

// ---------------------------------------------------------------------------
// Small helpers
// ---------------------------------------------------------------------------

function readJson(file) {
    try { return JSON.parse(fs.readFileSync(file, 'utf8')); } catch (e) { void e; return null; }
}

/** The capture's site: its host without a leading www. -- the recorder's rule. */
function siteOf(uri) {
    let host;
    try { host = new URL(uri).hostname.toLowerCase(); } catch (e) { void e; return null; }
    if (!host) return null;
    return host.startsWith('www.') ? host.slice(4) : host;
}

function hostnameOf(uri) {
    try { return new URL(uri).hostname.toLowerCase(); } catch (e) { void e; return null; }
}

function onSite(site, hostOrUrl) {
    if (!site || !hostOrUrl) return false;
    let host = String(hostOrUrl).toLowerCase();
    if (host.includes('://')) host = hostnameOf(host);
    if (!host) return false;
    host = host.replace(/:\d+$/, '');
    return host === site || host.endsWith(`.${site}`);
}

/** CI is set to something other than an explicit "off". */
function ciEnvironment(env) {
    const value = env && env.CI !== undefined && env.CI !== null ? String(env.CI).trim() : '';
    return value !== '' && !/^(false|0|no)$/i.test(value);
}

// ---------------------------------------------------------------------------
// Observed request parameters, from the SCRUBBED capture
// ---------------------------------------------------------------------------

// Parameters that vary on every request, or carry a credential, and say nothing
// about what the operator chose. A list of names rather than a judgement about
// values, so a credential-shaped value is never even looked at.
const NOISE_NAME = /^(_|cb|ts|t|v|ver|rnd|rand|random|callback|jsonp|nonce|_ga|_gl|_gid|gclid|fbclid|msclkid|dclid|yclid|cachebuster|cache_buster|timestamp|time|now|requestid|request_id|traceid|trace_id|correlationid|correlation_id|spanid|sessionid|session_id|sid|uid|deviceid|device_id|visitorid|visitor_id|clientid|client_id|pageid|page_id|viewid|view_id)$/i;
const NOISE_PART = /(utm_|token|csrf|xsrf|secret|password|passwd|auth|apikey|api_key|signature|sig$|cookie|bearer|session|fingerprint|captcha|recaptcha|nonce)/i;

const STATIC_PATH = /\.(js|mjs|css|map|png|jpe?g|gif|webp|avif|svg|ico|bmp|woff2?|ttf|otf|eot|mp4|webm|mp3|wav|m4a|pdf|zip|wasm)$/i;

function isNoiseName(name) {
    const leaf = String(name).split('.').pop();
    return !leaf || NOISE_NAME.test(leaf) || NOISE_PART.test(name) || leaf.length > 40;
}

/**
 * A value short and plain enough to be a CHOICE -- an enum member, a small
 * count, a flag -- rather than an identifier, a pseudonym or free text. Only
 * these are kept; anything else is reduced to the parameter's name.
 */
function choiceValue(value) {
    if (typeof value === 'boolean') return String(value);
    if (typeof value === 'number') return Number.isInteger(value) && value >= 0 && value <= 99 ? String(value) : null;
    if (typeof value !== 'string') return null;
    const v = value.trim();
    if (/^(true|false)$/i.test(v)) return v.toLowerCase();
    if (/^\d{1,2}$/.test(v)) return v;
    // A letter first, then up to 24 word characters. Mixed digits and letters
    // in a long run read as an id, so they are left out.
    if (!/^[A-Za-z][A-Za-z0-9_.-]{0,23}$/.test(v)) return null;
    if ((v.match(/\d/g) || []).length > 3) return null;
    return v;
}

function isApiEntry(entry, url) {
    if (STATIC_PATH.test(url.pathname)) return false;
    const method = String(entry.request && entry.request.method || 'GET').toUpperCase();
    if (method !== 'GET') return true;
    const kind = String(entry._resourceType || '').toLowerCase();
    if (kind === 'xhr' || kind === 'fetch') return true;
    const mime = String(entry.response && entry.response.content && entry.response.content.mimeType || '').toLowerCase();
    return /json|xml|graphql/.test(mime);
}

/** Scalar fields of a JSON body, two levels deep, as dotted names. */
function jsonScalars(value, prefix, out, depth) {
    if (out.length >= 60 || value === null || value === undefined) return;
    if (Array.isArray(value)) {
        if (value.length && typeof value[0] === 'object') jsonScalars(value[0], prefix, out, depth);
        else for (const v of value.slice(0, 5)) out.push([prefix, v]);
        return;
    }
    if (typeof value === 'object') {
        if (depth >= 2) return;
        for (const [k, v] of Object.entries(value)) {
            jsonScalars(v, prefix ? `${prefix}.${k}` : k, out, depth + 1);
        }
        return;
    }
    if (prefix) out.push([prefix, value]);
}

function bodyParameters(postData) {
    if (!postData) return [];
    const out = [];
    if (Array.isArray(postData.params) && postData.params.length) {
        for (const p of postData.params) if (p && p.name) out.push([p.name, p.value]);
        return out;
    }
    const text = typeof postData.text === 'string' ? postData.text : '';
    if (!text) return out;
    const mime = String(postData.mimeType || '').toLowerCase();
    if (mime.includes('json') || /^\s*[[{]/.test(text)) {
        try { jsonScalars(JSON.parse(text), '', out, 0); } catch (e) { void e; }
        return out;
    }
    if (mime.includes('x-www-form-urlencoded')) {
        for (const [k, v] of new URLSearchParams(text)) out.push([k, v]);
    }
    return out;
}

/**
 * Every request parameter the capture sent to its own site's API: name, where
 * it was (query or body), the choice-like values seen, and how often.
 */
function observedParameters(scrubbedPath, site) {
    const found = new Map();
    const note = (name, where, value, endpoint) => {
        if (!name || isNoiseName(name)) return;
        const key = name.toLowerCase();
        let p = found.get(key);
        if (!p) {
            p = { name, where, count: 0, values: new Set(), opaque: 0, endpoints: new Set() };
            found.set(key, p);
        }
        p.count++;
        p.endpoints.add(endpoint);
        const choice = choiceValue(value);
        if (choice === null) p.opaque++;
        else if (p.values.size < 20) p.values.add(choice);
    };
    const doc = openHarDocument(scrubbedPath);
    for (const entry of doc.entries()) {
        let url;
        try { url = new URL(entry.request.url); } catch (e) { void e; continue; }
        if (!onSite(site, url.hostname) || !isApiEntry(entry, url)) continue;
        const endpoint = `${String(entry.request.method || 'GET').toUpperCase()} ${url.pathname}`;
        for (const [k, v] of url.searchParams) note(k, 'query', v, endpoint);
        for (const [k, v] of bodyParameters(entry.request.postData)) note(k, 'body', v, endpoint);
    }
    return [...found.values()]
        .map((p) => ({
            name: p.name, where: p.where, count: p.count,
            values: [...p.values], opaque: p.opaque > 0, endpoints: [...p.endpoints].slice(0, 5)
        }))
        .sort((a, b) => b.count - a.count || a.name.localeCompare(b.name));
}

// ---------------------------------------------------------------------------
// The site, read in the capture browser that is still open -- READ-ONLY
// ---------------------------------------------------------------------------

/**
 * Runs inside each page. Reads the DOM and returns labels, names and the
 * options of choice controls. It never reads `.value` of a field a person
 * types into, never clicks, never focuses, never navigates.
 */
/* istanbul ignore next -- runs in the browser */
function extractPageShape() {
    const clean = (s) => String(s || '').replace(/\s+/g, ' ').trim().slice(0, 80);
    const labelOf = (el) => {
        const aria = el.getAttribute('aria-label');
        if (clean(aria)) return clean(aria);
        const by = el.getAttribute('aria-labelledby');
        if (by) {
            const t = by.split(/\s+/).map((id) => document.getElementById(id))
                .filter(Boolean).map((e) => e.textContent).join(' ');
            if (clean(t)) return clean(t);
        }
        if (el.labels && el.labels.length && clean(el.labels[0].textContent)) return clean(el.labels[0].textContent);
        if (clean(el.getAttribute('placeholder'))) return clean(el.getAttribute('placeholder'));
        return clean(el.getAttribute('name') || el.id || '');
    };
    // A control that holds the person's own data -- saved cards, travellers,
    // addresses -- is not a variation to try, and its options are account data.
    const personal = /(name|email|tel|phone|address|postal|zip|cc-|card|payment|wallet|saved|travel+er|birth|bday|password|username|one-time|account|profile)/i;
    const controls = [];
    for (const s of document.querySelectorAll('select')) {
        if (personal.test(`${s.getAttribute('autocomplete') || ''} ${s.getAttribute('name') || ''} ${s.id} ${labelOf(s)}`)) continue;
        controls.push({
            kind: 'select', name: s.getAttribute('name') || s.id || null, label: labelOf(s),
            options: Array.from(s.options).slice(0, 40).map((o) => ({ label: clean(o.textContent), value: clean(o.getAttribute('value') ?? o.textContent) }))
        });
    }
    const radios = new Map();
    for (const r of document.querySelectorAll('input[type=radio]')) {
        const name = r.getAttribute('name') || r.id || '';
        if (!radios.has(name)) {
            const legend = r.closest('fieldset') && r.closest('fieldset').querySelector('legend');
            const group = r.closest('[role=radiogroup]');
            radios.set(name, {
                kind: 'choice', name: name || null,
                label: clean(legend && legend.textContent) || (group && labelOf(group)) || name,
                options: []
            });
        }
        radios.get(name).options.push({ label: labelOf(r), value: clean(r.getAttribute('value')) });
    }
    for (const group of radios.values()) {
        if (!personal.test(`${group.name || ''} ${group.label || ''}`)) controls.push(group);
    }
    for (const group of document.querySelectorAll('[role=radiogroup],[role=tablist]')) {
        if (group.querySelector('input[type=radio]')) continue;
        const items = group.querySelectorAll('[role=radio],[role=tab]');
        if (!items.length) continue;
        controls.push({
            kind: 'choice', name: group.id || null, label: labelOf(group),
            options: Array.from(items).slice(0, 40).map((i) => ({ label: clean(i.getAttribute('aria-label') || i.textContent), value: null }))
        });
    }
    for (const el of document.querySelectorAll('input')) {
        const type = (el.getAttribute('type') || 'text').toLowerCase();
        const auto = el.getAttribute('autocomplete') || '';
        const name = el.getAttribute('name') || el.id || null;
        let kind = null;
        if (type === 'checkbox') kind = 'toggle';
        else if (['date', 'datetime-local', 'month', 'week', 'time'].includes(type)) kind = 'date';
        else if (type === 'number' || type === 'range') kind = 'count';
        else if ((type === 'text' || type === 'search') && !personal.test(`${auto} ${name || ''}`)) kind = 'text';
        if (!kind) continue;
        controls.push({ kind, name, label: labelOf(el), options: [] });
    }
    const nav = [];
    const links = document.querySelectorAll(
        'nav a[href], header a[href], footer a[href], [role=navigation] a[href], [role=menu] a[href], a[role=menuitem][href]');
    for (const a of links) {
        if (nav.length >= 300) break;
        let u;
        try { u = new URL(a.getAttribute('href'), location.href); } catch (e) { continue; }
        if (!/^https?:$/.test(u.protocol)) continue;
        nav.push({ label: clean(a.getAttribute('aria-label') || a.textContent), host: u.hostname, path: u.pathname });
    }
    return { path: location.pathname, title: clean(document.title), controls: controls.slice(0, 150), nav };
}

function withTimeout(promise, ms, what) {
    let timer;
    return Promise.race([
        promise,
        new Promise((resolve, reject) => {
            timer = setTimeout(() => reject(new Error(`${what} took longer than ${ms} ms`)), ms);
        })
    ]).finally(() => clearTimeout(timer));
}

/** Is `endpoint` a browser on THIS machine? Only those are ever contacted. */
function isLoopbackEndpoint(endpoint) {
    let host = null;
    try { host = new URL(endpoint).hostname.replace(/^\[|\]$/g, ''); } catch (e) { void e; }
    return ['127.0.0.1', 'localhost', '::1'].includes(host);
}

async function browserAnswers(endpoint) {
    try {
        const controller = new AbortController();
        const timer = setTimeout(() => controller.abort(), PROBE_TIMEOUT_MS);
        const res = await fetch(`${endpoint}/json/version`, { signal: controller.signal });
        clearTimeout(timer);
        return res.ok;
    } catch (e) { void e; return false; }
}

/**
 * The pages of the capture's site open in the capture browser, read once each.
 * Returns { read, endpoint, pages, note }. Never throws: a browser that is not
 * there is a fact to report, not a failure of the pass.
 */
async function readSitePages(endpoint, site, opts = {}) {
    if (!endpoint) {
        return { read: false, endpoint: null, pages: [], note: 'the capture records no browser endpoint' };
    }
    // LOOPBACK ONLY. The endpoint comes from session.json, and the capture
    // browser is always on this machine; anything else is not that browser.
    if (!isLoopbackEndpoint(endpoint)) {
        return { read: false, endpoint, pages: [], note: `${endpoint} is not a browser on this machine, so it was not read` };
    }
    if (!(await browserAnswers(endpoint))) {
        return {
            read: false, endpoint, pages: [],
            note: `no browser is answering at ${endpoint} -- it was closed when the recording ended`
        };
    }
    let playwright = opts.playwright;
    if (!playwright) {
        const resolved = nodeDep.resolvePlaywright({ toolDir: __dirname, env: opts.env });
        if (!resolved.found) {
            return { read: false, endpoint, pages: [], note: 'the playwright module is not installed, so the open browser could not be read' };
        }
        playwright = require(resolved.path);
    }
    let browser = null;
    const pages = [];
    try {
        // Bounded twice: Playwright's own timeout, and ours. An attach that
        // completes after ours gave up is detached at once, or its open socket
        // would keep this process -- and the capture waiting on it -- alive.
        const bound = opts.connectTimeoutMs || CONNECT_TIMEOUT_MS;
        const connecting = playwright.chromium.connectOverCDP(endpoint, { timeout: bound });
        try {
            browser = await withTimeout(connecting, bound + 1000, 'attaching to the browser');
        } catch (e) {
            connecting.then((late) => late.close()).catch(() => {});
            throw e;
        }
        for (const context of browser.contexts()) {
            for (const page of context.pages()) {
                if (!onSite(site, page.url())) continue;
                try {
                    pages.push(await withTimeout(page.evaluate(extractPageShape), PAGE_READ_TIMEOUT_MS, 'reading a page'));
                } catch (e) { void e; }
            }
        }
    } catch (e) {
        return { read: false, endpoint, pages: [], note: `the browser at ${endpoint} could not be read: ${e.message}` };
    } finally {
        // DETACH, never close: on a CDP connection close() disconnects and
        // leaves the browser, its window and its tabs exactly as they were.
        if (browser) await browser.close().catch(() => {});
    }
    if (!pages.length) {
        return { read: false, endpoint, pages, note: `the browser at ${endpoint} has no tab open on ${site}` };
    }
    return { read: true, endpoint, pages, note: `read ${pages.length} tab(s) on ${site} in the browser at ${endpoint}` };
}

// ---------------------------------------------------------------------------
// The two lists
// ---------------------------------------------------------------------------

const STOP_WORDS = new Set(['the', 'and', 'for', 'your', 'our', 'with', 'all', 'you', 'my', 'new', 'more',
    'get', 'see', 'view', 'page', 'here', 'now', 'out', 'about']);

// Links that are not features of the site: legal, corporate and account
// boilerplate every site carries.
const BOILERPLATE = /^(home|sign ?in|log ?in|sign ?up|register|log ?out|sign ?out|privacy|privacy policy|terms|terms of (use|service)|cookies?( policy| settings| preferences)?|accessibility|sitemap|site map|careers|jobs|press|newsroom|investors?|contact( us)?|about( us)?|legal|help|support|faq|skip to (main )?content|menu|close|back|english|language)$/i;

// A signed-in header greets the person by name ("Hi, Jo"); that is not a feature.
const GREETING = /^(hi|hello|hey|welcome)\b|'s (account|profile|trips)$/i;

function tokens(text) {
    return String(text || '')
        .replace(/([a-z])([A-Z])/g, '$1 $2')
        .toLowerCase()
        .split(/[^a-z0-9]+/)
        .filter((w) => w.length >= 3 && !STOP_WORDS.has(w) && !/^\d+$/.test(w))
        .map((w) => (w.length > 3 && w.endsWith('s') ? w.slice(0, -1) : w));
}

function rowTokens(rows) {
    const set = new Set();
    for (const r of rows) {
        if (!r || typeof r !== 'object') continue;
        for (const t of tokens(r.Action)) set.add(t);
        for (const t of tokens(r.Description)) set.add(t);
        for (const e of Array.isArray(r.Endpoints) ? r.Endpoints : []) for (const t of tokens(e)) set.add(t);
    }
    return set;
}

function covered(words, known) {
    return words.length > 0 && words.every((w) => known.has(w));
}

function sameName(a, b) {
    if (!a || !b) return false;
    const norm = (s) => String(s).toLowerCase().split('.').pop().replace(/[^a-z0-9]/g, '');
    return norm(a) === norm(b);
}

function listed(values) {
    const shown = values.slice(0, MAX_VALUES_SHOWN);
    return shown.join(', ') + (values.length > shown.length ? `, +${values.length - shown.length} more` : '');
}

/**
 * A page label short and plain enough to be a choice ("Round trip", "Economy")
 * rather than account data ("Visa ending 1234", "jo@example.test").
 */
function choiceLabel(label) {
    const v = String(label || '').trim();
    if (!v || v.length > 30 || /@/.test(v) || /\d{3,}/.test(v)) return null;
    return v;
}

/**
 * One control per kind/name/label across every page read. The page is LIVE,
 * not scrubbed, so its option values pass the same test request values do,
 * and a label that is not choice-like is dropped.
 */
function mergeControls(pages) {
    const seen = new Map();
    for (const page of pages) {
        for (const c of page.controls || []) {
            const key = `${c.kind}|${c.name || ''}|${c.label || ''}`.toLowerCase();
            if (seen.has(key)) continue;
            // An option whose LABEL is account data ("Visa ending 4242") is
            // dropped whole: its value is that account's id, however short.
            const options = (c.options || [])
                .filter((o) => o && (!String(o.label || '').trim() || choiceLabel(o.label)))
                .map((o) => ({ label: choiceLabel(o.label), value: choiceValue(o.value) }))
                .filter((o) => o.label || o.value);
            seen.set(key, { ...c, label: choiceLabel(c.label) || choiceLabel(c.name), options });
        }
    }
    return [...seen.values()];
}

function controlTitle(c) {
    const label = c.label || c.name || 'an unnamed control';
    switch (c.kind) {
        case 'select':
        case 'choice': return `Every option of "${label}"`;
        case 'toggle': return `"${label}" on and off`;
        case 'date': return `Different dates for "${label}"`;
        case 'count': return `Different counts for "${label}"`;
        default: return `Different values for "${label}"`;
    }
}

/**
 * The two lists, numbered as one sequence: deepen first, then other.
 *
 * Pure -- everything it knows is in `input`, so the behaviour is testable on an
 * invented capture with no browser at all.
 */
function buildGaps(input) {
    const params = input.params || [];
    const pages = input.pages || [];
    const runRows = input.runRows || [];
    const hostRows = input.hostRows || [];
    const controls = mergeControls(pages);
    const deepen = [];
    const matched = new Set();

    for (const p of params.slice(0, MAX_PARAMETER_ITEMS)) {
        const control = controls.find((c) => sameName(c.name, p.name) || sameName(c.label, p.name));
        if (control) matched.add(control);
        const options = control ? control.options.map((o) => o.value || o.label).filter(Boolean) : [];
        const unseen = options.filter((o) => !p.values.some((v) => v.toLowerCase() === String(o).toLowerCase()));
        let title;
        let detail;
        if (control && unseen.length) {
            title = `Every option of ${p.name}`;
            detail = `seen ${p.values.length ? listed(p.values) : 'one value'}; the page also offers ${listed(unseen)}`;
        } else if (p.values.length && p.values.every((v) => /^(true|false)$/.test(v))) {
            title = `${p.name} on and off`;
            detail = `seen ${listed(p.values)}`;
        } else if (p.values.length && p.values.every((v) => /^\d+$/.test(v))) {
            title = `Other counts for ${p.name}`;
            detail = `seen ${listed(p.values)}`;
        } else if (p.values.length) {
            title = `Other values of ${p.name}`;
            detail = `seen ${listed(p.values)}`;
        } else {
            title = `Other values of ${p.name}`;
            detail = 'seen only values that are ids or free text';
        }
        deepen.push({
            title, basis: 'parameter', detail, parameter: p.name, where: p.where,
            observed: p.values, options: unseen, endpoints: p.endpoints
        });
    }

    let controlItems = 0;
    for (const c of controls) {
        if (matched.has(c) || controlItems >= MAX_CONTROL_ITEMS) continue;
        if ((c.kind === 'select' || c.kind === 'choice') && c.options.length < 2) continue;
        if (!c.label && !c.name) continue;
        controlItems++;
        const options = c.options.map((o) => o.label || o.value).filter(Boolean);
        deepen.push({
            title: controlTitle(c), basis: 'control',
            detail: options.length ? `the page offers ${listed(options)}; no request carried it` : 'on the page; no request carried it',
            control: c.name || c.label, controlKind: c.kind || null, label: c.label || c.name || null, options
        });
    }

    // The discovery checklist's standing items: what a capture of one happy
    // path almost never reaches on its own.
    const checklist = [
        ['Filters, sorting and paging of the results', 'every filter and sort the results offer, and the next page'],
        ['Detail and breakdown pages', 'the per-result detail view and the price or fee breakdown behind it'],
        ['Error cases', 'no availability, an invalid input, a date in the past, an out-of-range count'],
        ['Guest vs signed in', 'prices, availability and offers often differ, and the difference is part of the API']
    ];
    for (const [title, detail] of checklist) deepen.push({ title, basis: 'checklist', detail });

    const known = rowTokens([...runRows, ...hostRows]);
    const other = [];
    const seenLabels = new Set();
    for (const page of pages) {
        for (const link of page.nav || []) {
            if (other.length >= MAX_OTHER_ITEMS) break;
            const label = String(link.label || '').trim();
            if (!label || label.length > 40 || /@|\d{3,}/.test(label) || BOILERPLATE.test(label) || GREETING.test(label)) continue;
            if (!onSite(input.site, link.host)) continue;
            const key = label.toLowerCase();
            if (seenLabels.has(key)) continue;
            seenLabels.add(key);
            const labelWords = tokens(label);
            if (!labelWords.length) continue;
            const pathWords = tokens((link.path || '').split('/').filter(Boolean).pop() || '');
            if (covered(labelWords, known) || covered(pathWords, known)) continue;
            other.push({ title: label, basis: 'navigation', path: link.path || null, host: link.host || null });
        }
    }

    let n = 0;
    for (const item of deepen) item.n = ++n;
    for (const item of other) item.n = ++n;
    return { deepen, other };
}

// ---------------------------------------------------------------------------
// Picks: "1-8 ai 10 me"
// ---------------------------------------------------------------------------

/**
 * Reads a pick. Numbers and ranges collect until `ai` or `me` claims them;
 * numbers with no owner after them go to `ai`. Returns { ai, me, errors }.
 */
function parsePicks(text, max) {
    const ai = [];
    const me = [];
    const errors = [];
    const owner = new Map();
    let pending = [];
    const claim = (who) => {
        for (const n of pending) {
            if (owner.has(n)) { errors.push(`${n} is listed twice`); continue; }
            owner.set(n, who);
            (who === 'ai' ? ai : me).push(n);
        }
        pending = [];
    };
    for (const raw of String(text || '').split(/[\s,]+/).filter(Boolean)) {
        const token = raw.toLowerCase();
        if (token === 'ai' || token === 'me') { claim(token); continue; }
        const range = /^(\d+)(?:-(\d+))?$/.exec(token);
        if (!range) { errors.push(`"${raw}" is not a number, a range, "ai" or "me"`); continue; }
        const from = Number(range[1]);
        const to = range[2] === undefined ? from : Number(range[2]);
        if (to < from) { errors.push(`${raw} runs backwards`); continue; }
        for (let k = from; k <= to; k++) {
            if (k < 1 || k > max) { errors.push(`${k} is not on the list (1-${max})`); break; }
            pending.push(k);
        }
    }
    claim('ai');
    ai.sort((a, b) => a - b);
    me.sort((a, b) => a - b);
    return { ai, me, errors };
}

function formatLists(gaps) {
    const lines = [];
    const describe = gaps.capture.describe ? ` (${gaps.capture.describe})` : '';
    lines.push(`Deepen what you did${describe}:`);
    for (const item of gaps.deepen) lines.push(`  ${String(item.n).padStart(2)}. ${item.title}${item.detail ? ` -- ${item.detail}` : ''}`);
    lines.push('Other features on this site:');
    if (gaps.other.length) {
        for (const item of gaps.other) lines.push(`  ${String(item.n).padStart(2)}. ${item.title}${item.path ? `  (${item.path})` : ''}`);
    } else {
        lines.push(gaps.sources.browser.read
            ? '  none found -- every feature in the site\'s navigation has a catalogue row'
            : '  not looked for -- the site itself could not be read (see below)');
    }
    return lines;
}

const PICK_PROMPT = 'Pick (e.g. "1-8 ai  10 me"; numbers alone mean ai), or Enter to skip: ';

/**
 * Asks for picks on `input`, writing to `output`. Re-asks on a pick it cannot
 * read, three times at most. Resolves { raw, ai, me } or null for a skip.
 */
async function askForPicks(max, input, output) {
    const rl = readline.createInterface({ input, output, terminal: false });
    const lines = rl[Symbol.asyncIterator]();
    try {
        for (let attempt = 0; attempt < 3; attempt++) {
            output.write(PICK_PROMPT);
            const next = await lines.next();
            if (next.done) return null;
            const raw = String(next.value).trim();
            if (!raw) return null;
            const parsed = parsePicks(raw, max);
            if (!parsed.errors.length) return { raw, ai: parsed.ai, me: parsed.me };
            output.write(`  ${parsed.errors.join('; ')}\n`);
        }
        output.write('  no pick recorded.\n');
        return null;
    } finally {
        rl.close();
    }
}

// ---------------------------------------------------------------------------
// The pass
// ---------------------------------------------------------------------------

function gitTopLevel(dir) {
    try {
        return execFileSync('git', ['rev-parse', '--show-toplevel'], {
            cwd: dir, encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'], windowsHide: true
        }).trim() || null;
    } catch (e) { void e; return null; }
}

/** The folder that holds the capture's .har-captures, or null. */
function storeRootOf(dir) {
    let d = path.resolve(dir);
    for (;;) {
        if (path.basename(d) === store.CAPTURES_DIR) return path.dirname(d);
        const up = path.dirname(d);
        if (up === d) return null;
        d = up;
    }
}

/** The host's committed catalogue: the working tree here first, then the store's. */
function findHostCatalogue(hostname, dir, cwd) {
    if (!hostname) return null;
    const roots = [];
    for (const r of [gitTopLevel(cwd), gitTopLevel(dir), storeRootOf(dir)]) {
        if (r && !roots.some((x) => path.resolve(x) === path.resolve(r))) roots.push(r);
    }
    for (const root of roots) {
        const file = path.join(root, REFERENCE_DIR, hostname, store.CATALOGUE_FILE);
        if (fs.existsSync(file)) return file;
    }
    return null;
}

/**
 * Computes the lists for one capture and writes gaps.json. Asks nothing.
 *
 * `opts.readPages(endpoint, site)` replaces the browser read -- the seam the
 * tests use to hand it an invented page.
 */
async function runCoverage(dir, opts = {}) {
    const sessionPath = path.join(dir, store.SESSION_FILE);
    const session = readJson(sessionPath);
    if (!session || typeof session !== 'object' || Array.isArray(session)) {
        return { error: `${dir} has no readable ${store.SESSION_FILE}, so it is not a capture this pass can read.` };
    }
    const site = siteOf(session.uri);
    if (!site) return { error: `${dir}: ${store.SESSION_FILE} names no site this pass can read.` };

    const runCatalogue = store.catalogueFile(session, dir);
    const runRows = (runCatalogue && readJson(runCatalogue)) || [];
    const hostCatalogue = findHostCatalogue(hostnameOf(session.uri), dir, opts.cwd || process.cwd());
    const hostRows = (hostCatalogue && readJson(hostCatalogue)) || [];

    const scrubbed = path.join(dir, store.SCRUBBED_HAR);
    let params = [];
    let paramsNote = null;
    if (fs.existsSync(scrubbed)) {
        try { params = observedParameters(scrubbed, site); } catch (e) { paramsNote = `the scrubbed capture could not be read: ${e.message}`; }
    } else {
        paramsNote = 'there is no scrubbed capture, so no request parameters were read';
    }

    const readPages = opts.readPages || ((endpoint, s) => readSitePages(endpoint, s, { env: opts.env }));
    const browser = await readPages(session.cdpEndpoint || null, site);

    const lists = buildGaps({
        site, params, pages: browser.pages || [],
        runRows: Array.isArray(runRows) ? runRows : [], hostRows: Array.isArray(hostRows) ? hostRows : []
    });
    const gaps = {
        version: GAPS_VERSION,
        generatedUtc: (opts.now || new Date()).toISOString(),
        capture: {
            site,
            stamp: path.basename(dir),
            captureId: session.captureId || null,
            describe: session.describe || null
        },
        sources: {
            runCatalogue: runCatalogue || null,
            hostCatalogue,
            observedParameters: paramsNote ? null : store.SCRUBBED_HAR,
            observedParametersNote: paramsNote,
            browser: { read: !!browser.read, endpoint: browser.endpoint || null, pages: (browser.pages || []).length, note: browser.note || null }
        },
        deepen: lists.deepen,
        other: lists.other,
        prompted: false,
        notPromptedBecause: null,
        picks: null,
        earlierPicks: []
    };
    const gapsPath = path.join(dir, GAPS_FILE);
    // PICKS ARE NEVER LOST TO A RE-RUN. A person's earlier picks are carried
    // forward, with the titles they picked -- the numbers belong to the list
    // they were picked from, which this run may number differently.
    const prior = readJson(gapsPath);
    if (prior && typeof prior === 'object') {
        if (Array.isArray(prior.earlierPicks)) gaps.earlierPicks.push(...prior.earlierPicks);
        if (prior.picks) gaps.earlierPicks.push(Object.assign({ listGeneratedUtc: prior.generatedUtc || null }, prior.picks));
    }
    fs.writeFileSync(gapsPath, JSON.stringify(gaps, null, 2) + '\n', 'utf8');
    return { gaps, gapsPath };
}

function recordPicks(gapsPath, gaps, picks, now) {
    const byNumber = new Map([...gaps.deepen, ...gaps.other].map((i) => [i.n, i.title]));
    gaps.prompted = true;
    gaps.picks = picks ? {
        raw: picks.raw,
        ai: picks.ai.map((n) => ({ n, title: byNumber.get(n) })),
        me: picks.me.map((n) => ({ n, title: byNumber.get(n) })),
        pickedUtc: (now || new Date()).toISOString()
    } : null;
    fs.writeFileSync(gapsPath, JSON.stringify(gaps, null, 2) + '\n', 'utf8');
}

/** Why nothing is asked, or null when a person can answer. */
function whyNotInteractive(stdin, env) {
    if (ciEnvironment(env)) return 'CI is set';
    if (!stdin || !stdin.isTTY) return 'stdin is not a terminal';
    return null;
}

async function main(argv, io = {}) {
    const stdin = io.stdin || process.stdin;
    const stderr = io.stderr || process.stderr;
    const stdout = io.stdout || process.stdout;
    const env = io.env || process.env;
    const dir = argv[0];
    if (!dir || argv.length > 1) {
        stderr.write('usage: node coverage.js <capture directory>\n');
        return 2;
    }
    const result = await runCoverage(path.resolve(dir), { cwd: io.cwd, env, readPages: io.readPages });
    if (result.error) {
        stderr.write(`coverage: ${result.error}\n`);
        return 3;
    }
    const { gaps, gapsPath } = result;
    stderr.write('\n' + formatLists(gaps).join('\n') + '\n');
    if (!gaps.sources.browser.read) {
        stderr.write(`  The site was not read: ${gaps.sources.browser.note}. These lists come from the catalogues ` +
            'and the observed request parameters alone.\n');
    }
    if (gaps.sources.observedParametersNote) stderr.write(`  ${gaps.sources.observedParametersNote}.\n`);

    const why = whyNotInteractive(stdin, env);
    if (why) {
        gaps.notPromptedBecause = why;
        fs.writeFileSync(gapsPath, JSON.stringify(gaps, null, 2) + '\n', 'utf8');
        stderr.write(`Not asking for picks (${why}). The lists are in ${gapsPath}\n`);
    } else {
        const picks = await askForPicks(gaps.deepen.length + gaps.other.length, stdin, stderr);
        recordPicks(gapsPath, gaps, picks);
        stderr.write(picks
            ? `Recorded: ai ${picks.ai.join(' ') || '-'}; me ${picks.me.join(' ') || '-'} -- in ${gapsPath}\n`
            : `Skipped. The lists are in ${gapsPath}\n`);
    }
    const line = JSON.stringify({
        gapsPath, deepen: gaps.deepen.length, other: gaps.other.length,
        browserRead: gaps.sources.browser.read, prompted: gaps.prompted, picks: gaps.picks
    }) + '\n';
    // Flushed before returning: the caller exits the process straight after.
    await new Promise((resolve) => stdout.write(line, resolve));
    return 0;
}

module.exports = {
    GAPS_FILE,
    siteOf,
    onSite,
    choiceValue,
    isNoiseName,
    observedParameters,
    extractPageShape,
    readSitePages,
    isLoopbackEndpoint,
    browserAnswers,
    buildGaps,
    parsePicks,
    formatLists,
    askForPicks,
    runCoverage,
    recordPicks,
    whyNotInteractive,
    findHostCatalogue,
    main
};

if (require.main === module) {
    // process.exit, not exitCode: a handle something left open (a browser
    // socket) must not keep the pass -- and the capture behind it -- running.
    main(process.argv.slice(2)).then((code) => process.exit(code), (e) => {
        process.stderr.write(`coverage: ${e && e.stack || e}\n`);
        process.exit(1);
    });
}
