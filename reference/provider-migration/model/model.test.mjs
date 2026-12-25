// The quick part of the model: the small scenarios with every rule on, one fault, the stated limit.
// The whole run, and what it said, is in RESULTS.md. The sequences of faults.log are played against the
// rules of the service by MoveReplayTests.cs in tenant-manager's tests.
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { explore, on, RULES } from './model.mjs';
import { SCENARIOS } from './run.mjs';

for (const [name, S] of Object.entries(SCENARIOS)) if (/orders|two targets|both restored|customer|release/.test(name)) test(name, () => {
  const r = explore(on(), S, { live: true });
  assert.ok(r.complete && r.accepted);
  assert.deepEqual([...r.found.keys()], []);
  assert.equal(r.stuck.count, 0);
});
test('the model can fail: a list made while a Pod runs puts the tenant up in two hubs', () =>
  assert.ok(explore({ ...on(), sealClosed: false }, SCENARIOS['orders on both sides, resumes, returns'], { stop: true }).found.has('P1 up in two hubs')));
test('stated limit: a late order given only at the source does not stop the target', () =>
  assert.ok(explore(on(), SCENARIOS['orders on both sides, resumes, returns']).late));
test('faults.log has one entry for each rule of the model, in the same words', () => {
  const said = readFileSync(new URL('./faults.log', import.meta.url), 'utf8').split('\n').filter((l) => l.includes(' | ')).map((l) => l.split(' | ').slice(0, 2));
  assert.deepEqual(said, Object.entries(RULES));
});
