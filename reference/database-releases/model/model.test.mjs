import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createModel } from './model.mjs';
import { explore } from './checker.mjs';

// Walks one path: at each step the only successor whose text matches is taken.
function walker(opts = {}, pick = 0) {
  const m = createModel(opts);
  let s = m.inits()[pick];
  const w = {
    m, get s() { return s; }, viol: 0,
    can: (re) => m.successors(s).some((x) => re.test(x.text)),
    go(...res) {
      for (const re of res) {
        const all = m.successors(s).filter((x) => re.test(x.text)), hit = all.some((x) => x.legit) ? all.filter((x) => x.legit) : all;
        assert.ok(hit.length >= 1, `no action ${re}; there are:\n${m.successors(s).map((x) => x.text).join('\n')}`);
        s = hit[0].state; w.viol = hit[0].viol;
      }
      return w;
    },
    run() { // the migrator to its end
      for (let i = 0; i < 20 && m.successors(s).some((x) => /^migrator/.test(x.text)); i++) w.go(/^migrator/);
      return w;
    },
    fill() { // the backfill to complete
      for (let i = 0; i < 20 && w.d().bf !== 'complete'; i++) w.go(/^backfill/);
      return w;
    },
    d: () => m.decode(s),
  };
  return w;
}
const toR1 = (o, pick) => walker(o, pick).go(/commit R1/).run().go(/process of R1 starts/);
const toR2 = (o) => toR1(o).fill().go(/commit R2/).run().go(/process of R2 starts/);
const toR3 = (o) => toR2(o).go(/commit R3/).run().go(/process of R3 starts/);

test('4a-4h: a forward run records the pair, gives rights to both, logs', () => {
  const d = toR1().d();
  assert.deepEqual(d.pair, ['R1', 'R0']); assert.deepEqual(d.rights, ['R0', 'R1']);
  assert.equal(d.log, 'R1'); assert.equal(d.bf, 'open(0)');
});
test('4b: R2 is refused while the backfill is open, and nothing changed', () => {
  const w = toR1(); const before = w.d();
  w.go(/commit R2/).run(); const d = w.d();
  assert.equal(d.job, 'refused');
  assert.deepEqual([d.pair, d.rights, d.bf], [before.pair, before.rights, before.bf]);
  w.go(/writer puts the previous file back/); assert.equal(w.d().file, 'R1');
});
test('9: the final pass shuts R0 out and completes; a second run of R1 gives it nothing back', () => {
  const w = toR1().fill(); assert.deepEqual(w.d().shut, ['R0']); assert.deepEqual(w.d().rights, ['R1']);
  w.go(/raises the attempt/).run(); assert.deepEqual(w.d().rights, ['R1']);
});
test('4c: back to R0 reopens the backfill before the rights come back', () => {
  const w = toR1().fill().go(/way back to R0/, /^migrator/, /^migrator/);
  assert.equal(w.d().bf, 'open(0)'); assert.deepEqual(w.d().rights, ['R1']);
  w.run(); assert.deepEqual(w.d().rights, ['R0', 'R1']); assert.equal(w.d().log, 'R0');
});
test('4d, 4e: R0 is out for good after R2; the way back to R0 is refused', () => {
  const w = toR2(); assert.equal(w.d().bf, 'closed'); assert.deepEqual(w.d().pair, ['R2', 'R1']);
  w.go(/way back to R1/).run().go(/way back to R0/).run(); assert.equal(w.d().job, 'refused');
});
test('8, 9: rights taken, session kept: no new transaction, an open one still commits; with the session ended it does not', () => {
  // the row is absent at the start, so the insert of R0 is not seen by the slice and does not hold it
  const w = walker({ zombies: 1 }, 1).go(/commit R1/).run().go(/process of R0 is frozen/, /frozen R0 .*opens/, /one slice/, /shut out/);
  assert.deepEqual(w.d().rights, ['R1']); assert.ok(w.can(/frozen R0 commits/));
  w.go(/sessions of R0 are ended/); assert.ok(!w.can(/frozen R0 commits/));
  w.go(/frozen R0 connects/); assert.ok(!w.can(/frozen R0 .*opens/));
});
test('4e: ending the sessions loses the open transaction', () => {
  const w = toR1({ zombies: 1 }).fill().go(/process of R1 is frozen/).go(/commit R2/).run().go(/process of R2 starts/, /frozen R1 .*opens/, /commit R3/, /^migrator/, /^migrator/);
  assert.ok(w.can(/frozen R1 commits/)); w.go(/^migrator/); assert.ok(!w.can(/frozen R1 commits/));
});
test('barrier: with an open transaction the run is undone and refused', () => {
  const w = toR2({ zombies: 1, engine: 'shared' }).go(/process of R2 is frozen/, /frozen R2 .*opens/, /commit R3/, /^migrator/, /^migrator/);
  assert.equal(w.d().job, 'refused'); assert.deepEqual(w.d().pair, ['R2', 'R1']);
});
test('MongoDB: pair, rights and backfill are three steps', () => {
  const w = toR1({ engine: 'mongo' }).fill().go(/commit R2/, /^migrator/, /^migrator/);
  assert.deepEqual(w.d().pair, ['R2', 'R1']); assert.equal(w.d().bf, 'complete');
  w.go(/^migrator/, /^migrator/); assert.equal(w.d().bf, 'closed');
});
test('4f, 4g: R4 copies, compares and removes; P4 is silent', () => {
  const w = toR3().go(/commit R4/); let bad = 0;
  while (w.can(/^migrator/)) { w.go(/^migrator/); bad ||= w.viol; }
  assert.equal(bad, 0); assert.equal(w.d().old, 'removed'); assert.equal(w.d().log, 'R4');
});
test('a crash leaves the facts and asks for another run', () => {
  const w = toR1().fill().go(/commit R2/, /^migrator/, /^migrator/, /crashes/);
  assert.equal(w.d().job, 'to run'); assert.deepEqual(w.d().pair, ['R2', 'R1']);
});
test('13, 12: a tenant suspended on a withdrawn release resumes on the one before', () => {
  const w = toR2({ withdrawals: 1, suspensions: 1 }).go(/suspend/, /R2 is withdrawn/, /resume/);
  assert.equal(w.d().file, 'R1'); w.run().go(/process of R1 starts/, /commit R2'/).run(); assert.deepEqual(w.d().pair, ["R2'", 'R1']);
});
test('14: a restore rewinds the facts of the database, not the server', () => {
  const w = toR1({ restores: 1 }).go(/backup point/).fill().go(/commit R2/).run().go(/process of R2 starts/, /is restored/, /after the restore/);
  assert.deepEqual(w.d().pair, ['R1', 'R0']); assert.equal(w.d().file, 'R1'); assert.equal(w.d().bf, 'open(0)');
});
test('15: a change of tier takes every right, and the migrator runs again', () => {
  const w = toR1({ tier: true }).go(/tier/); assert.deepEqual(w.d().rights, []); assert.equal(w.d().job, 'to run');
  w.run(); assert.deepEqual(w.d().rights, ['R0', 'R1']);
});
test('18: a new tenant has a pair of one', () => {
  const w = walker({ start: 'new', newAt: 3 }).run(); assert.deepEqual(w.d().pair, ['R3', '-']); assert.equal(w.d().bf, 'closed');
});
test('an inexact value blocks "complete" until a person settles it', () => {
  const w = toR1({ inexact: true }, 1);
  for (let i = 0; i < 12; i++) w.go(/^backfill/);
  assert.notEqual(w.d().bf, 'complete'); w.go(/settles/).fill(); assert.equal(w.d().bf, 'complete');
});
test('checker: finds the shortest path, and a dead end on the graph', () => {
  const toy = (edges, serve, bad = []) => ({
    inits: () => [Buffer.from([0])],
    expand(buf, emit) { for (const [t, legit] of edges[buf[0]] ?? []) emit(Buffer.from([t]), 1, 1, legit, bad.includes(t) ? 1 : 0); },
    serves: (b) => serve.includes(b[0]), done: (b) => serve.includes(b[0]), length: 1,
  });
  assert.equal(explore(toy({ 0: [[1, 1], [2, 1]], 1: [[2, 1]], 2: [[3, 1]] }, [0, 1, 2, 3], [3])).violation.path.length, 2);
  const r = explore(toy({ 0: [[1, 1]], 1: [[0, 0]] }, [0])); // the only way out of 1 is not a written action
  assert.equal(r.dead.P3.index, 1);
});
test('1: a second way back cannot be committed before the first has run', () => {
  const w = toR2().go(/way back to R1/); assert.ok(!w.can(/way back to R0/));
});
test('proposal finalTakesLock: the final pass does not begin while a migrator runs', () => {
  const path = (o) => toR1(o).go(/one slice/, /shut out/, /sessions of R0/, /way back to R0/, /^migrator/, /^migrator/, /^migrator/);
  assert.ok(path().can(/final pass begins/)); assert.ok(!path({ on: ['finalTakesLock'] }).can(/final pass begins/));
});
test('proposal returnLastGood: two refused files in a row still return to the one that ran', () => {
  const o = { hand: true }; const path = (q) => walker(q).go(/commits R3 by hand/, /way back to R2/).run().go(/previous file back/).d().file;
  assert.equal(path(o), 'R3'); assert.equal(path({ ...o, on: ['returnLastGood'] }), 'R0');
});
test('revision 5, startedEver: a release that ran before and is still running does not have to start again', () => {
  const again = (on) => toR1({ on }).go(/way back to R0/).run().go(/commit R1/).run(); // R0 never stopped, and R1 did not either
  assert.equal(again([]).d().job, 'refused');
  assert.equal(again(['startedEver']).fill().go(/commit R2/).run().d().job, 'exit 0');
});
test('revision 5, startedEver: a release that never started is not passed over', () => {
  const w = toR1({ on: ['startedEver'], broken: [2], hand: true }).fill().go(/commit R2/).run().go(/commits R3 by hand/).run();
  assert.equal(w.d().job, 'refused');
});
test('revision 5: without the closing of the backfill R0 stays out by the pair', () => {
  const w = toR1({ off: ['closedByR2'] }).fill().go(/commit R2/).run().go(/process of R2 starts/);
  assert.equal(w.d().bf, 'complete'); w.go(/way back to R1/).run(); assert.equal(w.d().bf, 'complete'); assert.deepEqual(w.d().rights, ['R1', 'R2']);
});
test('14, without a snapshot: the database stays, the rest is of a later time', () => {
  const w = toR1({ restoreJump: true, withdrawals: 1, zombies: 1 });
  const all = w.m.successors(w.s).filter((x) => /restored to this moment/.test(x.text)).map((x) => w.m.decode(x.state));
  assert.ok(all.length > 5); for (const d of all) { assert.equal(d.log, 'R1'); assert.equal(d.tenant, 'suspended'); }
  assert.ok(all.some((d) => d.zombies.includes('R3:no session')));
});
test('14, rule off: after the restore the file is the one of the later time', () => {
  const w = toR1({ restoreJump: true, off: ['restoreFile'] });
  assert.ok(w.m.successors(w.s).filter((x) => /restored to this moment/.test(x.text)).some((x) => w.m.decode(x.state).file === 'R3'));
});
test('9: a CronJob of R1 can still start until its workload is gone; it does nothing once the log names R0', () => {
  const path = (off) => toR1({ off }).go(/way back to R0/).run();
  assert.ok(!path([]).can(/^backfill/)); assert.ok(path(['sliceOfLastRelease']).can(/^backfill/));
});
test('4f: a copy can be bad; the comparison refuses it and the next run copies again', () => {
  const w = toR3({ badCopy: true }).go(/commit R4/); while (!w.can(/makes a copy that lacks/)) w.go(/^migrator/);
  w.go(/makes a copy that lacks/, /compares/); assert.equal(w.d().job, 'refused'); assert.equal(w.d().copy, 'none');
});
test('16: a patch build does not serve without its own migration', () => {
  const w = walker({ patches: true }).go(/commit R1, patch/).run().go(/process of R1 starts/); assert.ok(w.m.serves(w.s));
});
test('9, rule off: "complete" is decided and written in two steps', () => {
  const w = toR1({ off: ['completeChecksFinal'] }); for (let i = 0; i < 6; i++) w.go(/^backfill/);
  assert.ok(!w.d().bf.startsWith('complete')); w.go(/^backfill/); assert.equal(w.d().bf, 'complete');
});
test('a broken release is migrated but never starts', () => {
  const w = toR1({ broken: [2] }).fill().go(/commit R2/).run(); assert.ok(!w.can(/process of R2 starts/)); assert.ok(w.can(/way back to R1/));
});
test('OPEN 4, the other choice: no barrier when a run migrates and closes nothing', () => {
  const path = (o) => toR2({ zombies: 1, engine: 'shared', ...o }).go(/process of R1 is frozen/, /frozen R1 .*opens/, /raises the attempt/, /^migrator/, /^migrator/).d().job;
  assert.equal(path({}), 'refused'); assert.equal(path({ barrier: 'affected' }), 'running');
});
test('17: the password of the owner changes first; its old session goes on until the Job ends it, and the mark comes last', () => {
  const w = walker({ zombies: 1, start: 'adoption', on: ['markInMigrator'] }).go(/password of the owner is changed/);
  assert.deepEqual([w.d().owner, w.d().mark], ['password changed', false]); assert.ok(w.d().zombies.some((z) => z.startsWith('L:')), 'the old process still has its session');
  assert.equal(walker({ zombies: 1, start: 'adoption', on: ['markInMigrator'] }).go(/password of the owner is changed/, /commit R1/).run().d().job, 'refused', 'no mark, no R1');
  w.go(/sessions of the owner end, then the mark/); assert.equal(w.d().mark, true); assert.deepEqual(w.d().zombies, []);
  w.go(/commit R1/).run(); assert.equal(w.d().job, 'exit 0');
});
test('17, rule off: the mark is written although the old session is there', () => {
  const w = walker({ zombies: 1, start: 'adoption', off: ['ownerSessions'] }).go(/password of the owner is changed/, /then the mark/);
  assert.equal(w.d().mark, true); assert.ok(w.d().zombies.some((z) => z.startsWith('L:')));
});
test('18: a new tenant has the mark from its first run, and no owner to take out', () => {
  const w = walker({ start: 'new', newAt: 1, on: ['markInMigrator'] }); assert.equal(w.d().mark, true); assert.ok(!w.can(/owner/));
});
test('3: without the login of its own release the migrator is busy and gives nothing; with it, it ends well', () => {
  const w = walker({ loginLate: true }).go(/commit R1/); while (!w.can(/is busy/)) w.go(/^migrator/);
  w.go(/is busy/); assert.equal(w.d().job, 'to run'); assert.deepEqual(w.d().rights, ['R0']); assert.ok(!w.can(/process of R1 starts/));
  w.go(/the login of R1 is made/).run(); assert.equal(w.d().job, 'exit 0'); assert.deepEqual(w.d().rights, ['R0', 'R1']);
});
test('3: a request takes out a login without rights that is not in the pair, and no other', () => {
  const w = toR2(); assert.ok(w.can(/takes the login of R0 out/)); assert.ok(!w.can(/takes the login of R1 out/)); assert.ok(!w.can(/takes the login of R2 out/));
  // After the final pass the release before has no rights, and is still the way back.
  const f = toR1().fill(); assert.deepEqual(f.d().rights, ['R1']); assert.ok(!f.can(/takes the login of R0 out/));
});
