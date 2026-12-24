import test from 'node:test';
import assert from 'node:assert/strict';
import { compare, FIELDS, I, LITERAL, FIXED, SCENARIOS } from './model.mjs';
import { explore } from './run.mjs';

const ROW = { active: 1, suspended: 2, deleting: 3, deleted: 4 }, FILE = { active: 1, suspended: 2, purge: 3 };
const st = ({ row, file, off, list, cluster }) => {
  const s = new Array(FIELDS.length).fill(0);
  if (row) { s[I.Rst] = ROW[row[0]]; s[I.Rg] = row[1]; } if (file) { s[I.Fl] = FILE[file[0]]; s[I.Fg] = file[1]; } if (off) s[I.Off] = off;
  if (list) { s[I.lT] = 1; s[I.lst] = ROW[list[0]]; s[I.lg] = list[1]; } if (cluster) { s[I.Cl] = FILE[cluster[0]]; s[I.Cg] = cluster[1]; } return s;
};
const alive = SCENARIOS['hub and Git lost, stamps alive'], names = Object.keys(SCENARIOS);

test('the table of design.md, every cell, one generation', () => {
  // open 0, suspended 1, purge held 2, deleted 3, unknown -1; columns: active, suspended, purge, no file + offboard commit, no file
  const want = { active: [0, 1, 2, 3, 0], suspended: [1, 1, 2, 3, 1], deleting: [2, 2, 2, 3, 2], deleted: [3, 3, 3, 3, 3], none: [0, 1, 2, -1, -1] };
  for (const [r, w] of Object.entries(want)) [{ file: ['active', 1] }, { file: ['suspended', 1] }, { file: ['purge', 1] }, { off: 1 }, {}].forEach((f, i) =>
    assert.equal(compare(st({ ...(r === 'none' ? {} : { row: [r, 1] }), ...f }), LITERAL, alive).v, w[i], `${r} column ${i}`));
});
test('on the last known list only: made, suspended', () => assert.equal(compare(st({ list: ['active', 1] }), LITERAL, alive).v, 1));
test('the list is a third voice', () => assert.equal(compare(st({ row: ['active', 1], file: ['active', 1], list: ['suspended', 1] }), LITERAL, alive).v, 1));
test('proposed: a later generation beats an earlier, more closed one', () => {
  const s = st({ row: ['deleted', 1], file: ['active', 2], off: 1, cluster: ['active', 2] });
  assert.equal(compare(s, LITERAL, alive).v, 3); assert.equal(compare(s, FIXED, alive).v, 0);
});
test('proposed: the living cluster is a voice', () => {
  const s = st({ row: ['active', 1], file: ['active', 1], cluster: ['suspended', 1] });
  assert.equal(compare(s, LITERAL, alive).v, 0); assert.equal(compare(s, FIXED, alive).v, 1);
});
test('proposed rules: only limits are left, every search complete', () => {
  for (const n of names) { const r = explore(n, FIXED); assert.ok(r.complete); assert.deepEqual([...r.found.values()].filter((f) => f.k < 2).map((f) => f.what), [], n); }
});
test('the model can fail: registry always wins opens a closed tenant', () => {
  const r = explore(names[0], { ...FIXED, rule: 'registry' }); assert.ok([...r.found.values()].some((f) => f.k === 0 && f.what === 'P1 closed tenant opened'));
});
