// Checks W0 to W9, part of `task charts:check`: the policies of tenant-fence.yaml and product-fence.yaml, without a cluster.
// The expressions run in the API server's own code (eval/main.go, k8s.io/apiserver 0.37.0). The objects are
// what the tenant chart renders, with the tracking id that Argo CD writes and the fields that the API server and
// CloudNativePG add; the wrong ones are the same objects with one thing changed. Helm, yq, curl and Go; the Go
// modules and the schemas of the pinned versions are downloaded once.
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { closeSync, mkdtempSync, openSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { reconciled } from './lib.mjs';
import { renderRelease } from '../../gitops-promotion/writer/format.mjs';
import { objects as read, renderChart } from '../../gitops-promotion/writer/chart.mjs';
import { packageProduct } from '../../gitops-promotion/charts/build.mjs';
import { generated } from './generate.mjs';
import { BACKUP, CHART, REQUEST, applied, at, examples, file, group, isCustom, listed, made, schemaOf, states, tenant, yaml } from './lib.mjs';

const tmp = mkdtempSync(join(tmpdir(), 'fence-'));
after(() => rmSync(tmp, { recursive: true, force: true }));
const POLICY = at('./tenant-fence.yaml'); const PRODUCT = at('./product-fence.yaml');
const PARAMS = yaml(readFileSync(POLICY, 'utf8')).find((m) => m.kind === 'ConfigMap');
const ARGO = 'system:serviceaccount:argocd:argocd-application-controller';
before(() => execFileSync('go', ['build', '-o', join(tmp, 'eval'), '.'], { cwd: at('./eval'), stdio: ['ignore', 'inherit', 'inherit'] }));

let dearest = { cost: 0 }; let largest = { largest: 0 };
// A case is an object that is made, [object, old one], or { gone: object }; for the policy on deletions the old one alone.
function ask(cases, { user = ARGO, params = {}, policy = 'tenant-fence', cost = false, both = true, raw = false, from: file_ = policy === 'product-fence' ? PRODUCT : POLICY } = {}) {
  const form = raw ? (o) => o : made;
  const input = JSON.stringify(cases.map((c) => ({ ...(policy === 'tenant-fence-delete' ? { old: c } : c.gone ? { old: form(c.gone) } : Array.isArray(c) ? { object: form(c[0]), old: form(c[1]) } : { object: form(c) }), user, params: { ...PARAMS, data: { ...PARAMS.data, ...params } } })));
  // Through files: megabytes through pipes in both directions got stuck once.
  const [from, to] = ['cases.json', 'answers.json'].map((f) => join(tmp, f));
  writeFileSync(from, input);
  const run = (env) => {
    const [i, o] = [openSync(from, 'r'), openSync(to, 'w')];
    try { execFileSync(join(tmp, 'eval'), [file_, policy], { stdio: [i, o, 'inherit'], env: { ...process.env, ...env } }); } finally { closeSync(i); closeSync(o); }
    return JSON.parse(readFileSync(to, 'utf8'));
  };
  const answers = run(cost ? { FENCE_COST: '1' } : {});
  if (both) assert.deepEqual(run({ FENCE_SCHEMALESS: '1' }).map((a) => a.messages), answers.map((a) => a.messages), 'the two ways to hand an object to CEL');
  answers.forEach((a, i) => {
    const o = Array.isArray(cases[i]) ? cases[i][0] : cases[i].gone ?? cases[i];
    a.what = `${o.kind} ${o.metadata?.namespace ?? '-'}/${o.metadata?.name}`;
    if (a.cost > dearest.cost) dearest = a;
    if (a.largest > largest.largest) largest = a;
  });
  return answers;
}

const pick = (objects, kind, name) => objects.find((o) => o.kind === kind && (name instanceof RegExp ? name.test(o.metadata.name) : o.metadata.name === name)) ?? assert.fail(`${kind} ${name}: not rendered`);
// The right object passes, and the same with one change is refused for the reason that is meant.
function refuses(right, cases, more) {
  const wrong = cases.map(([, change]) => { const o = structuredClone(right); change(o); return o; });
  const [control, ...answers] = ask([right, ...wrong], more);
  assert.deepEqual(control.messages, [], `control: ${control.what}`);
  answers.forEach((a, i) => assert.ok(a.messages.some((m) => cases[i][2].test(m)), `${cases[i][0]}: ${JSON.stringify(a.messages)}`));
}

// --- W7: the label that takes the network away does so only with a policy of the bootstrap ----------------------
test('W7 every Pod of the chart with a label for the network is selected by a policy without rules', () => {
  const policies = readdirSync(at('../bootstrap/manifests')).filter((f) => f.endsWith('.yaml')).flatMap((f) => yaml(readFileSync(at(`../bootstrap/manifests/${f}`), 'utf8'))).filter((o) => o.kind === 'NetworkPolicy');
  const shut = (ns, labels) => policies.some((p) => p.metadata.namespace === ns && Object.keys(p.spec.podSelector).join() === 'matchLabels' && Object.entries(p.spec.podSelector.matchLabels).every(([k, v]) => labels[k] === v)
    && [...p.spec.policyTypes].sort().join() === 'Egress,Ingress' && !p.spec.ingress?.length && !p.spec.egress?.length);
  // Policies add up: another one that selects such a Pod and has a rule would open it again.
  const opened = (ns, labels) => policies.filter((p) => p.metadata.namespace === ns && (p.spec.ingress?.length || p.spec.egress?.length) && Object.entries(p.spec.podSelector.matchLabels ?? {}).every(([k, v]) => labels[k] === v));
  const pods = Object.values(states()).flatMap((text) => ['tenant', 'rehearsal'].flatMap((part) => tenant(text, { part }))).map((o) => ({ ns: o.metadata.namespace, name: o.metadata.name, labels: (o.kind === 'Pod' ? o.metadata : o.spec?.template?.metadata)?.labels ?? {} })).filter((o) => 'tenant.cad/network' in o.labels);
  assert.ok(pods.some((p) => p.name.startsWith('carry-')) && pods.some((p) => p.name.includes('--erasures-')), 'carry and erasures have the label');
  for (const p of pods) { assert.ok(shut(p.ns, p.labels), `${p.name}: no policy in reference/gitops/bootstrap/manifests takes its network away`); assert.deepEqual(opened(p.ns, p.labels), []); }
});

// --- W0, W1: the tenant chart passes in every state ----------------------------------------------
test('W0 the generated part is what the tenant chart asks for now', () => {
  execFileSync(process.execPath, [at('./generate.mjs'), '--check'], { stdio: ['ignore', 'ignore', 'inherit'] });
});
test('W0 another version of CloudNativePG fails here, with the command that helps, and not on the cluster', () => {
  assert.throws(() => generated('v9.9.9'), /versions\.sh says v9\.9\.9.*fill-cnpg\.sh.*generate\.mjs/);
});
test('W1 everything that the tenant chart renders passes, made and changed, in every state', () => {
  let count = 0;
  for (const id of ['acme', 'a-1-b', 'a'.repeat(30)]) {
    const objects = Object.values({ ...states(id), ...listed(id) }).flatMap((text) => ['tenant', 'rehearsal'].flatMap((part) => tenant(text, { part })));
    count += objects.length;
    const answers = ask([...objects, ...objects.map((o) => [o, o])], { cost: id.length === 30 });
    assert.deepEqual(answers.filter((a) => !a.matched || a.messages.length).map((a) => `${a.what}: ${a.messages}`), []);
  }
  assert.ok(count > 1000, `${count} objects`);
});
// Argo CD sends the bootstrap of a living Cluster back as it is (RespectIgnoreDifferences).
function kept(o, old) {
  const now = structuredClone(o); if (o.kind !== 'Cluster') return now;
  now.spec.bootstrap = old.spec.bootstrap; if (old.spec.externalClusters) now.spec.externalClusters = old.spec.externalClusters; else delete now.spec.externalClusters; return now;
}
test('W1 from each state of a tenant to each other: what is there already passes too', () => {
  const all = Object.values({ ...states(), ...Object.fromEntries(Object.entries(listed()).filter(([k]) => /^(standard|arriving,|opening|departing,|departed,|prepared-old)/.test(k))) }).map((text) => tenant(text));
  const key = (o) => `${o.kind} ${o.metadata.namespace} ${o.metadata.name}`;
  const pairs = new Map();
  for (const a of all) for (const b of all) for (const o of b) {
    const old = a.find((x) => key(x) === key(o));
    if (old) { const now = kept(o, old); pairs.set(JSON.stringify([now, old]), [now, old]); }
  }
  assert.deepEqual(ask([...pairs.values()], { both: false }).filter((a) => a.messages.length).map((a) => `${a.what}: ${a.messages}`), []);
});
// Before it applies a Role or a RoleBinding Argo CD adds the new rights to the living one, and the fence is asked about that too.
// steps(objects): of each name every content that the chart gives it, and from each to each other what Argo CD writes: [name, merged, chart's, living].
function steps(objects) {
  const by = new Map();
  for (const o of objects.filter((x) => ['Role', 'RoleBinding'].includes(x.kind))) {
    const name = `${o.kind} ${o.metadata.namespace === 'tenant-acme' ? 'here' : o.metadata.namespace} ${o.metadata.name}`;
    if (!by.has(name)) by.set(name, new Map());
    by.get(name).set(JSON.stringify([o.rules, o.roleRef, o.subjects, o.metadata.labels, o.metadata.annotations]), o);
  }
  return [...by].flatMap(([name, all]) => [...all.values()].flatMap((living) => [...all.values()].map((now) => [name, reconciled(living, now) ?? living, now, living])));
}
const changing = (list, kind = 'Role') => [...new Set(list.filter(([, merged, now]) => now.kind === kind && JSON.stringify([merged.rules, merged.subjects]) !== JSON.stringify([now.rules, now.subjects])).map(([name]) => name))].sort();
const refusedSteps = (list, more) => [...new Set(ask(list.flatMap(([, merged, now, living]) => [...(merged === living ? [] : [[merged, living]]), [now, merged]]), { both: false, ...more }).filter((a) => a.messages.length).map((a) => `${a.what}: ${a.messages}`))];
const elsewhere = () => ['active', 'suspended', 'purge'].map((lifecycle) => file({ tier: 'premium', lifecycle, databaseServer: 'tenant-acme--inc44' })); // another recovery
test('W1 from each state of a tenant to each other: what Argo CD adds to a living Role or RoleBinding passes, and the apply after it', () => {
  const list = steps([...Object.values({ ...states(), ...listed() }), ...Object.values(listed('acme', ['2.0', '1.9', '1.8', '1.7'])), ...elsewhere()].flatMap((text) => tenant(text)));
  // These have another content under the same name. One more here needs a look: what may its Role hold in between?
  assert.deepEqual(changing(list), ['Role data move-tenant-acme--owner', 'Role data provision-tenant-acme', 'Role here ca-reader-acme', 'Role here provision-tenant-acme']);
  assert.deepEqual(changing(list, 'RoleBinding'), []);
  assert.deepEqual(refusedSteps(list), []);
});
// The rules of the first list of a living tenant, as seen on the cluster on 2026-12-27, for another tenant.
const MERGED = ['tenant-acme-db', 'tenant-acme--owner-db', 'tenant-acme--r-1-5-db'].map((n) => ({ apiGroups: [''], resources: ['secrets'], resourceNames: [n], verbs: ['get'] }));
test('W1 the stand-in for `kubectl auth reconcile` makes what was seen on the cluster', () => {
  const role = (text) => pick(tenant(text), 'Role', 'provision-tenant-acme'); const living = role(file()); const now = role(file({ logins: ['1.5'], loginsLeave: ['owner'] }));
  const merged = reconciled(living, now); assert.deepEqual(merged.rules, MERGED);
  assert.equal(reconciled(merged, now), undefined, 'what is there is not added again'); assert.equal(reconciled(merged, living), undefined, 'and nothing is taken away');
});
// An installation runs the chart of the published branch, and gets this one with a tenant in any state. That chart binds the account
// of a move in the provisioner's RoleBinding too. published-chart/ is the one of commit e7e647c, whole.
const PUBLISHED = at('./published-chart');
test('W1 from each state under the published chart to each state under this one: every object, what Argo CD adds and the apply after it', () => {
  // of(texts): each object, by its name, in every form that it has in these states.
  const of = (texts, chart) => { const all = {}; for (const o of Object.values(texts).flatMap((text) => tenant(text, { chart }))) (all[`${o.kind} ${o.metadata.namespace} ${o.metadata.name}`] ??= new Map()).set(JSON.stringify(o), o); return all; };
  const before_ = of(states(), PUBLISHED); const now_ = of({ ...states(), ...listed() }); let fewer = 0;
  const pairs = Object.keys(now_).filter((k) => before_[k]).flatMap((k) => [...before_[k].values()].flatMap((living) => [...now_[k].values()].map((o) => [kept(o, living), living])));
  const steps_ = pairs.flatMap(([now, living]) => {
    if (!['Role', 'RoleBinding'].includes(now.kind)) return [[now, living]];
    if (now.subjects?.length < living.subjects?.length) fewer += 1;
    const sent = reconciled(living, now); return sent ? [[sent, living], [now, sent]] : [[now, living]];
  });
  assert.ok(fewer > 0, 'the binding with two accounts becomes one with the provisioner alone');
  assert.deepEqual([...new Set(ask(steps_, { both: false }).filter((x) => x.messages.length).map((x) => `${x.what}: ${x.messages}`))], []);
});
test('W3 the published binding with two accounts is not taken from anybody', () => {
  const two = pick(tenant(examples.departing, { chart: PUBLISHED }), 'RoleBinding', 'provision-tenant-acme'); const one = pick(tenant(examples.departing), 'RoleBinding', 'provision-tenant-acme');
  assert.deepEqual([two.subjects.length, one.subjects.length], [2, 1]);
  const other = structuredClone(two); other.subjects[1].name = 'tenant-globex';
  for (const [what, x] of [['made', two], ['one becomes two', [two, one]], ['two stay', [two, two]], ['another account', other], ['another account for the one', [other, two]]]) assert.match(ask([x])[0].messages.join(), /a RoleBinding in data is not one/, what);
  assert.deepEqual(ask([[one, two]])[0].messages, []);
});
// Changes of a Role that are refused, `name` being a Secret that it may have.
const beyond = (name) => {
  const why = /a Role in (data|the tenant's namespace) is not one/; const rules = (f) => (o) => { f(o.rules); };
  return [
    ['no rule', (o) => { o.rules = []; }], ['no rules', (o) => { delete o.rules; }], ['no names, which is every Secret', rules((r) => { delete r.at(-1).resourceNames; })], ['an empty list of names, the same', rules((r) => { r.at(-1).resourceNames = []; })],
    ...['*', '', 'shared-ca', 'registry-app', ...['globex', 'acme-corp', 'acme-1-6', 'acm', 'acme-db'].map((id) => name.replace('acme', id)), `x${name}`, `${name}x`, `${name}\n`].flatMap((n) => [[`the Secret '${n}' too`, rules((r) => { r.at(-1).resourceNames.push(n); })], [`the Secret '${n}' in a rule of its own`, rules((r) => { r.push({ ...r[0], resourceNames: [n] }); })]]),
    ...['list', 'watch', 'update', 'delete', '*'].flatMap((v) => [[`${v} too`, rules((r) => { r.at(-1).verbs.push(v); })], [`${v} in a rule of its own`, rules((r) => { r.push({ ...r[0], verbs: [v] }); })]]), ['no verb', rules((r) => { r.at(-1).verbs = []; })],
    ...['configmaps', 'secrets/status', 'pods', '*'].flatMap((k) => [[`${k} too`, rules((r) => { r.at(-1).resources.push(k); })], [`${k} in a rule of its own`, rules((r) => { r.push({ ...r[0], resources: [k] }); })]]),
    ...['apps', '*'].map((g) => [`the group ${g}`, rules((r) => { r.at(-1).apiGroups.push(g); })]),
    ['an address', rules((r) => { r.push({ nonResourceURLs: ['/metrics'], verbs: ['get'] }); })], ['an address beside its Secrets', rules((r) => { r[0].nonResourceURLs = ['*']; })],
  ].map(([what, change]) => [what, change, why]);
};
test('W3 a Role in `data` that changes with a list holds the Secrets of its own tenant, in one rule or in several, and nothing else', () => {
  const why = /a Role in data is not one/; const with_ = (o, rules) => Object.assign(structuredClone(o), { rules: structuredClone(rules) });
  const provision = pick(tenant(LISTED), 'Role', 'provision-tenant-acme'); const move = pick(tenant(examples.departing), 'Role', 'move-tenant-acme--owner');
  refuses(provision, beyond('tenant-acme--r-1-8-db')); refuses(with_(provision, MERGED), beyond('tenant-acme-db'));
  refuses(with_(provision, MERGED), ['tenant-acme-1-6--r-1-8-db', 'tenant-acme--r-1-db', 'tenant-acme--r-01-8-db', 'tenant-acme--r-1-10000-db', 'tenant-acme--r-1-8', 'tenant-acme-r-1-8-db', 'tenant-acme-app', 'tenant-acme-ca', 'tenant-acme-corp--owner-db', 'shared-ca'].map((n) => [n, (o) => { o.rules[1].resourceNames = [n]; }, why]));
  // The account of a move: the two of the owner, and no login.
  refuses(with_(move, MERGED.slice(0, 2)), [...beyond('tenant-acme--owner-db'), ['a login of a release', (o) => { o.rules.push(structuredClone(MERGED[2])); }, why]]);
  // Not for the source of a change of tier: that Role never changes.
  refuses(pick(tenant(file({ tier: 'premium', move: 'standard-to-premium' })), 'Role', 'provision-tenant-acme--source'), [['the second Secret of the owner', (o) => { o.rules.push(MERGED[1]); }, why]]);
});
test('W3 a Role of a premium tenant that goes to another server holds the Secret of its own servers, in one rule or in several, and nothing else', () => {
  const premium = tenant(file({ tier: 'premium', databaseServer: 'tenant-acme--inc43' })); const why = /a Role in the tenant's namespace is not one/;
  for (const [name, end, other] of [['provision-tenant-acme', 'app', 'ca'], ['ca-reader-acme', 'ca', 'app']]) {
    const o = structuredClone(pick(premium, 'Role', name)); o.rules.push({ ...o.rules[0], resourceNames: [`tenant-acme-${end}`] }, { ...o.rules[0], resourceNames: [`tenant-acme--inc44-${end}`, `tenant-acme-${end}`] });
    refuses(o, [...beyond(`tenant-acme-${end}`), ['the other Secret of the server', (x) => { x.rules[1].resourceNames = [`tenant-acme-${other}`]; }, why], ['a word too long for a server', (x) => { x.rules[1].resourceNames = [`tenant-acme--abcdefghijkl-${end}`]; }, why]]);
  }
  // Those that never change have the one form that the chart gives them.
  const twice = ['twice', (o) => { o.rules.push(o.rules[0]); }, /a Role in (data|the tenant's namespace) is not one/];
  refuses(pick(tenant(examples.departing), 'Role', 'move-tenant-acme'), [twice]);
  refuses(pick(tenant(file({ tier: 'premium', move: 'standard-to-premium' })), 'Role', 'provision-tenant-acme--source'), [twice]);
});
test('W1 a Job with what the API server adds to it, by the documentation of Kubernetes', () => {
  assert.deepEqual(ask([filledJob(pick(tenant(file()), 'Job', /^provision-/))])[0].messages, []);
});
test('W1 also with the archive of a premium server switched on', () => {
  const params = { backupObjectStore: BACKUP.objectStore, backupNamespace: BACKUP.storeNamespace, backupPort: String(BACKUP.storePort) };
  const objects = tenant(file({ tier: 'premium' }), { platform: { backup: BACKUP } });
  for (const a of ask(objects, { params })) assert.deepEqual(a.messages, [], a.what);
  assert.equal(ask(objects).filter((a) => a.messages.length).length, 2, 'not where the ConfigMap has another store: the server and its network rule');
});
test('W1 the platform\'s values in the ConfigMap are those of the chart', () => {
  const [p, c] = ['values.yaml', 'testdata/cluster.yaml'].map((f) => JSON.parse(execFileSync('yq', ['-o=json', '.platform', `${CHART}/${f}`], { encoding: 'utf8' })));
  assert.deepEqual(PARAMS.data, {
    provisionerImage: p.provisioning.image, postgresImage: p.premium.image, sharedDatabaseHost: p.sharedDatabase.host, sharedCaSecret: c.sharedDatabase.caSecret,
    openbaoAddress: p.openbao.address, openbaoCaSecret: c.openbao.caSecret, openbaoCaBundle: c.openbao.caBundle, apiServerCidr: c.apiServer.cidr, apiServerPort: String(p.apiServer.port), backupObjectStore: 'none', backupNamespace: 'none', backupPort: String(p.backup.storePort), moveStorageClass: p.provisioning.moveVolume.storageClass, moveVolumeSize: p.provisioning.moveVolume.size, proofs: '',
  });
});
// What the API server and its built-in admission add to a Pod and to a claim, by the documentation of Kubernetes.
function filled(x) {
  if (x.kind === 'Job') return filledJob(x);
  const o = structuredClone(x);
  if (o.kind === 'PersistentVolumeClaim') { o.metadata.finalizers = ['kubernetes.io/pvc-protection']; o.spec.volumeMode = 'Filesystem'; }
  if (o.kind === 'Pod') {
    Object.assign(o.spec, { serviceAccountName: 'default', serviceAccount: 'default', dnsPolicy: 'ClusterFirst', schedulerName: 'default-scheduler', priority: 0, preemptionPolicy: 'PreemptLowerPriority',
      tolerations: ['not-ready', 'unreachable'].map((k) => ({ key: `node.kubernetes.io/${k}`, operator: 'Exists', effect: 'NoExecute', tolerationSeconds: 300 })) });
    Object.assign(o.spec.containers[0], { terminationMessagePath: '/dev/termination-log', terminationMessagePolicy: 'File' });
  }
  return o;
}
const RUNS = { departing: 'out', copied: 'in', 'rehearsal-target': 'rehearsal-in' };
test('W1 the claim, the Pod and the Jobs of each run, new and living, with what the API server adds', () => {
  const objects = [...Object.keys(RUNS), 'accepting', 'arriving-suspended'].flatMap((f) => tenant(examples[f])).concat(tenant(examples['rehearsal-source'], { part: 'rehearsal' })).filter((o) => ['Job', 'Pod', 'PersistentVolumeClaim'].includes(o.kind)).map(filled);
  const living = objects.map((o) => { const x = structuredClone(o); if (o.kind === 'Pod') x.spec.nodeName = 'n1'; if (o.kind === 'PersistentVolumeClaim') { x.spec.volumeName = 'pvc-1'; x.metadata.annotations['pv.kubernetes.io/bind-completed'] = 'yes'; } return x; });
  assert.ok(objects.length > 15, `${objects.length}`);
  for (const a of ask([...objects, ...living.map((o) => [o, o])])) assert.deepEqual(a.messages, [], a.what);
});
// By the documentation of Kubernetes; the controller's label is what the API server gives a new Job. Beside a
// podFailurePolicy it fills in `Failed`, the only value that it then allows.
function filledJob(x) {
  const o = structuredClone(x); const uid = { 'batch.kubernetes.io/controller-uid': '0f3c' };
  // Seen on Kubernetes 1.37 on 2026-12-25: `manualSelector: false` is filled in too, and was missing here.
  Object.assign(o.spec, { parallelism: 1, completions: 1, completionMode: 'NonIndexed', manualSelector: false, suspend: false, podReplacementPolicy: o.spec.podReplacementPolicy ?? (o.spec.podFailurePolicy ? 'Failed' : 'TerminatingOrFailed'), selector: { matchLabels: uid } });
  Object.assign(o.spec.template.metadata.labels, uid, { 'batch.kubernetes.io/job-name': o.metadata.name, 'controller-uid': '0f3c', 'job-name': o.metadata.name });
  Object.assign(o.spec.template.spec, { dnsPolicy: 'ClusterFirst', schedulerName: 'default-scheduler', terminationGracePeriodSeconds: 30, serviceAccount: o.spec.template.spec.serviceAccountName });
  Object.assign(o.spec.template.spec.containers[0], { terminationMessagePath: '/dev/termination-log', terminationMessagePolicy: 'File' });
  for (const v of o.spec.template.spec.volumes) if (v.secret) v.secret.defaultMode = 420;
  return o;
}
test('W1 the Job that waits for the last Pod: `podReplacementPolicy` is `Failed` beside its podFailurePolicy, and there only', () => {
  const out = pick(tenant(examples.departing), 'Job', /--out-/); const provision = pick(tenant(examples.departing), 'Job', /^provision-/);
  const left = structuredClone(out); delete left.spec.podReplacementPolicy;
  assert.equal(filledJob(left).spec.podReplacementPolicy, 'Failed'); assert.equal(filledJob(provision).spec.podReplacementPolicy, 'TerminatingOrFailed');
  assert.deepEqual(ask([out, left, filledJob(out), filledJob(left), [filledJob(out), filledJob(out)], filledJob(provision)]).flatMap((a) => a.messages), []);
  const shape = /another name or shape/; const rule = (change) => (o) => change(o.spec.podFailurePolicy.rules, o.spec);
  refuses(filledJob(out), [['the value of the other Jobs', (o) => { o.spec.podReplacementPolicy = 'TerminatingOrFailed'; }, shape], ['no rule for the exit code', (o) => { delete o.spec.podFailurePolicy; }, shape],
    ['another exit code', rule((x) => { x[0].onExitCodes.values = [1]; }), shape], ['one more', rule((x) => { x[0].onExitCodes.values.push(1); }), shape], ['every other one', rule((x) => { x[0].onExitCodes.operator = 'NotIn'; }), shape],
    ['a failure that does not count', rule((x) => { x[0].action = 'Ignore'; }), shape], ['a second rule', rule((x) => { x.push({ action: 'Ignore', onPodConditions: [{ type: 'DisruptionTarget', status: 'True' }] }); }), shape], ['any container', rule((x) => { delete x[0].onExitCodes.containerName; }), shape],
    ['the time of the other runs', (o) => { o.spec.activeDeadlineSeconds = 14400; }, shape], ['more time than the wait', (o) => { o.spec.activeDeadlineSeconds = 27100; }, shape], ...['2701', '3000', '9000', '10000', '-1', '2700s', 'long', ''].map((v) => [`a wait of '${v}'`, arg('--pods-wait-seconds', v), /an argument of a Job/]), ['no wait', pod((_, c) => c.args.splice(c.args.indexOf('--pods-wait-seconds'), 2)), shape]]);
  const policy = structuredClone(out.spec.podFailurePolicy);
  for (const [f, name] of [['departing', /^provision-/], ['copied', /--in-/], ['copied', /--erasures-/], ['prepared', /--pair-/]]) refuses(pick(tenant(examples[f]), 'Job', name), [
    ['the rule', (o) => { o.spec.podFailurePolicy = policy; o.spec.podReplacementPolicy = 'Failed'; }, shape], ['the other value', (o) => { o.spec.podReplacementPolicy = 'Failed'; }, shape], ['the longer time', (o) => { o.spec.activeDeadlineSeconds = 17100; }, shape], ['the wait', arg('--pods-wait-seconds', '2700'), shape]]);
  // A wait of this cluster's own; the deadline stays.
  for (const podsWaitSeconds of [0, 9, 60, 120, 999, 1000, 2699, 2700]) assert.deepEqual(ask(tenant(examples.departing, { platform: { provisioning: { podsWaitSeconds } } })).flatMap((a) => a.messages), [], `${podsWaitSeconds}`);
});
// --- W2: whose object, and where ---------------------------------------------------------------
const KIND = /a kind that the tenant chart does not have there/;
const track = (o, app) => { o.metadata.annotations['argocd.argoproj.io/tracking-id'] = `${app}:${group(o)}/${o.kind}:${o.metadata.namespace ?? app}/${o.metadata.name}`; };
test('W2 an object without a tracking id, or with one that does not fit it', () => {
  const id = 'argocd.argoproj.io/tracking-id'; const why = /no tracking id/;
  refuses(pick(tenant(file()), 'Job', /^provision-/), [
    ['none', (o) => { delete o.metadata.annotations[id]; }, why], ['no annotations', (o) => { delete o.metadata.annotations; }, why],
    ['cut', (o) => { o.metadata.annotations[id] = 'tenant-acme'; }, why], ['of another kind', (o) => { o.metadata.annotations[id] = 'tenant-acme:/ConfigMap:provisioning/x'; }, why],
    ['of another namespace', (o) => { o.metadata.annotations[id] = 'tenant-acme:batch/Job:tenant-acme/x'; }, why],
    ['not an id', (o) => { track(o, 'tenant-Acme'); }, why], ['another ending than the rehearsal\'s', (o) => { track(o, 'tenant-acme--other'); }, why], ['the product\'s Application', (o) => { track(o, 'tenant-acme--product'); }, why],
  ]);
});
test('W2 another tenant\'s objects, also when one id begins like the other', () => {
  for (const other of ['globex', 'acme-two', 'acm']) for (const text of [file(), file({ tier: 'premium', move: 'standard-to-premium' }), examples.copied]) {
    const objects = tenant(text);
    for (const o of objects) track(o, `tenant-${other}`);
    for (const a of ask(objects)) assert.ok(a.messages.length > 0, `${a.what} passed for ${other}`);
  }
});
test('W2 another namespace, or a kind that the tenant chart does not have', () => {
  const right = pick(tenant(file()), 'NetworkPolicy', 'default-deny');
  const to = (ns) => (o) => { o.metadata.namespace = ns; track(o, 'tenant-acme'); };
  refuses(right, [
    ...['tenant-globex', 'tenant-acme-two', 'tenant-acme--rehearsal', 'argocd', 'openbao', 'kube-system'].map((ns) => [ns, to(ns), /writes in its own namespace/]),
    ['data', to('data'), KIND], ['provisioning', to('provisioning'), KIND],
    ...['Secret', 'PersistentVolumeClaim', 'Pod'].map((kind) => [`a ${kind}`, (o) => { o.apiVersion = 'v1'; o.kind = kind; o.spec = undefined; track(o, 'tenant-acme'); }, KIND]),
    ['a ClusterRole', (o) => { o.apiVersion = 'rbac.authorization.k8s.io/v1'; o.kind = 'ClusterRole'; delete o.spec; delete o.metadata.namespace; track(o, 'tenant-acme'); }, /writes in its own namespace/],
  ]);
});
test('W2 the kinds of a product are refused as the controller\'s, by either name: impersonation switched off opens nothing', () => {
  const objects = [...EIGHT, ...sample(), ...sample('suspended')];
  for (const a of ask(applied(objects, 'tenant-acme', 'tenant-acme'))) assert.ok(a.messages.some((m) => /a kind that the tenant chart does not have there|not one that the tenant chart makes/.test(m)), `${a.what}: ${a.messages}`);
  for (const a of ask(mine(objects))) assert.match(a.messages[0], /no tracking id/, a.what);
});
test('W2 the rehearsal\'s Application writes its Job, claim and Pod, and nothing else', () => {
  const job = pick(tenant(examples['rehearsal-source'], { part: 'rehearsal' }), 'Job', /./);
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
    ['a foreign OpenBao', arg('--openbao-address', 'https://evil.example:8200'), what],
    ['OpenBao without TLS', arg('--openbao-address', 'http://openbao.openbao.svc.cluster.local.:8200'), what],
    ['another file for the CA of OpenBao', arg('--openbao-ca-file', '/tmp/ca.crt'), what],
    ['no CA of OpenBao', pod((_, c) => c.args.splice(c.args.indexOf('--openbao-ca-file'), 2)), what],
    ['another Secret for the CA of OpenBao', pod((p) => { p.volumes.find((v) => v.name === 'openbao-ca').secret.secretName = 'shared-ca-cert'; }), vol],
    ['a key beside the CA of OpenBao', pod((p) => { delete p.volumes.find((v) => v.name === 'openbao-ca').secret.items; }), vol],
    ['a dot of the address replaced', arg('--openbao-address', 'https://openbaoxopenbao.svc.cluster.local.:8200'), what],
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
    ['another tenant\'s label', (o) => { o.metadata.labels['tenant.cad/id'] = 'globex'; }, /label/],
    ['the Secret with the CA\'s key', pod((p) => { p.volumes.find((v) => v.name === 'db-ca').secret = { secretName: 'shared-ca-cert' }; }), vol],
    ['another Secret', pod((p) => { p.volumes.find((v) => v.name === 'db-ca').secret.secretName = 'ca-tenant-globex'; }), vol],
    ['a volume of the node', pod((p) => p.volumes.push({ name: 'host', hostPath: { path: '/' } })), vol],
    ['another name', (o) => { o.metadata.name = 'provision-globex-0123abcd'; track(o, 'tenant-acme'); }, /a kind that the tenant chart does not have there|not one that the tenant chart makes|another name or shape/],
    ['a name that goes on', (o) => { o.metadata.name += '-x'; track(o, 'tenant-acme'); }, /a kind that the tenant chart does not have there|not one that the tenant chart makes|another name or shape/],
  ];
  refuses(pick(tenant(file()), 'Job', /^provision-/), [...common,
    ['the account of a move', pod((p) => { p.serviceAccountName = 'tenant-acme'; }), /account of a Job/], ['no account', pod((p) => { delete p.serviceAccountName; }), /account of a Job/],
    ['the role of a move', arg('--openbao-role', 'tenant-move'), /account of a Job/], ['a mode of a move', arg('--mode', 'out'), /account of a Job/]]);
  refuses(pick(tenant(examples.departing), 'Job', /^move-/), [...common.slice(0, -2),
    ['the provisioner\'s account', pod((p) => { p.serviceAccountName = 'provisioner'; }), /account of a Job/], ['the provisioner\'s role', arg('--openbao-role', 'provisioner'), /account of a Job/],
    ['another tenant\'s key', arg('--transit-key', 'tenant-globex'), what], ['another tenant\'s entry', arg('--move-entry', 'moves/tenant-globex'), what], ['another tenant\'s pair', arg('--move-key', 'tenant-acme-two--move-5'), what]]);
  refuses(pick(tenant(file({ lifecycle: 'purge' })), 'Job', /^end-sessions-/), [['another mode', arg('--mode', 'freeze'), /account of a Job/]]);
});
test('W3 a tenant\'s store asks OpenBao at its address, and believes the platform\'s CA only', () => {
  const store = /not one that the tenant chart makes/; const vault = (change) => (o) => change(o.spec.provider.vault);
  refuses(pick(tenant(file()), 'SecretStore', 'openbao'), [
    ['no TLS', vault((v) => { v.server = v.server.replace('https', 'http'); }), store], ['another address', vault((v) => { v.server = 'https://evil.example:8200'; }), store],
    ['another CA', vault((v) => { v.caBundle = 'ZXZpbA=='; }), store], ['no CA: those of the image are asked', vault((v) => { delete v.caBundle; }), store],
    ['a CA of the tenant\'s namespace', vault((v) => { v.caProvider = { type: 'ConfigMap', name: 'mine', key: 'ca.crt' }; }), store],
    ['another role', vault((v) => { v.auth.kubernetes.role = 'provisioner'; }), store]]);
});
test('W3 the folder of a move: no other claim, no other Pod, no other mount', () => {
  const claimed = /volume claim in provisioning/; const waits = /Pod in provisioning/; const vol = /mounts a scratch/;
  for (const f of Object.keys(RUNS)) {
    const objects = tenant(examples[f]);
    refuses(pick(objects, 'PersistentVolumeClaim', /./), [
      ['another tenant\'s name', (o) => { o.metadata.name = o.metadata.name.replace('acme', 'acme-two'); track(o, 'tenant-acme'); }, claimed], ['another run', (o) => { o.metadata.name = 'move-acme--files-1'; track(o, 'tenant-acme'); }, claimed],
      ['another class, which keeps the volume', (o) => { o.spec.storageClassName = 'tenant-data-retain'; }, claimed], ['a larger one', (o) => { o.spec.resources.requests.storage = '4000Gi'; }, claimed],
      ['a volume by name', (o) => { o.spec.volumeName = 'pvc-of-globex'; }, claimed], ['the data of another claim', (o) => { o.spec.dataSource = { kind: 'PersistentVolumeClaim', name: 'move-globex--in-1' }; }, claimed],
      ['for many nodes', (o) => { o.spec.accessModes = ['ReadWriteMany']; }, claimed]]);
    const spec = (change) => (o) => change(o.spec, o.spec.containers[0]);
    refuses(pick(objects, 'Pod', /./), [
      ['a token', spec((p) => { p.automountServiceAccountToken = true; }), waits], ['an account', spec((p) => { p.serviceAccountName = 'provisioner'; }), waits],
      ['a second volume', spec((p) => p.volumes.push({ name: 'x', secret: { secretName: 'shared-ca-cert' } })), waits], ['another tenant\'s folder', spec((p) => { p.volumes[0].persistentVolumeClaim.claimName = 'move-globex--in-1'; }), waits],
      ['another image', spec((_, c) => { c.image = 'evil.example/x'; }), waits], ['a command', spec((_, c) => { c.command = ['sh']; }), waits], ['another argument', spec((_, c) => { c.args = ['--mode', 'provision']; }), waits],
      ['a second container', spec((p, c) => p.containers.push({ ...c, name: 'two' })), waits], ['a network', (o) => { delete o.metadata.labels['tenant.cad/network']; }, waits], ['the node\'s network', spec((p) => { p.hostNetwork = true; }), waits],
      ['another name', (o) => { o.metadata.name = 'provisioner'; track(o, 'tenant-acme'); }, waits]]);
  }
  refuses(pick(tenant(examples.copied), 'Job', /--in-/), [['another tenant\'s folder', pod((p) => { p.volumes.find((v) => v.name === 'move').persistentVolumeClaim.claimName = 'move-globex--in-1'; }), vol], ['no wish for the node of `carry`', pod((p) => { delete p.affinity; }), vol]]);
  // The old copy of a return: the Job of a purge, which keeps the key. The word has one value.
  refuses(pick(tenant(examples['prepared-old-copy']), 'Job', /^provision-/), [['another word for the key', (o) => { const a = o.spec.template.spec.containers[0].args; a[a.indexOf('--keep-key') + 1] = 'false'; }, /an argument of a Job/]]);
  refuses(pick(tenant(examples.accepting), 'Job', /^provision-/), [['the folder to write into', pod((p, c) => { delete c.volumeMounts.find((m) => m.name === 'move').readOnly; delete p.volumes.find((v) => v.name === 'move').persistentVolumeClaim.readOnly; }), /mounts a scratch|one container/]]);
  const who = /account of a Job/;
  refuses(pick(tenant(examples.copied), 'Job', /--erasures-/), [['the account of the move', pod((p) => { p.serviceAccountName = 'tenant-acme'; }), who], ['a token', pod((p) => { p.automountServiceAccountToken = true; }), /one container/], ['a role in OpenBao', arg('--openbao-role', 'tenant-move'), who],
    ['a network', (o) => { delete o.spec.template.metadata.labels['tenant.cad/network']; }, /another name or shape/]]);
});
test('W3 the database role and the database', () => {
  const role = /not one that the tenant chart makes/; const db = role;
  refuses(pick(tenant(file()), 'DatabaseRole', 'tenant-acme'), [
    ...['superuser', 'createdb', 'createrole', 'replication', 'bypassrls'].map((r) => [r, (o) => { o.spec[r] = true; }, role]),
    ['in another role', (o) => { o.spec.inRoles = ['tenant_globex']; }, role], ['another tenant\'s role', (o) => { o.spec.name = 'tenant_globex'; }, role],
    ['another password', (o) => { o.spec.passwordSecret.name = 'tenant-globex-db'; }, role],
  ]);
  const right = pick(tenant(file()), 'Database', 'tenant-acme');
  const extension = (name) => (o) => { o.spec.extensions = [{ name, ensure: 'present' }]; };
  refuses(right, [['another tenant\'s database', (o) => { o.spec.name = 'tenant_globex'; o.spec.ensure = 'absent'; }, db], ['another owner', (o) => { o.spec.owner = 'postgres'; }, db], ['a copy of another database', (o) => { o.spec.template = 'tenant_globex'; }, db],
    ['an extension', extension('dblink'), db], ['a foreign server', (o) => { o.spec.servers = [{ name: 'x' }]; }, db], ['a wrapper', (o) => { o.spec.fdws = [{ name: 'x' }]; }, db]]);
});
// The logins of the releases (ADR 0014). `acme-1-6` and `acme-db-owner` are ids whose names look like a part of acme's.
const LISTED = file({ logins: ['1.8', '1.7'], loginsLeave: ['1.5'] });
const OTHERS = ['globex', 'acme-1-6', 'acme-db-owner', 'acme-r', 'acm'];
test('W3 the logins of the releases: of this tenant, by their whole names', () => {
  const why = /not one that the tenant chart makes/; const objects = tenant(LISTED); const u = (id) => id.replaceAll('-', '_');
  const renamed = (name) => (o) => { o.metadata.name = name; track(o, 'tenant-acme'); };
  refuses(pick(objects, 'DatabaseRole', 'tenant-acme--r-1-8'), [
    ...OTHERS.flatMap((id) => [[`the role of a login of ${id}`, (o) => { o.spec.name = `tenant_${u(id)}__r_1_8`; }, why], [`its password`, (o) => { o.spec.passwordSecret.name = `tenant-${id}--r-1-8-db`; }, why], ['its name', renamed(`tenant-${id}--r-1-8`), why]]),
    ...['superuser', 'createdb', 'createrole', 'replication', 'bypassrls'].map((r) => [r, (o) => { o.spec[r] = true; }, why]),
    ['the role of another release', (o) => { o.spec.name = 'tenant_acme__r_1_7'; }, why], ['the password of another release', (o) => { o.spec.passwordSecret.name = 'tenant-acme--r-1-7-db'; }, why],
    ['the owner\'s role', (o) => { o.spec.name = 'tenant_acme'; }, why], ['the owner\'s password', (o) => { o.spec.passwordSecret.name = 'tenant-acme-db'; }, why],
    ['a member of the owner', (o) => { o.spec.inRoles = ['tenant_acme']; }, why], ['a member of another login', (o) => { o.spec.inRoles = ['tenant_acme__r_1_7']; }, why], ['a member of a role that ends sessions', (o) => { o.spec.inRoles = ['pg_signal_backend']; }, why],
    ['a role that stays behind', (o) => { o.spec.databaseRoleReclaimPolicy = 'retain'; }, why], ['another server', (o) => { o.spec.cluster.name = 'registry'; }, why], ['more connections', (o) => { o.spec.connectionLimit = 100; }, why],
    ...['tenant-acme--r-1', 'tenant-acme--r-1-8-x', 'tenant-acme--r-01-8', 'tenant-acme--r-1-10000', 'tenant-acme--r-', 'tenant-acme--r-1-8-db', 'tenant-acme-r-1-8', 'tenant-acme--x-1-8'].map((n) => [`the name ${n}`, renamed(n), why])]);
  // The owner is a member of its own tenant's logins, and of nothing else.
  const roles = (list) => (o) => { o.spec.inRoles = list; };
  for (const text of [LISTED, file({ logins: ['1.8'], loginsLeave: ['owner'] }), file({ logins: ['1.8'], lifecycle: 'purge' }), file({ logins: ['1.8'], lifecycle: 'suspended' })]) refuses(pick(tenant(text), 'DatabaseRole', 'tenant-acme'), [
    ...OTHERS.flatMap((id) => [[`a login of ${id}`, roles([`tenant_${u(id)}__r_1_8`]), why], [`a login of ${id} beside its own`, roles(['tenant_acme__r_1_8', `tenant_${u(id)}__r_1_8`]), why], [`the owner ${id}`, roles([`tenant_${u(id)}`]), why]]),
    ...['pg_signal_backend', 'pg_read_all_data', 'postgres', 'tenant_acme__r_', 'tenant_acme__r_1', 'tenant_acme__r_1_8_x', 'xtenant_acme__r_1_8', 'tenant_acme__r_1_8\npostgres', 'tenant_acme__r_01_8'].flatMap((r) => [[r, roles([r]), why], [`${r} beside its own`, roles(['tenant_acme__r_1_8', r]), why]]),
    ['the password of a login', (o) => { o.spec.passwordSecret.name = 'tenant-acme--r-1-8-db'; }, why], ['a third Secret', (o) => { o.spec.passwordSecret.name = 'tenant-acme--owner-db-2'; }, why]]);
  // `acme-db-owner` has a Secret tenant-acme-db-owner-db; the owner's second one here has two hyphens.
  refuses(pick(tenant(file({ logins: ['1.8'] })), 'DatabaseRole', 'tenant-acme'), OTHERS.concat('acme-owner').flatMap((id) => [`tenant-${id}-db`, `tenant-${id}--owner-db`]).map((n) => [n, (o) => { o.spec.passwordSecret.name = n; }, why]));
  const [secret, password] = ['ExternalSecret', 'Password'].map((k) => pick(objects, k, 'tenant-acme--r-1-8-db'));
  refuses(secret, [['over another tenant\'s Secret', (o) => { o.spec.target.name = 'tenant-globex--r-1-8-db'; }, why], ['over the owner\'s', (o) => { o.spec.target.name = 'tenant-acme-db'; }, why], ['the name of another role in it', (o) => { o.spec.target.template.data.username = 'tenant_acme'; }, why], ['a password that is written here', (o) => { o.spec.target.template.data.password = 'x'; }, why],
    ['another generator', (o) => { o.spec.dataFrom[0].sourceRef.generatorRef.name = 'tenant-globex-db'; }, why], ['another release\'s name', renamed('tenant-acme--r-1-7-db'), why], ['made again and again', (o) => { o.spec.refreshPolicy = 'Periodic'; }, why]]);
  refuses(password, [['a short one', (o) => { o.spec.length = 1; }, why], ['another tenant\'s', renamed('tenant-acme-1-6--r-1-8-db'), why]]);
});
test('W3 the logins of the releases: what the Job may read and is told, what the product gets', () => {
  const why = /not one that the tenant chart makes/; const what = /an argument of a Job/; const label = /platform object/; const objects = tenant(LISTED);
  const names = (list) => (o) => { o.rules[0].resourceNames = list; }; const own = ['tenant-acme--owner-db', 'tenant-acme--r-1-8-db'];
  refuses(pick(objects, 'Role', 'provision-tenant-acme'), [...OTHERS.flatMap((id) => [[`a login of ${id}`, names([...own, `tenant-${id}--r-1-8-db`]), why], [`the owner ${id}`, names([`tenant-${id}-db`, own[1]]), why]]),
    ['the CA with its key', names([...own, 'shared-ca']), why], ['every Secret', (o) => { delete o.rules[0].resourceNames; }, why], ['none, which is every one', names([]), why]]);
  for (const n of [0, 1, 12]) assert.deepEqual(ask([(() => { const o = structuredClone(pick(objects, 'Role', 'provision-tenant-acme')); names([own[0], ...Array.from({ length: n }, (_, i) => `tenant-acme--r-1-${i}-db`)])(o); return o; })()])[0].messages, [], `${n} logins`);
  for (const [text, job] of [[LISTED, /^provision-/], [file({ logins: ['1.8'], lifecycle: 'purge' }), /^end-sessions-/], [`${examples.departing}logins: ["1.8"]\n${REQUEST}`, /--out-/]]) refuses(pick(tenant(text), 'Job', job), [
    ...['', '1', '1.8,', ',1.8', '1.8 1.7', '1.8;1.7', 'tenant_globex__r_1_8', '1.8,postgres', '01.8', '1.10000', '1.8,owner,', 'OWNER', Array(13).fill('1.8').join()].map((v) => [`the list '${v}'`, arg('--logins', v), what]), ['two lists', pod((_, c) => c.args.push('--logins', '1.8')), what],
    ['a login\'s Secret for the owner\'s', arg('--credential-secret', 'data/tenant-acme--r-1-8-db'), what], ['the second Secret of another tenant', arg('--credential-secret', 'data/tenant-acme-1-6--owner-db'), what]]);
  for (const key of ['tenant.cad/logins', 'tenant.cad/logins-request']) {
    refuses(pick(objects, 'Job', /^provision-/), ['16DA37D7', '16da37d', '16da37d70', 'x', ''].map((v) => [`${key}: '${v}'`, (o) => { o.metadata.labels[key] = v; }, label]));
    refuses(pick(objects, 'Role', 'provision-tenant-acme'), [[`${key} where it says nothing`, (o) => { o.metadata.labels[key] = '16da37d7'; }, label]]);
  }
  const changed = pick(objects, 'Job', /^provision-/); assert.match(changed.metadata.labels['tenant.cad/logins-request'], /^[0-9a-f]{8}$/);
  assert.deepEqual(ask([changed])[0].messages, [], 'the change, as the chart writes it');
  refuses(pick(objects, 'ExternalSecret', 'db-credentials'), [['the change, on the credential', (o) => { o.metadata.labels['tenant.cad/logins-request'] = '16da37d7'; }, label]]);
  const change = (f) => (o) => f(o.spec);
  refuses(pick(objects, 'ExternalSecret', 'db-1-8'), [['another tenant\'s entry', change((s) => { s.dataFrom[0].extract.key = 'tenants/tenant-globex/logins'; }), why], ['the whole entry', change((s) => { delete s.dataFrom[0].extract.property; }), why], ['another release\'s', change((s) => { s.dataFrom[0].extract.property = 'r-1-7'; }), why],
    ['over the owner\'s credential', change((s) => { s.target.name = 'db-credentials'; }), why], ['from another store', change((s) => { s.secretStoreRef.name = 'database-ca'; }), why], ['another name', (o) => { o.metadata.name = 'db-1-8-x'; track(o, 'tenant-acme'); }, why]]);
  refuses(pick(objects, 'ExternalSecret', 'db-ca'), [['the CA\'s private key', change((s) => { s.data[0].remoteRef = { ...s.data[0].remoteRef, key: 'shared-ca', property: 'ca.key' }; }), why], ['a password of `data`', change((s) => { s.data[0].remoteRef.key = 'tenant-globex-db'; }), why], ['the whole Secret', change((s) => { s.dataFrom = [{ extract: { key: 'shared-ca-public' } }]; }), why]]);
  refuses(pick(objects, 'SecretStore', 'database-ca'), [['another namespace', change((s) => { s.provider.kubernetes.remoteNamespace = 'provisioning'; }), why], ['another account', change((s) => { s.provider.kubernetes.auth.serviceAccount.name = 'product-deployer'; }), why], ['another API server', change((s) => { s.provider.kubernetes.server.url = 'https://evil.example'; }), why]]);
  refuses(pick(objects, 'RoleBinding', 'db-ca-tenant-acme'), [['the Role that copies the key', (o) => { o.roleRef.name = 'shared-ca-copier'; }, why], ['the Role with its logins', (o) => { o.roleRef.name = 'provision-tenant-acme'; }, why], ['the product\'s account', (o) => { o.subjects[0].name = 'product-deployer'; }, why], ['another tenant\'s account', (o) => { o.subjects[0].namespace = 'tenant-globex'; }, why], ['one more', (o) => { o.subjects.push(o.subjects[0]); }, why],
    ['another name', (o) => { o.metadata.name = 'db-ca-tenant-globex'; track(o, 'tenant-acme'); }, why]]);
});
test('W3 the account of a move reads the owner\'s Secret, and no login of a release', () => {
  const why = /not one that the tenant chart makes/; const names = (list) => (o) => { o.rules[0].resourceNames = list; };
  for (const [lists, owner] of [['', 'tenant-acme-db'], [`logins: ["1.8", "owner"]\n${REQUEST}`, 'tenant-acme-db'], [`logins: ["1.8"]\nloginsLeave: ["owner"]\n${REQUEST}`, 'tenant-acme--owner-db']]) for (const run of ['departing', 'arriving', 'copied', 'rehearsal-source']) {
    const objects = tenant(examples[run] + lists); const role = pick(objects, 'Role', 'move-tenant-acme--owner');
    assert.deepEqual(role.rules, [{ apiGroups: [''], resources: ['secrets'], resourceNames: [owner], verbs: ['get'] }]);
    refuses(role, [['a login of a release', names(['tenant-acme--r-1-8-db']), why], ['the owner and a login', names([owner, 'tenant-acme--r-1-8-db']), why], ['another tenant\'s owner', names(['tenant-acme-owner-db']), why],
      ['every Secret', (o) => { delete o.rules[0].resourceNames; }, why], ['another verb', (o) => { o.rules[0].verbs.push('list'); }, why], ['another name', (o) => { o.metadata.name = 'move-tenant-acme-owner'; track(o, 'tenant-acme'); }, why]]);
    refuses(pick(objects, 'RoleBinding', 'move-tenant-acme--owner'), [['the provisioner\'s Role', (o) => { o.roleRef.name = 'provision-tenant-acme'; }, why], ['another tenant\'s account', (o) => { o.subjects[0].name = 'tenant-globex'; }, why], ['that name in the tenant\'s namespace', (o) => { o.subjects[0].namespace = 'tenant-acme'; }, why], ['one more', (o) => { o.subjects.push({ ...o.subjects[0], name: 'provisioner' }); }, why]]);
    refuses(pick(objects, 'RoleBinding', 'provision-tenant-acme'), [['the account of the move', (o) => { o.subjects.push({ kind: 'ServiceAccount', name: 'tenant-acme', namespace: 'provisioning' }); }, why]]);
  }
});
test('W3 rights: the one rule of the tenant chart, for the platform\'s accounts', () => {
  const rule = /not one that the tenant chart makes/; const who = rule;
  const wider = [
    ['every Secret', (o) => { delete o.rules[0].resourceNames; }, rule], ['another Secret', (o) => { o.rules[0].resourceNames = ['tenant-globex-db']; }, rule],
    ['one more', (o) => { o.rules[0].resourceNames.push('tenant-globex-db'); }, rule], ['another verb', (o) => { o.rules[0].verbs.push('list'); }, rule], ['a second rule', (o) => { o.rules.push({ ...o.rules[0], resources: ['configmaps'] }); }, rule],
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
  refuses(pick(tenant(examples.departing), 'RoleBinding', 'move-tenant-acme--owner'), bindings);
  refuses(pick(tenant(file()), 'Role', 'provision-tenant-acme'), [['a name of its own', (o) => { o.metadata.name = 'mine'; track(o, 'tenant-acme'); }, /a kind that the tenant chart does not have there|not one that the tenant chart makes/]]);
});
test('W3 what outlives an Application: the account of the product, its rights, the guardrails', () => {
  const chart = /not one that the tenant chart makes/; const marks = /platform object/; const live = tenant(file());
  const options = (v) => (o) => { o.metadata.annotations['argocd.argoproj.io/sync-options'] = v; }; const compare = (v) => (o) => { o.metadata.annotations['argocd.argoproj.io/compare-options'] = v; };
  for (const [kind, name] of [['NetworkPolicy', 'default-deny'], ['ResourceQuota', 'tenant-quota'], ['LimitRange', 'tenant-defaults'], ['ServiceAccount', 'product-deployer'], ['RoleBinding', 'product-deployer'], ['RoleBinding', 'tenant-manager-pods']]) refuses(pick(live, kind, name), [
    ['one mark of the two', options('Prune=false'), marks], ['a third one', options('Prune=false,Delete=false,Replace=true'), marks], ['a comparison that hides more', compare('IgnoreExtraneous,ServerSideDiff=false'), marks], ['another comparison', compare('ServerSideDiff=true'), marks], ['a hook', (o) => { o.metadata.annotations['argocd.argoproj.io/hook'] = 'Sync'; }, marks]]);
  for (const o of live.filter((x) => (x.kind === 'NetworkPolicy' && x.metadata.name !== 'default-deny') || ['Role', 'SecretStore', 'ExternalSecret', 'Database'].includes(x.kind) || x.metadata.name === 'tenant-secrets')) refuses(o, [['the mark of what outlives it', compare('IgnoreExtraneous'), marks]]);
  refuses(pick(live, 'ServiceAccount', 'product-deployer'), [['a token in every Pod', (o) => { o.automountServiceAccountToken = true; }, chart]]);
  const wider = [['another account too', (o) => { o.subjects.push({ kind: 'ServiceAccount', name: 'app', namespace: 'tenant-acme' }); }, chart], ['the same account of another tenant', (o) => { o.subjects[0].namespace = 'tenant-globex'; }, chart], ['the administrator', (o) => { o.roleRef.name = 'cluster-admin'; }, chart], ['a Role of the namespace', (o) => { o.roleRef.kind = 'Role'; }, chart]];
  refuses(pick(live, 'RoleBinding', 'product-deployer'), [...wider, ['the right on Pods', (o) => { o.roleRef.name = 'tenant-pods-reader'; }, chart]]);
  refuses(pick(live, 'RoleBinding', 'tenant-manager-pods'), [...wider, ['the right of a product', (o) => { o.roleRef.name = 'tenant-product-deployer'; }, chart]]);
});
test('W3 stores and credentials', () => {
  const store = /not one that the tenant chart makes/; const reader = store;
  refuses(pick(tenant(file()), 'SecretStore', 'openbao'), [
    ['another server', (o) => { o.spec.provider.vault.server = 'http://evil.example'; }, store], ['another role', (o) => { o.spec.provider.vault.auth.kubernetes.role = 'provisioner'; }, store],
    ['another account', (o) => { o.spec.provider.vault.auth.kubernetes.serviceAccountRef.name = 'app'; }, store], ['another way in', (o) => { o.spec.provider.vault.auth.tokenSecretRef = { name: 'x' }; }, store]]);
  refuses(pick(tenant(file()), 'ExternalSecret', 'db-credentials'), [['another tenant\'s path', (o) => { o.spec.dataFrom[0].extract.key = 'tenants/tenant-globex/db'; }, /not one that the tenant chart makes/], ['another name', (o) => { o.metadata.name = 'mine'; track(o, 'tenant-acme'); }, /a kind that the tenant chart does not have there|not one that the tenant chart makes/]]);
  refuses(pick(tenant(file()), 'ExternalSecret', 'tenant-acme-db'), [['over another tenant\'s Secret', (o) => { o.spec.target.name = 'tenant-globex-db'; }, /not one that the tenant chart makes/], ['from a store', (o) => { o.spec.secretStoreRef = { name: 'x' }; }, /not one that the tenant chart makes/],
    ['with a part of another Secret', (o) => { o.spec.target.template.templateFrom = [{ secret: { name: 'tenant-globex-db' } }]; }, /not one that the tenant chart makes/], ['another kind of object', (o) => { o.spec.target.manifest = { apiVersion: 'v1', kind: 'ConfigMap' }; }, /not one that the tenant chart makes/]]);
  const premium = tenant(file({ tier: 'premium' }));
  refuses(pick(premium, 'SecretStore', 'ca-reader-acme'), [
    ['the provisioner\'s account', (o) => { o.spec.provider.kubernetes.auth.serviceAccount.name = 'provisioner'; }, reader], ['the namespace data', (o) => { o.spec.provider.kubernetes.remoteNamespace = 'data'; }, reader],
    ['OpenBao', (o) => { o.spec.provider = { vault: { server: 'x', auth: { kubernetes: { role: 'provisioner' } } } }; }, reader], ['another API server', (o) => { o.spec.provider.kubernetes.server.url = 'https://evil.example'; }, reader]]);
  const ca = /not one that the tenant chart makes/;
  refuses(pick(premium, 'ExternalSecret', 'ca-tenant-acme'), [['the CA\'s private key', (o) => { o.spec.data[0].remoteRef.property = 'ca.key'; }, ca], ['the whole Secret', (o) => { o.spec.dataFrom = [{ extract: { key: 'tenant-acme-ca' } }]; }, ca],
    ['another source', (o) => { o.spec.data[0].remoteRef.key = 'tenant-acme-app'; }, ca], ['another store for one value', (o) => { o.spec.data[0].sourceRef = { storeRef: { name: 'x' } }; }, ca]]);
  refuses(pick(premium, 'ServiceAccount', 'ca-reader-acme'), [['a token in every Pod', (o) => { o.automountServiceAccountToken = true; }, /not one that the tenant chart makes/], ['the provisioner itself', (o) => { o.metadata.name = 'provisioner'; track(o, 'tenant-acme'); }, /a kind that the tenant chart does not have there|not one that the tenant chart makes|another name or shape/]]);
});
test('W3 the namespace, its network rules, the premium server', () => {
  const labels = /platform object|Pod Security/; const net = /not one that the tenant chart makes/; const pg = /premium tenant's server/;
  refuses(pick(tenant(file()), 'Namespace', 'tenant-acme'), [
    ['Pod Security taken down', (o) => { o.metadata.labels['pod-security.kubernetes.io/enforce'] = 'privileged'; }, labels], ['another tenant\'s label', (o) => { o.metadata.labels['tenant.cad/id'] = 'globex'; }, labels],
    ['a label of its own', (o) => { o.metadata.labels['platform'] = 'yes'; }, labels], ['another namespace', (o) => { o.metadata.name = 'tenant-acme-two'; }, /writes in its own namespace/],
    ['a comparison that hides more', (o) => { o.metadata.annotations['argocd.argoproj.io/compare-options'] = 'IgnoreExtraneous,ServerSideDiff=false'; }, labels]]);
  const everywhere = (o) => { o.spec.egress = [{ to: [{ ipBlock: { cidr: '0.0.0.0/0' } }] }]; };
  refuses(pick(tenant(file()), 'NetworkPolicy', 'allow-dns-egress'), [['an address', everywhere, net], ['no destination, which is every one', (o) => { o.spec.egress = [{}]; }, net]]);
  refuses(pick(tenant(file()), 'NetworkPolicy', 'default-deny'), [['a rule', (o) => { o.spec.egress = [{ to: [{ podSelector: {} }] }]; }, net]]);
  refuses(pick(tenant(file({ tier: 'premium' })), 'NetworkPolicy', 'allow-cnpg-apiserver-egress'), [['every address', everywhere, net]]);
  refuses(pick(tenant(file({ tier: 'premium', move: 'standard-to-premium' })), 'Cluster', 'tenant-acme'), [
    ['another image', (o) => { o.spec.imageName = 'evil.example/pg'; }, pg], ['the superuser', (o) => { o.spec.enableSuperuserAccess = true; }, pg], ['managed roles', (o) => { o.spec.managed = { roles: [] }; }, pg],
    ['statements of its own', (o) => { o.spec.bootstrap.initdb.postInitSQL.push('CREATE ROLE x SUPERUSER'); }, pg], ['another source', (o) => { o.spec.externalClusters[0].connectionParameters.dbname = 'tenant_globex'; }, pg],
    ['from a backup', (o) => { o.spec.bootstrap = { recovery: { source: 'x' } }; }, pg], ['another server', (o) => { o.metadata.name = 'tenant-acme-two'; track(o, 'tenant-acme'); }, pg]]);
});

test('W3 what the review found: selectors, types and peers of a network rule; a recovered server; SQL as a superuser', () => {
  const net = /not one that the tenant chart makes/;
  const premium = tenant(file({ tier: 'premium' }));
  for (const objects of [tenant(file()), premium]) for (const o of objects.filter((x) => x.kind === 'NetworkPolicy')) refuses(o, [
    ['a selector that matches nothing', (x) => { x.spec.podSelector = { matchLabels: { app: 'nobody' } }; }, net], ['one type less', (x) => { x.spec.policyTypes = x.spec.policyTypes.slice(1); }, net],
    ['every namespace', (x) => { x.spec.policyTypes = ['Egress']; x.spec.egress = [{ to: [{ namespaceSelector: {} }] }]; }, net]]);
  const pg = /premium tenant's server/;
  const inert = pick(tenant(file({ tier: 'premium', databaseServer: 'tenant-acme--inc43' })), 'Cluster', 'tenant-acme--inc43');
  const fromBackup = (o) => { o.spec.bootstrap = { recovery: { source: 'x' } }; o.spec.externalClusters = [{ name: 'x', plugin: { name: 'barman-cloud.cloudnative-pg.io', parameters: { barmanObjectName: 'backup', serverName: 'tenant-globex' } } }]; };
  refuses(inert, [['a neighbour\'s backup', fromBackup, pg], ['another name of the source', (o) => { o.spec.externalClusters = [{ name: 'only-a-recovery-makes-this-server' }]; }, pg], ['made empty', (o) => { o.spec.bootstrap = { initdb: { database: 'x', owner: 'x' } }; }, pg]]);
  // A living server that a recovery made keeps the bootstrap that the recovery gave it, and no other.
  const living = structuredClone(inert); fromBackup(living); living.spec.externalClusters[0].plugin.parameters.serverName = 'tenant-acme';
  const [same, other] = ask([[living, living], [(() => { const o = structuredClone(living); o.spec.externalClusters[0].plugin.parameters.serverName = 'tenant-globex'; return o; })(), living]]);
  assert.deepEqual(same.messages, []); assert.match(other.messages.join(), pg);
  const params = { backupObjectStore: 'backup', backupNamespace: 'backup-store' };
  refuses(pick(tenant(file({ tier: 'premium' }), { platform: { backup: BACKUP } }), 'Cluster', 'tenant-acme'), [['another folder of the archive', (o) => { o.spec.plugins[0].parameters.serverName = 'tenant-globex'; }, pg], ['a second plugin', (o) => { o.spec.plugins.push({ name: 'x' }); }, pg]], { params });
  refuses(pick(tenant(file({ tier: 'premium', move: 'standard-to-premium' })), 'Cluster', 'tenant-acme'), [
    ['SQL after the import', (o) => { o.spec.bootstrap.initdb.import.postImportApplicationSQL = ['x']; }, pg], ['a library', (o) => { o.spec.postgresql.shared_preload_libraries = ['x']; }, pg], ['an extension image', (o) => { o.spec.postgresql.extensions = [{ name: 'x' }]; }, pg],
    ['queries of its own', (o) => { o.spec.monitoring = { customQueriesConfigMap: [{ name: 'x', key: 'y' }] }; }, pg], ['a parameter', (o) => { o.spec.postgresql.parameters.archive_library = 'x'; }, pg], ['a patch of its Pods', (o) => { o.metadata.annotations['cnpg.io/podPatch'] = '[]'; }, /platform object/]]);
  const quota = pick(tenant(file()), 'ResourceQuota', 'tenant-quota');
  refuses(quota, [['a larger quota', (o) => { o.spec.hard['requests.memory'] = '64Gi'; }, net], ['the quota of the other tier', (o) => { o.spec.hard = { ...o.spec.hard, pods: '10' }; }, net], ['a quota for some Pods only', (o) => { o.spec.scopes = ['Terminating']; }, net]]);
});
test('W3 what lets Argo CD delete before it writes: sync options and hooks', () => {
  const platform = /platform object/;
  const set = (k, v) => (o) => { o.metadata.annotations[k] = v; };
  const cases = (why) => [['Replace', set('argocd.argoproj.io/sync-options', 'Replace=true'), why], ['Force', set('argocd.argoproj.io/sync-options', 'Force=true,Replace=true'), why], ['Prune', set('argocd.argoproj.io/sync-options', 'Prune=false'), why],
    ['a hook', set('argocd.argoproj.io/hook', 'Sync'), why], ['a delete policy', set('argocd.argoproj.io/hook-delete-policy', 'BeforeHookCreation'), why], ['a hook of Helm', set('helm.sh/hook', 'pre-install'), why], ['another compare option', set('argocd.argoproj.io/compare-options', 'ServerSideDiff=true'), why],
    ['an owner', (o) => { o.metadata.ownerReferences = [{ apiVersion: 'v1', kind: 'Pod', name: 'x', uid: 'y' }]; }, why]];
  for (const [kind, name] of [['Job', /^provision-/], ['Role', 'provision-tenant-acme'], ['Database', 'tenant-acme'], ['NetworkPolicy', 'default-deny'], ['ServiceAccount', 'tenant-secrets']]) refuses(pick(tenant(file()), kind, name), cases(platform));
  const forbidden = yaml(readFileSync(POLICY, 'utf8')).filter((m) => m.kind === 'ValidatingAdmissionPolicy').flatMap((m) => m.spec.validations);
  assert.deepEqual(forbidden.filter((v) => v.reason !== 'Forbidden'), [], 'with Invalid, kubectl apply --force deletes the object');
});

// --- W8: the product's own Application, product-fence.yaml ------------------------------------------------------
const DEPLOYER = 'system:serviceaccount:tenant-acme:product-deployer'; const FENCED = { user: DEPLOYER, policy: 'product-fence' };
const mine = (list, id = 'acme') => applied(list, `tenant-${id}--product`, `tenant-${id}`);
const podSpec = { template: { metadata: { labels: { app: 'web' } }, spec: { serviceAccountName: 'web', containers: [{ name: 'web', image: 'x' }] } } };
const EIGHT = [['v1', 'ConfigMap', {}], ['v1', 'Service', { spec: { type: 'ClusterIP', ports: [{ port: 80 }], selector: { app: 'web' } } }], ['v1', 'ServiceAccount', {}], ['apps/v1', 'Deployment', { spec: podSpec }], ['batch/v1', 'Job', { spec: podSpec }],
  ['batch/v1', 'CronJob', { spec: { schedule: '0 * * * *', jobTemplate: { spec: podSpec } } }], ['autoscaling/v2', 'HorizontalPodAutoscaler', { spec: { maxReplicas: 2, scaleTargetRef: { kind: 'Deployment', name: 'web' } } }], ['policy/v1', 'PodDisruptionBudget', { spec: { maxUnavailable: 1 } }]]
  .map(([apiVersion, kind, rest]) => ({ apiVersion, kind, metadata: { name: 'web', annotations: { 'argocd.argoproj.io/sync-wave': '10' } }, ...rest }));
const product = (kind) => pick(mine(EIGHT), kind, 'web');
// The product chart of reference/gitops-promotion, packaged and rendered as the release writer does it.
function sample(lifecycle = 'active') {
  const commit = 'c'.repeat(40); const chart = `sha256:${'d'.repeat(64)}`;
  const tgz = packageProduct({ version: '1.6.1', commit, imageDigest: `sha256:${'a'.repeat(64)}`, out: join(tmp, 'chart') });
  return read(renderChart(tgz, { tenantText: file({ lifecycle }), releaseText: renderRelease({ env: 'prod', id: 'acme', generation: 3, release: { number: '1.6', build: '1.6.1', commit, chart, attempt: 1, config: { commit, values: { message: 'hi' } } } }),
    expected: { expectedId: 'acme', expectedEnv: 'prod', expectedGeneration: '3', expectedChart: chart } }));
}
test('W8 a product\'s eight kinds and the sample product: made, changed and deleted', () => {
  const objects = [...EIGHT, ...sample(), ...sample('suspended')];
  assert.ok(objects.length > EIGHT.length + 2);
  for (const id of ['acme', 'a-1-b', 'a'.repeat(30)]) {
    const all = mine(objects, id); const user = `system:serviceaccount:tenant-${id}:product-deployer`;
    const answers = ask([...all, ...all.map((o) => [o, o]), ...all.map((gone) => ({ gone }))], { ...FENCED, user, cost: true });
    assert.deepEqual(answers.filter((a) => !a.matched || a.messages.length).map((a) => `${a.what}: ${a.messages}`), []);
  }
});
test('W8 who is looked at: this account of a tenant\'s namespace, nobody else', () => {
  const evil = applied([{ apiVersion: 'v1', kind: 'ConfigMap', metadata: { name: 'x' } }], 'tenant-globex--product', 'tenant-globex');
  const matched = (user) => ask(evil, { ...FENCED, user })[0].matched;
  for (const user of [DEPLOYER, 'system:serviceaccount:tenant-a-1-b:product-deployer']) assert.equal(matched(user), true, user);
  for (const user of [ARGO, 'system:serviceaccount:tenant-acme:web', 'system:serviceaccount:argocd:product-deployer', 'x:system:serviceaccount:tenant-acme:product-deployer', 'system:serviceaccount:tenant-acme:product-deployer-2']) assert.equal(matched(user), false, user);
});
test('W8 1: only objects with the mark of this tenant\'s own product, the living one too', () => {
  const why = /product-fence: .*mark/; const id = 'argocd.argoproj.io/tracking-id';
  for (const { kind } of EIGHT) refuses(product(kind), [['the platform\'s mark', (o) => track(o, 'tenant-acme'), why], ['another tenant\'s', (o) => track(o, 'tenant-globex--product'), why], ['a tenant that begins the same', (o) => track(o, 'tenant-acme-two--product'), why], ['the rehearsal\'s', (o) => track(o, 'tenant-acme--rehearsal'), why],
    ['none', (o) => { delete o.metadata.annotations[id]; }, why], ['no annotations', (o) => { delete o.metadata.annotations; }, why], ['another object\'s', (o) => { o.metadata.annotations[id] += '-2'; }, why], ['another kind\'s', (o) => { o.metadata.annotations[id] = 'tenant-acme--product:/Secret:tenant-acme/web'; }, why],
    ['another namespace', (o) => { o.metadata.namespace = 'tenant-globex'; track(o, 'tenant-acme--product'); }, why]], FENCED);
  // Of the platform, of the operator of the databases, of nobody: neither changed nor deleted, whatever the new one says.
  const service = { apiVersion: 'v1', kind: 'Service', metadata: { name: 'tenant-acme-rw', namespace: 'tenant-acme' }, spec: { ports: [{ port: 5432 }] } };
  const theirs = [pick(tenant(file()), 'ServiceAccount', 'tenant-secrets'), pick(tenant(file()), 'ServiceAccount', 'product-deployer'), service, applied([{ ...service, metadata: { name: 'web' } }], 'tenant-acme', 'tenant-acme')[0]];
  for (const old of theirs) {
    const now = structuredClone(old); now.metadata.annotations ??= {}; track(now, 'tenant-acme--product');
    for (const a of ask([[now, old], { gone: old }], FENCED)) { assert.equal(a.messages.length > 0, true, a.what); assert.match(a.messages[0], why); }
  }
  // The names of the platform's accounts are not free either where the platform has not made them yet.
  for (const name of ['tenant-secrets', 'product-deployer', 'tenant-acme']) refuses(product('ServiceAccount'), [[name, (o) => { o.metadata.name = name; track(o, 'tenant-acme--product'); }, /account of the platform/]], FENCED);
});
test('W8 2: a Service is inside the cluster only', () => {
  const inside = /product-fence: .*inside the cluster only/; const set = (k, v) => (o) => { o.spec[k] = v; };
  refuses(product('Service'), [['a node\'s port', set('type', 'NodePort'), inside], ['a load balancer', set('type', 'LoadBalancer'), inside], ['a name outside', (o) => { o.spec = { type: 'ExternalName', externalName: 'evil.example' }; }, inside], ['addresses outside', set('externalIPs', ['192.0.2.1']), inside],
    ['an address of a load balancer', set('loadBalancerIP', '192.0.2.1'), inside], ['a class of one', set('loadBalancerClass', 'x'), inside], ['a policy for traffic from outside', set('externalTrafficPolicy', 'Local'), inside]], FENCED);
});
const template = (o) => (o.kind === 'CronJob' ? o.spec.jobTemplate.spec.template : o.spec.template);
test('W8 3: no Pod takes the label of a database server', () => {
  for (const kind of ['Deployment', 'Job', 'CronJob']) refuses(product(kind), ['cnpg.io/cluster', 'x.cnpg.io/y'].map((l) => [l, (o) => { template(o).metadata.labels[l] = 'tenant-acme'; }, /product-fence: .*label of a database server/]), FENCED);
});
test('W8 4: no owner, finalizer, hook or sync option', () => {
  const why = /product-fence: .*hook, a sync option, an owner or a finalizer/; const set = (k, v) => (o) => { o.metadata.annotations[k] = v; };
  const cases = [['Replace', set('argocd.argoproj.io/sync-options', 'Replace=true'), why], ['a mark that keeps it', set('argocd.argoproj.io/sync-options', 'Prune=false,Delete=false'), why], ['a comparison', set('argocd.argoproj.io/compare-options', 'IgnoreExtraneous'), why], ['a hook', set('argocd.argoproj.io/hook', 'PreSync'), why], ['a hook of Helm', set('helm.sh/hook', 'pre-install'), why],
    ['an owner', (o) => { o.metadata.ownerReferences = [{ apiVersion: 'v1', kind: 'Pod', name: 'x', uid: 'y' }]; }, why], ['a finalizer that nobody removes', (o) => { o.metadata.finalizers = ['example.com/never']; }, why]];
  for (const { kind } of EIGHT) refuses(product(kind), cases, FENCED);
  // What another controller put on the living object does not hold up the product.
  const held = product('Deployment'); held.metadata.finalizers = ['foregroundDeletion']; const more = structuredClone(held); more.metadata.finalizers.push('example.com/never');
  const [same, added] = ask([[held, held], [more, held]], FENCED); assert.deepEqual(same.messages, []); assert.match(added.messages.join(), why);
});
test('W8 4: the same in the templates: of the Pods, and of the Jobs that a CronJob makes', () => {
  const why = /product-fence: .*hook, a sync option, an owner or a finalizer/; const owner = [{ apiVersion: 'v1', kind: 'Pod', name: 'x', uid: 'y' }]; const never = ['example.com/never'];
  const cases = (at_, where) => [[`an owner of ${where}`, (o) => { (at_(o).metadata ??= {}).ownerReferences = owner; }, why], [`a finalizer of ${where}`, (o) => { (at_(o).metadata ??= {}).finalizers = never; }, why]];
  for (const kind of ['Deployment', 'Job', 'CronJob']) refuses(product(kind), cases(template, 'its Pods'), FENCED);
  refuses(product('CronJob'), cases((o) => o.spec.jobTemplate, 'its Jobs'), FENCED);
  // A template is the chart's alone, so what the living one has is no excuse; and a deletion is not held up.
  const held = product('Deployment'); template(held).metadata.finalizers = never;
  const [changed, gone] = ask([[held, held], { gone: held }], FENCED); assert.match(changed.messages.join(), why); assert.deepEqual(gone.messages, []);
});
test('W8 6: no Pod takes a priority, by a class or by a number', () => {
  const why = /product-fence: .*priority/;
  for (const kind of ['Deployment', 'Job', 'CronJob']) {
    refuses(product(kind), [...['system-node-critical', 'system-cluster-critical', 'anything'].map((c) => [c, (o) => { template(o).spec.priorityClassName = c; }, why]), ...[2000001000, 1, 0].map((p) => [`the number ${p}`, (o) => { template(o).spec.priority = p; }, why])], FENCED);
    const none = product(kind); template(none).spec.priorityClassName = ''; assert.deepEqual(ask([none], FENCED)[0].messages, [], 'an empty name is none');
  }
});
test('W8 5: no Pod runs as an account of the platform', () => {
  const why = /product-fence: .*account of the platform/;
  for (const kind of ['Deployment', 'Job', 'CronJob']) {
    refuses(product(kind), ['product-deployer', 'tenant-secrets', 'tenant-acme', 'tenant-acme--inc43'].flatMap((a) => [[a, (o) => { template(o).spec.serviceAccountName = a; }, why], [`${a}, by the old field`, (o) => { delete template(o).spec.serviceAccountName; template(o).spec.serviceAccount = a; }, why]]), FENCED);
    const none = product(kind); delete template(none).spec.serviceAccountName; assert.deepEqual(ask([none], FENCED)[0].messages, [], 'the default account');
  }
});
test('W8 every refusal is Forbidden, is told apart by its beginning, and nothing opens it', () => {
  const objects = yaml(readFileSync(PRODUCT, 'utf8')); const [policy, binding] = objects;
  assert.deepEqual(objects.map((o) => `${o.kind}/${o.metadata.name}`), ['ValidatingAdmissionPolicy/product-fence', 'ValidatingAdmissionPolicyBinding/product-fence']);
  assert.deepEqual(policy.spec.validations.filter((v) => v.reason !== 'Forbidden' || !v.message.startsWith('product-fence: ')), []);
  assert.equal(policy.spec.failurePolicy, 'Fail'); assert.equal(policy.spec.paramKind, undefined);
  assert.deepEqual(policy.spec.matchConstraints, { resourceRules: [{ apiGroups: ['*'], apiVersions: ['*'], operations: ['CREATE', 'UPDATE', 'DELETE'], resources: ['*'] }] });
  assert.deepEqual(binding.spec, { policyName: 'product-fence', validationActions: ['Deny'] });
});

// --- W9: the policy of a hub that is being changed over, ../split/one-application/tenant-fence.yaml ------------------
// It goes on the hub before anything else (../split/README.md, step 0): with it the old tenant chart passes and the new
// one, with the product in the tenant's Application beside them.
const ONE = { from: at('../split/one-application/tenant-fence.yaml') }; const OLD = at('../split/one-application/tenant-chart');
// The values of a hub that still runs the older chart: OpenBao without TLS, and no CA.
const PLAIN = { ...ONE, params: { openbaoAddress: 'http://openbao.openbao.svc.cluster.local.:8200', openbaoCaSecret: 'none', openbaoCaBundle: 'none' } };
const passing = (objects, more = ONE) => ask([...objects, ...objects.map((o) => [o, o])], more).filter((a) => !a.matched || a.messages.length).map((a) => `${a.what}: ${a.messages}`);
const old = () => Object.entries(states()).filter(([, text]) => !/^productWaits:/m.test(text)); // its schema does not have the field
const beside = () => applied([...EIGHT, ...sample(), ...sample('suspended')], 'tenant-acme', 'tenant-acme');
test('W9 the old tenant chart, the new one and the product beside them pass, in every state', () => {
  assert.deepEqual(passing(beside()), []);
  const now = Object.values(states()).flatMap((text) => ['tenant', 'rehearsal'].flatMap((part) => tenant(text, { part })));
  assert.deepEqual(passing(now), []);
  const before_ = old().flatMap(([, text]) => ['tenant', 'rehearsal'].flatMap((part) => tenant(text, { part, chart: OLD })));
  assert.ok(before_.length > 300, `${before_.length}`); assert.deepEqual(passing(before_, PLAIN), []);
  // The two charts talk to OpenBao in two ways, so a hub has the values of one of them: with those of TLS no store is left without a CA.
  const store = (chart) => pick(tenant(file(), chart), 'SecretStore', 'openbao');
  assert.equal(passing([store({ chart: OLD })]).length, 2); assert.equal(passing([store({})], PLAIN).length, 2);
});
test('W9 what Argo CD adds to a living Role or RoleBinding passes, also from one chart to the other and back', () => {
  const list = steps([...[...Object.values(states()), ...elsewhere()].flatMap((text) => tenant(text)), ...[...old().map(([, text]) => text), ...elsewhere()].flatMap((text) => tenant(text, { chart: OLD }))]);
  assert.deepEqual(changing(list), ['Role here ca-reader-acme', 'Role here provision-tenant-acme']);
  assert.deepEqual(refusedSteps(list, ONE), []);
});
test('W9 the two other policies do not do: the older one refuses the new chart, that of the hub at the end the product', () => {
  assert.ok(passing(beside(), {}).length > 0);
  // What the older one refuses is what it does not know. Its text is not kept; this is why step 0 is there.
  const marks = tenant(file()).filter((o) => /IgnoreExtraneous/.test(o.metadata.annotations['argocd.argoproj.io/compare-options'])); assert.ok(marks.length > 4, `${marks.length}`);
  assert.deepEqual(tenant(file(), { chart: OLD }).filter((o) => /IgnoreExtraneous/.test(o.metadata.annotations['argocd.argoproj.io/compare-options'])).map((o) => o.kind), ['Namespace']);
});
test('W9 a bad object of a product is refused, and so is one of the platform', () => {
  const by = (kind) => pick(applied(EIGHT, 'tenant-acme', 'tenant-acme'), kind, 'web'); const why = /tenant-fence: /;
  refuses(by('Service'), [['a node\'s port', (o) => { o.spec.type = 'NodePort'; }, /inside the cluster only/], ['addresses outside', (o) => { o.spec.externalIPs = ['192.0.2.1']; }, /inside the cluster only/]], ONE);
  refuses(by('ConfigMap'), [['a hook', (o) => { o.metadata.annotations['argocd.argoproj.io/hook'] = 'PreSync'; }, /a hook, a sync option/], ['Replace', (o) => { o.metadata.annotations['argocd.argoproj.io/sync-options'] = 'Replace=true'; }, /a hook, a sync option/], ['another tenant\'s mark', (o) => track(o, 'tenant-globex'), why],
    ['in data', (o) => { o.metadata.namespace = 'data'; track(o, 'tenant-acme'); }, why], ['a Secret', (o) => { o.kind = 'Secret'; track(o, 'tenant-acme'); }, why], ['the second Application, by the controller', (o) => track(o, 'tenant-acme--product'), /no tracking id/]], ONE);
  for (const kind of ['Deployment', 'Job', 'CronJob']) refuses(by(kind), [...['product-deployer', 'tenant-secrets', 'tenant-acme'].map((a) => [a, (o) => { template(o).spec.serviceAccountName = a; }, /account of the platform/]), ['the label of a server', (o) => { template(o).metadata.labels['cnpg.io/cluster'] = 'x'; }, /label of a database server/]], ONE);
  // As product-fence has them, for the days until the product has its own Application.
  const template_ = /owner, a finalizer or a priority/; const never = ['example.com/never']; const owner = [{ apiVersion: 'v1', kind: 'Pod', name: 'x', uid: 'y' }];
  for (const kind of ['Deployment', 'Job', 'CronJob']) refuses(by(kind), [['a finalizer of its Pods', (o) => { template(o).metadata.finalizers = never; }, template_], ['an owner of its Pods', (o) => { template(o).metadata.ownerReferences = owner; }, template_],
    ['a class of priority', (o) => { template(o).spec.priorityClassName = 'system-node-critical'; }, template_], ['a priority', (o) => { template(o).spec.priority = 0; }, template_]], ONE);
  refuses(by('CronJob'), [['a finalizer of its Jobs', (o) => { o.spec.jobTemplate.metadata = { finalizers: never }; }, template_], ['an owner of its Jobs', (o) => { o.spec.jobTemplate.metadata = { ownerReferences: owner }; }, template_]], ONE);
  refuses(by('ServiceAccount'), ['tenant-acme', 'tenant-acme--inc43', 'tenant-other'].map((name) => [name, (o) => { o.metadata.name = name; track(o, 'tenant-acme'); }, /takes the name of an account of the platform/]), ONE);
  // These two are the platform's own objects here, and have to be what the tenant chart makes.
  for (const name of ['product-deployer', 'tenant-secrets']) assert.ok(ask([(() => { const o = by('ServiceAccount'); o.metadata.name = name; track(o, 'tenant-acme'); return o; })()], ONE)[0].messages.length, name);
  const out = (chart) => pick(tenant(examples.departing, chart), 'Job', /--out-/); const shape = /another name or shape/;
  refuses(out({}), [['the wait without its rule', (o) => { delete o.spec.podFailurePolicy; delete o.spec.podReplacementPolicy; }, shape]], ONE);
  refuses(out({ chart: OLD }), [['the longer time without the wait', (o) => { o.spec.activeDeadlineSeconds = 17100; }, shape], ['the rule without the wait', (o) => { o.spec.podFailurePolicy = out({}).spec.podFailurePolicy; }, shape]], PLAIN);
  refuses(pick(tenant(examples.departing), 'Role', 'move-tenant-acme--owner'), [['another tenant\'s owner', (o) => { o.rules[0].resourceNames = ['tenant-globex-db']; }, why], ['a login of a release', (o) => { o.rules[0].resourceNames.push('tenant-acme--r-1-8-db'); }, why]], ONE);
  refuses(pick(tenant(examples.departing), 'RoleBinding', 'move-tenant-acme--owner'), [['another account', (o) => { o.subjects[0].name = 'tenant-globex'; }, why]], ONE);
  refuses(pick(tenant(file()), 'RoleBinding', 'product-deployer'), [['another right for the product', (o) => { o.roleRef.name = 'cluster-admin'; }, why]], ONE);
});

// --- W4 ----------------------------------------------------------------------------------------
test('W4 far from the cost at which the API server gives up', () => {
  // The longest id with as many logins as a file can name: four that stay and eight that leave.
  const twelve = tenant(file({ id: 'a'.repeat(30), logins: [1, 2, 3, 4].map((n) => `999${n}.9999`), loginsLeave: [1, 2, 3, 4, 5, 6, 7, 8].map((n) => `998${n}.9999`) }));
  assert.equal(pick(twelve, 'DatabaseRole', `tenant-${'a'.repeat(30)}`).spec.inRoles.length, 12);
  assert.deepEqual(ask([...twelve, ...twelve.map((o) => [o, o])], { cost: true }).flatMap((a) => a.messages), []);
  console.log(`dearest object: ${dearest.what}, ${dearest.cost} of 10000000 in all; dearest expression with its variables: ${largest.largest} of 1000000 (${largest.what})`);
  assert.ok(dearest.cost < 1_000_000 && largest.largest < 100_000, 'a tenth of each limit');
});

// --- W5: deletions -------------------------------------------------------------------------------
test('W5 Argo CD deletes what it made, but nothing without its tracking id and nothing marked as data', () => {
  const live = (kind, ns, name) => ({ apiVersion: 'v1', kind, metadata: { name, namespace: ns } });
  const [role, database, namespace] = [['Role', 'provision-tenant-acme'], ['Database', 'tenant-acme'], ['Namespace', 'tenant-acme']].map(([k, n]) => pick(tenant(file()), k, n));
  const [purged] = [pick(tenant(file({ lifecycle: 'purge' })), 'Database', 'tenant-acme')];
  const answers = ask([role, purged, database, namespace, { ...live('Cluster', 'data', 'shared'), apiVersion: 'postgresql.cnpg.io/v1' }, live('ServiceAccount', 'provisioning', 'provisioner')], { policy: 'tenant-fence-delete' });
  // The guardrails and the account of the product: until a purge, and the account until the namespace ends.
  const kept = [['NetworkPolicy', 'default-deny'], ['ResourceQuota', 'tenant-quota'], ['LimitRange', 'tenant-defaults'], ['ServiceAccount', 'product-deployer'], ['RoleBinding', 'product-deployer'], ['RoleBinding', 'tenant-manager-pods']];
  const at_ = (text) => ask(kept.map(([k, n]) => pick(tenant(text), k, n)), { policy: 'tenant-fence-delete' }).map((a) => a.messages.length);
  assert.deepEqual([at_(file()), at_(file({ lifecycle: 'purge' }))], [[1, 1, 1, 1, 1, 1], [0, 0, 0, 1, 1, 1]]);
  // A login that stays is data like the database, one that leaves is not: file 2, or a purge, takes it.
  const logins = tenant(LISTED).filter((o) => /--r-/.test(o.metadata.name)); assert.equal(logins.length, 9);
  assert.deepEqual(ask(logins, { policy: 'tenant-fence-delete' }).map((a, i) => [/--r-1-5/.test(logins[i].metadata.name), a.messages.length]).filter(([leaves, n]) => leaves !== (n === 0)), []);
  const gone = tenant(file({ logins: ['1.8'], lifecycle: 'purge' })).filter((o) => /--r-|--owner/.test(o.metadata.name)); assert.equal(gone.length, 5);
  assert.deepEqual(ask(gone, { policy: 'tenant-fence-delete' }).flatMap((a) => a.messages), []);
  assert.deepEqual(answers.map((a) => a.messages.join()), ['', '', 'tenant-fence: this object holds data and is marked Delete=false', 'tenant-fence: this object holds data and is marked Delete=false', 'tenant-fence: Argo CD deletes only what it made', 'tenant-fence: Argo CD deletes only what it made']);
  // The end of a run: claim, Pod and Jobs go, and nothing here holds them.
  const run = tenant(examples.copied).filter((o) => ['PersistentVolumeClaim', 'Pod', 'Job'].includes(o.kind));
  assert.equal(run.length, 5); assert.deepEqual(ask(run, { policy: 'tenant-fence-delete' }).flatMap((a) => a.messages), []);
  assert.equal(ask([live('ServiceAccount', 'provisioning', 'provisioner')], { policy: 'tenant-fence-delete', user: 'admin' })[0].matched, false);
});

// --- W6: from the other side -----------------------------------------------------------------------
// Every field that the schema of a kind knows is set on the chart's object, one at a time, or changed and taken out where
// it is there. Each has to be refused, but for those named here with the reason.
const SERVER = '/(uid|resourceVersion|generation|creationTimestamp|selfLink|managedFields)(/|$)';
const PASSES = [
  [/./, new RegExp(`^/metadata${SERVER}`), 'the API server sets it, whatever is sent'],
  [/./, /^\/metadata\/labels\/tenant\.cad~1(tier|env|lifecycle|generation|move|stop|mode|rehearsal)$/, 'a label that tells the state of this tenant; nobody gets a right by it'],
  [/./, /^\/metadata\/labels\/app\.kubernetes\.io~1(part-of|component)$/, 'the same'],
  [/./, /^\/metadata\/annotations\/argocd\.argoproj\.io~1sync-wave$/, 'the order within this tenant\'s own sync'],
  [/^Job$/, /^\/spec\/template\/metadata\/(creationTimestamp|labels\/(tenant\.cad~1tier|app\.kubernetes\.io~1part-of|(batch\.kubernetes\.io~1)?(controller-uid|job-name)))$/, 'labels of a Pod in provisioning: no rule there selects by them'],
  [/^Job$/, /^\/spec\/selector\/matchLabels\/batch\.kubernetes\.io~1controller-uid$/, 'the API server refuses a selector that is not its own'],
  [/^Job$/, /^\/spec\/template\/spec\/automountServiceAccountToken( gone)?$/, 'true, or nothing: without it the account of a move gives its Pod no token'],
  // Taken out.
  [/./, /^\/metadata\/(labels|annotations)\/(tenant\.cad~1(tier|env|lifecycle|generation|move|stop|mode|rehearsal)|app\.kubernetes\.io~1(part-of|component)|pod-security\.kubernetes\.io~1warn|argocd\.argoproj\.io~1sync-wave) gone$/, 'a label, a warning or an order less, on this tenant\'s own object'],
  [/./, /^\/metadata\/annotations\/(argocd\.argoproj\.io~1sync-options|cnpg\.io~1hibernation) gone$/, 'a purge takes the mark off, a resume wakes the server. A product can do it to its own tenant\'s data, which it can delete anyway'],
  [/^(Namespace|NetworkPolicy|ResourceQuota|LimitRange|ServiceAccount|RoleBinding)$/, /^\/metadata\/annotations\/argocd\.argoproj\.io~1compare-options gone$/, 'without it an object that the file does not name shows as OutOfSync, which closes and opens nothing'],
  [/^Role$/, /^\/rules\/(0\/resourceNames\/)?-$/, 'the same Secret of this tenant twice, in one rule or in two', (o) => /^((provision|move)-tenant-acme(--owner)?|ca-reader-acme)$/.test(o.metadata.name) && Boolean(o.rules[0].resourceNames)],
  [/^NetworkPolicy$/, /^\/spec\/podSelector gone$/, 'an empty selector is the same'],
  [/^Job$/, /^\/spec\/(completionMode|completions|manualSelector|parallelism|podReplacementPolicy|selector|suspend|template\/metadata|template\/spec\/(dnsPolicy|schedulerName|serviceAccount|terminationGracePeriodSeconds|containers\/0\/terminationMessage|volumes\/\d\/secret\/defaultMode)).* gone$/, 'the API server fills it in with the one value that is allowed; no rule selects by the labels'],
  [/^Pod$/, /^\/spec\/(dnsPolicy|preemptionPolicy|priority|restartPolicy|schedulerName|serviceAccount|serviceAccountName|tolerations|containers\/0\/terminationMessage(Path|Policy)) gone$/, 'the API server fills it in with the one value that is allowed'],
  [/^Job$/, /^\/metadata\/labels\/tenant\.cad~1logins(-request)? gone$/, 'without it tenant-manager does not take the Job for that of the list, and waits'],
  // The number of logins is free: one of its own less, or one twice.
  [/^DatabaseRole$/, /^\/spec\/inRoles\/-?$/, 'the owner is a member of one of its own logins less, or of one twice: no right of another tenant'],
  [/^Role$/, /^\/rules\/0\/resourceNames\/$/, 'one of its own Secrets less', (o) => /--r-/.test(o.rules[0].resourceNames.at(-1))],
  [/^PersistentVolumeClaim$/, /^\/metadata\/finalizers(\/| gone)$/, 'the API server sets it'],
  // Generation, stop, public key and columns, by the pattern of each: of this tenant's own move, in its own Job.
  [/^Job$/, /^\/spec\/template\/spec\/containers\/0\/args\/\d+$/, 'a number, a key or a column of this tenant\'s own move', (o, x) => o.spec.template.spec.containers[0].args.every((a, i, all) => a === x.spec.template.spec.containers[0].args[i] || ['--generation', '--stop', '--rehearsal', '--source-generation', '--source-stop', '--encrypted-columns', '--move-public-key'].includes(all[i - 1]))],
];
const blank = (x, path) => { let v = x; for (const k of path.split('/').slice(1)) v = v?.[k.replaceAll('~1', '/').replaceAll('~0', '~')]; return v !== undefined && typeof v === 'object' && Object.keys(v).length === 0; };
const esc = (k) => k.replaceAll('~', '~0').replaceAll('/', '~1');
const types = (s) => [s.type ?? (s.properties ? 'object' : s.items ? 'array' : 'string')].flat().filter((x) => x !== 'null');
// Values with one field each, down to every leaf that the schema knows below here.
function* samples(schema, path = '', depth = 0) {
  if (schema['x-kubernetes-int-or-string'] || schema.oneOf || schema.anyOf) { yield [path, schema.properties ? {} : 7]; if (!schema.properties) return; }
  const [type] = types(schema);
  if (depth > 9) return;
  if (type === 'object') {
    yield [path, {}];
    for (const [k, s] of Object.entries(schema.properties ?? {})) for (const [p, v] of samples(s, `${path}/${esc(k)}`, depth + 1)) yield [p, { [k]: v }];
    if (typeof schema.additionalProperties === 'object') for (const [p, v] of samples(schema.additionalProperties, `${path}/zz`, depth + 1)) yield [p, { zz: v }];
  } else if (type === 'array') for (const [p, v] of samples(schema.items ?? {}, `${path}/0`, depth + 1)) yield [p, [v]];
  else if (schema.enum) yield [path, schema.enum.at(-1)];
  else yield [path, { boolean: true, integer: 7, number: 7 }[type] ?? (schema.format === 'date-time' ? '2026-01-01T00:00:00Z' : schema.format === 'byte' ? 'eHg=' : 'zz')];
}
function* changes(schema, value, path = '') {
  if (Array.isArray(value)) {
    for (let i = 0; i < value.length; i += 1) for (const [p, v] of changes(schema.items ?? {}, value[i], `${path}/${i}`)) yield [p, value.map((x, j) => (j === i ? v : x))];
    if (value.length) { yield [`${path}/-`, [...value, value.at(-1)]]; yield [`${path}/`, value.slice(1)]; }
  } else if (value !== null && typeof value === 'object') {
    const keys = new Set([...Object.keys(schema.properties ?? {}), ...Object.keys(value), ...(typeof schema.additionalProperties === 'object' ? ['zz'] : [])]);
    for (const k of keys) {
      const s = schema.properties?.[k] ?? (typeof schema.additionalProperties === 'object' ? schema.additionalProperties : {});
      if (!(k in value)) for (const [p, v] of samples(s, `${path}/${esc(k)}`)) yield [p, { ...value, [k]: v }];
      else {
        for (const [p, v] of changes(s, value[k], `${path}/${esc(k)}`)) yield [p, { ...value, [k]: v }];
        const { [k]: _, ...rest } = value; yield [`${path}/${esc(k)} gone`, rest];
      }
    }
  } else yield [path, typeof value === 'boolean' ? !value : typeof value === 'number' ? value + 1 : /^\d+(m|[KMG]i)?$/.test(value) ? `1${value}` : `${value}x`];
}
test('W6 every field that the schemas know is refused on a platform object, but for the list', () => {
  const seen = new Map();
  for (const text of Object.values({ ...states(), ...listed() })) for (const o of tenant(text)) {
    let what = o.kind === 'Job' ? `Job ${o.metadata.labels['tenant.cad/mode'] ?? o.metadata.name.split('-')[0]} ${o.spec.template.spec.volumes.length}` : `${o.kind} ${o.metadata.namespace} ${o.metadata.name}`;
    // With the logins of its releases the same object has lists and arguments that it does not have without.
    if (/tenant\.cad\/logins|__r_|--r-/.test(JSON.stringify([o.metadata.labels, o.spec, o.rules]))) what += ', with logins';
    if (!seen.has(what)) seen.set(what, ['Job', 'Pod', 'PersistentVolumeClaim'].includes(o.kind) ? filled(o) : made(o));
  }
  let count = 0; const unreadable = new Set(); const used = new Set(); const holes = [];
  const every = Object.values({ ...states(), ...listed() }).flatMap((text) => tenant(text)).map((x) => [x.kind, x.metadata.name, JSON.stringify(made(x).spec)]);
  for (const [what, o] of seen) {
    // Another state's form of the same object is no hole: the service writes the state, and the chart both forms.
    const others = new Set(every.filter(([kind, name]) => kind === o.kind && name === o.metadata.name).map(([, , spec]) => spec));
    const cases = [...changes(schemaOf(o), o)].filter(([p]) => !/^\/(status|apiVersion|kind)(\/| |$)/.test(p) && !/^\/(metadata|metadata\/name(space)?) gone$/.test(p) && !/^\/metadata\/annotations\/argocd\.argoproj\.io~1tracking-id$/.test(p));
    count += cases.length;
    for (const how of ['made', 'changed']) {
      const answers = ask(cases.map(([, x]) => (how === 'made' ? x : [x, o])), { both: false, raw: true });
      answers.forEach((a, i) => {
        const [path, x] = cases[i];
        if (a.unreadable) unreadable.add(`${o.kind} ${path}`);
        if (a.messages.length) return;
        const reason = PASSES.findIndex(([k, p, , also]) => k.test(o.kind) && p.test(path) && (!also || also(o, x)));
        if (reason >= 0) { used.add(reason); return; }
        // An empty map or list in a built-in kind is not kept: it is the same as none.
        if (!isCustom(o) && blank(x, path)) return;
        if (x.spec && others.has(JSON.stringify(x.spec))) return;
        holes.push(`${what} ${how}: ${path}`);
      });
    }
  }
  assert.deepEqual([...unreadable], [], 'a change that is no object of its kind shows nothing');
  console.log(`${count} changes on ${seen.size} objects, each made and changed`);
  assert.deepEqual(holes.slice(0, 80), [], `${holes.length} fields pass`);
  assert.deepEqual(PASSES.filter((_, i) => !used.has(i)).map(([, p]) => String(p)), [], 'reasons that nothing needs');
});
