#!/usr/bin/env node
// Behavior tests for "a CSRF token carried in a form body is cookie+csrf"
// (issue #268).
//
// detect-auth.js keyed cookie+csrf only on request HEADERS (X-CSRF-Token,
// X-Requested-With, ...). Google's WIZ `batchexecute` endpoint sends its XSRF
// token as the urlencoded form field `at`, so the capture classified as plain
// `cookie` and a generated client would omit the token.
//
// Every value below is made up. Zero-dep, runs with `node <this file>`.

'use strict';

const assert = require('assert');
const path = require('path');

const { classifyAuth } = require(path.join(__dirname, 'detect-auth.js'));

const FORM = 'application/x-www-form-urlencoded;charset=UTF-8';

function harOf(...entries) {
  return { log: { version: '1.2', entries } };
}

function signInEntry() {
  return {
    request: { method: 'GET', url: 'https://example.test/', headers: [] },
    response: { status: 200, headers: [{ name: 'Set-Cookie', value: 'SID=fake-session; Path=/' }] },
  };
}

function formPost(url, text, params) {
  const postData = { mimeType: FORM };
  if (text !== undefined) postData.text = text;
  if (params) postData.params = params;
  return {
    request: {
      method: 'POST',
      url,
      headers: [{ name: 'Content-Type', value: FORM }],
      postData,
    },
    response: { status: 200, headers: [] },
  };
}

const BATCH_URL = 'https://example.test/_/Svc/data/batchexecute?rpcids=abc123&rt=c';

let failures = 0;
function test(name, fn) {
  try {
    fn();
    process.stdout.write(`ok - ${name}\n`);
  } catch (err) {
    failures++;
    process.stdout.write(`not ok - ${name}\n  ${err.message.split('\n').join('\n  ')}\n`);
  }
}

test('batchexecute with an at= form field classifies as cookie+csrf', () => {
  const body = 'f.req=%5B%5B%5B%22abc123%22%2C%22%5B%5D%22%5D%5D%5D&at=FAKE-XSRF-TOKEN%3A1700000000000&';
  const r = classifyAuth(harOf(signInEntry(), formPost(BATCH_URL, body)));
  assert.strictEqual(r.authModel, 'cookie+csrf', JSON.stringify(r));
  const signals = r.evidence.map((e) => e.signal);
  assert.ok(signals.includes('at form field in request body'),
    `evidence should name the field that carries the token: ${JSON.stringify(signals)}`);
});

test('a CSRF field given only in postData.params is recognised', () => {
  const entry = formPost('https://example.test/session', undefined,
    [{ name: 'authenticity_token', value: 'fake-token' }, { name: 'q', value: 'x' }]);
  const r = classifyAuth(harOf(signInEntry(), entry));
  assert.strictEqual(r.authModel, 'cookie+csrf', JSON.stringify(r));
  assert.ok(r.evidence.some((e) => e.signal === 'authenticity_token form field in request body'),
    JSON.stringify(r.evidence));
});

for (const field of ['csrfmiddlewaretoken', '_csrf', 'csrf_token']) {
  test(`the ${field} form field classifies as cookie+csrf`, () => {
    const r = classifyAuth(harOf(signInEntry(), formPost('https://example.test/save', `name=x&${field}=fake`)));
    assert.strictEqual(r.authModel, 'cookie+csrf', JSON.stringify(r));
  });
}

test('a cookie-only capture still classifies as cookie', () => {
  const r = classifyAuth(harOf(signInEntry(), formPost(BATCH_URL, 'f.req=%5B%5D&hl=en')));
  assert.strictEqual(r.authModel, 'cookie', JSON.stringify(r));
});

test('a field merely containing "at" (attr, format, data) is not a CSRF token', () => {
  const r = classifyAuth(harOf(signInEntry(),
    formPost(BATCH_URL, 'attr=1&format=json&data=at%3D1&cat=at&my_csrf_token_hint=x')));
  assert.strictEqual(r.authModel, 'cookie', JSON.stringify(r));
});

test('an empty at= field is not a CSRF token', () => {
  const r = classifyAuth(harOf(signInEntry(), formPost(BATCH_URL, 'f.req=%5B%5D&at=')));
  assert.strictEqual(r.authModel, 'cookie', JSON.stringify(r));
});

test('a JSON body with an "at" key is not read as a form field', () => {
  const entry = formPost(BATCH_URL, '{"at":"fake"}');
  entry.request.postData.mimeType = 'application/json';
  const r = classifyAuth(harOf(signInEntry(), entry));
  assert.strictEqual(r.authModel, 'cookie', JSON.stringify(r));
});

if (failures > 0) {
  process.stdout.write(`\n${failures} test(s) failed\n`);
  process.exit(1);
}
process.stdout.write('\nall tests passed\n');
