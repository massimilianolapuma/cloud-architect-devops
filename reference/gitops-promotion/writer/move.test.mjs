// Check F10 of `task release-files:check`: a tenant for which nothing may be written. It leaves this hub or arrives,
// changes its tier, or its product waits for the platform's part. The first file of an accepted one has the digest
// that arrived.
// Real Git, GnuPG and Helm on throwaway repositories; no network, no cluster.
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { STEPS, build, builds, cleanup, commit, copyOf, git, keys, step, tenantFile, world, writesNothing } from './testkit.mjs';
import { parseRelease } from './format.mjs';
import { adopt, approve, follow, snapshot } from './release-writer.mjs';

after(cleanup);
before(() => { for (const v of ['1.6.1', '1.6.2', '1.7.0']) build(v); });

const pathOf = (id) => `prod/releases/local/${id}.yaml`;
const releaseOf = (w, id) => { const t = w.read('prod', pathOf(id)); return t && parseRelease(pathOf(id), t).release; };
const rollout = async (w, version, steps = STEPS) => { for (const s of steps) await step(w, 'prod', version, s); };
const put = (w, ...ts) => commit(w.tenants, keys['tenant-manager'], `tenant(${ts.map((t) => t.id).join(', ')})`, Object.fromEntries(ts.map((t) => [`tenants/${t.id}.yaml`, tenantFile({ env: 'prod', ...t })])));
const chart = (v) => builds[v].chart;
// Made once for each list of builds, and copied: what a test does to its world, no other one sees.
const begun = new Map();
const ready = async (...versions) => {
  const key = versions.join(' ');
  if (!begun.has(key)) begun.set(key, (async () => { const w = world(); for (const v of ['1.6.1', '1.6.2', '1.7.0']) w.record(v); for (const v of versions) await rollout(w, v); return w; })());
  return copyOf(await begun.get(key));
};
const STATES = { departing: { move: 'departing', stop: 1 }, departed: { move: 'departed' }, prepared: { move: 'prepared' }, arriving: { move: 'arriving' }, refused: { move: 'refused' },
  'standard-to-premium': { move: 'standard-to-premium' }, 'standard-to-premium-retire': { move: 'standard-to-premium-retire' }, 'cut-short': { move: 'standard-to-premium', lifecycle: 'suspended' }, waiting: { productWaits: true } };
const says = (state) => STATES[state].move ?? 'waiting';

const states = Object.entries(STATES);
const ringOf = { ring: 'internal' };

test('F10 follow writes no first file and restores no lost one in these states, and goes on with the others', async () => {
  const w = await ready();
  put(w, ...states.map(([id]) => ({ id, ...ringOf })));
  await rollout(w, '1.6.1', ['internal']);
  put(w, ...states.flatMap(([state, fields]) => [state, `new-${state}`].map((id) => ({ id, ...ringOf, ...fields, arrivalChart: chart('1.6.1') }))));
  commit(w.prod, keys['writer-prod'], 'lost', Object.fromEntries(['hq', ...Object.keys(STATES)].map((id) => [pathOf(id), null])));
  const from = w.head('prod');
  await follow(w.opts('prod'));
  assert.deepEqual(w.changed('prod', from), [pathOf('hq')], 'control: the lost file of another tenant is back');
});
test('F10 a promotion passes over a tenant in one of these states, and says so', async () => {
  const w = await ready();
  put(w, ...states.map(([id]) => ({ id })));
  await rollout(w, '1.6.1');
  put(w, ...states.map(([id, fields]) => ({ id, ...fields, arrivalChart: chart('1.6.1') })));
  await rollout(w, '1.6.2', STEPS.slice(0, 2));
  const said = [];
  await step(w, 'prod', '1.6.2', 'standard-1', { log: (l) => said.push(l) });
  assert.equal(releaseOf(w, 'beta').build, '1.6.2', 'control: their neighbour at the same step');
  for (const [state] of states) {
    assert.equal(releaseOf(w, state).build, '1.6.1');
    assert.match(said.join('\n'), new RegExp(`${state}: ${says(state)}`));
    await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.2', 'standard-1', { again: state }), new RegExp(`${state} is ${says(state)}`));
  }
});
test('F10 an emergency passes over them too', async () => {
  const w = await ready('1.6.1');
  const urgent = { approval: undefined, emergency: true, reason: 'critical fix' };
  put(w, ...states.map(([id, fields]) => ({ id, ...ringOf, ...fields })));
  const from = w.head('prod');
  await step(w, 'prod', '1.6.2', 'internal', urgent);
  assert.deepEqual(w.changed('prod', from), [pathOf('hq'), 'prod/waves.yaml']);
  for (const [state] of states) await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.2', 'internal', { ...urgent, again: state }), new RegExp(`${state} is ${says(state)}`));
});
test('F10 a premium tenant in one of these states is not moved, although its window is open', async () => {
  const w = await ready('1.6.1');
  const premium = (id) => ({ id, tier: 'premium', ring: 'premium', cluster: 'prem-1' });
  put(w, ...states.map(([id]) => premium(id)));
  await follow(w.opts('prod'));
  await rollout(w, '1.7.0');
  put(w, ...states.map(([id, fields]) => ({ ...premium(id), ...fields, arrivalChart: chart('1.6.1') })));
  await follow(w.opts('prod', { openWindows: ['prime', ...Object.keys(STATES)] }));
  assert.equal(releaseOf(w, 'prime').build, '1.7.0', 'control');
  for (const [state] of states) assert.equal(releaseOf(w, state).build, '1.6.1');
});
test('F10 a state that the writer does not know counts as a move; a rehearsal does not', async () => {
  const w = await ready();
  await step(w, 'prod', '1.6.1', 'internal');
  put(w, { id: 'one', ...ringOf, move: 'leaving' });
  put(w, { id: 'three', ...ringOf, rehearsal: { stop: 1 } });
  await follow(w.opts('prod'));
  assert.deepEqual(['one', 'three'].map((id) => releaseOf(w, id)?.build), [undefined, '1.6.1']);
});
test('F10 the first file of an accepted tenant has the digest that arrived, not the build of its step', async () => {
  const w = await ready('1.6.1', '1.7.0');
  put(w, { id: 'late', move: 'arriving', arrivalChart: chart('1.6.1'), generation: 2 });
  await follow(w.opts('prod'));
  assert.equal(releaseOf(w, 'late'), null);
  put(w, { id: 'late', arrivalChart: chart('1.6.1'), generation: 2 });
  put(w, { id: 'fresh' });
  await follow(w.opts('prod'));
  assert.deepEqual([releaseOf(w, 'late').chart, releaseOf(w, 'late').build], [chart('1.6.1'), '1.6.1']);
  assert.equal(releaseOf(w, 'fresh').build, '1.7.0', 'control: a new tenant gets the build of its step');
  const from = w.head('prod');
  await follow(w.opts('prod'));
  assert.equal(w.head('prod'), from, 'nothing more to do');
});
test('F10 also before any step of that build here, once it is open, and for a premium tenant without a window', async () => {
  const w = await ready('1.7.0');
  put(w, { id: 'late', arrivalChart: chart('1.6.2'), lifecycle: 'suspended' });
  put(w, { id: 'first', tier: 'premium', ring: 'premium', cluster: 'prem-1', arrivalChart: chart('1.6.1') });
  await follow(w.opts('prod'));
  assert.deepEqual([releaseOf(w, 'late'), releaseOf(w, 'first').build], [null, '1.6.1'], 'a tenant that is closed gets nothing yet');
  put(w, { id: 'late', arrivalChart: chart('1.6.2') });
  await follow(w.opts('prod')); assert.equal(releaseOf(w, 'late').build, '1.6.2');
});
test('F10 a used id: the file of an earlier generation does not count as the first', async () => {
  const w = await ready('1.6.1', '1.7.0');
  put(w, { id: 'beta', generation: 4, arrivalChart: chart('1.6.2') });
  await follow(w.opts('prod'));
  const f = parseRelease(pathOf('beta'), w.read('prod', pathOf('beta')));
  assert.deepEqual([f.generation, f.release.build], [4, '1.6.2']);
});
test('F10 after its first file an accepted tenant is like any other: promoted, and a lost file comes back', async () => {
  const w = await ready('1.6.1');
  put(w, { id: 'late', arrivalChart: chart('1.6.1') });
  await follow(w.opts('prod'));
  await rollout(w, '1.7.0');
  assert.equal(releaseOf(w, 'late').build, '1.7.0');
  commit(w.prod, keys['writer-prod'], 'lost', { [pathOf('late')]: null });
  await follow(w.opts('prod'));
  assert.equal(releaseOf(w, 'late').build, '1.7.0');
});
test('F10 refuses a digest that it cannot write: unknown here, not a digest, or of a refused build', async () => {
  const w = await ready('1.6.1');
  const go = () => follow(w.opts('prod'));
  put(w, { id: 'late', arrivalChart: `sha256:${'9'.repeat(64)}` });
  await writesNothing(w, 'prod', go, /late.*no record/);
  put(w, { id: 'late', arrivalChart: '1.6.1' });
  await writesNothing(w, 'prod', go, /late.*digest/);
  await step(w, 'prod', '1.6.2', 'internal', { approval: undefined, emergency: true, reason: 'critical fix' });
  await approve(w.opts('prod', { build: '1.6.2', decision: 'refused', approval: { action: 'approve', env: 'prod', build: '1.6.2', startedBy: 'sara', approvedBy: 'piero', url: 'https://x.invalid' } }));
  put(w, { id: 'late', arrivalChart: chart('1.6.2') });
  await writesNothing(w, 'prod', go, /late.*refused/);
  put(w, { id: 'late', arrivalChart: chart('1.6.1') });
  await go(); // control
});
test('F10 a promotion before the first file is refused, unless it brings the digest that arrived', async () => {
  const w = await ready('1.6.1');
  put(w, { id: 'late', ring: 'internal', arrivalChart: chart('1.6.1') });
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.2', 'internal'), /late.*follow/);
  await follow(w.opts('prod'));
  await step(w, 'prod', '1.6.2', 'internal'); // control
  assert.equal(releaseOf(w, 'late').build, '1.6.2');
  const v = await ready('1.6.1');
  put(v, { id: 'late', ring: 'internal', arrivalChart: chart('1.6.2') });
  await step(v, 'prod', '1.6.2', 'internal');
  assert.equal(releaseOf(v, 'late').build, '1.6.2');
});
test('F10 a first file written by hand with another digest is put right by the one that arrived', async () => {
  const w = await ready('1.6.1');
  put(w, { id: 'late', ...ringOf });
  await follow(w.opts('prod'));
  const own = w.read('prod', pathOf('late'));
  put(w, { id: 'late', ...ringOf, generation: 2, arrivalChart: chart('1.6.2') });
  commit(w.prod, keys['writer-prod'], 'by hand', { [pathOf('late')]: own.replace('generation: 1', 'generation: 2') });
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.7.0', 'internal'), /late.*arrived/);
  await step(w, 'prod', '1.6.2', 'internal');
  assert.equal(releaseOf(w, 'late').chart, chart('1.6.2'));
});
test('F10 snapshot passes a moving tenant over', async () => {
  const w = world(); const v = '1.6.0-snapshot.4';
  build(v, { as: 'moved', commit: commit(w.product, null, 'merged') }); w.record('moved', { passed: {} });
  commit(w.tenants, keys['tenant-manager'], 'leaving', { 'tenants/snap.yaml': tenantFile({ id: 'snap', env: 'dev', ring: 'snapshot', move: 'departing', stop: 1 }) });
  await writesNothing(w, 'dev', () => snapshot(w.opts('dev', { build: v })), /no tenant kept/);
  commit(w.tenants, keys['tenant-manager'], 'waiting', { 'tenants/snap.yaml': tenantFile({ id: 'snap', env: 'dev', ring: 'snapshot', productWaits: true }) });
  await writesNothing(w, 'dev', () => snapshot(w.opts('dev', { build: v })), /no tenant kept/);
  commit(w.tenants, keys['tenant-manager'], 'back', { 'tenants/snap.yaml': tenantFile({ id: 'snap', env: 'dev', ring: 'snapshot' }) });
  await snapshot(w.opts('dev', { build: v })); // control
});
test('F10 adopt refuses a first file with another digest, and is not held up by a tenant that began to leave', async () => {
  const emergency = async (fields) => {
    const w = await ready('1.6.1');
    put(w, { id: 'late', ring: 'internal', ...fields });
    await step(w, 'prod', '1.6.2', 'internal', { approval: undefined, emergency: true, reason: 'fix', offline: true, second: 'piero' });
    return w;
  };
  const adoption = (w) => () => adopt(w.opts('prod', { approval: { action: 'adopt', env: 'prod', head: w.head('prod'), startedBy: 'sara', approvedBy: 'piero', url: 'https://x.invalid' } }));
  const w = await emergency({});
  put(w, { id: 'late', ring: 'internal', arrivalChart: chart('1.6.1') });
  await writesNothing(w, 'prod', adoption(w), /late.*arrived/);
  for (const fields of [STATES.departing, STATES.waiting]) {
    const v = await emergency({});
    put(v, { id: 'late', ring: 'internal', ...fields });
    const file = v.read('prod', pathOf('late'));
    await adoption(v)();
    assert.equal(v.read('prod', pathOf('late')), file);
    assert.equal(git(v.prod, 'log', '-1', '--format=%GP', 'origin/main'), keys['writer-prod']);
  }
});

// The tenants repository moves on between the decision and the push. A release published then would be for a file that
// is no longer there: tenant-manager may have shut the door in it (productWaits), and asks only once.
const shut = (w, t) => { let times = 0; return { count: () => times, beforePush: () => { times += 1; if (times === 1) put(w, { ...t, productWaits: true }); } }; };
test('F10 promote: a tenants repository that moved since the decision starts the round again', async () => {
  const w = await ready();
  put(w, { id: 'late', ...ringOf });
  const race = shut(w, { id: 'late', ...ringOf });
  await step(w, 'prod', '1.6.1', 'internal', race);
  assert.deepEqual([race.count(), releaseOf(w, 'late'), releaseOf(w, 'hq').build], [2, null, '1.6.1']);
  let once = 0; // control: nothing moved, one round
  await step(w, 'prod', '1.6.1', 'early', { beforePush: () => { once += 1; } });
  assert.equal(once, 1);
});
test('F10 follow and snapshot look again too', async () => {
  const w = await ready();
  await step(w, 'prod', '1.6.1', 'internal');
  put(w, { id: 'late', ...ringOf }); put(w, { id: 'other', ...ringOf });
  const race = shut(w, { id: 'late', ...ringOf });
  await follow(w.opts('prod', race));
  assert.deepEqual([race.count(), releaseOf(w, 'late'), releaseOf(w, 'other').build], [2, null, '1.6.1']);
  const v = '1.6.0-snapshot.5';
  build(v, { as: 'raced', commit: commit(w.product, null, 'merged') }); w.record('raced', { passed: {} });
  const door = shut(w, { id: 'snap', env: 'dev', ring: 'snapshot' });
  await writesNothing(w, 'dev', () => snapshot(w.opts('dev', { build: v, ...door })), /no tenant kept/);
  assert.equal(door.count(), 1);
});
test('F10 a commit about another tenant does not start the round again; one about a tenant that is written does, also its end', async () => {
  const w = await ready(); put(w, { id: 'late', ...ringOf }); let times = 0;
  const each = (change) => ({ beforePush: () => { times += 1; if (times === 1) change(); } });
  await step(w, 'prod', '1.6.1', 'internal', each(() => { put(w, { id: 'beta', logins: ['1.7', 'owner'] }); put(w, { id: 'new-one' }); }));
  assert.deepEqual([times, releaseOf(w, 'late').build], [1, '1.6.1']);
  times = 0; await step(w, 'prod', '1.6.1', 'early', each(() => put(w, { id: 'acme', ring: 'early', logins: ['1.7', 'owner'] }))); assert.equal(times, 2);
  // follow takes away the release file of a tenant that has ended; it came back meanwhile.
  commit(w.tenants, keys['tenant-manager'], 'tenant(late): offboard', { 'tenants/late.yaml': null }); times = 0;
  await follow(w.opts('prod', each(() => put(w, { id: 'late', ...ringOf })))); assert.equal(releaseOf(w, 'late').build, '1.6.1');
  // A head that is not the service's is no reason to go on, whatever it changes.
  times = 0; await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.1', 'standard-1', each(() => commit(w.tenants, null, 'unsigned', { 'tenants/x.yaml': tenantFile({ id: 'x', env: 'prod' }) }))), /not signed by tenant-manager/);
});
test('F10 what is not published within the limit after the second look is given up', async () => {
  const w = await ready();
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.1', 'internal', { publishWithinMs: 0 }), /gives up/);
  const hook = join(w.dir, 'releases-prod.git', 'hooks', 'pre-receive');
  writeFileSync(hook, '#!/bin/sh\nsleep 6\nexit 1\n', { mode: 0o755 });
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.1', 'internal', { publishWithinMs: 3000 }), /gives up/);
  rmSync(hook);
  await step(w, 'prod', '1.6.1', 'internal'); // control
});
