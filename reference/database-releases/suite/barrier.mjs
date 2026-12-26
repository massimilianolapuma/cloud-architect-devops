// E1: the barrier of a server shared by several tenants, where the migrator may not end sessions.
// `shared` marks the cases that run with DR_SHARED=1, the owner without any right on the server.
import assert from 'node:assert/strict';
import { sleep } from './harness.mjs';

const eq = assert.deepEqual;
const error = (a, why = /./) => { assert.ok('error' in a, `expected an error, got ${JSON.stringify(a)}`); assert.match(a.error, why); };
const late = (id, more = {}) => ({ op: 'put', id, label: 'LATE', number: id, ...more });
async function atR2(w) {
  await w.fresh(); const { '1.6.1': r1 } = await w.upTo('1.6.1', '1.7.1'); for (const i of [1, 2, 3]) await r1.ok({ op: 'put', id: i, label: 'before', number: i }); await w.logins('1.8'); return r1;
}
const shared = {
  'E1 the barrier waits for an open transaction; what it commits is seen, nothing is stored after': async (w) => {
    const r1 = await atR2(w); await r1.ok({ op: 'begin' }); await r1.ok(late(1));
    let over = false; const run = w.s.migrate('1.8.1').finally(() => { over = true; }); await sleep(2500); assert.equal(over, false, 'it has to wait'); // no look at the facts here: on SQL Server the waiting migrator holds the row of the pair
    await r1.ok({ op: 'commit' }); const r = await run; assert.equal(r.code, 0, r.out);
    error(await r1.send(late(2)), w.s.denied); eq(Object.values(await w.rows()).map((x) => x.label), ['LATE', 'before', 'before']);
  },
  'E1 the barrier waits for a running statement': async (w) => {
    const r1 = await atR2(w); const t = Date.now(); const running = r1.send(late(1, { slow: true })); await sleep(700); const r = await w.s.migrate('1.8.1'); const took = Date.now() - t; const a = await running;
    w.note(`the statement: ${JSON.stringify(a)}; the migrator: exit ${r.code} after ${(took / 1000).toFixed(1)} s from the start of the statement`); assert.equal(r.code, 0, r.out); assert.ok(took > 3000, 'the two did not overlap');
    const after = await w.rows(); await sleep(1000); eq(await w.rows(), after); error(await r1.send(late(2)), w.s.denied);
  },
  'E1 broken: rights taken and no barrier, the open transaction is stored after the run': async (w) => {
    const r1 = await atR2(w); await r1.ok({ op: 'begin' }); await r1.ok(late(1));
    const r = await w.s.migrate('1.8.1', { DR_BREAK: 'keep-sessions', DR_SHARED: '', DR_LOCK_SECONDS: '1', DR_LOCK_TRIES: '1' }); w.note(`exit ${r.code}`); await r1.ok({ op: 'commit' }); assert.equal((await w.rows())[1].label, 'LATE');
  },
};
export const barrier = {
  sqlserver: {
    ...shared,
    'E1 pair, rights and table lock in one transaction: at the limit everything is undone': async (w) => {
      const r1 = await atR2(w); await r1.ok({ op: 'begin' }); await r1.ok(late(1)); const before = await w.facts(); const t = Date.now();
      const r = await w.exit(11, '1.8.1', { DR_LOCK_SECONDS: '2' }); w.note(`${((Date.now() - t) / 1000).toFixed(1)} s: ${r.out.split('\n').at(-1)}`); eq(await w.facts(), before); await r1.ok({ op: 'commit' }); await r1.ok({ op: 'put', id: 2, label: 'still served', number: 2 });
    },
    'E1 a second write of the open transaction, while the migrator waits': async (w) => {
      const r1 = await atR2(w); await r1.ok({ op: 'begin' }); await r1.ok(late(1)); const run = w.s.migrate('1.8.1'); await sleep(1500);
      const a = await r1.send(late(2)); const c = await r1.send({ op: 'commit' }); const r = await run; w.note(`second write: ${JSON.stringify(a)}; commit: ${JSON.stringify(c)}; migrator: exit ${r.code}`);
      const labels = Object.values(await w.rows()).map((x) => x.label); assert.equal(labels[0] === 'LATE', labels[1] === 'LATE', 'both writes or none (XACT_ABORT ON)');
      if (r.code !== 0) await w.exit(0, '1.8.1'); error(await r1.send(late(3))); error(await r1.send(late(3)), w.s.denied);
    },
  },
  mongodb: {
    ...shared,
    'E1 at the limit nothing was migrated; the pair and the rights have moved, and the next run completes': async (w) => {
      const r1 = await atR2(w); await r1.ok({ op: 'begin' }); await r1.ok(late(1)); const before = await w.facts();
      const r = await w.exit(11, '1.8.1', { DR_LOCK_SECONDS: '2' }); const f = await w.facts(); w.note(`${r.out.split('\n').at(-1)}; pair ${before.pair} -> ${f.pair}, rights ${before.rights} -> ${f.rights}`);
      eq([f.list, f.last, f.pair], [before.list, '1.7', ['1.8', '1.7']]); error(await r1.send(late(2)), w.s.denied);
      // A refused write does not end the transaction: until it ends (60 s at most, the server's limit) the next run waits too.
      await w.exit(11, '1.8.1', { DR_LOCK_SECONDS: '1' }); w.note(`its commit: ${JSON.stringify(await r1.send({ op: 'commit' }))}`); await w.exit(0, '1.8.1'); const rows = await w.rows(); error(await r1.send(late(3)), w.s.denied); eq(await w.rows(), rows);
    },
    'E1 a write that is trying again after a conflict: is it stored after the barrier has returned?': async (w) => {
      const r1 = await atR2(w); let stored = 0, refused = 0, after = 0, seen = 0; const rounds = 20, controls = 3;
      for (let i = 0; i < rounds + controls; i += 1) {
        const control = i >= rounds; // the last rounds without the barrier: the measure has to see the late write
        await w.do('give', { release: '1.6' }); await r1.ok({ op: 'put', id: 1, label: 'before', number: 1 }); const from = await w.do('clock');
        await w.do('hold', { id: 1 }); const trying = r1.send(late(1)); await sleep(150);
        const run = w.s.start('migrate', { DR_BUILD: '1.7.1', DR_USER: w.s.owner(), DR_ATTEMPT: String(i + 2), DR_OUT: '1.6', ...(control ? { DR_BREAK: 'keep-sessions' } : {}) }); await run.until(/rights taken/); await sleep(control ? 1500 : 100 + 37 * i); await w.do('unhold');
        const r = await run.done; assert.equal(r.code, 0, r.out); const a = await trying; if (!control) { if ('error' in a) refused += 1; else stored += 1; }
        const log = await w.do('oplog', { from }); if (log.indexOf('late') > log.indexOf('barrier') && log.includes('late')) { if (control) seen += 1; else after += 1; }
      }
      w.note(`${rounds} rounds: stored ${stored}, refused ${refused}; stored after the barrier had returned: ${after}. Without the barrier: ${seen} of ${controls}`); assert.equal(seen, controls, 'the control has to see the late write'); assert.equal(after, 0, 'a write of the older release was stored after the barrier: the shared server stays out of I1');
      assert.ok(stored > 0, 'the case has to happen at least once');
    },
  },
};
for (const cases of Object.values(barrier)) for (const f of Object.values(cases)) f.shared = true;
