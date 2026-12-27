// F6 of `task release-files:check`: the product chart under a suspension or a purge and while the product waits, what
// it refuses, and the placeholder.
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { COMMIT, build, builds, cleanup, root, tenantFile } from '../writer/testkit.mjs';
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
// The platform's part of the tenant file is not seen applied yet: the product is as under a suspension, whatever else
// the file says, and what a state of a move does not render stays away.
for (const lifecycle of ['active', 'suspended', 'purge']) for (const move of ['', 'standard-to-premium', 'standard-to-premium-retire', 'departing', 'departed', 'prepared', 'arriving', 'refused']) test(`F6 productWaits, ${lifecycle}${move && `, ${move}`}: no Pod and no Job`, () => {
  const o = objects(render({ tenant: { lifecycle, ...(move && { move, ...MOVE }) }, extraTenant: 'productWaits: true\n' }));
  const d = o.filter((x) => x.kind === 'Deployment');
  assert.equal(d.length, ['prepared', 'arriving', 'refused'].includes(move) ? 0 : 1);
  for (const x of d) { assert.equal(x.spec.replicas, 0); assert.equal(x.metadata.annotations['argocd.argoproj.io/sync-wave'], '-1'); }
  assert.deepEqual(o.filter((x) => ['Job', 'CronJob', 'HorizontalPodAutoscaler'].includes(x.kind)), []);
});
// The chart of a tenant without a release file. It gets the files as Argo CD gives them: a missing one is left out.
const PLACEHOLDER = fileURLToPath(new URL('./placeholder', import.meta.url));
const placeholder = (rel, { tenant = {}, expected = {} } = {}) => {
  const files = [tenantFile({ id: 'acme', env: 'prod', ...tenant }), ...(rel ? [renderRelease(rel)] : [])].flatMap((text, i) => { const f = join(root, `placeholder-${i}.yaml`); writeFileSync(f, text); return ['-f', f]; });
  const sets = Object.entries({ expectedId: 'acme', expectedEnv: 'prod', expectedGeneration: '1', expectedChart: `sha256:${'0'.repeat(64)}`, ...expected }).flatMap(([k, v]) => ['--set-string', `${k}=${v}`]);
  return execFileSync('helm', ['template', 'product', PLACEHOLDER, ...files, ...sets], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim();
};
test('F6 the placeholder renders nothing without a release file, and beside one of an earlier generation or another environment', () => {
  assert.equal(placeholder(null), '');
  assert.equal(placeholder(null, { tenant: { productWaits: true } }), '');
  assert.equal(placeholder(release(), { tenant: { generation: 2 }, expected: { expectedGeneration: '2' } }), '');
  assert.equal(placeholder(release({ env: 'test' })), '');
});
test('F6 the placeholder fails beside the release file of this very tenant, so that a waiting release is seen', () => {
  assert.throws(() => placeholder(release()), /placeholder: .*1\.6\.1.*acme/);
  assert.throws(() => placeholder(release(), { tenant: { productWaits: true } }), /placeholder: /);
  assert.throws(() => placeholder(release({ generation: 1234567 }), { tenant: { generation: 1234567 }, expected: { expectedGeneration: '1234567' } }), /placeholder: /, 'a long number is not compared as 1.234567e+06');
});
test('F6 the placeholder has a version of its own: a hub that holds the older one, which never fails, gets the new one', () => {
  assert.match(execFileSync('helm', ['show', 'chart', PLACEHOLDER], { encoding: 'utf8' }), /^version: 0\.0\.1$/m);
});
// The logins of the releases are the platform's part (ADR 0014): the product chart accepts the two fields, one by one and
// together, and renders the same. A chart whose schema does not know them would refuse also the file that closes a tenant.
test('F6 a file with both fields of the logins renders what it renders without', () => {
  const LOGINS = 'logins: ["1.8","1.7","owner"]\n'; const LEAVE = 'loginsLeave: ["1.5"]\n';
  for (const tenant of [{}, { lifecycle: 'suspended' }, { lifecycle: 'purge' }, { move: 'departing', ...MOVE }]) {
    const as = render({ tenant });
    for (const extraTenant of [LOGINS + LEAVE, LOGINS, LEAVE]) assert.equal(render({ tenant, extraTenant }), as, `${JSON.stringify(tenant)} ${extraTenant}`);
    assert.equal(placeholder(null, { tenant: { ...tenant, logins: ['1.8'], loginsLeave: ['owner'] } }), '');
  }
});
test('F6 the two fields: numbers as a release has them, or owner; each once, never empty, four and eight at most', () => {
  const ok = (extraTenant) => render({ extraTenant }); const no = (extraTenant) => assert.throws(() => ok(extraTenant), /logins/, extraTenant);
  for (const list of ['["0.1"]', '["9999.9999"]', '["owner"]', '["1.8","1.7","1.6","owner"]']) for (const field of ['logins', 'loginsLeave']) ok(`${field}: ${list}\n`);
  for (const list of ['[]', '["1.8","1.8"]', '["1.6.1"]', '["01.6"]', '["12345.1"]', '["1"]', '["1_6"]', '["Owner"]', '["owner "]', '["1.6\\n"]', '[1.6]', '"1.6"', 'null']) for (const field of ['logins', 'loginsLeave']) no(`${field}: ${list}\n`);
  const many = (n) => JSON.stringify(Array.from({ length: n }, (_, i) => `1.${i}`)); no(`logins: ${many(5)}\n`); ok(`loginsLeave: ${many(8)}\n`); no(`loginsLeave: ${many(9)}\n`);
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
