// changeover.sh against a cluster that is a file (testkit.mjs): the order of what it does, what it refuses, that no Pod is
// made anew, and that the way back ends where it began. Git, Helm and the script are real. Part of
// `task release-files:check`. The same on minikube, with Argo CD: check.sh changeover.
import { after, before, describe, test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync, spawn, spawnSync } from 'node:child_process';
import { chmodSync, existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { COMMIT, build, builds, cleanup, layout, root, tenantFile } from '../../gitops-promotion/writer/testkit.mjs';
import { renderRelease } from '../../gitops-promotion/writer/format.mjs';
import { packChart, writeLayout } from '../../gitops-promotion/writer/oci.mjs';
import { MARK } from './plan.mjs';
import { call } from './testkit.mjs';

const at = (p) => fileURLToPath(new URL(p, import.meta.url));
let NEW; const REAL_HELM = execFileSync('which', ['helm'], { encoding: 'utf8' }).trim();
let server; let port; const bin = join(root, 'bin');
const tool = (name, body) => { writeFileSync(join(bin, name), `#!/bin/bash\n${body}\n`); chmodSync(join(bin, name), 0o755); };
before(async () => {
  build('1.6.1'); mkdirSync(bin);
  execFileSync(REAL_HELM, ['package', at('../../gitops-promotion/charts/placeholder'), '-d', root], { stdio: 'ignore' });
  const placeholder = packChart(join(root, 'product-0.0.1.tgz')); writeLayout(layout, placeholder); NEW = placeholder.digest;
  // The registry: the charts of the layout, and the placeholder by its version.
  server = createServer((q, r) => {
    if (q.method === 'POST') { // kubectl or helm: what it is, the folder of the cluster, how many arguments, these, standard input
      const parts = []; q.on('data', (d) => parts.push(d)); q.on('end', () => {
        const [as, dir, count, ...rest] = Buffer.concat(parts).toString('utf8').split('\0'); const { ok: fine, text } = call(as, dir, rest.slice(0, Number(count)), rest.slice(Number(count)).join('\0'));
        r.writeHead(fine ? 200 : 500); r.end(text);
      }); return;
    }
    const name = q.url.split('/').at(-1);
    if (name === '0.0.1') { r.writeHead(200, { 'docker-content-digest': NEW }); r.end(); return; }
    const f = join(layout, name.replace(':', '-')); if (existsSync(f)) r.end(readFileSync(f)); else { r.writeHead(name === '' ? 200 : 404); r.end(); }
  });
  await new Promise((done) => { server.listen(0, '127.0.0.1', done); }); port = server.address().port;
  tool('podman', 'case "$*" in "machine list"*) echo "cad true" ;; "machine inspect"*) echo true ;; *) exit 1 ;; esac');
  tool('minikube', 'exit 1'); 
  // Half a second is the wait for a port-forward, 60 times (lib.sh): made too short, a busy computer has not answered by then.
  tool('sleep', 'case "$1" in 0.5) exec /bin/sleep 0.15 ;; *) exec /bin/sleep 0.02 ;; esac');
  const ask = (as) => `code="$({ printf '%s\\0' ${as} "$FAKE" "$#" "$@"; case "$*" in (*"-f -"*) cat ;; esac; } | curl -s -o "$FAKE/answer.$$" -w '%{http_code}' --data-binary @- "http://127.0.0.1:${port}/call")"
if [ "$code" = 200 ]; then printf '%s\\n' "$(<"$FAKE/answer.$$")"; else printf '%s\\n' "$(<"$FAKE/answer.$$")" >&2; exit 1; fi`;
  tool('kubectl', ask('kubectl')); tool('helm', `[ "$1" = --kube-context ] || exec "${REAL_HELM}" "$@"\n${ask('helm')}`);
});
after(() => { server.close(); cleanup(); });

const git = (dir, ...a) => execFileSync('git', ['-c', 'user.name=t', '-c', 'user.email=t@example.invalid', '-c', 'commit.gpgsign=false', ...a], { cwd: dir, encoding: 'utf8' }).trim();
const set = (name, digest) => JSON.parse(readFileSync(at(`./one-application/${name}.json`), 'utf8').replaceAll('__PLACEHOLDER__', digest));
let n = 0;
/** Two tenants with one Application each: acme runs a build, beta is on the placeholder. */
function cluster() {
  const dir = join(root, `cluster-${n += 1}`); mkdirSync(join(dir, 'git'), { recursive: true });
  const heads = {};
  const repository = (name, files) => {
    const work = join(dir, 'work', name); for (const [p, text] of Object.entries(files)) { mkdirSync(join(work, p, '..'), { recursive: true }); writeFileSync(join(work, p), text); }
    git(work, 'init', '-q', '-b', 'main'); git(work, 'add', '-A'); git(work, 'commit', '-q', '-m', 'x'); git(dir, 'clone', '-q', '--bare', work, join(dir, 'git', `${name}.git`));
    heads[`http://git.gitops.svc.cluster.local.:8080/git/${name}.git`] = git(work, 'rev-parse', 'HEAD');
  };
  repository('platform', { 'charts/tenant/Chart.yaml': 'apiVersion: v2\nname: tenant\nversion: 0.1.0\n', 'charts/tenant/values.yaml': 'platform: {}\n', 'charts/tenant/values-cluster.yaml': 'platform: {}\n', 'charts/tenant/templates/sa.yaml': 'apiVersion: v1\nkind: ServiceAccount\nmetadata: {name: product-deployer, namespace: "tenant-{{ .Values.id }}"}\n' });
  repository('tenants', { 'tenants/acme.yaml': tenantFile({ id: 'acme', env: 'prod' }), 'tenants/beta.yaml': tenantFile({ id: 'beta', env: 'test' }) });
  repository('releases', { 'test/waves.yaml': 'env: "test"\nsteps:\n' });
  repository('releases-prod', { 'prod/releases/local/acme.yaml': renderRelease({ env: 'prod', id: 'acme', generation: 1, release: { number: '1.6', build: '1.6.1', commit: COMMIT, chart: builds['1.6.1'].chart, attempt: 1, config: { commit: COMMIT, values: {} } } }) });
  const object = (group, kind, ns, name) => ({ apiVersion: group ? `${group}/v1` : 'v1', kind, metadata: { name, namespace: ns, uid: `uid-${ns}-${name}`, resourceVersion: '1', annotations: { [MARK]: `${ns}:${group}/${kind}:${ns}/${name}`, 'argocd.argoproj.io/sync-options': 'Prune=false,Delete=false' } } });
  const mine = [['', 'ConfigMap', 'only-in-1.6.1'], ['apps', 'Deployment', 'app'], ['batch', 'Job', 'migrate-1.6.1-1']];
  const account = (ns) => object('', 'ServiceAccount', ns, 'product-deployer');
  const project = (name) => ({ metadata: { name }, spec: { ...JSON.parse(readFileSync(at('./one-application/appproject.json'), 'utf8')).spec, ...(name === 'tenants' && { syncWindows: undefined }) } });
  const state = {
    clock: 1, port, heads, placeholder: NEW, tenants: [{ id: 'acme', env: 'prod', chart: builds['1.6.1'].chart }, { id: 'beta', env: 'test' }],
    rows: JSON.stringify(['acme', 'beta'].map((id) => ({ id, state: 'ready', movePhase: null, applied: false, purge: false, waits: false, logins: false, pending: false }))),
    sets: Object.fromEntries(['tenants-nonprod', 'tenants-prod'].map((x) => [x, { ...set(x, NEW), status: {} }])), applications: {}, projects: { tenants: project('tenants'), products: project('products') },
    replicas: { 'argocd/argocd-applicationset-controller': 1, 'control-plane/tenant-manager': 1 }, release: { argocd: { project: 'tenants', productsProject: '' }, logins: { enabled: false } },
    policies: [{ metadata: { name: 'tenant-fence' }, spec: { variables: ['product', 'outlives'].map((name) => ({ name })) } }, { metadata: { name: 'product-fence' }, spec: {} }],
    settings: { 'application.sync.impersonation.enabled': 'true', 'application.sync.impersonation.enforced': 'true' },
    objects: [...mine.map(([g, k, x]) => object(g, k, 'tenant-acme', x)), account('tenant-acme'), account('tenant-beta')],
    accounts: ['tenant-acme', 'tenant-beta'].flatMap((ns) => [account(ns), object('rbac.authorization.k8s.io', 'RoleBinding', ns, 'product-deployer')]),
    rendered: [...mine.map(([g, k, x]) => ({ part: 'product', namespace: 'tenant-acme', key: `${g}/${k}:tenant-acme/${x}` })), ...['tenant-acme', 'tenant-beta'].map((ns) => ({ part: 'tenant', namespace: ns, key: `/ServiceAccount:${ns}/product-deployer` }))],
    pods: [{ kind: 'Pod', metadata: { name: 'app-1', namespace: 'tenant-acme', uid: 'pod-1', ownerReferences: [{ kind: 'ReplicaSet' }] }, status: { containerStatuses: [{ restartCount: 0 }] } }],
  };
  const c = {
    dir, folder: join(dir, 'kept'), read: () => JSON.parse(readFileSync(join(dir, 'state.json'), 'utf8')),
    write: (change) => { const x = c.read(); change(x); writeFileSync(join(dir, 'state.json'), JSON.stringify(x)); },
    did: () => (existsSync(join(dir, 'did')) ? readFileSync(join(dir, 'did'), 'utf8').split('\n').filter(Boolean) : []), forget: () => writeFileSync(join(dir, 'did'), ''),
    tenant: (t) => { const work = join(dir, 'work', 'tenants'); writeFileSync(join(work, `tenants/${t.id}.yaml`), tenantFile(t)); git(work, 'add', '-A'); git(work, 'commit', '-q', '-m', 'y'); git(work, 'push', '-q', join(dir, 'git', 'tenants.git'), 'main'); c.write((x) => { x.heads['http://git.gitops.svc.cluster.local.:8080/git/tenants.git'] = git(work, 'rev-parse', 'HEAD'); }); },
    marks: () => Object.fromEntries(c.read().objects.map((o) => [`${o.metadata.namespace}/${o.metadata.name}`, o.metadata.annotations[MARK].split(':')[0]])),
  };
  writeFileSync(join(dir, 'state.json'), JSON.stringify(state)); assert.ok(call('kubectl', dir, ['--context', 'cad', 'annotate']).ok); // the first comparison
  return c;
}
// The new layout is the real one, as reference/gitops/applicationsets.sh prints it.
function changeover(c, ...args) {
  const { CAD_PROFILE, ...env } = process.env;
  const child = spawn('bash', [at('./changeover.sh'), ...args], { env: { ...env, PATH: `${bin}:${env.PATH}`, FAKE: c.dir, SPLIT_LIMIT_MINUTES: '1', SPLIT_LOOK_SECONDS: '1', ...c.env,
    GIT_CONFIG_COUNT: '1', GIT_CONFIG_KEY_0: `url.${c.dir}/git/.insteadOf`, GIT_CONFIG_VALUE_0: `http://127.0.0.1:${port}/git/` } });
  let said = ''; for (const o of [child.stdout, child.stderr]) o.on('data', (d) => { said += d; });
  return new Promise((done) => { child.on('close', (status) => done({ status, said })); });
}
const ok = async (c, ...args) => { const r = await changeover(c, ...args); assert.equal(r.status, 0, r.said); return r.said; };
const refused = async (c, why, ...args) => { const r = await changeover(c, ...args); assert.notEqual(r.status, 0, r.said); assert.match(r.said, why); return r.said; };
const open = (c) => { const x = c.read(); return [Object.values(x.projects).map((p) => p.spec.syncWindows ?? null), x.replicas]; };

// Each test has a cluster, a folder and repositories of its own; the script mostly waits for other programs.
describe('changeover.sh', { concurrency: 4 }, () => {
test('plan writes the list for a person and changes nothing', async () => {
  const c = cluster(); const was = c.read().objects;
  const said = await ok(c, 'plan', c.folder);
  assert.match(said, /acme: Deployment tenant-acme\/app, uid uid-tenant-acme-app: tenant-acme -> tenant-acme--product/);
  assert.equal(JSON.parse(readFileSync(join(c.folder, 'plan.json'), 'utf8')).length, 3);
  assert.deepEqual(c.did(), []); assert.deepEqual(c.read().objects, was);
});
test('plan stops at an object that does not fit', async () => {
  const c = cluster(); c.write((x) => { const o = structuredClone(x.objects[0]); o.metadata.name = 'foreign'; o.metadata.annotations[MARK] = 'tenant-acme:/ConfigMap:tenant-acme/foreign'; x.objects.push(o); x.rendered.push({ part: 'product', namespace: 'tenant-acme', key: '/ConfigMap:tenant-acme/foreign' }); });
  await refused(c, /acme: \/ConfigMap:tenant-acme\/foreign has the mark/, 'plan', c.folder);
  assert.ok(!existsSync(join(c.folder, 'plan.json')));
});
test('apply, then back, then apply again: in this order, with the same Pods, and back to where it began', async () => {
  const c = cluster(); const pods = c.read().pods; const [windows, replicas] = open(c);
  await ok(c, 'plan', c.folder);
  await refused(c, /release writer/, 'apply', c.folder);
  assert.deepEqual(c.did(), []);
  c.write((x) => { x.touched = ['app']; }); // somebody writes the status between the list and the change
  await ok(c, 'apply', c.folder, '--writer-stopped');
  const shut = ['scale tenant-manager 0 productsProject=', 'windows tenants deny', 'windows products deny', 'scale argocd-applicationset-controller 0'];
  assert.deepEqual(c.did(), [...shut, 'apply sets products-nonprod products-prod tenants-nonprod tenants-prod', 'scale argocd-applicationset-controller 1',
    'mark /ConfigMap:tenant-acme/only-in-1.6.1 tenant-acme--product', 'mark apps/Deployment:tenant-acme/app tenant-acme--product', 'mark batch/Job:tenant-acme/migrate-1.6.1-1 tenant-acme--product',
    'windows tenants open', 'windows products open', 'helm productsProject=products', 'scale tenant-manager 1 productsProject=products']);
  assert.deepEqual(c.read().pods, pods); assert.deepEqual(open(c), [windows, replicas]);
  assert.deepEqual(c.marks(), { 'tenant-acme/only-in-1.6.1': 'tenant-acme--product', 'tenant-acme/app': 'tenant-acme--product', 'tenant-acme/migrate-1.6.1-1': 'tenant-acme--product', 'tenant-acme/product-deployer': 'tenant-acme', 'tenant-beta/product-deployer': 'tenant-beta' });
  assert.deepEqual(Object.keys(c.read().applications).sort(), ['tenant-acme', 'tenant-acme--product', 'tenant-beta', 'tenant-beta--product']);

  c.forget(); await ok(c, 'back', c.folder);
  assert.deepEqual(c.did(), ['scale tenant-manager 0 productsProject=products', ...shut.slice(1), 'delete set products-nonprod orphan', 'delete set products-prod orphan',
    'finalizers tenant-acme--product none', 'delete application tenant-acme--product', 'finalizers tenant-beta--product none', 'delete application tenant-beta--product',
    'mark /ConfigMap:tenant-acme/only-in-1.6.1 tenant-acme', 'mark apps/Deployment:tenant-acme/app tenant-acme', 'mark batch/Job:tenant-acme/migrate-1.6.1-1 tenant-acme',
    'apply sets tenants-nonprod tenants-prod', 'scale argocd-applicationset-controller 1', 'windows tenants open', 'windows products open', 'helm productsProject=', 'scale tenant-manager 1 productsProject=']);
  assert.deepEqual(c.read().pods, pods); assert.deepEqual(open(c), [windows, replicas]);
  assert.deepEqual([...new Set(Object.values(c.marks()))], ['tenant-acme', 'tenant-beta']);
  assert.equal(c.read().applications['tenant-acme'].spec.sources.length, 4);

  c.forget(); await ok(c, 'plan', c.folder); await ok(c, 'apply', c.folder, '--writer-stopped');
  assert.deepEqual(c.read().pods, pods);
});
test('apply refuses a list that is no longer the one that was read, before anything is shut', async () => {
  const c = cluster(); await ok(c, 'plan', c.folder);
  c.write((x) => { x.objects.find((o) => o.metadata.name === 'app').metadata.uid = 'another'; });
  await refused(c, /made anew since the list/, 'apply', c.folder, '--writer-stopped');
  assert.deepEqual(c.did(), []);
  await refused(cluster(), /run plan first/, 'apply', join(root, 'nothing'), '--writer-stopped');
});
test('windows that were there come back as they were', async () => {
  const of = (name) => [{ kind: 'allow', schedule: '0 8 * * 1-5', duration: '8h', applications: [name], manualSync: true }];
  const [first, second] = [of('tenant-acme'), of('tenant-acme--product')];
  const c = cluster(); c.write((x) => { x.projects.tenants.spec.syncWindows = first; x.projects.products.spec.syncWindows = first; });
  await refused(c, /acme: the window .*tenant-acme--product/, 'plan', c.folder);
  c.write((x) => { x.projects.products.spec.syncWindows = second; });
  await ok(c, 'plan', c.folder); await ok(c, 'apply', c.folder, '--writer-stopped');
  assert.deepEqual(open(c)[0], [first, second]);
  await ok(c, 'back', c.folder); assert.deepEqual(open(c)[0], [first, second]);
});
test('an apply that stops halfway leaves everything shut and says what to run; back puts it right', async () => {
  for (const failOn of ['apply -f -', 'annotate applications.argoproj.io', 'scale deployment/argocd-applicationset-controller --replicas=1']) {
    const c = cluster(); const pods = c.read().pods; const was = open(c);
    await ok(c, 'plan', c.folder); c.write((x) => { x.failOn = failOn; });
    await refused(c, /changeover\.sh back/, 'apply', c.folder, '--writer-stopped');
    for (const w of open(c)[0]) assert.equal(w[0].kind, 'deny', failOn);
    assert.equal(c.read().replicas['control-plane/tenant-manager'], 0);
    await refused(c, /stopped halfway/, 'apply', c.folder, '--writer-stopped');
    await ok(c, 'back', c.folder);
    assert.deepEqual(c.read().pods, pods); assert.deepEqual(open(c), was); assert.deepEqual([...new Set(Object.values(c.marks()))], ['tenant-acme', 'tenant-beta']);
  }
});
test('back is refused while a tenant is being opened, and opens what it had shut', async () => {
  const c = cluster(); await ok(c, 'plan', c.folder); await ok(c, 'apply', c.folder, '--writer-stopped'); const was = open(c); c.forget();
  c.tenant({ id: 'beta', env: 'test', productWaits: true });
  await refused(c, /beta: its file has productWaits/, 'back', c.folder);
  assert.deepEqual(c.did(), []); assert.deepEqual(open(c), was);
});
test('a tenant with logins of its releases: plan and apply refuse before anything is shut, and the hub stays open', async () => {
  const c = cluster(); const was = open(c); const calm = c.read().rows; const row = (more) => c.write((x) => { x.rows = JSON.stringify(JSON.parse(calm).map((r) => (r.id === 'beta' ? { ...r, ...more } : r))); });
  const file = (more) => [() => c.tenant({ id: 'beta', env: 'test', ...more }), () => c.tenant({ id: 'beta', env: 'test' })], inRow = (more) => [() => row(more), () => row({})];
  await ok(c, 'plan', c.folder); c.forget(); // control: without a list
  for (const [[change, without], why] of [[file({ logins: ['1.8', 'owner'] }), /beta: its file has logins/], [file({ loginsLeave: ['1.7'] }), /beta: its file has loginsLeave/],
    [inRow({ logins: true }), /beta: its row has logins/], [inRow({ pending: true }), /beta: a commit of it is still in the outbox/]]) {
    change();
    await refused(c, why, 'apply', c.folder, '--writer-stopped'); const said = await refused(c, why, 'plan', c.folder); assert.doesNotMatch(said, /THE HUB IS SHUT/);
    assert.deepEqual(c.did(), []); assert.deepEqual(open(c), was); without();
  }
  await ok(c, 'apply', c.folder, '--writer-stopped');
});
const fence = (...variables) => (x) => { x.policies[0].spec.variables = variables.map((name) => ({ name })); };
test('lists of logins: the last act of a change-over, only under the fence of the end; back turns them off before anything else', async () => {
  const c = cluster(); await ok(c, 'plan', c.folder);
  await refused(c, /changed over with this folder/, 'logins', c.folder); // before the change-over
  await ok(c, 'apply', c.folder, '--writer-stopped'); assert.equal(c.read().release.logins.enabled, false);
  c.forget(); await refused(c, /tenant-fence/, 'logins', c.folder); assert.deepEqual(c.did(), []); // the fence of step 0 is still there
  c.write(fence('loginNames')); await ok(c, 'logins', c.folder);
  assert.deepEqual(c.did(), ['helm logins=true', 'scale tenant-manager 1 productsProject=products']); assert.equal(c.read().release.logins.enabled, true);
  await ok(c, 'logins', c.folder); // again

  // Back, with the fence of the end still there: from now on nobody gets a list, and the fence can be exchanged.
  c.forget(); await refused(c, /logins\.enabled is off now/, 'back', c.folder);
  assert.deepEqual(c.did(), ['helm logins=false', 'scale tenant-manager 1 productsProject=products']); assert.deepEqual(open(c)[0], [null, null]);
  c.write(fence('product', 'outlives')); c.forget(); await ok(c, 'back', c.folder); assert.equal(c.read().release.logins.enabled, false);
});
test('back turns the lists of logins off first, also when nothing else is in its way', async () => {
  const c = cluster(); await ok(c, 'plan', c.folder); await ok(c, 'apply', c.folder, '--writer-stopped'); c.write((x) => { x.release.logins.enabled = true; });
  c.forget(); await ok(c, 'back', c.folder);
  assert.deepEqual(c.did().slice(0, 3), ['helm logins=false', 'scale tenant-manager 1 productsProject=products', 'scale tenant-manager 0 productsProject=products']);
});
test('back leaves the lists of logins on where a tenant has one: there is no way back, and nothing was changed', async () => {
  const c = cluster(); await ok(c, 'plan', c.folder); await ok(c, 'apply', c.folder, '--writer-stopped'); c.write((x) => { x.release.logins.enabled = true; x.rows = JSON.stringify(JSON.parse(x.rows).map((r) => ({ ...r, logins: r.id === 'beta' }))); });
  c.forget(); await refused(c, /beta: its row has logins/, 'back', c.folder); assert.deepEqual(c.did(), []); assert.equal(c.read().release.logins.enabled, true);
});
test('back stops where the lists of logins cannot be turned off, and the hub stays open', async () => {
  const c = cluster(); await ok(c, 'plan', c.folder); await ok(c, 'apply', c.folder, '--writer-stopped'); c.write((x) => { x.release.logins.enabled = true; x.failOn = 'logins.enabled=false'; }); const was = open(c);
  c.forget(); const said = await refused(c, /not turned off/, 'back', c.folder); assert.doesNotMatch(said, /THE HUB IS SHUT/); assert.deepEqual(c.did(), []); assert.deepEqual(open(c), was);
});
// What the service did last, between the look and its stop: no file shows it.
const LATE = [['a list of logins that was asked for', { logins: true, pending: true }, /beta.*its row has logins/], ['its commit alone', { pending: true }, /beta.*outbox/], ['a row that waits', { waits: true }, /beta.*product_waits/], ['a commit that is still to be written', { pending: true }, /beta.*outbox/], ['a tenant that is being opened', { state: 'provisioning' }, /beta: is provisioning/]];
test('what a tenant began before the service stopped: apply and back open the hub again, with the service as it was', async () => {
  const c = cluster(); await ok(c, 'plan', c.folder); const calm = c.read().rows; const begin = (more) => c.write((x) => { x.late = JSON.stringify(JSON.parse(calm).map((r) => (r.id === 'beta' ? { ...r, ...more } : r))); });
  const settle = () => c.write((x) => { x.rows = calm; });
  const refusedAndOpen = async (what, why, ...args) => {
    const was = c.read(); const before_ = open(c); c.forget();
    const said = await refused(c, why, ...args); assert.match(said, /the hub is as it was/, what); assert.doesNotMatch(said, /THE HUB IS SHUT/, what);
    assert.deepEqual(open(c), before_, what); assert.equal(c.read().release.argocd.productsProject, was.release.argocd.productsProject, what);
    assert.deepEqual(c.marks(), Object.fromEntries(was.objects.map((o) => [`${o.metadata.namespace}/${o.metadata.name}`, o.metadata.annotations[MARK].split(':')[0]])), what);
    assert.ok(!c.did().some((l) => /mark|delete|apply|helm/.test(l)), c.did().join('\n')); settle();
  };
  for (const [what, more, why] of LATE) { begin(more); await refusedAndOpen(`apply, ${what}`, why, 'apply', c.folder, '--writer-stopped'); }
  await ok(c, 'apply', c.folder, '--writer-stopped');
  for (const [what, more, why] of LATE) { begin(more); await refusedAndOpen(`back, ${what}`, why, 'back', c.folder); }
  await ok(c, 'back', c.folder);
});
test('a service that does not start with the new setting: the layout is there, and back takes it away', async () => {
  const c = cluster(); const was = open(c); await ok(c, 'plan', c.folder); c.write((x) => { x.failOn = 'scale deployment/tenant-manager --replicas=1'; });
  const said = await refused(c, /tenant-manager did not start/, 'apply', c.folder, '--writer-stopped'); assert.doesNotMatch(said, /THE HUB IS SHUT/);
  await ok(c, 'back', c.folder); assert.deepEqual(open(c), was);
});
// The helpers of check.sh that put the policies back are called where `set -e` does not count: `put_back || say so`.
test('check.sh says so when a policy is not put back: a refused change, and one that is there and not in force', () => {
  const text = readFileSync(at('./check.sh'), 'utf8'); const [helpers] = /^bare\(\) [\s\S]*?(?=^put_back\(\))/m.exec(text); const strict = at('../fence/tenant-fence.yaml');
  const run = (kc, call) => spawnSync('bash', ['-c', `set -euo pipefail\nSAVED="${root}"; FENCES="one two"; note() { :; }; sleep() { :; }\n${helpers}\n${kc}\n${call} || { echo "NOT PUT BACK"; exit 7; }`], { encoding: 'utf8' });
  const living = join(root, 'living.json'); const objects = execFileSync('yq', ['-p=yaml', '-o=json', '-I=0', 'select(.kind != "ConfigMap")', strict], { encoding: 'utf8' }).split('\n').filter(Boolean).map((l) => JSON.parse(l));
  const answer = (change = () => {}) => { const all = structuredClone(objects); for (const o of all) { o.spec.matchPolicy = 'Equivalent'; o.metadata.uid = 'x'; } change(all); writeFileSync(living, all.map((o) => JSON.stringify(o)).join('\n')); }; // what the API server fills in is no difference
  const kc = (apply) => `kc() { case "$1" in apply) cat >/dev/null; ${apply} ;; get) jq -c --arg k "$2" --arg n "$3" 'select((.kind | ascii_downcase) == $k and .metadata.name == $n)' "${living}" ;; esac; }`;
  answer(); let r = run(kc('return 0'), `fence_of "${strict}"`); assert.equal(r.status, 0, r.stdout + r.stderr);
  r = run(kc('return 1'), `fence_of "${strict}"`); assert.equal(r.status, 7, 'the apply was refused');
  for (const change of [(all) => { all[0].spec.validations.pop(); }, (all) => { all[0].spec.variables[0].expression = 'true'; }, (all) => { all[1].spec.validationActions = ['Audit']; }, (all) => { all.pop(); }]) { answer(change); r = run(kc('return 0'), `fence_of "${strict}"`); assert.equal(r.status, 7, String(change)); }
  for (const f of ['one', 'two']) writeFileSync(join(root, `${f}.json`), JSON.stringify({ kind: 'ValidatingAdmissionPolicyBinding', metadata: { name: f }, spec: { policyName: f } }));
  r = run('kc() { cat >/dev/null; return 0; }', 'fence_on'); assert.equal(r.status, 0, r.stderr);
  r = run('kc() { grep -q \'"one"\' && return 1; return 0; }', 'fence_on'); assert.equal(r.status, 7, 'the first of two is refused');
  for (const call of ['impersonation true', 'fence_off']) assert.equal(run('kc() { return 1; }', call).status, 7, call);
});
test('when the limit is over nothing is opened', async () => {
  const c = cluster(); await ok(c, 'plan', c.folder);
  c.env = { SPLIT_LIMIT_MINUTES: '0' };
  await refused(c, /limit/, 'apply', c.folder, '--writer-stopped');
  assert.ok(!c.did().some((l) => /open|PRUNED|CASCADE/.test(l)), c.did().join('\n'));
});
});
