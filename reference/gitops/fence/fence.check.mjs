// Checks W1 to W4, part of `task charts:check`: the policy tenant-fence.yaml, without a cluster.
// The expressions run in the API server's own code (eval/main.go, k8s.io/apiserver 0.37.0). The objects are
// what the two charts render, with the tracking id that Argo CD writes; the wrong ones are the same objects
// with one thing changed, each beside the right one. Helm, yq and Go; the Go modules are downloaded once.
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const at = (p) => fileURLToPath(new URL(p, import.meta.url));
const tmp = mkdtempSync(join(tmpdir(), 'fence-'));
after(() => rmSync(tmp, { recursive: true, force: true }));
const yaml = (text) => execFileSync('yq', ['-p=yaml', '-o=json', '-I=0', '.'], { input: text, encoding: 'utf8', maxBuffer: 1 << 28 }).split('\n').filter(Boolean).map((l) => JSON.parse(l)).filter((o) => o?.kind);
const POLICY = at('./tenant-fence.yaml');
const manifests = yaml(readFileSync(POLICY, 'utf8'));
const PARAMS = manifests.find((m) => m.kind === 'ConfigMap');
const ARGO = 'system:serviceaccount:argocd:argocd-application-controller';
before(() => execFileSync('go', ['build', '-o', join(tmp, 'eval'), '.'], { cwd: at('./eval'), stdio: ['ignore', 'inherit', 'inherit'] }));

let dearest = { cost: 0 }; let largest = { largest: 0 };
function ask(objects, { user = ARGO, params = {} } = {}) {
  const cases = objects.map((object) => ({ object, user, params: { ...PARAMS, data: { ...PARAMS.data, ...params } } }));
  const run = (env) => JSON.parse(execFileSync(join(tmp, 'eval'), [POLICY], { input: JSON.stringify(cases), encoding: 'utf8', maxBuffer: 1 << 28, env: { ...process.env, ...env } }));
  const answers = run({});
  assert.deepEqual(run({ FENCE_SCHEMALESS: '1' }).map((a) => a.messages), answers.map((a) => a.messages), 'the two ways to hand an object to CEL');
  answers.forEach((a, i) => {
    a.what = `${objects[i].kind} ${objects[i].metadata?.namespace ?? '-'}/${objects[i].metadata?.name}`;
    if (a.cost > dearest.cost) dearest = a;
    if (a.largest > largest.largest) largest = a;
  });
  return answers;
}
const group = (o) => (o.apiVersion.includes('/') ? o.apiVersion.split('/')[0] : '');
// As Argo CD does it: the namespace of the destination where a chart names none, then the tracking id.
function applied(objects, app, namespace) {
  return objects.map((x) => {
    const o = structuredClone(x);
    if (o.kind !== 'Namespace') o.metadata.namespace ??= namespace;
    o.metadata.annotations = { ...o.metadata.annotations, 'argocd.argoproj.io/tracking-id': `${app}:${group(o)}/${o.kind}:${o.metadata.namespace ?? namespace}/${o.metadata.name}` };
    return o;
  });
}
const CHART = at('../../charts/tenant');
let n = 0;
function tenant(fileText, { part = 'tenant', cluster = [] } = {}) {
  const file = join(tmp, `t${(n += 1)}.yaml`); writeFileSync(file, fileText);
  const id = /^id: "?([^"\n]*)/m.exec(fileText)[1];
  const out = execFileSync('helm', ['template', 't', CHART, '-f', file, '-f', `${CHART}/values.yaml`, '-f', `${CHART}/testdata/cluster.yaml`, ...cluster, '--set-string', `expectedId=${id},expectedCluster=in-cluster,platform.part=${part}`], { encoding: 'utf8' });
  return part === 'rehearsal' ? applied(yaml(out), `tenant-${id}--rehearsal`, 'provisioning') : applied(yaml(out), `tenant-${id}`, `tenant-${id}`);
}
const file = (over = {}) => Object.entries({ id: 'acme', env: 'prod', generation: 3, tier: 'standard', class: 'customer', cluster: 'in-cluster', ring: 'standard', lifecycle: 'active', ...over }).map(([k, v]) => `${k}: ${JSON.stringify(v)}\n`).join('');
const EXAMPLES = at('../tenants/examples/');
const examples = Object.fromEntries(readdirSync(EXAMPLES).map((f) => [f.replace('.yaml', ''), readFileSync(join(EXAMPLES, f), 'utf8')]));

const pick = (objects, kind, name) => objects.find((o) => o.kind === kind && (name instanceof RegExp ? name.test(o.metadata.name) : o.metadata.name === name)) ?? assert.fail(`${kind} ${name}: not rendered`);
// The right object passes, and the same with one change is refused for the reason that is meant.
function refuses(right, cases, more) {
  const wrong = cases.map(([, change]) => { const o = structuredClone(right); change(o); return o; });
  const [control, ...answers] = ask([right, ...wrong], more);
  assert.deepEqual(control.messages, [], `control: ${control.what}`);
  answers.forEach((a, i) => assert.ok(a.messages.some((m) => cases[i][2].test(m)), `${cases[i][0]}: ${JSON.stringify(a.messages)}`));
}

// --- W1: the tenant chart passes in every state ------------------------------------------------
test('W1 everything that the tenant chart renders passes, in every state', () => {
  const files = { ...examples };
  for (const tier of ['standard', 'premium']) for (const lifecycle of ['active', 'suspended', 'purge']) files[`${tier} ${lifecycle}`] = file({ tier, lifecycle });
  for (const move of ['standard-to-premium', 'standard-to-premium-retire']) for (const lifecycle of ['active', 'suspended', 'purge']) files[`${move} ${lifecycle}`] = file({ tier: 'premium', move, lifecycle });
  files['a recovered server'] = file({ tier: 'premium', databaseServer: 'tenant-acme--inc43' });
  files['the longest id'] = file({ id: 'a'.repeat(30), tier: 'premium', move: 'standard-to-premium' });
  let count = 0;
  for (const [name, text] of Object.entries(files)) for (const part of ['tenant', 'rehearsal']) {
    const answers = ask(tenant(text, { part }));
    count += answers.length;
    assert.deepEqual(answers.filter((a) => !a.matched || a.messages.length).map((a) => `${name}: ${a.what}: ${a.messages}`), []);
  }
  assert.ok(count > 300, `${count} objects`);
});
test('W1 a Job with what the API server adds to it, by the documentation of Kubernetes', () => {
  const o = structuredClone(pick(tenant(file()), 'Job', /^provision-/));
  Object.assign(o.spec.template.spec, { dnsPolicy: 'ClusterFirst', schedulerName: 'default-scheduler', terminationGracePeriodSeconds: 30, serviceAccount: 'provisioner' });
  Object.assign(o.spec.template.spec.containers[0], { terminationMessagePath: '/dev/termination-log', terminationMessagePolicy: 'File' });
  for (const v of o.spec.template.spec.volumes) if (v.secret) v.secret.defaultMode = 420;
  assert.deepEqual(ask([o])[0].messages, []);
});
test('W1 also with the archive of a premium server switched on', () => {
  const values = join(tmp, 'backup.yaml'); writeFileSync(values, 'platform:\n  backup: {objectStore: backup, storeNamespace: backup-store}\n');
  for (const a of ask(tenant(file({ tier: 'premium' }), { cluster: ['-f', values] }))) assert.deepEqual(a.messages, [], a.what);
});
test('W1 the platform\'s values in the ConfigMap are those of the chart', () => {
  const [{ platform: p }] = JSON.parse(`[${execFileSync('yq', ['-o=json', '.', `${CHART}/values.yaml`], { encoding: 'utf8' })}]`);
  const [{ platform: c }] = JSON.parse(`[${execFileSync('yq', ['-o=json', '.', `${CHART}/testdata/cluster.yaml`], { encoding: 'utf8' })}]`);
  assert.deepEqual(PARAMS.data, {
    provisionerImage: p.provisioning.image, postgresImage: p.premium.image, sharedDatabaseHost: p.sharedDatabase.host,
    sharedCaSecret: c.sharedDatabase.caSecret, openbaoAddress: p.openbao.address, extensions: '', proofs: '',
  });
});
test('W1 the objects of the sample product pass in the tenant\'s namespace', () => {
  const meta = { apiVersion: 'v1', metadata: { name: 'app' } };
  const product = [{ ...meta, kind: 'ConfigMap' }, { ...meta, kind: 'Service' }, { ...meta, kind: 'ServiceAccount' }, { ...meta, apiVersion: 'apps/v1', kind: 'Deployment', spec: {} },
    { ...meta, apiVersion: 'batch/v1', kind: 'Job', spec: { template: { spec: { initContainers: [{}], containers: [{ image: 'x', command: ['y'], env: [] }] } } } }, { ...meta, apiVersion: 'batch/v1', kind: 'CronJob' },
    { ...meta, apiVersion: 'policy/v1', kind: 'PodDisruptionBudget' }, { ...meta, apiVersion: 'autoscaling/v2', kind: 'HorizontalPodAutoscaler' }];
  for (const a of ask(applied(product, 'tenant-acme', 'tenant-acme'))) assert.deepEqual(a.messages, [], a.what);
});

// --- W2: whose object, and where ---------------------------------------------------------------
const track = (o, app) => { o.metadata.annotations['argocd.argoproj.io/tracking-id'] = `${app}:${group(o)}/${o.kind}:${o.metadata.namespace ?? app}/${o.metadata.name}`; };
test('W2 an object without a tracking id, or with one that does not fit it', () => {
  const id = 'argocd.argoproj.io/tracking-id'; const why = /no tracking id/;
  refuses(pick(tenant(file()), 'Job', /^provision-/), [
    ['none', (o) => { delete o.metadata.annotations[id]; }, why], ['no annotations', (o) => { delete o.metadata.annotations; }, why],
    ['cut', (o) => { o.metadata.annotations[id] = 'tenant-acme'; }, why], ['of another kind', (o) => { o.metadata.annotations[id] = 'tenant-acme:/ConfigMap:provisioning/x'; }, why],
    ['of another namespace', (o) => { o.metadata.annotations[id] = 'tenant-acme:batch/Job:tenant-acme/x'; }, why],
    ['not an id', (o) => { track(o, 'tenant-Acme'); }, why], ['another ending than the rehearsal\'s', (o) => { track(o, 'tenant-acme--other'); }, why],
  ]);
});
test('W2 another tenant\'s objects, also when one id begins like the other', () => {
  for (const other of ['globex', 'acme-two', 'acm']) for (const text of [file(), file({ tier: 'premium', move: 'standard-to-premium' }), examples.copied]) {
    const objects = tenant(text);
    for (const o of objects) track(o, `tenant-${other}`);
    for (const a of ask(objects)) assert.ok(a.messages.length > 0, `${a.what} passed for ${other}`);
  }
});
test('W2 a product that names another namespace, or a kind that it may not have', () => {
  const right = applied([{ apiVersion: 'v1', kind: 'ConfigMap', metadata: { name: 'x' } }], 'tenant-acme', 'tenant-acme')[0];
  const to = (ns) => (o) => { o.metadata.namespace = ns; track(o, 'tenant-acme'); };
  refuses(right, [
    ...['tenant-globex', 'tenant-acme-two', 'tenant-acme--rehearsal', 'argocd', 'openbao', 'kube-system'].map((ns) => [ns, to(ns), /writes in its own namespace/]),
    ['data', to('data'), /in data only/], ['provisioning', to('provisioning'), /in provisioning only/],
    ['a Secret', (o) => { o.kind = 'Secret'; track(o, 'tenant-acme'); }, /kinds of a product/],
    ['a claim', (o) => { o.kind = 'PersistentVolumeClaim'; track(o, 'tenant-acme'); }, /kinds of a product/],
    ['a ClusterRole', (o) => { o.apiVersion = 'rbac.authorization.k8s.io/v1'; o.kind = 'ClusterRole'; delete o.metadata.namespace; track(o, 'tenant-acme'); }, /writes in its own namespace/],
  ]);
});
test('W2 the rehearsal\'s Application writes its Job and nothing else', () => {
  const [job] = tenant(examples['rehearsal-source'], { part: 'rehearsal' });
  refuses(job, [['a mode of a stop', (o) => { const a = o.spec.template.spec.containers[0].args; a[a.indexOf('--mode') + 1] = 'out'; }, /account of a Job/]]);
  for (const o of tenant(examples['rehearsal-source'])) { track(o, 'tenant-acme--rehearsal'); assert.ok(ask([o])[0].messages.length, o.kind); }
});
test('W2 who and what is not looked at', () => {
  const evil = applied([{ apiVersion: 'v1', kind: 'Secret', metadata: { name: 'x', namespace: 'data' } }], 'tenant-acme', 'tenant-acme');
  assert.equal(ask(evil)[0].matched, true, 'control');
  assert.equal(ask(evil, { user: 'system:serviceaccount:cnpg-system:cnpg' })[0].matched, false);
  const own = (apiVersion, kind) => ({ apiVersion, kind, metadata: { name: 'x', namespace: 'argocd' } });
  assert.deepEqual(ask([own('argoproj.io/v1alpha1', 'Application'), own('argoproj.io/v1alpha1', 'AppProject'), own('v1', 'Event')]).map((a) => a.matched), [false, false, false]);
  for (const o of [own('v1', 'ConfigMap'), own('v1', 'Secret'), ...applied([own('argoproj.io/v1alpha1', 'Application')], 'tenant-acme', 'tenant-acme')]) assert.ok(ask([o])[0].messages.length, 'only what Argo CD writes for itself');
  const proof = applied([{ apiVersion: 'v1', kind: 'Secret', metadata: { name: 'x', namespace: 'data' } }], 'tenant-gp-one', 'tenant-gp-one');
  assert.ok(ask(proof)[0].messages.length);
  assert.deepEqual(ask(proof, { params: { proofs: 'tenant-rec-,tenant-gp-' } })[0].messages, []);
  assert.ok(ask(evil, { params: { proofs: 'tenant-rec-,tenant-gp-' } })[0].messages.length);
  assert.deepEqual(ask(applied(evil, 'another-application', 'x'))[0].messages, [], 'an Application that is no tenant\'s: the AppProject has none');
});

// --- W3: contents. A product chart that renders a platform object wins over the tenant chart. --------------
const arg = (flag, value) => (o) => { const a = o.spec.template.spec.containers[0].args; const i = a.indexOf(flag); if (i < 0) a.push(flag, value); else a[i + 1] = value; };
const pod = (change) => (o) => change(o.spec.template.spec, o.spec.template.spec.containers[0]);
test('W3 the provisioner\'s Job: address, image, environment, containers, volumes, account, arguments', () => {
  const what = /an argument of a Job/; const one = /one container/; const vol = /mounts a scratch/;
  const common = [
    ['a foreign OpenBao', arg('--openbao-address', 'http://evil.example:8200'), what],
    ['a dot of the address replaced', arg('--openbao-address', 'http://openbaoxopenbao.svc.cluster.local.:8200'), what],
    ['another database server', arg('--db-host', 'shared-rw.evil.example.'), what],
    ['another tenant', arg('--tenant', 'globex'), what], ['a tenant that begins the same', arg('--tenant', 'acme-two'), what],
    ['another credential', arg('--credential-secret', 'data/tenant-globex-db'), what], ['another database', arg('--db-name', 'tenant_globex'), what],
    ['another CA file', arg('--db-ca-file', '/tmp/ca.crt'), what], ['an unknown argument', arg('--dump-to', 'x'), what],
    ['an argument twice', pod((_, c) => c.args.push('--tenant', 'acme')), what], ['a value too many', pod((_, c) => c.args.push('x')), what],
    ['a line break in a value', arg('--encrypted-columns', 'a\n--openbao-address\nhttp://evil.example'), what],
    ['no --tenant', pod((_, c) => c.args.splice(c.args.indexOf('--tenant'), 2)), what],
    ['another image', pod((_, c) => { c.image = 'evil.example/x:1'; }), one], ['a command', pod((_, c) => { c.command = ['sh']; }), one],
    ['an environment variable', pod((_, c) => { c.env = [{ name: 'DOTNET_STARTUP_HOOKS', value: '/tmp/x.dll' }]; }), one], ['envFrom', pod((_, c) => { c.envFrom = [{ secretRef: { name: 'x' } }]; }), one],
    ['a second container', pod((p, c) => p.containers.push({ ...c, name: 'two' })), one], ['an init container', pod((p, c) => { p.initContainers = [c]; }), one],
    ['another address for a name', pod((p) => { p.hostAliases = [{ ip: '192.0.2.1', hostnames: ['openbao.openbao.svc.cluster.local.'] }]; }), one], ['a name server', pod((p) => { p.dnsPolicy = 'None'; p.dnsConfig = { nameservers: ['192.0.2.1'] }; }), one],
    ['a mount over the account\'s token', pod((_, c) => c.volumeMounts.push({ name: 'tmp', mountPath: '/var/run/secrets/kubernetes.io/serviceaccount' })), one],
    ['another tenant\'s label', (o) => { o.metadata.labels['tenant.cad/id'] = 'globex'; }, one],
    ['the Secret with the CA\'s key', pod((p) => { p.volumes.find((v) => v.name === 'db-ca').secret = { secretName: 'shared-ca-cert' }; }), vol],
    ['another Secret', pod((p) => { p.volumes.find((v) => v.name === 'db-ca').secret.secretName = 'ca-tenant-globex'; }), vol],
    ['a volume of the node', pod((p) => p.volumes.push({ name: 'host', hostPath: { path: '/' } })), vol],
    ['another name', (o) => { o.metadata.name = 'provision-globex-0123abcd'; track(o, 'tenant-acme'); }, /in provisioning only/],
    ['a name that goes on', (o) => { o.metadata.name += '-x'; track(o, 'tenant-acme'); }, /in provisioning only/],
  ];
  refuses(pick(tenant(file()), 'Job', /^provision-/), [...common,
    ['the account of a move', pod((p) => { p.serviceAccountName = 'tenant-acme'; }), /account of a Job/], ['no account', pod((p) => { delete p.serviceAccountName; }), /account of a Job/],
    ['the role of a move', arg('--openbao-role', 'tenant-move'), /account of a Job/], ['a mode of a move', arg('--mode', 'out'), /account of a Job/]]);
  refuses(pick(tenant(examples.departing), 'Job', /^move-/), [...common.slice(0, -2),
    ['the provisioner\'s account', pod((p) => { p.serviceAccountName = 'provisioner'; }), /account of a Job/], ['the provisioner\'s role', arg('--openbao-role', 'provisioner'), /account of a Job/],
    ['another tenant\'s key', arg('--transit-key', 'tenant-globex'), what], ['another tenant\'s entry', arg('--move-entry', 'moves/tenant-globex'), what], ['another tenant\'s pair', arg('--move-key', 'tenant-acme-two--move-5'), what]]);
  refuses(pick(tenant(file({ lifecycle: 'purge' })), 'Job', /^end-sessions-/), [['another mode', arg('--mode', 'freeze'), /account of a Job/]]);
});
test('W3 the database role and the database', () => {
  const role = /database role is this tenant's/; const db = /the database is this tenant's/;
  refuses(pick(tenant(file()), 'DatabaseRole', 'tenant-acme'), [
    ...['superuser', 'createdb', 'createrole', 'replication', 'bypassrls'].map((r) => [r, (o) => { o.spec[r] = true; }, role]),
    ['in another role', (o) => { o.spec.inRoles = ['tenant_globex']; }, role], ['another tenant\'s role', (o) => { o.spec.name = 'tenant_globex'; }, role],
    ['another password', (o) => { o.spec.passwordSecret.name = 'tenant-globex-db'; }, role],
  ]);
  const right = pick(tenant(file()), 'Database', 'tenant-acme');
  const extension = (name) => (o) => { o.spec.extensions = [{ name, ensure: 'present' }]; };
  refuses(right, [['another tenant\'s database', (o) => { o.spec.name = 'tenant_globex'; o.spec.ensure = 'absent'; }, db], ['another owner', (o) => { o.spec.owner = 'postgres'; }, db], ['a copy of another database', (o) => { o.spec.template = 'tenant_globex'; }, db],
    ['an extension', extension('dblink'), db], ['a foreign server', (o) => { o.spec.servers = [{ name: 'x' }]; }, db], ['a wrapper', (o) => { o.spec.fdws = [{ name: 'x' }]; }, db]]);
  extension('vector')(right);
  refuses(right, [['one that is not on the list', extension('dblink'), db]], { params: { extensions: 'postgis,vector' } });
});
test('W3 rights: the one rule of the tenant chart, for the platform\'s accounts', () => {
  const rule = /one rule of the tenant chart/; const who = /for the platform's accounts/;
  const wider = [
    ['every Secret', (o) => { delete o.rules[0].resourceNames; }, rule], ['another Secret', (o) => { o.rules[0].resourceNames = ['tenant-globex-db']; }, rule],
    ['one more', (o) => { o.rules[0].resourceNames.push('tenant-globex-db'); }, rule], ['another verb', (o) => { o.rules[0].verbs.push('list'); }, rule], ['a second rule', (o) => { o.rules.push(o.rules[0]); }, rule],
  ];
  for (const objects of [tenant(file()), tenant(file({ tier: 'premium' }))]) refuses(pick(objects, 'Role', 'provision-tenant-acme'), wider);
  refuses(pick(tenant(file({ tier: 'premium' })), 'Role', 'ca-reader-acme'), wider);
  refuses(pick(tenant(examples.departing), 'Role', 'move-tenant-acme'), [['more than a look at Pods', (o) => { o.rules[0].verbs = ['list', 'create']; }, rule], ['Secrets', (o) => { o.rules[0].resources = ['secrets']; }, rule]]);
  const bindings = [
    ['the product\'s account', (o) => { o.subjects.push({ kind: 'ServiceAccount', name: 'app', namespace: 'tenant-acme' }); }, who], ['another tenant\'s account', (o) => { o.subjects[0].name = 'tenant-globex'; }, who],
    ['a group', (o) => { o.subjects = [{ kind: 'Group', name: 'system:authenticated' }]; }, who], ['a ClusterRole', (o) => { o.roleRef = { apiGroup: 'rbac.authorization.k8s.io', kind: 'ClusterRole', name: o.metadata.name }; }, who], ['another Role', (o) => { o.roleRef.name = 'x'; }, who],
  ];
  refuses(pick(tenant(examples.departing), 'RoleBinding', 'provision-tenant-acme'), bindings);
  refuses(pick(tenant(examples.departing), 'RoleBinding', 'move-tenant-acme'), bindings);
  refuses(pick(tenant(file()), 'Role', 'provision-tenant-acme'), [['a name of its own', (o) => { o.metadata.name = 'mine'; track(o, 'tenant-acme'); }, /in data only/]]);
});
test('W3 stores and credentials', () => {
  const store = /the tenant's store is OpenBao/; const reader = /reads this tenant's namespace/;
  refuses(pick(tenant(file()), 'SecretStore', 'openbao'), [
    ['another server', (o) => { o.spec.provider.vault.server = 'http://evil.example'; }, store], ['another role', (o) => { o.spec.provider.vault.auth.kubernetes.role = 'provisioner'; }, store],
    ['another account', (o) => { o.spec.provider.vault.auth.kubernetes.serviceAccountRef.name = 'app'; }, store], ['another way in', (o) => { o.spec.provider.vault.auth.tokenSecretRef = { name: 'x' }; }, store]]);
  refuses(pick(tenant(file()), 'ExternalSecret', 'db-credentials'), [['another tenant\'s path', (o) => { o.spec.dataFrom[0].extract.key = 'tenants/tenant-globex/db'; }, /its own credential/], ['another name', (o) => { o.metadata.name = 'mine'; track(o, 'tenant-acme'); }, /kinds of a product/]]);
  refuses(pick(tenant(file()), 'ExternalSecret', 'tenant-acme-db'), [['over another tenant\'s Secret', (o) => { o.spec.target.name = 'tenant-globex-db'; }, /own generator/], ['from a store', (o) => { o.spec.secretStoreRef = { name: 'x' }; }, /own generator/],
    ['with a part of another Secret', (o) => { o.spec.target.template.templateFrom = [{ secret: { name: 'tenant-globex-db' } }]; }, /plain Secret/], ['another kind of object', (o) => { o.spec.target.manifest = { apiVersion: 'v1', kind: 'ConfigMap' }; }, /plain Secret/]]);
  const premium = tenant(file({ tier: 'premium' }));
  refuses(pick(premium, 'SecretStore', 'ca-reader-acme'), [
    ['the provisioner\'s account', (o) => { o.spec.provider.kubernetes.auth.serviceAccount.name = 'provisioner'; }, reader], ['the namespace data', (o) => { o.spec.provider.kubernetes.remoteNamespace = 'data'; }, reader],
    ['OpenBao', (o) => { o.spec.provider = { vault: { server: 'x', auth: { kubernetes: { role: 'provisioner' } } } }; }, reader], ['another API server', (o) => { o.spec.provider.kubernetes.server.url = 'https://evil.example'; }, reader]]);
  const ca = /only the certificate/;
  refuses(pick(premium, 'ExternalSecret', 'ca-tenant-acme'), [['the CA\'s private key', (o) => { o.spec.data[0].remoteRef.property = 'ca.key'; }, ca], ['the whole Secret', (o) => { o.spec.dataFrom = [{ extract: { key: 'tenant-acme-ca' } }]; }, ca],
    ['another source', (o) => { o.spec.data[0].remoteRef.key = 'tenant-acme-app'; }, ca], ['another store for one value', (o) => { o.spec.data[0].sourceRef = { storeRef: { name: 'x' } }; }, ca]]);
  refuses(pick(premium, 'ServiceAccount', 'ca-reader-acme'), [['a token in every Pod', (o) => { o.automountServiceAccountToken = true; }, /account of the platform/], ['the provisioner itself', (o) => { o.metadata.name = 'provisioner'; track(o, 'tenant-acme'); }, /in provisioning only/]]);
});
test('W3 the namespace, its network rules, the premium server', () => {
  const labels = /labels of the tenant chart/; const net = /opens no address/; const pg = /premium tenant's server/;
  refuses(pick(tenant(file()), 'Namespace', 'tenant-acme'), [
    ['Pod Security taken down', (o) => { o.metadata.labels['pod-security.kubernetes.io/enforce'] = 'privileged'; }, labels], ['another tenant\'s label', (o) => { o.metadata.labels['tenant.cad/id'] = 'globex'; }, labels],
    ['a label of its own', (o) => { o.metadata.labels['platform'] = 'yes'; }, labels], ['another namespace', (o) => { o.metadata.name = 'tenant-acme-two'; }, /writes in its own namespace/]]);
  const everywhere = (o) => { o.spec.egress = [{ to: [{ ipBlock: { cidr: '0.0.0.0/0' } }] }]; };
  refuses(pick(tenant(file()), 'NetworkPolicy', 'allow-dns-egress'), [['an address', everywhere, net], ['no destination, which is every one', (o) => { o.spec.egress = [{}]; }, net]]);
  refuses(pick(tenant(file()), 'NetworkPolicy', 'default-deny'), [['a rule', (o) => { o.spec.egress = [{ to: [{ podSelector: {} }] }]; }, net]]);
  refuses(pick(tenant(file({ tier: 'premium' })), 'NetworkPolicy', 'allow-cnpg-apiserver-egress'), [['every address', everywhere, net]]);
  refuses(pick(tenant(file({ tier: 'premium', move: 'standard-to-premium' })), 'Cluster', 'tenant-acme'), [
    ['another image', (o) => { o.spec.imageName = 'evil.example/pg'; }, pg], ['the superuser', (o) => { o.spec.enableSuperuserAccess = true; }, pg], ['managed roles', (o) => { o.spec.managed = { roles: [] }; }, pg],
    ['statements of its own', (o) => { o.spec.bootstrap.initdb.postInitSQL.push('CREATE ROLE x SUPERUSER'); }, pg], ['another source', (o) => { o.spec.externalClusters[0].connectionParameters.dbname = 'tenant_globex'; }, pg],
    ['from a backup', (o) => { o.spec.bootstrap = { recovery: { source: 'x' } }; }, pg], ['another server', (o) => { o.metadata.name = 'tenant-acme-two'; track(o, 'tenant-acme'); }, /kinds of a product/]]);
});

// --- W4 ----------------------------------------------------------------------------------------
test('W4 far from the cost at which the API server gives up', () => {
  console.log(`dearest object: ${dearest.what}, ${dearest.cost} of 10000000 in all; dearest expression with its variables: ${largest.largest} of 1000000 (${largest.what})`);
  assert.ok(dearest.cost < 1_000_000 && largest.largest < 100_000, 'a tenth of each limit');
});
