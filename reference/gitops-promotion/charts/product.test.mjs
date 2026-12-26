// F6 of `task release-files:check`: the product chart under a suspension or a purge, and what it refuses.
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { COMMIT, build, builds, cleanup, tenantFile } from '../writer/testkit.mjs';
import { renderRelease } from '../writer/format.mjs';
import { objects, renderChart } from '../writer/chart.mjs';

after(cleanup);
before(() => build('1.6.1'));

const release = (over = {}) => ({ env: 'prod', id: 'acme', generation: 1, ...over, release: { number: '1.6', build: '1.6.1', commit: COMMIT, chart: builds['1.6.1'].chart, attempt: 1, config: { commit: COMMIT, values: { message: 'hi' } }, ...over.release } });
const render = ({ tenant = {}, rel = release(), relText, expected = {}, extraTenant = '' } = {}) =>
  renderChart(builds['1.6.1'].tgz, {
    tenantText: tenantFile({ id: 'acme', env: 'prod', ...tenant }) + extraTenant,
    releaseText: relText ?? renderRelease(rel),
    expected: { expectedId: 'acme', expectedEnv: 'prod', expectedGeneration: '1', expectedChart: builds['1.6.1'].chart, ...expected },
  });

test('F6 control: an active tenant has a workload and one migration, a plain Job named after build and attempt', () => {
  const o = objects(render());
  assert.equal(o.find((x) => x.kind === 'Deployment').spec.replicas, 1);
  const jobs = o.filter((x) => x.kind === 'Job');
  assert.equal(jobs.length, 1);
  assert.equal(jobs[0].metadata.name, 'migrate-1.6.1-1');
  assert.equal(jobs[0].metadata.annotations['argocd.argoproj.io/hook'], undefined);
});
for (const lifecycle of ['suspended', 'purge']) test(`F6 ${lifecycle}: every workload at zero, in the first wave, and no migration`, () => {
  const o = objects(render({ tenant: { lifecycle } }));
  const d = o.filter((x) => x.kind === 'Deployment');
  assert.ok(d.length > 0);
  for (const x of d) { assert.equal(x.spec.replicas, 0); assert.equal(x.metadata.annotations['argocd.argoproj.io/sync-wave'], '-1'); }
  assert.deepEqual(o.filter((x) => ['Job', 'CronJob', 'HorizontalPodAutoscaler'].includes(x.kind)), []);
});
// A move of the tenant to another hub. At the hub that it leaves the workload is there and goes to zero, like
// under a suspension; at the other one nothing was ever there.
const FROM = { result: 'b'.repeat(64), generation: 7, stop: 1 };
const MOVE = { stop: 2, arrivalChart: `sha256:${'a'.repeat(64)}`, arrival: { generation: 5, publicKey: 'TUlJQ0lqQU4=' }, copied: FROM, encryptedColumns: 'public.orders.card' };
for (const move of ['departing', 'departed']) test(`F6 ${move}: every workload at zero, in the first wave, and no migration`, () => {
  const o = objects(render({ tenant: { move, ...MOVE } }));
  const d = o.filter((x) => x.kind === 'Deployment');
  assert.ok(d.length > 0);
  for (const x of d) { assert.equal(x.spec.replicas, 0); assert.equal(x.metadata.annotations['argocd.argoproj.io/sync-wave'], '-1'); }
  assert.deepEqual(o.filter((x) => ['Job', 'CronJob', 'HorizontalPodAutoscaler'].includes(x.kind)), []);
});
for (const lifecycle of ['active', 'suspended']) for (const move of ['prepared', 'arriving', 'refused']) test(`F6 ${move}, ${lifecycle}: nothing is rendered`, () => {
  assert.deepEqual(objects(render({ tenant: { lifecycle, move, ...MOVE } })), []);
});
test('F6 a rehearsal, an acceptance and a tier change leave the product on; a word that the chart does not know does not', () => {
  const on = render();
  for (const tenant of [{ rehearsal: { stop: 1 }, arrival: MOVE.arrival }, { arrivalChart: MOVE.arrivalChart }, { move: 'standard-to-premium' }, { move: 'standard-to-premium-retire' }]) assert.equal(render({ tenant }), on, JSON.stringify(tenant));
  assert.equal(objects(render({ tenant: { move: 'leaving' } })).find((x) => x.kind === 'Deployment').spec.replicas, 0);
});
test('F6 a file with productWaits is accepted, and only with the value true', () => {
  render({ extraTenant: 'productWaits: true\n' });
  assert.throws(() => render({ extraTenant: 'productWaits: false\n' }), /productWaits/);
});
test('F6 refuses values that differ from the parameters', () => {
  for (const [k, v, why] of [['expectedId', 'beta', /id/], ['expectedEnv', 'test', /env/], ['expectedGeneration', '2', /generation/], ['expectedChart', `sha256:${'0'.repeat(64)}`, /another chart/]])
    assert.throws(() => render({ expected: { [k]: v } }), why, k);
  assert.throws(() => render({ rel: release({ release: { build: '1.6.2' } }) }), /another build/);
});
test('F6 refuses a key outside the schema, in the tenant file, the release and the configuration', () => {
  assert.throws(() => render({ extraTenant: 'debug: true\n' }), /debug/);
  assert.throws(() => render({ relText: renderRelease(release()).replace('  attempt: 1', '  attempt: 1\n  image: "x"') }), /image/);
  assert.throws(() => render({ rel: release({ release: { config: { commit: COMMIT, values: { replicas: 5 } } } }) }), /replicas/);
});
test('F6 the chart\'s own values win over the tenant file and the release file', () => {
  const own = 'product:\n  image:\n    digest: "sha256:' + 'f'.repeat(64) + '"\n';
  assert.equal(render({ extraTenant: own }), render());
  assert.equal(render({ relText: renderRelease(release()) + own }), render());
});
