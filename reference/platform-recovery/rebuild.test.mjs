// The rules of the rebuild, without a cluster.
import test from 'node:test';
import assert from 'node:assert/strict';
import { open, begin, end, moment, setMoment, judge, times, STEPS } from './rebuild.mjs';
const inc = () => open({ incident: 'INC-1', lostAt: '2026-12-24T10:00:00Z', accepted: 15, by: 'Ada', at: '2026-12-24T10:20:00Z' });
const until = (n) => STEPS.slice(1, STEPS.indexOf(n)).reduce((f, s) => end(begin(f, s, 'Ada', '2026-12-24T11:00:00Z'), s, '2026-12-24T11:01:00Z', 'OK'), inc());

test('a loss needs a time with its offset, a gap and a name', () => {
  assert.throws(() => open({ incident: 'INC-1', lostAt: '2026-12-24T10:00:00', accepted: 15, by: 'Ada', at: '2026-12-24T10:20:00Z' }), /offset/);
  assert.throws(() => open({ incident: 'INC-1', lostAt: '2026-12-24T10:30:00Z', accepted: 15, by: 'Ada', at: '2026-12-24T10:20:00Z' }), /later than now/);
  assert.throws(() => open({ incident: 'x/../y', lostAt: '2026-12-24T10:00:00Z', accepted: 15, by: 'Ada', at: '2026-12-24T10:20:00Z' }), /incident/);
  assert.throws(() => open({ incident: 'INC-1', lostAt: '2026-12-24T10:00:00Z', accepted: 15, by: '', at: '2026-12-24T10:20:00Z' }), /name/);
});
test('a step waits for the one before it, and can be run again by somebody else', () => {
  assert.throws(() => begin(inc(), 4, 'Ada', '2026-12-24T11:00:00Z'), /step 2 has not ended/);
  const f = begin(until(4), 4, 'Ada', '2026-12-24T11:00:00Z');
  assert.throws(() => begin(f, 6, 'Ada', '2026-12-24T11:00:00Z'), /step 4 has not ended/);
  assert.equal(begin(f, 4, 'Bea', '2026-12-24T11:05:00Z').steps.at(-1).by, 'Bea');
});
test('steps that this place cannot run are refused by name, not passed over in silence', () => {
  for (const n of [3, 5, 13]) assert.throws(() => begin(until(4), n, 'Ada', '2026-12-24T11:00:00Z'), /cannot be run here/);
});
test('after two failures the second name goes on', () => {
  let f = until(8);
  f = begin(begin(f, 8, 'Ada', '2026-12-24T11:00:00Z'), 8, 'Ada', '2026-12-24T11:05:00Z');
  assert.throws(() => begin(f, 8, 'Ada', '2026-12-24T11:10:00Z'), /somebody else/);
  assert.equal(begin(f, 8, 'Bea', '2026-12-24T11:10:00Z').steps.at(-1).by, 'Bea');
});
test('going back to the comparison takes the steps after it back', () => {
  const f = begin(until(14), 11, 'Ada', '2026-12-24T12:00:00Z');
  assert.throws(() => begin(f, 14, 'Ada', '2026-12-24T12:00:00Z'), /step 11 has not ended/);
});
test('the archive may be opened again, on another computer, at any time', () => {
  const f = end(begin(until(9), 2, 'Bea', '2026-12-24T12:00:00Z'), 2, '2026-12-24T12:01:00Z', 'OK');
  assert.equal(begin(f, 9, 'Ada', '2026-12-24T12:02:00Z').steps.at(-1).step, 9);
});
const logs = { registry: '2026-12-24T09:58:00Z', 'openbao-db': '2026-12-24T09:55:00Z' };
test('one moment for both servers, not later than either log', () => {
  assert.throws(() => moment(inc(), logs), /name the moment.*registry.*09:58.*openbao-db.*09:55/s);
  assert.throws(() => moment(setMoment(inc(), '2026-12-24T09:57:00Z', 'Ada'), logs), /openbao-db.*09:55/);
  assert.deepEqual(moment(setMoment(inc(), '2026-12-24T09:50:00Z', 'Ada'), logs), { moment: '2026-12-24T09:50:00.000Z', gap: 10 });
});
test('a larger gap than accepted is refused without a name', () => {
  const f = setMoment(inc(), '2026-12-24T09:30:00Z', 'Ada');
  assert.throws(() => moment(f, logs), /30 minutes.*accepted 15/);
  assert.throws(() => setMoment(inc(), '2026-12-24T10:01:00Z', 'Ada'), /after the loss/);
  assert.deepEqual(moment({ ...f, gapAcceptedBy: 'Cleo', gapAccepted: 30 }, logs), { moment: '2026-12-24T09:30:00.000Z', gap: 30 });
  assert.throws(() => moment({ ...setMoment(inc(), '2026-12-24T09:00:00Z', 'Ada'), gapAcceptedBy: 'Cleo', gapAccepted: 30 }, logs), /60 minutes/);
});
test('a copy of OpenBao passes only when it was read, whole, and nothing is wrong', () => {
  const good = { listed: 4, read: 4, tokens: 2, tokensBroken: 0, tenants: 1, tenantsWrong: [], versionsNamed: 5, versionsStored: 5, transit: [] };
  assert.deepEqual(judge(good), []);
  assert.match(judge({ ...good, listed: 0, read: 0 })[0], /nothing was listed/);
  assert.match(judge({ ...good, read: 3 })[0], /1 of 4 keys/);
  assert.match(judge({ ...good, tokensBroken: 1 })[0], /1 of 2 tokens/);
  assert.match(judge({ ...good, tenantsWrong: ['acme: no policy'] })[0], /acme: no policy/);
  assert.match(judge({ ...good, versionsStored: 6 })[0], /6 versions are stored, 5 are named/);
  assert.match(judge({ ...good, transit: ['signer: version 2 is missing'] })[0], /signer/);
});
test('the times per step', () => assert.deepEqual(times(until(6)).map((t) => [t.step, t.seconds]), [[2, 60], [4, 60]]));
