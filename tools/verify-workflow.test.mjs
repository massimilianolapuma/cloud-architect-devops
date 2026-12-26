import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import matter from 'gray-matter';

const yaml = async (path) => matter.engines.yaml.parse(await readFile(new URL(`../${path}`, import.meta.url), 'utf8'));
const { tasks } = await yaml('Taskfile.yml');
const { jobs } = await yaml('.github/workflows/verify.yml');
const { gates, ...parts } = jobs;
const run = Object.values(parts).flatMap((job) => job.steps.flatMap((s) => /^task (\S+)$/.exec(s.run ?? '')?.[1] ?? []));

test('the workflow runs each gate of task verify once, and no other; doctor needs the test bed', () => {
  const wanted = tasks.verify.cmds.map((c) => c.task).filter((t) => t !== 'doctor');
  assert.deepEqual([...run].sort(), [...wanted].sort());
});

test('the job gates waits for every other job, also when one failed', () => {
  assert.deepEqual([...gates.needs].sort(), Object.keys(parts).sort());
  assert.equal(gates.if, 'always()');
});

test('no gate can fail without failing its job', () => {
  for (const [name, job] of Object.entries(parts)) {
    assert.equal(job['continue-on-error'], undefined, name);
    assert.equal(job.if, undefined, name);
    for (const s of job.steps) { assert.equal(s['continue-on-error'], undefined, name); assert.equal(s.if, undefined, name); }
  }
});
