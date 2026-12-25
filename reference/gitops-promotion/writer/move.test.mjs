// Check F10 of `task release-files:check`: a tenant that moves to another hub. The writer writes nothing for
// one that leaves or arrives, and the first file of an accepted one has the digest that arrived.
// Real Git, GnuPG and Helm on throwaway repositories; no network, no cluster.
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { STEPS, build, builds, cleanup, commit, git, keys, step, tenantFile, world, writesNothing } from './testkit.mjs';
import { parseRelease } from './format.mjs';
import { adopt, approve, follow, snapshot } from './release-writer.mjs';

after(cleanup);
before(() => { for (const v of ['1.6.1', '1.6.2', '1.7.0']) build(v); });

const pathOf = (id) => `prod/releases/local/${id}.yaml`;
const releaseOf = (w, id) => { const t = w.read('prod', pathOf(id)); return t && parseRelease(pathOf(id), t).release; };
const rollout = async (w, version, steps = STEPS) => { for (const s of steps) await step(w, 'prod', version, s); };
const put = (w, t) => commit(w.tenants, keys['tenant-manager'], `tenant(${t.id})`, { [`tenants/${t.id}.yaml`]: tenantFile({ env: 'prod', ...t }) });
const chart = (v) => builds[v].chart;
const ready = async (...versions) => { const w = world(); for (const v of ['1.6.1', '1.6.2', '1.7.0']) w.record(v); for (const v of versions) await rollout(w, v); return w; };
const STATES = { departing: { move: 'departing', stop: 1 }, departed: { move: 'departed' }, prepared: { move: 'prepared' }, arriving: { move: 'arriving' }, refused: { move: 'refused' } };

const states = Object.entries(STATES);
const ringOf = { ring: 'internal' };

test('F10 follow writes no first file and restores no lost one in the five states, and goes on with the others', async () => {
  const w = await ready();
  for (const [state] of states) put(w, { id: state, ...ringOf });
  await rollout(w, '1.6.1', ['internal']);
  for (const [state, fields] of states) for (const id of [state, `new-${state}`]) put(w, { id, ...ringOf, ...fields, arrivalChart: chart('1.6.1') });
  commit(w.prod, keys['writer-prod'], 'lost', Object.fromEntries(['hq', ...Object.keys(STATES)].map((id) => [pathOf(id), null])));
  const from = w.head('prod');
  await follow(w.opts('prod'));
  assert.deepEqual(w.changed('prod', from), [pathOf('hq')], 'control: the lost file of another tenant is back');
});
test('F10 a promotion passes over a tenant in one of the five states, and says so', async () => {
  const w = await ready();
  for (const [state] of states) put(w, { id: state });
  await rollout(w, '1.6.1');
  for (const [state, fields] of states) put(w, { id: state, ...fields, arrivalChart: chart('1.6.1') });
  await rollout(w, '1.6.2', STEPS.slice(0, 2));
  const said = [];
  await step(w, 'prod', '1.6.2', 'standard-1', { log: (l) => said.push(l) });
  assert.equal(releaseOf(w, 'beta').build, '1.6.2', 'control: their neighbour at the same step');
  for (const [state] of states) {
    assert.equal(releaseOf(w, state).build, '1.6.1');
    assert.match(said.join('\n'), new RegExp(`${state}: ${state}`));
    await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.2', 'standard-1', { again: state }), new RegExp(`is ${state}`));
  }
});
test('F10 a premium tenant in one of the five states is not moved, although its window is open', async () => {
  const w = await ready('1.6.1');
  const premium = (id) => ({ id, tier: 'premium', ring: 'premium', cluster: 'prem-1' });
  for (const [state] of states) put(w, premium(state));
  await follow(w.opts('prod'));
  await rollout(w, '1.7.0');
  for (const [state, fields] of states) put(w, { ...premium(state), ...fields, arrivalChart: chart('1.6.1') });
  await follow(w.opts('prod', { openWindows: ['prime', ...Object.keys(STATES)] }));
  assert.equal(releaseOf(w, 'prime').build, '1.7.0', 'control');
  for (const [state] of states) assert.equal(releaseOf(w, state).build, '1.6.1');
});
test('F10 a state that the writer does not know counts as a move; a tier change and a rehearsal do not', async () => {
  const w = await ready();
  await step(w, 'prod', '1.6.1', 'internal');
  put(w, { id: 'one', ...ringOf, move: 'leaving' });
  put(w, { id: 'two', ...ringOf, move: 'standard-to-premium' });
  put(w, { id: 'three', ...ringOf, rehearsal: { stop: 1 } });
  await follow(w.opts('prod'));
  assert.deepEqual(['one', 'two', 'three'].map((id) => releaseOf(w, id)?.build), [undefined, '1.6.1', '1.6.1']);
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
test('F10 also before any step of that build here, suspended, and for a premium tenant without a window', async () => {
  const w = await ready('1.7.0');
  put(w, { id: 'late', arrivalChart: chart('1.6.2'), lifecycle: 'suspended' });
  put(w, { id: 'first', tier: 'premium', ring: 'premium', cluster: 'prem-1', arrivalChart: chart('1.6.1') });
  await follow(w.opts('prod'));
  assert.deepEqual([releaseOf(w, 'late').build, releaseOf(w, 'first').build], ['1.6.2', '1.6.1']);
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
  put(w, { id: 'late', ring: 'internal', ...STATES.departing });
  const file = w.read('prod', pathOf('late'));
  await adoption(w)();
  assert.equal(w.read('prod', pathOf('late')), file);
  assert.equal(git(w.prod, 'log', '-1', '--format=%GP', 'origin/main'), keys['writer-prod']);
});
