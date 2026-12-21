'use strict';
// #468: a parse-parity refusal named only a place and an offset, so a defect in
// a capture nobody may read could not be diagnosed. The report now carries the
// SHAPE around the break -- letters as `a`, digits as `9`, other non-ASCII as
// `?`, punctuation kept -- which says what the scrub did to the structure and
// carries no value.
const test = require('node:test');
const assert = require('node:assert');
const path = require('path');
const jsonParity = require(path.join(__dirname, 'json-parity.js'));

test('maskShape keeps punctuation and hides every letter and digit', () => {
    assert.strictEqual(jsonParity.maskShape('{"name":"Zoë 42"}'), '{"aaaa":"aa? 99"}');
});

test('a break is described with the masked shape before and after, never a value', () => {
    const before = '{"pnr":"ABC123","n":1}';
    const after = '{"pnr":"XYZ"9","n":1}';
    const shape = jsonParity.breakShape(before, after, 11);
    assert.ok(!/ABC|XYZ|123/.test(JSON.stringify(shape)), 'no value leaks into the shape');
    assert.strictEqual(shape.before, '{"aaa":"aaa999","a":9}');
    assert.strictEqual(shape.after, '{"aaa":"aaa"9","a":9}');
    assert.match(shape.error, /position|Unexpected|Expected/i);
});

test('a long piece is cut to a window around the break', () => {
    const before = '{"x":"' + 'q'.repeat(500) + '","y":"b"}';
    const after = '{"x":"' + 'q'.repeat(500) + '","y":"b"' + '}}';
    const shape = jsonParity.breakShape(before, after, 510);
    assert.ok(shape.after.length <= 2 * jsonParity.SHAPE_RADIUS + 2, `window too wide: ${shape.after.length}`);
    assert.ok(shape.after.startsWith('…'));
});

test('a failure far from the first change gets its own window', () => {
    const pad = 'q'.repeat(200);
    const before = `{"a":"Bob","p":"${pad}","z":"x\\"y"}`;
    const after = `{"a":"Tim","p":"${pad}","z":"x"y"}`;
    const shape = jsonParity.breakShape(before, after, 6);
    assert.ok(shape.failAfter, 'the failure window is present');
    assert.match(shape.failBefore, /"a\\"a"/);
    assert.match(shape.failAfter, /"a"a"/);
    assert.match(jsonParity.describeBreak({ entryIndex: 1, where: 'request:body', offset: 6, shape }),
        /at the failure, before .* after /);
});

test('describeBreak prints the shape when a break carries one', () => {
    const line = jsonParity.describeBreak({ entryIndex: 7, where: 'request:body', offset: 3,
        shape: { before: '{"a":"aa"}', after: '{"a":"a"a"}', error: "Expected ',' after property value at position 8" } });
    assert.match(line, /entry 7 request:body \(first change at offset 3\)/);
    assert.match(line, /shape before \{"a":"aa"\} after \{"a":"a"a"\}/);
    assert.match(line, /position 8/);
});
