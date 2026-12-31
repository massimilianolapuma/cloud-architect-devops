// The incident file in a store where two people write at once.
import test from 'node:test';
import assert from 'node:assert/strict';
import { read, change, create } from './incident.mjs';
import { open, begin, finish, failed, order, setMoment } from './rebuild.mjs';

const at = '2026-12-24T10:20:00Z';
const fresh = (incident = 'INC-1') => open({ incident, lostAt: '2026-12-24T10:00:00Z', accepted: 15, by: 'Ada', at });
/** A store that takes a name once, as the real one does with If-None-Match. `before` runs ahead of a write. */
function memory({ before = () => {} } = {}) {
  const o = new Map();
  return { o, list: async (p) => [...o.keys()].filter((k) => k.startsWith(p)).sort(), get: async (k) => o.get(k), put: async (k, t) => { await before(o, k); if (o.has(k)) return false; o.set(k, t); return true; } };
}
test('an incident is opened once', async () => {
  const s = memory(); await create(s, fresh());
  await assert.rejects(create(s, fresh()), /open already/); assert.equal((await read(s, 'INC-1')).incident, 'INC-1');
});
test('every change is a new file, the old ones stay', async () => {
  const s = memory(); await create(s, fresh());
  await change(s, 'INC-1', (f) => setMoment(f, '2026-12-24T09:50:00Z', 'Ada'));
  assert.deepEqual([...s.o.keys()], ['incidents/INC-1/000001.json', 'incidents/INC-1/000002.json']); assert.equal((await read(s, 'INC-1')).moment, '2026-12-24T09:50:00.000Z');
});
test('an incident whose name begins like another one is another one', async () => {
  const s = memory(); await create(s, fresh('INC-1R')); assert.equal(await read(s, 'INC-1'), null);
  await assert.rejects(change(s, 'INC-1', (f) => f), /no incident INC-1/);
});
test('the file of another incident under this name is refused, and so is one that cannot be read', async () => {
  const s = memory(); s.o.set('incidents/INC-1/000001.json', JSON.stringify(fresh('INC-2'))); await assert.rejects(read(s, 'INC-1'), /is the one of INC-2/);
  s.o.set('incidents/INC-1/000002.json', '{'); await assert.rejects(read(s, 'INC-1'));
});
test('a write that somebody else overtook is made again on what he wrote: nothing is lost', async () => {
  let once = true;
  const s = memory({ before: (o, k) => { if (once && k.endsWith('000002.json')) { once = false; o.set(k, JSON.stringify(order(fresh(), 'acme', 1, 'purge', 'Cleo', at))); } } });
  await create(s, fresh());
  const f = await change(s, 'INC-1', (x) => setMoment(x, '2026-12-24T09:50:00Z', 'Ada'));
  assert.equal(f.orders.length, 1); assert.equal(f.moment, '2026-12-24T09:50:00.000Z');
});
test('twenty orders at the same time are twenty orders', async () => {
  const s = memory(); await create(s, fresh());
  await Promise.all(Array.from({ length: 20 }, (_, i) => change(s, 'INC-1', (f) => order(f, `t-${i}x`, 1, 'suspend', 'Cleo', at))));
  assert.equal((await read(s, 'INC-1')).orders.length, 20);
});
test('two people begin a step at the same time: one of them does', async () => {
  const s = memory(); await create(s, fresh());
  const r = await Promise.allSettled(['Ada', 'Bea'].map((by) => change(s, 'INC-1', (f) => begin(f, 2, by, at, by))));
  assert.deepEqual(r.map((x) => x.status).sort(), ['fulfilled', 'rejected']); assert.match(r.find((x) => x.status === 'rejected').reason.message, /has not ended/);
});
test('an order given while a step runs is in the file, and the step does not end on the old one', async () => {
  const s = memory(); await create(s, fresh());
  await change(s, 'INC-1', (f) => begin(f, 2, 'Ada', at, 'x')); await change(s, 'INC-1', (f) => order(f, 'acme', 1, 'suspend', 'Cleo', at));
  await assert.rejects(change(s, 'INC-1', (f) => finish(f, 'x', at, 'OK')), /orders changed while step 2 ran/);
  await change(s, 'INC-1', (f) => failed(f, 'x', at)); assert.equal((await read(s, 'INC-1')).orders.length, 1);
});
test('a refused rule writes nothing', async () => {
  const s = memory(); await create(s, fresh()); await assert.rejects(change(s, 'INC-1', (f) => setMoment(f, 'x', 'Ada'))); assert.equal(s.o.size, 1);
});
