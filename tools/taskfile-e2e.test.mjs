import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import matter from 'gray-matter';

const taskfile = matter.engines.yaml.parse(
  await readFile(new URL('../Taskfile.yml', import.meta.url), 'utf8'),
);
const tasks = taskfile.tasks ?? {};
const guard = { task: 'machine:status' };
const refNames = Object.keys(tasks).filter((n) => n.startsWith('ref:'));

test('e2e exists and starts with the machine guard', () => {
  assert.ok(tasks.e2e, 'task e2e is missing');
  assert.deepEqual(tasks.e2e.cmds?.[0], guard);
});

test('every ref:* task starts with the machine guard', () => {
  for (const name of refNames) {
    assert.deepEqual(tasks[name].cmds?.[0], guard, `${name} must start with task: machine:status`);
  }
});

// Slow and failure cases: `ref:<piece>-failures`, run by hand after `ref:<piece>`.
const failures = refNames.filter((n) => n.endsWith('-failures'));
const listed = (tasks.e2e?.cmds ?? []).map((c) => c?.task);

test('every ref:* task is listed in e2e, except the failure cases', () => {
  for (const name of refNames) {
    assert.equal(listed.includes(name), !failures.includes(name), name);
  }
});

test('ref:control-plane has its failure cases, and each such task belongs to a piece', () => {
  assert.ok(failures.includes('ref:control-plane-failures'));
  for (const name of failures) {
    assert.ok(refNames.includes(name.replace(/-failures$/, '')), `${name} has no piece`);
  }
});
