// L4 of `task db-releases:check`: what the product charts of this piece render, and that they ask the platform's
// tenant chart for nothing that it does not make. What that chart makes is tested beside it (reference/charts/tenant/tests.sh).
import { after, test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { checkObjects, objects } from '../../gitops-promotion/writer/chart.mjs';
import { renderRelease } from '../../gitops-promotion/writer/format.mjs';
import { composeProduct } from './compose.mjs';

const dir = mkdtempSync(join(tmpdir(), 'dbrel-charts-')); after(() => rmSync(dir, { recursive: true, force: true }));
const TENANT = fileURLToPath(new URL('../../charts/tenant', import.meta.url));
const digest = `sha256:${'a'.repeat(64)}`; const commit = 'c'.repeat(40);
const product = Object.fromEntries(['1.6.1', '1.7.1', '1.9.1'].map((v) => [v, composeProduct(join(dir, v), { version: v, commit, imageDigest: digest })]));
let n = 0; const file = (text) => { const p = join(dir, `v${n += 1}.yaml`); writeFileSync(p, text); return p; };
const tenantText = (more = {}) => Object.entries({ id: 'dr-a', env: 'prod', generation: 1, tier: 'standard', class: 'customer', cluster: 'in-cluster', ring: 'early', lifecycle: 'active', ...more }).map(([k, v]) => `${k}: ${JSON.stringify(v)}\n`).join('');
const release = (build) => renderRelease({ env: 'prod', id: 'dr-a', generation: 1, release: { number: build.slice(0, 3), build, commit, chart: digest, attempt: 1, config: { commit, values: {} } } });
const helm = (chart, files, sets, last = []) => execFileSync('helm', ['template', 'x', chart, ...files.flatMap((f) => ['-f', f]), '-f', join(chart, 'values.yaml'), ...last.flatMap((f) => ['-f', f]), ...sets.flatMap((s) => ['--set-string', s])], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] });
const renderTenant = (t) => objects(helm(TENANT, [file(tenantText(t))], [`expectedId=${t.id ?? 'dr-a'}`, 'expectedCluster=in-cluster'], [join(TENANT, 'testdata/cluster.yaml')]));
const renderProduct = (build, t = {}) => objects(helm(product[build], [file(tenantText(t)), file(release(build))], ['expectedId=dr-a', 'expectedEnv=prod', 'expectedGeneration=1', `expectedChart=${digest}`]));
const of = (list, kind) => list.filter((o) => o.kind === kind); const names = (list, kind) => of(list, kind).map((o) => o.metadata.name).sort();
const secretsOf = (podSpec) => [...new Set([...(podSpec.initContainers ?? []), ...podSpec.containers].flatMap((c) => c.env ?? []).map((e) => e.valueFrom?.secretKeyRef?.name).filter(Boolean))].sort();

test('L4 every container that connects has the CA file of the server, mounted, and a host name that a certificate can carry', () => {
  let seen = 0;
  for (const build of ['1.6.1', '1.7.1', '1.9.1']) {
    for (const o of renderProduct(build)) {
      const pod = o.spec?.jobTemplate?.spec.template.spec ?? o.spec?.template?.spec; if (!pod) continue;
      // No final dot in the name; asked as it is, not first with the search list of the Pod.
      assert.deepEqual(pod.dnsConfig, { options: [{ name: 'ndots', value: '1' }] });
      assert.deepEqual(pod.volumes.find((v) => v.name === 'db-ca'), { name: 'db-ca', secret: { secretName: 'db-ca', items: [{ key: 'ca.crt', path: 'ca.crt' }] } });
      for (const c of [...(pod.initContainers ?? []), ...pod.containers]) {
        const v = Object.fromEntries(c.env.map((e) => [e.name, e.value])); seen += 1;
        assert.equal(v.DR_DB_CA, '/db-ca/ca.crt', `${build} ${o.kind} ${c.name}`); assert.equal(v.DR_HOST, 'shared-rw.data.svc.cluster.local');
        assert.deepEqual(c.volumeMounts.find((m) => m.name === 'db-ca'), { name: 'db-ca', mountPath: '/db-ca', readOnly: true });
      }
    }
  }
  assert.equal(seen, 9);
});
test('L4 while the product waits for the platform\'s part: the workload at zero in the first wave, no migration and no backfill', () => {
  for (const [build, t] of [['1.6.1', {}], ['1.7.1', { tier: 'premium', move: 'standard-to-premium' }], ['1.9.1', {}]]) {
    const o = renderProduct(build, { ...t, productWaits: true });
    assert.deepEqual(o.filter((x) => ['Job', 'CronJob'].includes(x.kind)), [], build);
    const [d] = of(o, 'Deployment'); assert.equal(d.spec.replicas, 0); assert.equal(d.metadata.annotations['argocd.argoproj.io/sync-wave'], '-1');
  }
});
test('L4 lock is shorter than statement, statement than Job; exits 10 and 11 fail at once', () => {
  for (const [build, deadline] of [['1.7.1', 600], ['1.9.1', 1800]]) {
    const { spec } = of(renderProduct(build), 'Job')[0]; const pod = spec.template.spec; const main = pod.containers.find((c) => c.name === 'migrate'); const v = Object.fromEntries(main.env.map((e) => [e.name, Number(e.value)]));
    assert.ok(v.DR_LOCK_SECONDS * v.DR_LOCK_TRIES + v.DR_LOCK_PAUSE * (v.DR_LOCK_TRIES - 1) < v.DR_STATEMENT_SECONDS && v.DR_STATEMENT_SECONDS < spec.activeDeadlineSeconds);
    assert.deepEqual([spec.activeDeadlineSeconds, spec.backoffLimit, spec.podReplacementPolicy, pod.restartPolicy], [deadline, 2, 'Failed', 'Never']);
    const [rule] = spec.podFailurePolicy.rules; assert.equal(rule.action, 'FailJob'); assert.deepEqual([rule.onExitCodes.operator, rule.onExitCodes.values, rule.onExitCodes.containerName], ['In', [10, 11], undefined]);
    assert.deepEqual((pod.initContainers ?? []).map((c) => c.name), build === '1.9.1' ? ['shut-out', 'copy'] : []);
    // The copy runs psql and pg_dump, which read PG* and not DR_*: without them it would look for a local server.
    for (const c of (pod.initContainers ?? []).filter((x) => x.name === 'copy')) {
      const env = Object.fromEntries(c.env.map((e) => [e.name, e.value ?? e.valueFrom]));
      assert.ok(env.DR_HOST); assert.equal(env.PGHOST, env.DR_HOST); assert.equal(env.PGPORT, env.DR_PORT);
      assert.deepEqual([env.PGUSER, env.PGPASSWORD], [env.DR_USER, env.DR_PASSWORD]);
    }
  }
});
test('L4 a returned file, the same build with the next attempt, runs the migrator again and leaves the workload as it is', () => {
  const at = (attempt) => objects(helm(product['1.6.1'], [file(tenantText()), file(release('1.6.1').replace('attempt: 1', `attempt: ${attempt}`))], ['expectedId=dr-a', 'expectedEnv=prod', 'expectedGeneration=1', `expectedChart=${digest}`]));
  const [a, b] = [at(1), at(2)]; assert.deepEqual(of(b, 'Deployment'), of(a, 'Deployment')); assert.notDeepEqual(names(b, 'Job'), names(a, 'Job'));
});
test('L4 the Job\'s name carries build, attempt, tier and move, so that a change of tier runs the migrator again', () => {
  const name = (t) => of(renderProduct('1.7.1', t), 'Job')[0].metadata.name;
  assert.equal(name({}), 'migrate-1.7.1-1-standard-none'); assert.equal(name({ tier: 'premium', move: 'standard-to-premium' }), 'migrate-1.7.1-1-premium-standard-to-premium');
});
test('L4 the backfill: a CronJob of R1 only, after the workload, one run at a time, off when suspended', () => {
  const o = renderProduct('1.6.1'); const [c] = of(o, 'CronJob'); const wave = (x) => Number(x.metadata.annotations['argocd.argoproj.io/sync-wave']);
  assert.equal(c.spec.schedule, '*/5 * * * *'); assert.equal(c.spec.concurrencyPolicy, 'Forbid'); assert.ok(wave(c) > wave(of(o, 'Deployment')[0])); assert.ok(wave(of(o, 'Deployment')[0]) > wave(of(o, 'Job')[0]));
  assert.equal(of(renderProduct('1.7.1'), 'CronJob').length, 0);
  const off = renderProduct('1.6.1', { lifecycle: 'suspended' }); assert.equal(of(off, 'CronJob').length + of(off, 'Job').length, 0); assert.equal(of(off, 'Deployment')[0].spec.replicas, 0);
});
test('L4 nothing but the Job is applied before the Job: a refusal does not change the configuration of the running build', () => {
  const o = renderProduct('1.7.1'); const job = Number(of(o, 'Job')[0].metadata.annotations['argocd.argoproj.io/sync-wave']);
  for (const x of o.filter((y) => y.kind !== 'Job')) assert.ok(Number(x.metadata.annotations['argocd.argoproj.io/sync-wave']) > job || x.metadata.name.includes('1.7.1'), `${x.kind} ${x.metadata.name}`);
});
test('L4 the owner\'s Secret is in the migration Job and in the backfill only; the workload has the one of its release, and the migration waits for it', () => {
  const o = renderProduct('1.6.1');
  assert.deepEqual(secretsOf(of(o, 'Deployment')[0].spec.template.spec), ['db-1-6']); assert.deepEqual(secretsOf(of(o, 'Job')[0].spec.template.spec), ['db-1-6', 'db-credentials']);
  assert.deepEqual(secretsOf(of(o, 'CronJob')[0].spec.jobTemplate.spec.template.spec), ['db-credentials']);
  assert.deepEqual(secretsOf(of(renderProduct('1.9.1'), 'Job')[0].spec.template.spec), ['db-1-9', 'db-backup', 'db-credentials']);
  for (const v of ['1.6.1', '1.7.1', '1.9.1']) assert.doesNotThrow(() => checkObjects(renderProduct(v).map((x) => JSON.stringify(x)).join('\n---\n'), { suspended: false, allowHooks: false }));
});
test('L4 the platform\'s tenant chart makes every Secret that the products ask for, with the server\'s certificate; the backup\'s is the gate\'s', () => {
  const made = of(renderTenant({ logins: ['1.7', '1.6'] }), 'ExternalSecret').filter((o) => o.metadata.namespace === 'tenant-dr-a').map((o) => o.spec.target.name);
  for (const v of ['1.6.1', '1.7.1']) {
    const pods = renderProduct(v).map((o) => o.spec?.jobTemplate?.spec.template.spec ?? o.spec?.template?.spec).filter(Boolean);
    const asked = new Set(pods.flatMap((p) => [...secretsOf(p), ...p.volumes.map((x) => x.secret?.secretName).filter(Boolean)]));
    assert.ok(asked.has(`db-1-${v[2]}`) && asked.has('db-ca')); assert.deepEqual([...asked].filter((x) => !made.includes(x)), [], v);
  }
});
test('L7 the longest id and the longest release number: every name of the platform\'s objects fits in 63 characters; the product chart refuses what is no id', () => {
  const id = `a${'b'.repeat(28)}c`; const o = renderTenant({ id, logins: ['9999.9999', '1.6'], loginsLeave: ['9999.9998'], loginsRequest: '5f0c9a3e' });
  assert.ok(o.some((x) => x.metadata.name.includes('9999-9999')) && o.some((x) => x.spec?.name?.includes('9999_9999')));
  assert.deepEqual(o.flatMap((x) => [x.metadata.name, x.kind === 'DatabaseRole' ? x.spec.name : '', x.spec?.target?.name ?? '']).filter((x) => x.length > 63), []);
  for (const bad of ['acme--r-1-6', 'a'.repeat(31)]) assert.throws(() => helm(product['1.7.1'], [file(tenantText({ id: bad })), file(release('1.7.1').replaceAll('dr-a', bad))], [`expectedId=${bad}`, 'expectedEnv=prod', 'expectedGeneration=1', `expectedChart=${digest}`]), /\/id|at '\/id'|id:/, bad);
});
