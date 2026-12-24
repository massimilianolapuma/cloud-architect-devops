// K4 with oasdiff: from the PATH when it is there, or the command in OASDIFF (task ref:service-contracts gives the container).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { breaking, oasdiff } from './calls.mjs';
import { tree } from './releases.mjs';

const has = oasdiff(); const skip = has ? false : 'K4 SKIPPED, NOT PASSED: no oasdiff on the PATH; task ref:service-contracts runs it from its image';
if (skip && process.env.SC_NEED_OASDIFF) throw new Error('oasdiff was asked for and does not run');
if (skip) console.log(skip);
const API = 'components/orders/contract/openapi.yaml'; const base = tree('1.2.0').get(API);
const swap = (from, to) => { assert.ok(base.includes(from), from); return base.replace(from, to); };
const ORDER = 'required: [order, address, status, amount]\n';
const AMOUNT = '                amount: { type: integer, minimum: 1 }\n'; const OLD = base.replace(', minimum: 1', '');
const cases = [
  ['control: the same file', base, false],
  ['control: a new optional field in a request', swap(AMOUNT, `${AMOUNT}                note: { type: string }\n`), false],
  ['control: a new field in a response', swap(ORDER, `${ORDER}`).replace('        amount: { type: integer }\n', '        amount: { type: integer }\n        note: { type: string }\n'), false],
  ['control: a new refusal among the answers of a call', base, false, base.replace(/ {8}'409':\n.*\n/, '')],
  ['a minimum for a field of a request that had none', base, true, OLD],
  ['an operation removed', base.replace(/ {4}patch:[\s\S]*?(?= {2}\/v1\/orders\/\{order\}\/checkout)/, ''), true],
  ['a field of a response removed', swap(ORDER, 'required: [order, status, amount]\n').replace('        address: { type: string }\n        status', '        status'), true],
  ['a field of a response retyped', base.replace(/( {8})amount: \{ type: integer \}\n$/, '$1amount: { type: string }\n'), true],
  ['a new required field in a request', swap('required: [address, amount]', 'required: [address, amount, note]').replace(AMOUNT, `${AMOUNT}                note: { type: string }\n`), true],
  ['a new value in a response', swap('[placed, packed, shipped, cancelled]', '[placed, packed, shipped, cancelled, returned]'), true],
];
for (const [name, text, bad, was = base] of cases) test(`K4 ${bad ? 'refused: ' : ''}${name}`, { skip }, () => {
  if (!name.includes('same file')) assert.notEqual(text, was, 'the case changes the file');
  const found = breaking(was, text); assert.equal(found.length > 0, bad, found.join('\n') || 'nothing found');
});
test('K4 oasdiff itself does not follow a reference out of the file', { skip }, () => {
  const out = base.replaceAll("'#/components/schemas/Order'", "'./now.yaml#/components/schemas/Order'"); assert.notEqual(out, base); assert.throws(() => breaking(out, base), /did not run/);
});
