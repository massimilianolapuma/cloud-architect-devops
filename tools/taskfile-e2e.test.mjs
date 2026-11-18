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

test('every ref:* task is listed in e2e', () => {
  const listed = (tasks.e2e?.cmds ?? []).map((c) => c?.task);
  for (const name of refNames) {
    assert.ok(listed.includes(name), `${name} is not listed in e2e`);
  }
});
