// The release writer on the tenant files of tenant-manager. The example files are the service's own
// output, byte for byte: TenantRingTests.TheExampleTenantFiles_AreWhatTheServiceWrites fails otherwise.
// The rest of the writer's tests write their tenant files themselves and would not see a field missing.
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { STEPS, TENANTS, build, builds, cleanup, commit, keys, step, text, world, writesNothing } from '../gitops-promotion/writer/testkit.mjs';
import { follow } from '../gitops-promotion/writer/release-writer.mjs';
import { parseRelease } from '../gitops-promotion/writer/format.mjs';

after(cleanup);
before(() => build('1.6.1'));

const example = (name) => text(new URL(`../charts/tenant/examples/${name}.yaml`, import.meta.url));
const ACME = 'prod/releases/local/acme.yaml'; const HQ = 'prod/releases/local/ops-hq.yaml'; const GLOBEX = 'prod/releases/local/globex.yaml';
function platform(change = (files) => files) {
  const w = world(); w.record('1.6.1');
  const none = Object.fromEntries(TENANTS.map((t) => [`tenants/${t.id}.yaml`, null]));
  commit(w.tenants, keys['tenant-manager'], 'only the files of tenant-manager', change({ ...none, 'tenants/acme.yaml': example('standard'), 'tenants/globex.yaml': example('premium'), 'tenants/ops-hq.yaml': example('internal') }));
  commit(w.environments, null, 'the step of the cluster', { 'clusters.yaml': 'clusters:\n  in-cluster: "standard-1"\n' });
  return w;
}
const chartOf = (w, path) => { const t = w.read('prod', path); return t && parseRelease(path, t).release.chart; };

test('production: a standard tenant gets the build at the step of its cluster, a premium one in its window after the last', async () => {
  const w = platform();
  for (const s of STEPS.slice(0, 2)) { await step(w, 'prod', '1.6.1', s); assert.equal(chartOf(w, ACME), null, `at ${s}`); }
  await step(w, 'prod', '1.6.1', 'standard-1');
  assert.equal(chartOf(w, ACME), builds['1.6.1'].chart);
  await step(w, 'prod', '1.6.1', 'standard-2');
  assert.equal(chartOf(w, GLOBEX), null);
  await follow(w.opts('prod', { openWindows: ['globex'] }));
  assert.equal(chartOf(w, GLOBEX), builds['1.6.1'].chart);
});
test('production: an internal tenant is the first to get the build, and alone at that step', async () => {
  const w = platform();
  const from = w.head('prod');
  await step(w, 'prod', '1.6.1', 'internal');
  assert.equal(chartOf(w, HQ), builds['1.6.1'].chart);
  assert.deepEqual(w.changed('prod', from), [HQ, 'prod/waves.yaml']);
});
test('production: a tenant that chose the ring early gets the build at that step', async () => {
  const w = platform((f) => ({ ...f, 'tenants/acme.yaml': example('standard').replace('ring: "standard"', 'ring: "early"') }));
  await step(w, 'prod', '1.6.1', 'internal');
  await step(w, 'prod', '1.6.1', 'early');
  assert.equal(chartOf(w, ACME), builds['1.6.1'].chart);
});
test('control: without the ring, which is how it was until 2026-12-23, production is refused', async () => {
  const w = platform((f) => ({ ...f, 'tenants/acme.yaml': example('standard').replace(/^ring:.*\n/m, '') }));
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.1', 'internal'), /ring undefined/);
});
