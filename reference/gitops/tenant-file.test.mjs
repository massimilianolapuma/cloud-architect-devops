// The release writer on the tenant files of tenant-manager. The example files are the service's own
// output, byte for byte: TenantRingTests.TheExampleTenantFiles_AreWhatTheServiceWrites fails otherwise.
// The rest of the writer's tests write their tenant files themselves and would not see a field missing.
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { STEPS, TENANTS, build, builds, cleanup, commit, keys, step, text, world, writesNothing } from '../gitops-promotion/writer/testkit.mjs';
import { follow } from '../gitops-promotion/writer/release-writer.mjs';
import { parseRelease, parseYaml, renderRelease } from '../gitops-promotion/writer/format.mjs';
import { objects, renderChart } from '../gitops-promotion/writer/chart.mjs';
import { readdirSync } from 'node:fs';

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

// The files of a move to another hub: one form, which tenant-manager writes byte for byte (tenants/README.md).
const FIELDS = ['id', 'env', 'generation', 'tier', 'class', 'cluster', 'ring', 'lifecycle', 'move', 'productWaits', 'logins', 'loginsLeave', 'loginsRequest', 'oldCopy', 'stop', 'arrival', 'arrivalChart', 'copied', 'accepting', 'rehearsal', 'encryptedColumns'];
const written = (v) => (Array.isArray(v) ? `[${v.map((x) => JSON.stringify(x)).join(', ')}]` : v !== null && typeof v === 'object' ? `{${Object.entries(v).map(([k, x]) => `${JSON.stringify(k)}: ${JSON.stringify(x)}`).join(', ')}}` : JSON.stringify(v));
const moves = readdirSync(new URL('./tenants/examples/', import.meta.url)).map((f) => [f.replace('.yaml', ''), text(new URL(`./tenants/examples/${f}`, import.meta.url))]);
test('a list is written on one line, as tenant-manager writes the logins, and is read back', () => {
  assert.equal(written(['1.8', 'owner']), '["1.8", "owner"]');
  assert.deepEqual(parseYaml(`logins: ${written(['1.8', 'owner'])}\nloginsLeave: ${written(['1.5'])}\n`), { logins: ['1.8', 'owner'], loginsLeave: ['1.5'] });
});
test('the examples of a move are in the written form: the fields in their order, a map on one line', () => {
  assert.ok(moves.length > 0);
  for (const [name, file] of moves) {
    const t = parseYaml(file);
    assert.equal(file, FIELDS.filter((k) => k in t).map((k) => `${k}: ${written(t[k])}\n`).join(''), name);
    assert.deepEqual(Object.keys(t).filter((k) => !FIELDS.includes(k)), [], name);
  }
});
// `opening` and `accepting-waits` are open tenants whose product waits (`productWaits`): the chart keeps it at zero.
test('the product chart runs the product in the states of a move in which it may, and in no other', () => {
  const COMMIT = 'c'.repeat(40);
  const on = moves.filter(([, file]) => {
    const t = parseYaml(file);
    const release = { env: t.env, id: t.id, generation: t.generation, release: { number: '1.6', build: '1.6.1', commit: COMMIT, chart: builds['1.6.1'].chart, attempt: 1, config: { commit: COMMIT, values: {} } } };
    const o = objects(renderChart(builds['1.6.1'].tgz, { tenantText: file, releaseText: renderRelease(release), expected: { expectedId: t.id, expectedEnv: t.env, expectedGeneration: String(t.generation), expectedChart: builds['1.6.1'].chart } }));
    return o.some((x) => x.kind === 'Job' || (x.kind === 'Deployment' && x.spec.replicas > 0));
  }).map(([name]) => name);
  assert.deepEqual(on, ['accepted', 'accepting', 'called-off', 'rehearsal-source']);
});
