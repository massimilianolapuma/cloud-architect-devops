// The rules of revision 5 (FINAL). node --test
import test from 'node:test';
import assert from 'node:assert/strict';
import { compare, FIELDS, I, FINAL, SCENARIOS } from './model.mjs';
import { explore } from './run.mjs';
const ROW = { active: 1, suspended: 2, deleting: 3, deleted: 4 }, FILE = { active: 1, suspended: 2, purge: 3 };
const alive = SCENARIOS['hub and Git lost, stamps alive'], gone = SCENARIOS['hub, stamp and Git lost'];
const v = ({ row, lost, restored, marked, looked, held, offboarding, file, off, list, cluster, closed, opened }, sc = alive) => {
  const s = new Array(FIELDS.length).fill(0);
  if (row) { s[I.Rst] = ROW[row[0]]; s[I.Rg] = row[1]; } if (held) s[I.Rheld] = 1; if (offboarding) s[I.Rev] = 2; if (lost) s[I.D] = 1; if (restored) s[I.rr] = restored; if (marked) s[I.dm] = marked; if (looked) s[I.lk] = looked; if (file) { s[I.Fl] = FILE[file[0]]; s[I.Fg] = file[1]; } if (off) s[I.Off] = off;
  if (list) { s[I.lT] = 1; s[I.lst] = ROW[list[0]]; s[I.lg] = list[1]; } if (cluster) { s[I.Cl] = FILE[cluster[0]]; s[I.Cg] = cluster[1]; }
  if (closed) s[I.nc] = closed[0] * 4 + closed[1]; if (opened) s[I.dec] = opened;
  const c = compare(s, FINAL, sc); return [['unknown', 'open', 'suspended', 'held', 'deleted'][c.v + 1], c.g];
};
const cases = [
  // the table of design.md, one generation, cluster alive and agreeing with "active" unless said
  ['active, active', { row: ['active', 1], file: ['active', 1], cluster: ['active', 1] }, ['open', 1]],
  ['active, suspended', { row: ['active', 1], file: ['suspended', 1], cluster: ['active', 1] }, ['suspended', 1]],
  ['active, purge', { row: ['active', 1], file: ['purge', 1], cluster: ['active', 1] }, ['held', 1]],
  ['offboard commit, objects gone', { row: ['active', 1], off: 1 }, ['deleted', 1]],
  ['offboard commit, objects still there (F7)', { row: ['deleting', 1], off: 1, cluster: ['purge', 1] }, ['held', 1]],
  ['deleted row, old file, objects gone', { row: ['deleted', 1], file: ['active', 1] }, ['deleted', 1]],
  ['only the cluster knows the suspension (F1)', { row: ['active', 1], cluster: ['suspended', 1] }, ['suspended', 1]],
  ['a later generation beats a deleted earlier one (F2)', { row: ['deleted', 1], file: ['active', 2], off: 1, cluster: ['active', 2] }, ['open', 2]],
  ['a second run keeps a held purge (F4)', { row: ['suspended', 1], held: 1, file: ['active', 1], cluster: ['active', 1] }, ['held', 1]],
  ['no row, offboard commit, old list (F8)', { off: 1, list: ['active', 1] }, ['deleted', 1]],
  ['the cluster never opens: a generation only it knows', { row: ['deleted', 1], off: 1, cluster: ['active', 2] }, ['suspended', 2]],
  ['the cluster never opens: the same generation', { row: ['suspended', 1], file: ['suspended', 1], cluster: ['active', 1] }, ['suspended', 1]],
  ['should be active, absent on a living cluster', { row: ['active', 1], file: ['active', 1] }, ['suspended', 1]],
  ['absent on a living cluster: a name does not open it', { row: ['active', 1], file: ['active', 1], opened: 1 }, ['suspended', 1]],
  ['absent, and a person looked: a name opens it', { row: ['active', 1], file: ['active', 1], opened: 1, looked: 1 }, ['open', 1]],
  ['marked, and there again after the first sync: a name still does not', { row: ['suspended', 1], file: ['suspended', 1], cluster: ['suspended', 1], marked: 1, opened: 1 }, ['suspended', 1]],
  ['opened by name, second run, old list (F5)', { row: ['active', 1], file: ['active', 1], list: ['suspended', 1], cluster: ['suspended', 1], opened: 1 }, ['open', 1]],
  ['opened by name does not open a held purge', { row: ['active', 1], file: ['purge', 1], cluster: ['active', 1], opened: 1 }, ['held', 1]],
  ['an approved offboarding is held', { row: ['suspended', 1], offboarding: 1, file: ['suspended', 1], cluster: ['suspended', 1] }, ['held', 1]],
  ['and an opening by name does not lift it', { row: ['suspended', 1], offboarding: 1, file: ['suspended', 1], cluster: ['suspended', 1], opened: 1 }, ['held', 1]],
  ['closed by name in the incident file', { row: ['active', 1], file: ['active', 1], cluster: ['active', 1], closed: [1, 1] }, ['suspended', 1]],
];
for (const [name, s, want] of cases) test(name, () => assert.deepEqual(v(s), want));
test('the table of design.md, every cell, no cluster to add its voice', () => {
  const want = { active: ['open', 'suspended', 'held', 'deleted', 'open'], suspended: ['suspended', 'suspended', 'held', 'deleted', 'suspended'], deleting: ['held', 'held', 'held', 'deleted', 'held'],
    deleted: ['deleted', 'deleted', 'deleted', 'deleted', 'deleted'], none: ['open', 'suspended', 'held', 'deleted', 'unknown'] };
  for (const [row, w] of Object.entries(want)) [{ file: ['active', 1] }, { file: ['suspended', 1] }, { file: ['purge', 1] }, { off: 1 }, {}].forEach((f, i) =>
    assert.equal(v({ ...(row === 'none' ? {} : { row: [row, 1] }), ...f }, gone)[0], w[i], `${row} column ${i}`));
});
test('a tenant of a lost cluster stays closed until its restore is recorded for its generation', () => {
  const s = { row: ['active', 2], file: ['active', 2], lost: 1 };
  assert.deepEqual(v(s, gone), ['suspended', 2]); assert.deepEqual(v({ ...s, opened: 2 }, gone), ['suspended', 2]);
  assert.deepEqual(v({ ...s, restored: 1 }, gone), ['suspended', 2]); assert.deepEqual(v({ ...s, restored: 2 }, gone), ['open', 2]);
  // the comparison has closed the row; after the record only the resume in the service opens, not a name in the file
  assert.deepEqual(v({ row: ['suspended', 2], file: ['suspended', 2], lost: 1, restored: 2, opened: 2 }, gone), ['suspended', 2]);
});
test('no cluster left: three copies decide', () => assert.deepEqual(v({ row: ['active', 1], file: ['active', 1] }, gone), ['open', 1]));
test('revision 5: only limits are left, every search complete', () => {
  for (const n of Object.keys(SCENARIOS)) { const r = explore(n, FINAL); assert.ok(r.complete); assert.deepEqual([...r.found.values()].filter((f) => f.k < 2).map((f) => f.what), [], n); }
});
test('without the mark of an absent tenant an ordinary resume would open a purged one', () => {
  const r = explore('hub and Git lost, stamps alive', { ...FINAL, absentMarked: false });
  assert.ok([...r.found.values()].some((f) => f.k < 2 && f.what === 'P5 an ordinary resume would open a purged tenant'));
});
