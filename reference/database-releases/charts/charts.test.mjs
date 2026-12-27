// L4 of `task db-releases:check`: what the tenant chart and the product chart render from a release file.
import { after, test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { checkObjects, objects } from '../../gitops-promotion/writer/chart.mjs';
import { renderFile } from '../writer/writer.mjs';
import { composeProduct, composeTenant } from './compose.mjs';

const dir = mkdtempSync(join(tmpdir(), 'dbrel-charts-')); after(() => rmSync(dir, { recursive: true, force: true }));
const TODAY = fileURLToPath(new URL('../../gitops-promotion/charts/tenant', import.meta.url));
const digest = `sha256:${'a'.repeat(64)}`; const commit = 'c'.repeat(40);
const tenant = composeTenant(join(dir, 'tenant')); const product = Object.fromEntries(['1.6.1', '1.7.1', '1.9.1'].map((v) => [v, composeProduct(join(dir, v), { version: v, commit, imageDigest: digest })]));
let n = 0; const file = (text) => { const p = join(dir, `v${n += 1}.yaml`); writeFileSync(p, text); return p; };
const tenantText = (more = {}) => Object.entries({ id: 'dr-a', env: 'prod', generation: 1, tier: 'standard', class: 'customer', cluster: 'in-cluster', ring: 'early', lifecycle: 'active', ...more }).map(([k, v]) => `${k}: ${JSON.stringify(v)}\n`).join('');
const release = (build, more = {}) => renderFile({ env: 'prod', id: 'dr-a', generation: 1, release: { number: build.slice(0, 3), build, commit, chart: digest, attempt: 1, config: { commit, values: {} }, ...more } });
const helm = (chart, files, sets) => execFileSync('helm', ['template', 'x', chart, ...files.flatMap((f) => ['-f', f]), '-f', join(chart, 'values.yaml'), ...sets.flatMap((s) => ['--set-string', s])], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] });
const renderTenant = (rel, t = {}, chart = tenant) => helm(chart, [file(tenantText(t)), ...(rel ? [file(rel)] : [])], ['expectedId=dr-a', 'expectedCluster=in-cluster']);
const renderProduct = (build, more, t = {}) => objects(helm(product[build], [file(tenantText(t)), file(release(build, more))], ['expectedId=dr-a', 'expectedEnv=prod', 'expectedGeneration=1', `expectedChart=${digest}`]));
const of = (list, kind) => list.filter((o) => o.kind === kind); const names = (list, kind) => of(list, kind).map((o) => o.metadata.name).sort();
const secretsOf = (podSpec) => [...new Set([...(podSpec.initContainers ?? []), ...podSpec.containers].flatMap((c) => c.env ?? []).map((e) => e.valueFrom?.secretKeyRef?.name).filter(Boolean))].sort();
const two = { previous: '1.6', logins: ['1.7', '1.6'] };

test('L4 a tenant without a release file renders as today; a file without previous adds the delivery of the CA and nothing else', () => {
  const today = renderTenant(null, {}, TODAY); assert.equal(renderTenant(null), today);
  const id = (o) => `${o.kind}/${o.metadata.namespace}/${o.metadata.name}`; const [a, b] = [objects(today), objects(renderTenant(release('1.7.1')))];
  assert.deepEqual(b.filter((o) => !a.some((x) => id(x) === id(o))).map(id).sort(), ['ExternalSecret/tenant-dr-a/db-ca', 'Role/data/tenant-dr-a--db-ca', 'RoleBinding/data/tenant-dr-a--db-ca']);
  for (const o of a) assert.deepEqual(b.find((x) => id(x) === id(o)), o);
});
test('L4 a tenant may read the CA\'s certificate and never the Secret of CloudNativePG, which holds the CA\'s key too', () => {
  for (const logins of [undefined, ['1.7', '1.6']]) {
    const o = objects(renderTenant(release('1.7.1', logins ? { previous: '1.6', logins } : {})));
    const readable = of(o, 'Role').flatMap((r) => r.rules).flatMap((r) => { assert.ok(r.resourceNames?.length, 'a right on named Secrets only'); return r.resourceNames; });
    assert.ok(readable.includes('shared-ca-cert')); assert.ok(!readable.includes('shared-ca'));
    assert.deepEqual(of(o, 'ExternalSecret').find((x) => x.metadata.name === 'db-ca').spec.data, [{ secretKey: 'ca.crt', remoteRef: { key: 'shared-ca-cert', property: 'ca.crt' } }]);
  }
  assert.ok(!names(objects(renderTenant(release('1.7.1', two), { lifecycle: 'purge' })), 'ExternalSecret').includes('db-ca'));
  const platform = objects(readFileSync(fileURLToPath(new URL('../cluster/ca.yaml', import.meta.url)), 'utf8'));
  const [copy] = of(platform, 'ExternalSecret'); assert.equal(copy.spec.target.name, 'shared-ca-cert'); assert.deepEqual(copy.spec.data, [{ secretKey: 'ca.crt', remoteRef: { key: 'shared-ca', property: 'ca.crt' } }]); assert.equal(copy.spec.dataFrom, undefined);
});
test('L4 every container that connects has the CA file of the server, mounted, and a host name that a certificate can carry', () => {
  let seen = 0;
  for (const build of ['1.6.1', '1.7.1', '1.9.1']) {
    for (const o of renderProduct(build, { previous: '1.6', logins: [build.slice(0, 3), '1.5'] })) {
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
test('L4 the logins of the file, up to four: a role, a password and a delivered Secret for each; the owner is a member of each', () => {
  for (const logins of [['1.7', '1.6'], ['1.7', '1.6', '1.5', '1.4']]) {
    const o = objects(renderTenant(release('1.7.1', { previous: '1.6', logins }))); const slug = logins.map((l) => l.replace('.', '-')).sort();
    assert.deepEqual(names(o, 'DatabaseRole').sort(), ['tenant-dr-a', ...slug.map((s) => `tenant-dr-a--r-${s}`)].sort()); assert.deepEqual(names(o, 'Password'), ['tenant-dr-a-db', ...slug.map((s) => `tenant-dr-a--r-${s}-db`)].sort());
    const roles = Object.fromEntries(of(o, 'DatabaseRole').map((r) => [r.metadata.name, r.spec]));
    assert.deepEqual(roles['tenant-dr-a'].inRoles.sort(), logins.map((l) => `tenant_dr_a__r_${l.replace('.', '_')}`).sort());
    for (const s of slug) { const r = roles[`tenant-dr-a--r-${s}`]; assert.equal(r.databaseRoleReclaimPolicy, 'delete'); assert.equal(r.login, true); assert.equal(r.connectionLimit, 20); assert.equal(r.superuser || r.createdb || r.createrole, false); }
    assert.ok(slug.every((s) => names(o, 'ExternalSecret').includes(`db-${s}`)));
    assert.ok(of(o, 'DatabaseRole').filter((r) => r.metadata.name !== 'tenant-dr-a').every((r) => !r.metadata.annotations['argocd.argoproj.io/sync-options']), 'a login that leaves the file is pruned');
  }
  assert.throws(() => renderTenant(release('1.7.1', two).replace('["1.7","1.6"]', '["1","2","3","4","5"]')), /four|logins/);
});
const renderId = (id, rel, chart = tenant) => objects(helm(chart, [file(tenantText({ id })), file(rel)], [`expectedId=${id}`, 'expectedCluster=in-cluster']));
// Every name that a tenant's objects bring outside its own namespace: objects, roles of the server, Secrets that a Role opens.
const claims = (list, id) => list.flatMap((o) => [
  ...(o.metadata.namespace === `tenant-${id}` ? [] : [`${o.kind}/${o.metadata.namespace ?? ''}/${o.metadata.name}`]),
  ...(o.kind === 'DatabaseRole' ? [`role of the server ${o.spec.name}`] : []), ...(o.kind === 'Database' ? [`database ${o.spec.name}`] : []),
  ...(o.kind === 'ExternalSecret' && o.spec.target?.name ? [`Secret/${o.metadata.namespace}/${o.spec.target.name}`] : []),
  ...(o.kind === 'Role' ? o.rules.flatMap((r) => r.resourceNames).filter((n) => n !== 'shared-ca-cert').map((n) => `opens ${o.metadata.namespace}/${n}`) : []),
]);
test('L7 tenants whose ids begin alike share no object, no role of the server and no Secret that a Role opens', () => {
  const ids = ['acme', 'acme-1-6', 'acme-1-6-db', 'acme-1-7', 'acme-corp', 'acme-db', 'acme-db-ca', 'acme-r-1-6']; const owner = new Map(); const shared = [];
  for (const id of ids) for (const c of new Set(claims(renderId(id, release('1.7.1', two).replaceAll('dr-a', id)), id))) { if (owner.has(c)) shared.push(`${c}: ${owner.get(c)} and ${id}`); owner.set(c, id); }
  assert.deepEqual(shared, []); assert.ok(owner.size > ids.length * 10);
});
test('L7 the longest id and the longest release number stay within 63 characters, in Kubernetes and in PostgreSQL', () => {
  const id = `a${'b'.repeat(28)}c`; const o = renderId(id, release('1.7.1', { previous: '1.6', logins: ['9999.9999', '1.6'] }).replaceAll('dr-a', id)); const all = claims(o, id).map((c) => c.split(/[/ ]/).at(-1));
  assert.ok(all.some((n) => n.includes('9999-9999')) && all.some((n) => n.includes('9999_9999'))); for (const n of all) assert.ok(n.length <= 63, `${n}: ${n.length}`);
  assert.deepEqual(o.filter((x) => x.metadata.name.length > 63).map((x) => x.metadata.name), []);
});
test('L7 the charts refuse an id with two hyphens in a row or over 30 characters, and a login that is not a release number', () => {
  for (const id of ['acme--r-1-6', 'a'.repeat(31)]) {
    assert.throws(() => renderId(id, release('1.7.1', two).replaceAll('dr-a', id)), /two hyphens|30 characters/, id);
    assert.throws(() => helm(product['1.7.1'], [file(tenantText({ id })), file(release('1.7.1', two).replaceAll('dr-a', id))], [`expectedId=${id}`, 'expectedEnv=prod', 'expectedGeneration=1', `expectedChart=${digest}`]), /\/id|at '\/id'|id:/, id);
  }
  for (const bad of ['1.6-db', '01.6', '1.6.1', '12345.1', '1.6\\n', '1', '1_6']) {
    const text = release('1.7.1', two).replace('["1.7","1.6"]', `["1.7","${bad}"]`); assert.ok(text.includes(bad));
    assert.throws(() => renderTenant(text), /not a release number/, bad); assert.throws(() => helm(product['1.7.1'], [file(tenantText()), file(text)], ['expectedId=dr-a', 'expectedEnv=prod', 'expectedGeneration=1', `expectedChart=${digest}`]), /pattern/, bad);
  }
});
test('L4 a suspension switches off every login; a purge deletes every role', () => {
  for (const r of of(objects(renderTenant(release('1.7.1', two), { lifecycle: 'suspended' })), 'DatabaseRole')) assert.equal(r.spec.login, false, r.metadata.name);
  for (const r of of(objects(renderTenant(release('1.7.1', two), { lifecycle: 'purge' })), 'DatabaseRole')) assert.equal(r.spec.databaseRoleReclaimPolicy, 'delete', r.metadata.name);
});
test('L4 while the product waits for the platform\'s part: the workload at zero in the first wave, no migration and no backfill', () => {
  for (const [build, t] of [['1.6.1', {}], ['1.7.1', { tier: 'premium', move: 'standard-to-premium' }], ['1.9.1', {}]]) {
    const o = renderProduct(build, { previous: '1.5', logins: [build.slice(0, 3)] }, { ...t, productWaits: true });
    assert.deepEqual(o.filter((x) => ['Job', 'CronJob'].includes(x.kind)), [], build);
    const [d] = of(o, 'Deployment'); assert.equal(d.spec.replicas, 0); assert.equal(d.metadata.annotations['argocd.argoproj.io/sync-wave'], '-1');
  }
});
test('L4 the owner\'s Secret is in the migration Job and in the backfill only; the workload has the one of its release', () => {
  const o = renderProduct('1.6.1', { previous: '1.5', logins: ['1.6', '1.5'] });
  assert.deepEqual(secretsOf(of(o, 'Job')[0].spec.template.spec), ['db-credentials']); assert.deepEqual(secretsOf(of(o, 'CronJob')[0].spec.jobTemplate.spec.template.spec), ['db-credentials']);
  assert.deepEqual(secretsOf(of(o, 'Deployment')[0].spec.template.spec), ['db-1-6']);
  assert.deepEqual(secretsOf(of(renderProduct('1.6.1', {}), 'Deployment')[0].spec.template.spec), ['db-credentials'], 'without logins: as today');
});
test('L4 packaged with a login of its own, the chart asks for it without a word in the release file; the migration waits for it too', () => {
  const chart = composeProduct(join(dir, 'own'), { version: '1.9.1', commit, imageDigest: digest, ownLogin: true });
  const o = objects(helm(chart, [file(tenantText({ logins: ['1.9', '1.8'], loginsLeave: ['1.7'] })), file(release('1.9.1'))], ['expectedId=dr-a', 'expectedEnv=prod', 'expectedGeneration=1', `expectedChart=${digest}`]));
  assert.deepEqual(secretsOf(of(o, 'Deployment')[0].spec.template.spec), ['db-1-9']); assert.deepEqual(secretsOf(of(o, 'Job')[0].spec.template.spec), ['db-1-9', 'db-backup', 'db-credentials']);
  assert.ok(of(o, 'Job')[0].spec.template.spec.initContainers.every((c) => c.name !== 'migrate')); assert.doesNotThrow(() => checkObjects(o.map((x) => JSON.stringify(x)).join('\n---\n'), { suspended: false, allowHooks: false }));
});
test('L4 lock is shorter than statement, statement than Job; exits 10 and 11 fail at once', () => {
  for (const [build, deadline] of [['1.7.1', 600], ['1.9.1', 1800]]) {
    const { spec } = of(renderProduct(build, { previous: '1.6', logins: ['1.7', '1.6'] }), 'Job')[0]; const pod = spec.template.spec; const main = pod.containers.find((c) => c.name === 'migrate'); const v = Object.fromEntries(main.env.map((e) => [e.name, Number(e.value)]));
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
  const at = (attempt, logins) => objects(helm(product['1.6.1'], [file(tenantText()), file(release('1.6.1', { previous: '1.5', logins }).replace('attempt: 1', `attempt: ${attempt}`))], ['expectedId=dr-a', 'expectedEnv=prod', 'expectedGeneration=1', `expectedChart=${digest}`]));
  const [a, b] = [at(1, ['1.6', '1.5']), at(2, ['1.6', '1.5', '1.7'])]; assert.deepEqual(of(b, 'Deployment'), of(a, 'Deployment')); assert.notDeepEqual(names(b, 'Job'), names(a, 'Job'));
});
test('L4 the Job\'s name carries build, attempt, tier and move, so that a change of tier runs the migrator again', () => {
  const name = (t) => of(renderProduct('1.7.1', two, t), 'Job')[0].metadata.name;
  assert.equal(name({}), 'migrate-1.7.1-1-standard-none'); assert.equal(name({ tier: 'premium', move: 'standard-to-premium' }), 'migrate-1.7.1-1-premium-standard-to-premium');
});
test('L4 the backfill: a CronJob of R1 only, after the workload, one run at a time, off when suspended', () => {
  const o = renderProduct('1.6.1', { previous: '1.5', logins: ['1.6', '1.5'] }); const [c] = of(o, 'CronJob'); const wave = (x) => Number(x.metadata.annotations['argocd.argoproj.io/sync-wave']);
  assert.equal(c.spec.schedule, '*/5 * * * *'); assert.equal(c.spec.concurrencyPolicy, 'Forbid'); assert.ok(wave(c) > wave(of(o, 'Deployment')[0])); assert.ok(wave(of(o, 'Deployment')[0]) > wave(of(o, 'Job')[0]));
  assert.equal(of(renderProduct('1.7.1', two), 'CronJob').length, 0);
  const off = renderProduct('1.6.1', { previous: '1.5', logins: ['1.6', '1.5'] }, { lifecycle: 'suspended' }); assert.equal(of(off, 'CronJob').length + of(off, 'Job').length, 0); assert.equal(of(off, 'Deployment')[0].spec.replicas, 0);
});
test('L4 nothing but the Job is applied before the Job: a refusal does not change the configuration of the running build', () => {
  const o = renderProduct('1.7.1', two); const job = Number(of(o, 'Job')[0].metadata.annotations['argocd.argoproj.io/sync-wave']);
  for (const x of o.filter((y) => y.kind !== 'Job')) assert.ok(Number(x.metadata.annotations['argocd.argoproj.io/sync-wave']) > job || x.metadata.name.includes('1.7.1'), `${x.kind} ${x.metadata.name}`);
});
