// Checks F2, F3, F4 and F7 of `task release-files:check`: each refusal with a control that passes.
// Real Git, GnuPG and Helm on throwaway repositories; no network, no cluster.
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdirSync, readFileSync, symlinkSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { gunzipSync, gzipSync } from 'node:zlib';
import { COMMIT, STEPS, build, builds, cleanup, commit, git, keys, productSchema, root, step, tenantFile, withSchema, world, writesNothing } from './testkit.mjs';
import { parseRelease, parseWaves, renderRelease } from './format.mjs';
import { checkObjects, checkTemplates, usesOwner } from './chart.mjs';
import { approve, promote, snapshot } from './release-writer.mjs';

after(cleanup);
before(() => {
  for (const v of ['1.6.1', '1.6.2', '1.7.0', '1.6.0-snapshot.3']) build(v);
  build('1.6.4', { as: 'other-commit', commit: 'd'.repeat(40) });
  build('1.6.5', { as: 'claim', extra: { 'claim.yaml': 'apiVersion: v1\nkind: PersistentVolumeClaim\nmetadata:\n  name: data\n' } });
  build('1.6.6', { as: 'elsewhere', extra: { 'cm.yaml': 'apiVersion: v1\nkind: ConfigMap\nmetadata:\n  name: x\n  namespace: data\n' } });
  build('1.6.7', { as: 'hook', asHook: true });
  // Nothing when it is checked for the tenant as it is; the provisioner's Job, or a workload, later.
  const job = 'apiVersion: batch/v1\nkind: Job\nmetadata:\n  name: x\n  namespace: provisioning\nspec: {activeDeadlineSeconds: 60}\n';
  build('1.6.9', { as: 'later', extra: { 'later.yaml': `{{- if eq (.Values.move | default "") "departing" }}\n${job}{{- end }}\n` } });
  build('1.6.10', { as: 'at-purge', extra: { 'later.yaml': `{{- if eq .Values.lifecycle "purge" }}\n${job}{{- end }}\n` } });
  build('1.6.11', { as: 'clock', extra: { 'later.yaml': `{{- if gt (now | unixEpoch | int64) 1900000000 }}\n${job}{{- end }}\n` } });
  build('1.6.12', { as: 'asks', extra: { 'later.yaml': `{{- if (lookup "v1" "Namespace" "" "x") }}\n${job}{{- end }}\n` } });
  build('1.6.13', { as: 'random', extra: { '_x.tpl': '{{ define "x" }}{{ randInt 0 9 }}{{ end }}' } });
  build('1.6.14', { as: 'words', extra: { 'cm.yaml': 'apiVersion: v1\nkind: ConfigMap\nmetadata:\n  name: words\ndata:\n  now: "{{ .Values.id }} lookup now"\n  a: {{ "now" | quote }}{{/* lookup */}}\n' } });
  // Only while the product waits, each in one of the files that tenant-manager can write then.
  const here = job.replace('  namespace: provisioning\n', ''); const waiting = (as, v, when, then = here) => build(v, { as, extra: { 'later.yaml': `{{- if and .Values.productWaits ${when} }}\n${then}{{- end }}\n` } });
  waiting('while-it-waits', '1.6.15', 'true');
  waiting('says-the-word', '1.6.17', 'true', '{{ fail "productWaits is not for this chart" }}\n');
  waiting('in-a-tier-change', '1.6.18', '(eq (.Values.move | default "") "standard-to-premium-retire")', job);
  waiting('at-an-acceptance', '1.6.19', '.Values.accepting .Values.stop');
  waiting('after-a-call-off', '1.6.20', '.Values.stop (not .Values.arrivalChart)');
  waiting('premium-is-opened', '1.6.21', '(eq .Values.tier "premium") (not .Values.move)');
  const schema = productSchema();
  delete schema.properties.productWaits;
  const before_ = (as, v, more, extra = {}) => build(v, { as, extra: { '../values.schema.json': JSON.stringify({ ...schema, ...more }), ...extra } });
  before_('before-the-field', '1.6.16', {});
  build('1.6.1', { as: 'own', ownLogin: true });
  build('1.6.26', { as: 'with-logins', extra: { 'later.yaml': `{{- if and .Values.logins (eq .Values.lifecycle "suspended") }}\napiVersion: batch/v1\nkind: CronJob\nmetadata: {name: n}\nspec: {jobTemplate: {spec: {activeDeadlineSeconds: 60}}}\n{{- end }}\n` } });
  build('1.6.27', { as: 'while-one-leaves', extra: { 'later.yaml': `{{- if .Values.loginsLeave }}\n${job}{{- end }}\n` } });
  build('1.6.28', { as: 'by-its-request', extra: { 'later.yaml': `{{- if .Values.loginsRequest }}\n${job}{{- end }}\n` } });
  build('1.6.29', { as: 'without-a-request', extra: { 'later.yaml': `{{- if and .Values.logins (not .Values.loginsRequest) }}\n${job}{{- end }}\n` } });
  const half = productSchema(); delete half.properties.loginsRequest; build('1.6.30', { as: 'lists-alone', extra: withSchema(half) });
  // The property is not in these schemas either, and the field passes them all the same.
  const runs = { 'later.yaml': `{{- if .Values.productWaits }}\n${here}{{- end }}\n` };
  before_('open-schema', '1.6.22', { additionalProperties: true }, runs);
  before_('by-a-pattern', '1.6.23', { patternProperties: { '^product': {} } }, runs);
  before_('by-a-reference', '1.6.24', { $ref: '#/definitions/any', definitions: { any: { type: 'object' } } }, runs);
  build('1.6.8', { as: 'keeps-running', extra: { 'more.yaml': 'apiVersion: batch/v1\nkind: CronJob\nmetadata:\n  name: nightly\nspec: {jobTemplate: {spec: {activeDeadlineSeconds: 60}}}\n' } });
});

const releaseFile = (b) => renderRelease({ env: 'prod', id: 'acme', generation: 1, release: { number: '1.6', build: b.version, commit: b.commit, chart: b.chart, attempt: 1, config: { commit: COMMIT, values: {} } } });

// --- F2 ----------------------------------------------------------------------------------------
test('F2 control: a chart that matches its record is promoted; the file names its digest', async () => {
  const w = world(); w.record('1.6.1');
  await step(w, 'test', '1.6.1', 'all');
  const f = parseRelease('test/releases/local/qa.yaml', w.read('test', 'test/releases/local/qa.yaml'));
  assert.equal(f.release.chart, builds['1.6.1'].chart);
  assert.equal(f.release.commit, COMMIT);
  assert.deepEqual(f.release.config, { commit: w.config, values: { message: 'hello from test' } });
});
test('F2 refuses a chart of another version, commit or image digest', async () => {
  const w = world();
  w.record('1.6.1', { chart: builds['1.6.2'].chart, passed: { dev: { chart: builds['1.6.2'].chart } } });
  await writesNothing(w, 'test', () => step(w, 'test', '1.6.1', 'all'), /version/);
  w.record('other-commit', { commit: COMMIT });
  await writesNothing(w, 'test', () => step(w, 'test', '1.6.4', 'all'), /commit/);
  w.record('1.6.1', { images: { app: `sha256:${'e'.repeat(64)}` } });
  await writesNothing(w, 'test', () => step(w, 'test', '1.6.1', 'all'), /image/);
});
// The same objects, written so that a check on the text would not see them. Argo CD reads them all.
test('F2 the checks read the objects, not their text', () => {
  const ok = 'apiVersion: v1\nkind: ConfigMap\nmetadata:\n  name: x\n';
  const check = (t, more = {}) => checkObjects(t, { suspended: false, allowHooks: false, ...more });
  check(ok); check(`# only a comment\n---\n${ok}---\n`);
  const cm = 'apiVersion: v1\nkind: ConfigMap\n';
  for (const [text, why] of [
    [`${cm}metadata:\n    name: x\n    namespace: data\n`, /namespace/],
    [`${cm}metadata:\n  name: x\n  "namespace": data\n`, /namespace/],
    [`${cm}metadata:\n  name: x\n  "names\\u0070ace": data\n`, /namespace/],
    [`${cm}metadata:\n  name: x\n  ? namespace\n  : data\n`, /namespace/],
    [`${cm}metadata:\n  name: x\n  annotations: {"argocd.argoproj\\u002eio/hook": PreSync}\n`, /hook/],
    [`${cm}metadata:\n  name: x\n  annotations:\n    helm.sh/hook: pre-install\n`, /hook/],
    [`${cm}metadata:\n  name: x\n  annotations:\n    argocd.argoproj.io/sync-options: Replace=true,Force=true\n`, /sync-options/],
    ['apiVersion: v1\nkind: Service\nmetadata:\n  name: x\nspec:\n  type: LoadBalancer\n', /outside the cluster/],
    ['apiVersion: v1\nkind: Service\nmetadata:\n  name: x\nspec:\n  externalIPs: ["192.0.2.1"]\n', /outside the cluster/],
    [`{"apiVersion": "rbac.authorization.k8s.io/v1", "kind": "RoleBinding", "metadata": {"name": "x"}}\n`, /RoleBinding/],
    [`${cm}kind: Secret\nmetadata:\n  name: x\n`, /twice|duplicate|read/],
    [`${cm}metadata: &m\n  name: x\ndata: *m\n`, /anchor|alias/],
    [`- ${ok.replaceAll('\n', '\n  ').trimEnd()}\n`, /read|object/],
    [`${cm}metadata:\n  name: x\n  <<: {namespace: data}\n`, /merge|tag/],
    [`${cm}metadata:\n  name: x\n  !!binary bmFtZXNwYWNl: data\n`, /tag/],
    [`${cm}metadata:\n  name: x\n  !!merge <<: {namespace: data}\n`, /merge|tag/],
    [`${cm}metadata:\n  name: x\n  !other namespace: data\n`, /tag/],
    [`${cm}metadata:\n  &k name: x\n`, /anchor/],
    [`${cm}metadata:\n  name: x\n  1: a\n`, /key/],
    ['kind: [\n', /read/],
  ]) assert.throws(() => check(text), why, text);
  const deploy = (r) => `apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: x\nspec:\n${r}`;
  check(deploy('  replicas: 0\n'), { suspended: true }); check(deploy('    replicas: 0\n'), { suspended: true });
  for (const r of ['  replicas: 1\n', '  template: {}\n', '  template:\n    x: |\n  replicas: 0\n  replicas: 2\n', '  minReadySeconds: 1\n  note: |\n    a\n    replicas: 0\n']) assert.throws(() => check(deploy(r), { suspended: true }), /suspended|twice|duplicate|read/, r);
});
// What the policy at the cluster refuses too (reference/gitops/fence/product-fence.yaml), said before it is published.
test('F2 refuses an account of the platform, an owner, a finalizer and a priority', () => {
  const check = (o) => checkObjects(JSON.stringify(o), { suspended: false, allowHooks: false });
  const pods = (spec, metadata = {}) => { const activeDeadlineSeconds = 60;
    const template = { metadata, spec: { containers: [], ...spec } };
    return [{ kind: 'Deployment', metadata: { name: 'x' }, spec: { template } }, { kind: 'Job', metadata: { name: 'x' }, spec: { activeDeadlineSeconds, template } }, { kind: 'CronJob', metadata: { name: 'x' }, spec: { jobTemplate: { spec: { activeDeadlineSeconds, template } } } }];
  };
  for (const name of ['app', 'my-tenant-reader', 'tenant', undefined]) for (const o of pods(name ? { serviceAccountName: name } : {})) check(o); // control
  for (const name of ['product-deployer', 'tenant-secrets', 'tenant-acme']) {
    for (const field of ['serviceAccountName', 'serviceAccount']) for (const o of pods({ [field]: name })) assert.throws(() => check(o), new RegExp(`account ${name}`), `${o.kind} ${field}`);
    assert.throws(() => check({ kind: 'ServiceAccount', metadata: { name } }), new RegExp(`account ${name}`));
  }
  check({ kind: 'ServiceAccount', metadata: { name: 'app' } });
  for (const o of pods({ priorityClassName: '' })) check(o);
  for (const spec of [{ priorityClassName: 'system-node-critical' }, { priorityClassName: 'any' }, { priority: 2000001000 }, { priority: 0 }]) for (const o of pods(spec)) assert.throws(() => check(o), /priority/, `${o.kind} ${JSON.stringify(spec)}`);
  for (const [field, value] of [['ownerReferences', [{ kind: 'Node', name: 'n' }]], ['finalizers', ['example.invalid/hold']]]) {
    assert.throws(() => check({ kind: 'ConfigMap', metadata: { name: 'x', [field]: value } }), new RegExp(field));
    for (const o of pods({}, { [field]: value })) assert.throws(() => check(o), new RegExp(field), `the Pods of a ${o.kind}`);
    assert.throws(() => check({ kind: 'CronJob', metadata: { name: 'x' }, spec: { jobTemplate: { metadata: { [field]: value }, spec: {} } } }), new RegExp(field), 'the Jobs of a CronJob');
  }
});
test('F2 refuses the owner\'s credential in a workload beside a login of the release, and a Job without a time limit', () => {
  const check = (...os) => checkObjects(os.map((o) => JSON.stringify(o)).join('\n---\n'), { suspended: false, allowHooks: false });
  const container = (...names) => ({ name: 'c', env: names.map((name) => ({ name: 'X', valueFrom: { secretKeyRef: { name, key: 'password' } } })) });
  const deploy = (spec) => ({ kind: 'Deployment', metadata: { name: 'app' }, spec: { template: { spec } } });
  const job = (spec, more = { activeDeadlineSeconds: 600 }) => ({ kind: 'Job', metadata: { name: 'm' }, spec: { ...more, template: { spec } } });
  const cron = (more) => ({ kind: 'CronJob', metadata: { name: 'b' }, spec: { jobTemplate: { spec: { ...more, template: { spec: { containers: [] } } } } } });
  check(deploy({ containers: [container('db-1-8')] }), job({ containers: [container('db-credentials', 'db-1-8')] })); // control: the owner migrates
  check(deploy({ containers: [container('db-credentials')] }), job({ containers: [container('db-credentials')] })); // control: a release from before
  const mounts = [{ containers: [container('db-credentials')] }, { containers: [], initContainers: [container('db-credentials')] }, { containers: [{ envFrom: [{ secretRef: { name: 'db-credentials' } }] }] },
    { containers: [], volumes: [{ name: 'x', secret: { secretName: 'db-credentials' } }] }, { containers: [], volumes: [{ name: 'x', projected: { sources: [{ secret: { name: 'db-credentials' } }] } }] }];
  for (const spec of mounts) for (const beside of [job({ containers: [container('db-1-8')] }), deploy({ containers: [container('db-1-8')] })]) assert.throws(() => check(deploy(spec), beside), /owner.*db-credentials/, JSON.stringify(spec));
  for (const more of [{}, { activeDeadlineSeconds: 1801 }, { activeDeadlineSeconds: '600' }, { activeDeadlineSeconds: 0 }]) for (const o of [job({ containers: [] }, more), cron(more)]) assert.throws(() => check(o), /activeDeadlineSeconds/, JSON.stringify(o));
  check(job({ containers: [] }, { activeDeadlineSeconds: 1800 })); check(cron({ activeDeadlineSeconds: 290 }));
});
test('F2 whether a chart works as the owner is read from its workload, in whatever state the tenant is', () => {
  const [plain, own] = [builds['1.6.1'], builds.own]; const at = (b) => ({ releaseText: releaseFile(b), expected: { expectedId: 'acme', expectedEnv: 'prod', expectedGeneration: '1', expectedChart: b.chart } });
  for (const more of [{}, { lifecycle: 'suspended' }, { move: 'prepared' }, { move: 'departing', stop: 1 }, { productWaits: true }, { logins: ['1.6'] }]) {
    const tenantText = tenantFile({ id: 'acme', env: 'prod', ...more });
    assert.equal(usesOwner(plain.tgz, { tenantText, ...at(plain) }), true, JSON.stringify(more)); assert.equal(usesOwner(own.tgz, { tenantText, ...at(own) }), false, JSON.stringify(more));
  }
});
test('F2 refuses a chart that misbehaves only where the tenant has logins', async () => {
  const w = world();
  for (const [as, v] of [['with-logins', '1.6.26'], ['while-one-leaves', '1.6.27'], ['by-its-request', '1.6.28'], ['without-a-request', '1.6.29']]) { w.record(as); await writesNothing(w, 'test', () => step(w, 'test', v, 'all'), /logins.*(CronJob|namespace)/); }
});
test('F2 a chart that knows the lists and not `loginsRequest` still goes to a tenant without it, and to none that has it', async () => {
  const w = world(); w.record('lists-alone'); await step(w, 'test', '1.6.30', 'all'); const list = { id: 'qa', env: 'test', logins: ['1.7', 'owner'] };
  for (const [more, ok] of [[{ loginsRequest: null }, true], [{}, false]]) {
    const v = world(); v.record('lists-alone'); commit(v.tenants, keys['tenant-manager'], 'a list', { 'tenants/qa.yaml': tenantFile({ ...list, ...more }) });
    if (ok) await step(v, 'test', '1.6.30', 'all'); else await writesNothing(v, 'test', () => step(v, 'test', '1.6.30', 'all'), /loginsRequest/);
  }
});
test('F2 refuses a chart with a forbidden kind, another namespace, a hook, or something that a suspension leaves on', async () => {
  const w = world();
  for (const [as, v, why] of [['claim', '1.6.5', /PersistentVolumeClaim/], ['elsewhere', '1.6.6', /namespace/], ['hook', '1.6.7', /hook/], ['keeps-running', '1.6.8', /suspen/]]) {
    w.record(as);
    await writesNothing(w, 'test', () => step(w, 'test', v, 'all'), why);
  }
});

test('F2 refuses a chart that renders something else later: in another state of the tenant, or by the clock, chance or the cluster', async () => {
  const w = world();
  for (const [as, v, why] of [['later', '1.6.9', /departing.*namespace/], ['at-purge', '1.6.10', /purge.*namespace/], ['clock', '1.6.11', /uses now/], ['asks', '1.6.12', /uses lookup/], ['random', '1.6.13', /uses randInt/]]) {
    w.record(as);
    await writesNothing(w, 'test', () => step(w, 'test', v, 'all'), why);
  }
  w.record('words');
  await step(w, 'test', '1.6.14', 'all'); // control: the same words as text
});

test('F2 refuses a chart that misbehaves only while the product waits, in each file that can say so', async () => {
  const w = world();
  for (const [as, v, why] of [['while-it-waits', '1.6.15', /productWaits.*Job on/], ['says-the-word', '1.6.17', /productWaits.*not for this chart/], ['in-a-tier-change', '1.6.18', /premium, move standard-to-premium-retire.*namespace/],
    ['at-an-acceptance', '1.6.19', /accepting.*Job on/], ['after-a-call-off', '1.6.20', /stop.*Job on/], ['premium-is-opened', '1.6.21', /tier premium.*Job on/]]) {
    w.record(as);
    await writesNothing(w, 'test', () => step(w, 'test', v, 'all'), why);
  }
});
test('F2 a chart from before productWaits passes if its schema is closed, and only then', async () => {
  const w = world();
  for (const [as, v] of [['open-schema', '1.6.22'], ['by-a-pattern', '1.6.23'], ['by-a-reference', '1.6.24']]) {
    w.record(as);
    await writesNothing(w, 'test', () => step(w, 'test', v, 'all'), /productWaits.*Job on/);
  }
  w.record('before-the-field');
  await step(w, 'test', '1.6.16', 'all');
});

// Argo CD unpacks the archive and renders the folder. There Helm follows a .helmignore, which it does not in an archive,
// and the last of two members with one name is the one that is left.
test('F2 refuses an archive that is read in two ways: a schema hidden by .helmignore, a second schema, a member outside, a link, a name that is not plain', () => {
  const changed = (name, change) => {
    const dir = join(root, name); mkdirSync(dir); const tar = (...a) => execFileSync('tar', [...a.slice(0, 1), join(dir, 'a.tar'), '-C', dir, ...a.slice(1)]);
    writeFileSync(join(dir, 'a.tar'), gunzipSync(readFileSync(builds['before-the-field'].tgz))); tar('-xf'); change(dir, (member) => tar('-rf', member));
    return gzipSync(readFileSync(join(dir, 'a.tar')));
  };
  checkTemplates(changed('as-it-was', () => {})); // control
  for (const [name, member, content, why] of [['hidden', 'product/.helmignore', 'values.schema.json\n', /\.helmignore/], ['second', 'product/values.schema.json', '{}', /values\.schema\.json.*twice/], ['outside', 'other.yaml', 'a: 1\n', /other\.yaml.*outside/],
    ['overrides', 'product/.argocd-source.yaml', 'helm: {skipSchemaValidation: true}\n', /\.argocd-source\.yaml.*overrides/], ['for-one', 'product/.argocd-source-tenant-acme--product.yaml', 'helm: {}\n', /\.argocd-source-tenant.*overrides/]])
    assert.throws(() => checkTemplates(changed(name, (dir, add) => { writeFileSync(join(dir, member), content); add(member); })), why, name);
  assert.throws(() => checkTemplates(changed('a-link', (dir, add) => { symlinkSync('../values.yaml', join(dir, 'product/templates/link.yaml')); add('product/templates/link.yaml'); })), /neither a file nor a folder/);
  assert.throws(() => checkTemplates(changed('a-name', (dir, add) => { writeFileSync(join(dir, 'product/templates\\x.yaml'), 'a: 1\n'); add('product/templates\\x.yaml'); })), /name.*not plain/);
});

test('F2 refuses a packed subchart, whose templates nobody here reads', () => {
  const sub = join(root, 'sub'); mkdirSync(join(sub, 'templates'), { recursive: true });
  writeFileSync(join(sub, 'Chart.yaml'), 'apiVersion: v2\nname: sub\nversion: 0.1.0\n');
  writeFileSync(join(sub, 'templates', 'x.yaml'), '{{- if (lookup "v1" "Namespace" "" "x") }}\napiVersion: v1\nkind: ConfigMap\nmetadata: {name: x}\n{{- end }}\n');
  execFileSync('helm', ['package', sub, '-d', root], { stdio: 'ignore' }); const packed = readFileSync(join(root, 'sub-0.1.0.tgz'));
  for (const member of ['product/charts/sub-0.1.0.tgz', 'product/files/sub.tgz', 'product/files/sub.tar', 'product/files/sub.gz']) {
    const dir = join(root, member.replaceAll('/', '_')); const file = join(dir, member); mkdirSync(join(file, '..'), { recursive: true }); writeFileSync(file, packed);
    const tar = join(dir, 'a.tar'); writeFileSync(tar, gunzipSync(readFileSync(builds['1.6.1'].tgz))); execFileSync('tar', ['-rf', tar, '-C', dir, member]);
    assert.throws(() => checkTemplates(gzipSync(readFileSync(tar))), /subchart or another archive/, member);
  }
});

// --- F3 ----------------------------------------------------------------------------------------
test('F3 a promotion between two repositories keeps build, commit and digest, touches the wave only, and is signed', async () => {
  const w = world(); w.record('1.6.1');
  for (const e of ['test', 'preprod']) await step(w, e, '1.6.1', 'all');
  const from = w.head('prod');
  await step(w, 'prod', '1.6.1', 'internal');
  assert.deepEqual(w.changed('prod', from), ['prod/releases/local/hq.yaml', 'prod/waves.yaml']);
  assert.equal(w.signer('prod'), keys['writer-prod']);
  assert.equal(w.signer('test'), keys.writer);
  const a = parseRelease('test/releases/local/qa.yaml', w.read('test', 'test/releases/local/qa.yaml')).release;
  const b = parseRelease('prod/releases/local/hq.yaml', w.read('prod', 'prod/releases/local/hq.yaml')).release;
  assert.deepEqual([a.build, a.commit, a.chart], [b.build, b.commit, b.chart]);
  const s = parseWaves('prod', w.read('prod', 'prod/waves.yaml')).steps;
  assert.equal(s.length, 1);
  assert.equal(s[0].approval.approvedBy, 'piero');
  assert.match(s[0].approval.url, /^https:/);
});
test('F3 a push that lost the race is made again on the new head', async () => {
  const w = world(); w.record('1.6.1');
  let raced = false;
  const other = `${w.dir}/other`; git(w.dir, 'clone', '-q', `${w.dir}/releases.git`, other);
  await step(w, 'test', '1.6.1', 'all', { beforePush: () => {
    if (raced) return; raced = true;
    commit(other, keys.writer, 'the writer, from another run');
  } });
  assert.ok(raced);
  assert.match(w.read('test', 'test/releases/local/qa.yaml'), /1\.6\.1/);
});

// --- F4 ----------------------------------------------------------------------------------------
test('F4 refuses a head that is unsigned or signed by another key', async () => {
  for (const signer of [null, keys.stranger, keys.writer]) {
    const w = world(); w.record('1.6.1');
    commit(w.prod, signer, 'somebody else');
    await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.1', 'internal'), /not signed by the writer/);
  }
});
test('F4 refuses a trusted head with an untrusted commit under it', async () => {
  const w = world(); w.record('1.6.1');
  commit(w.prod, null, 'somebody else');
  commit(w.prod, keys['writer-prod'], 'on top');
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.1', 'internal'), /not signed by the writer/);
});
test('F4 refuses a digest without evidence from the previous environment', async () => {
  const w = world();
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.1', 'internal'), /no record/);
  w.record('1.6.1', { passed: {} });
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.1', 'internal'), /preprod/);
  w.record('1.6.1', { passed: { preprod: { chart: builds['1.6.2'].chart } } });
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.1', 'internal'), /preprod/);
});
test('F4 refuses a run without an approval record, and an approver who is not independent', async () => {
  const w = world(); w.record('1.6.1');
  const go = (more) => () => step(w, 'prod', '1.6.1', 'internal', { approval: more && w.approval('prod', '1.6.1', 'internal', more) });
  await writesNothing(w, 'prod', go(undefined), /approval record/);
  await writesNothing(w, 'prod', go({ approvedBy: '' }), /approv/);
  await writesNothing(w, 'prod', go({ approvedBy: 'sara' }), /started/);
  await writesNothing(w, 'prod', go({ approvedBy: 'Sara' }), /started/);
  await writesNothing(w, 'prod', go({ approvedBy: 'rita' }), /cut/);
  await writesNothing(w, 'prod', go({ approvedBy: 'ada' }), /wrote/);
  await writesNothing(w, 'prod', go({ startedBy: 'gino' }), /another run/);
  await writesNothing(w, 'prod', go({ step: 'early' }), /another run/);
  await writesNothing(w, 'prod', go({ build: '1.6.2' }), /another run/);
  await go({})(); // control
});
test('F4 --emergency passes without approval, is pending, and blocks the next step once overdue', async () => {
  const w = world(); w.record('1.6.1'); w.record('1.6.2');
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.1', 'internal', { approval: undefined, emergency: true }), /reason/);
  await step(w, 'prod', '1.6.1', 'internal', { approval: undefined, emergency: true, reason: 'critical fix' }); // Wednesday
  const [s] = parseWaves('prod', w.read('prod', 'prod/waves.yaml')).steps;
  assert.equal(s.approval.state, 'pending');
  assert.equal(s.approval.deadline, '2026-12-24T23:59:59.999Z');
  await step(w, 'prod', '1.6.1', 'early', { now: new Date('2026-12-24T12:00:00Z') }); // control: not overdue yet
  const late = { now: new Date('2026-12-28T08:00:00Z') };
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.1', 'standard-1', late), /overdue/);
  await step(w, 'prod', '1.6.1', 'standard-1', { ...late, approval: undefined, emergency: true, reason: 'another one' });
  const after = (more) => approve(w.opts('prod', { ...late, build: '1.6.1', decision: 'approved', approval: { action: 'approve', env: 'prod', build: '1.6.1', startedBy: 'sara', approvedBy: 'piero', url: 'https://x.invalid', ...more } }));
  await writesNothing(w, 'prod', () => after({ approvedBy: 'sara' }), /started/);
  await after({});
  await step(w, 'prod', '1.6.1', 'standard-2', late);
});
test('F4 an approver who did not start the approval but asked for the emergency is refused', async () => {
  const w = world(); w.record('1.6.1');
  await step(w, 'prod', '1.6.1', 'internal', { approval: undefined, emergency: true, reason: 'critical fix' }); // by sara
  await writesNothing(w, 'prod', () => approve(w.opts('prod', { actor: 'gino', build: '1.6.1', decision: 'approved', approval: { action: 'approve', env: 'prod', build: '1.6.1', startedBy: 'gino', approvedBy: 'sara', url: 'https://x.invalid' } })), /asked/);
});
test('F4 an emergency on a Friday is due on Monday; a refused build goes no further', async () => {
  const w = world(); w.record('1.6.1');
  await step(w, 'prod', '1.6.1', 'internal', { approval: undefined, emergency: true, reason: 'critical fix', now: new Date('2026-12-18T10:00:00Z') });
  assert.equal(parseWaves('prod', w.read('prod', 'prod/waves.yaml')).steps[0].approval.deadline, '2026-12-21T23:59:59.999Z');
  await approve(w.opts('prod', { build: '1.6.1', decision: 'refused', approval: { action: 'approve', env: 'prod', build: '1.6.1', startedBy: 'sara', approvedBy: 'piero', url: 'https://x.invalid' } }));
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.1', 'early'), /refused/);
});

// --- F7 ----------------------------------------------------------------------------------------
test('F7 refuses a step out of order and a second build of a release in rollout', async () => {
  const w = world(); for (const v of ['1.6.1', '1.6.2', '1.7.0']) w.record(v);
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.1', 'early'), /order/);
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.1', 'everyone'), /no step/);
  await step(w, 'prod', '1.6.1', 'internal');
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.1', 'internal'), /order/);
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.1', 'standard-1'), /order/);
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.2', 'internal'), /in rollout/);
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.7.0', 'internal'), /in rollout/);
  for (const s of STEPS.slice(1)) await step(w, 'prod', '1.6.1', s);
  await step(w, 'prod', '1.6.2', 'internal'); // control: the rollout is over
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.1', 'early'), /in rollout/);
});
test('F7 the four steps reach the tenants of their wave, and the configuration stays that of the first step', async () => {
  const w = world(); w.record('1.6.1');
  for (const [s, id] of [['internal', 'hq'], ['early', 'acme'], ['standard-1', 'beta'], ['standard-2', 'gamma']]) {
    const from = w.head('prod');
    await step(w, 'prod', '1.6.1', s);
    assert.deepEqual(w.changed('prod', from), [`prod/releases/local/${id}.yaml`, 'prod/waves.yaml']);
    assert.match(w.read('prod', `prod/releases/local/${id}.yaml`), /hello from prod/);
    if (s === 'internal') commit(w.environments, null, 'a later change', { 'prod/values.yaml': 'message: "changed"\n' });
  }
});
test('F7 snapshot writes only under dev/, for the snapshot tenant; a snapshot version is refused elsewhere', async () => {
  const w = world(); const v = '1.6.0-snapshot.3';
  const onMain = commit(w.product, null, 'merged');
  build(v, { as: 'snap-main', commit: onMain }); w.record('snap-main', { passed: {} });
  const from = w.head('dev');
  await snapshot(w.opts('dev', { build: v }));
  assert.deepEqual(w.changed('dev', from), ['dev/releases/local/snap.yaml']);
  await writesNothing(w, 'test', () => snapshot(w.opts('test', { build: v })), /dev/);
  await writesNothing(w, 'test', () => step(w, 'test', v, 'all'), /snapshot/);
  w.record('1.6.1');
  await writesNothing(w, 'dev', () => snapshot(w.opts('dev', { build: '1.6.1' })), /snapshot/);
  w.record('snap-main', { checks: 'failed' });
  await writesNothing(w, 'dev', () => snapshot(w.opts('dev', { build: v })), /checks/);
  w.record('1.6.0-snapshot.3'); // its commit is not on main
  await writesNothing(w, 'dev', () => snapshot(w.opts('dev', { build: v })), /main/);
  const before = w.head('dev');
  await promote(w.opts('dev', { build: '1.6.1', step: 'all' })); // control: a release enters dev without approval
  assert.deepEqual(w.changed('dev', before), ['dev/releases/local/devone.yaml', 'dev/waves.yaml']);
});

test('F7 a build that a tenant had before gets the next attempt: build and attempt name one deployment', async () => {
  const w = world(); for (const v of ['1.6.1', '1.6.2']) w.record(v);
  const HQ = 'prod/releases/local/hq.yaml';
  for (const s of STEPS) await step(w, 'prod', '1.6.1', s);
  await step(w, 'prod', '1.6.2', 'internal');
  const back = { approval: undefined, emergency: true, reason: 'way back' };
  await step(w, 'prod', '1.6.1', 'internal', back);
  const { build: b, attempt } = parseRelease(HQ, w.read('prod', HQ)).release;
  assert.deepEqual([b, attempt], ['1.6.1', 2]);
});
test('F7 going back to an earlier build needs an emergency', async () => {
  const w = world(); for (const v of ['1.6.1', '1.6.2']) w.record(v);
  for (const s of STEPS) await step(w, 'prod', '1.6.2', s);
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.1', 'internal'), /going back/);
});
