// The rules of the change-over from one Application per tenant to two, and of the way back. No cluster. Part of
// `task release-files:check`. The script that carries them out: changeover.test.mjs.
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdirSync, readFileSync, readdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { COMMIT, build, builds, cleanup, layout, root, tenantFile } from '../../gitops-promotion/writer/testkit.mjs';
import { KINDS as PRODUCT_KINDS } from '../../gitops-promotion/writer/chart.mjs';
import { renderRelease } from '../../gitops-promotion/writer/format.mjs';
import { KINDS, MARK, back, compared, differs, patchOf, plan, preconditions, renderedView, running, settled, view, mayTakeLogins, withLists } from './plan.mjs';

after(cleanup);
const key = (o) => `${o.group ?? ''}/${o.kind}:${o.namespace}/${o.name}`;
const DEPLOY = { group: 'apps', kind: 'Deployment', namespace: 'tenant-acme', name: 'app' };
const JOB = { group: 'batch', kind: 'Job', namespace: 'tenant-acme', name: 'migrate-1' };
const BUILD = { group: '', kind: 'ConfigMap', namespace: 'tenant-acme', name: 'only-in-1' };
const SECRETS = { group: '', kind: 'ServiceAccount', namespace: 'tenant-acme', name: 'tenant-secrets' };
const LOGIN = { group: 'postgresql.cnpg.io', kind: 'DatabaseRole', namespace: 'data', name: 'tenant-acme' };
let n = 0;
/** A living object, as kubectl gives it, with the mark of `app`. */
const alive = (o, app = 'tenant-acme', more = {}) => ({
  apiVersion: o.group ? `${o.group}/v1` : 'v1', kind: o.kind,
  metadata: { name: o.name, namespace: o.namespace, uid: `uid-${o.name}`, resourceVersion: String((n += 1)), ...(app && { annotations: { [MARK]: `${app}:${key(o)}` } }), ...more },
});
const acme = (more = {}) => ({ id: 'acme', app: 'tenant-acme', namespace: 'tenant-acme', platform: new Set([SECRETS, LOGIN].map(key)), product: new Set([DEPLOY, JOB, BUILD].map(key)), managed: [DEPLOY, JOB, BUILD, SECRETS, LOGIN].map(key), ...more });
const beta = { id: 'beta', app: 'tenant-beta', namespace: 'tenant-beta', platform: new Set(), product: new Set(), managed: [] };
const LIVING = [DEPLOY, JOB, BUILD, SECRETS].map((o) => alive(o));

// --- the list -------------------------------------------------------------------------------------------------------
test('the eight kinds are those that the release writer lets into a product chart', () => {
  assert.deepEqual(KINDS.map((k) => k.kind).sort(), [...PRODUCT_KINDS].sort());
});
test('a tenant with a product: its objects get the mark of the second Application, the platform\'s keep theirs', () => {
  const { changes, stops } = plan([acme()], LIVING);
  assert.deepEqual(stops, []);
  assert.deepEqual(changes.map((c) => [c.resource, c.from, c.to]), [
    ['configmaps', 'tenant-acme:/ConfigMap:tenant-acme/only-in-1', 'tenant-acme--product:/ConfigMap:tenant-acme/only-in-1'],
    ['deployments.apps', 'tenant-acme:apps/Deployment:tenant-acme/app', 'tenant-acme--product:apps/Deployment:tenant-acme/app'],
    ['jobs.batch', 'tenant-acme:batch/Job:tenant-acme/migrate-1', 'tenant-acme--product:batch/Job:tenant-acme/migrate-1'],
  ]);
  assert.deepEqual(changes[1], { tenant: 'acme', group: 'apps', kind: 'Deployment', resource: 'deployments.apps', namespace: 'tenant-acme', name: 'app', uid: 'uid-app', resourceVersion: LIVING[0].metadata.resourceVersion, from: changes[1].from, to: changes[1].to });
});
test('a tenant on the placeholder: nothing to change', () => {
  const o = { ...SECRETS, namespace: 'tenant-beta' };
  assert.deepEqual(plan([{ ...beta, platform: new Set([key(o)]), managed: [key(o)] }], [alive(o, 'tenant-beta')]), { changes: [], stops: [] });
});
test('what does not fit stops everything, and is named', () => {
  const stops = (views, living) => plan(views, living).stops.join('\n');
  const role = 'rbac.authorization.k8s.io/Role:tenant-acme/reader';
  assert.match(stops([acme({ managed: [...acme().managed, role] })], LIVING), /acme: .*Role:tenant-acme\/reader.*kind/, 'another kind');
  const elsewhere = { ...BUILD, namespace: 'data' };
  assert.match(stops([acme()], [...LIVING, alive(elsewhere)]), /acme: .*ConfigMap:data\/only-in-1.*namespace/, 'another namespace');
  const foreign = { ...BUILD, name: 'left-over' };
  assert.match(stops([acme()], [...LIVING, alive(foreign)]), /acme: .*left-over.*does not render/, 'nobody renders it');
  const ofBeta = { ...BUILD, name: 'of-beta' };
  assert.match(stops([acme(), beta], [...LIVING, alive(ofBeta, 'tenant-beta')]), /of-beta.*tenant-beta/, 'the mark of another tenant');
  assert.match(stops([acme()], [...LIVING, alive(ofBeta, 'tenant-ghost')]), /of-beta.*tenant-ghost/, 'the mark of no tenant that is looked at');
  assert.match(stops([acme()], LIVING.slice(1)), /acme: .*Deployment:tenant-acme\/app.*not there/, 'rendered and not there');
  assert.match(stops([acme()], [alive(DEPLOY, null), ...LIVING.slice(1)]), /Deployment:tenant-acme\/app.*not there with the mark/, 'there without a mark');
  assert.match(stops([acme({ platform: new Set([key(DEPLOY)]) })], LIVING), /Deployment:tenant-acme\/app.*both/, 'both charts render it');
});
test('a mark that names another object is not that object\'s: Argo CD does not look at it either', () => {
  const copy = alive({ ...BUILD, name: 'copy' }, null, { annotations: { [MARK]: `tenant-acme:${key(BUILD)}` } });
  assert.deepEqual(plan([acme()], [...LIVING, copy]), plan([acme()], LIVING));
});
test('the way back is the reverse, object by object', () => {
  const forth = plan([acme(), beta], LIVING).changes;
  const after_ = LIVING.map((o) => { const c = forth.find((x) => x.uid === o.metadata.uid); return c ? { ...o, metadata: { ...o.metadata, annotations: { [MARK]: c.to } } } : o; });
  const { changes, stops } = back([acme(), beta], after_);
  assert.deepEqual(stops, []);
  assert.deepEqual(changes, forth.map((c) => ({ ...c, from: c.to, to: c.from })));
  // An object that came later, with a release after the change-over, goes back too: it is in no file.
  const later = alive({ ...JOB, name: 'migrate-2' }, 'tenant-acme--product');
  assert.equal(back([acme()], [...after_, later]).changes.length, 4);
  assert.match(back([acme()], [alive({ ...BUILD, namespace: 'data' }, 'tenant-acme--product')]).stops.join(), /namespace/);
  assert.match(back([beta], after_).stops.join(), /tenant-acme--product/, 'the mark of a tenant that has no Application');
});
test('the list that a person read is compared with the list at the change, by object', () => {
  const read = plan([acme()], LIVING).changes;
  assert.deepEqual(differs(read, read.map((c) => ({ ...c, resourceVersion: '999' }))), [], 'a new version of the same object is no difference');
  assert.match(differs(read, read.slice(1)).join(), /only-in-1.*no longer/);
  assert.match(differs(read.slice(1), read).join(), /only-in-1.*not in the list/);
  assert.match(differs(read, read.map((c) => ({ ...c, uid: 'x' }))).join(), /made anew/);
});
test('a patch changes the mark and nothing else, and only on the version that was looked at', () => {
  const [c] = plan([acme()], LIVING).changes;
  assert.deepEqual(patchOf(c), { metadata: { uid: c.uid, resourceVersion: c.resourceVersion, annotations: { [MARK]: c.to } } });
});

// --- what Argo CD says ------------------------------------------------------------------------------------------------
const source = (releaseName) => ({ repoURL: 'x', helm: { releaseName } });
const res = (o, more = {}) => ({ ...o, version: 'v1', status: 'Synced', ...more });
const application = (name, resources, more = {}) => {
  const sources = [source(name.endsWith('--product') ? 'product' : 'tenant')];
  return { metadata: { name, labels: name.endsWith('--product') ? { 'tenant.cad/product-of': 'acme' } : { 'tenant.cad/id': 'acme' } },
    spec: { project: name.endsWith('--product') ? 'products' : 'tenants', sources, destination: { name: 'in-cluster', namespace: 'tenant-acme' } },
    status: { reconciledAt: '1', sync: { status: 'Synced', comparedTo: { sources } }, health: { status: 'Healthy' }, resources, ...more } };
};
test('who renders what is read from the comparison: an object to prune is rendered by nobody', () => {
  const main = application('tenant-acme', [res(SECRETS), res(DEPLOY, { requiresPruning: true })]);
  const second = application('tenant-acme--product', [res(DEPLOY), res({ ...JOB, hook: true }, { hook: true })]);
  const v = view(main, second);
  assert.deepEqual([v.id, v.app, v.namespace, [...v.platform], [...v.product]], ['acme', 'tenant-acme', 'tenant-acme', [key(SECRETS)], [key(DEPLOY)]]);
  assert.deepEqual(v.managed, [key(SECRETS), key(DEPLOY)]);
});
test('a comparison counts only if it is of the sources that the Application has now', () => {
  const main = application('tenant-acme', []); const second = application('tenant-acme--product', []);
  assert.deepEqual(compared([main, second], 'split'), []);
  assert.match(compared([main], 'split').join(), /tenant-acme--product.*not there/);
  assert.match(compared([{ ...main, spec: { ...main.spec, sources: [source('tenant'), source('product')] } }, second], 'split').join(), /tenant-acme: still renders the product/);
  assert.match(compared([main, { ...second, spec: { ...second.spec, sources: [{ ...source('product'), targetRevision: 'new' }] } }], 'split').join(), /--product: not compared/);
  assert.match(compared([main], 'one').join(), /does not render the product yet/);
  const whole = { ...main, spec: { ...main.spec, sources: [source('tenant'), source('product')] }, status: { ...main.status, sync: { status: 'Synced', comparedTo: { sources: [source('tenant'), source('product')] } } } };
  assert.deepEqual(compared([whole], 'one'), []);
  assert.match(compared([whole, second], 'one').join(), /tenant-acme--product: still there/);
});
test('settled: Synced and Healthy, no operation, no error, nothing to prune, and compared since', () => {
  const ok = application('tenant-acme', [res(SECRETS)]);
  assert.deepEqual(settled([ok], { 'tenant-acme': '0' }), []);
  assert.match(settled([ok], { 'tenant-acme': '1' }).join(), /not compared since/);
  assert.deepEqual(settled([ok]), [], 'without a moment to compare with');
  const bad = (more, why) => assert.match(settled([{ ...ok, ...more, status: { ...ok.status, ...more.status } }]).join(), why);
  bad({ status: { sync: { status: 'OutOfSync' } } }, /OutOfSync/);
  bad({ status: { health: { status: 'Degraded' } } }, /Degraded/);
  bad({ operation: { sync: {} } }, /operation/);
  for (const phase of ['Running', 'Failed', 'Error']) bad({ status: { operationState: { phase } } }, new RegExp(phase));
  // Synced beside an error: a commit that was refused leaves the status as it was.
  for (const type of ['ComparisonError', 'InvalidSpecError', 'SharedResourceWarning']) bad({ status: { conditions: [{ type, message: 'why' }] } }, new RegExp(`${type}.*why`));
  bad({ status: { resources: [res(DEPLOY, { requiresPruning: true })] } }, /prune.*Deployment/);
  bad({ metadata: { ...ok.metadata, deletionTimestamp: 'now' } }, /deleted/);
});
test('the Pods of a workload count with uid and restarts, the Jobs with their uid; the Pods of a Job come and go', () => {
  const pod = (name, uid, restarts, owner) => ({ kind: 'Pod', metadata: { name, uid, namespace: 'tenant-acme', ownerReferences: [{ kind: owner }] }, status: { containerStatuses: [{ restartCount: restarts }] } });
  const job = (name, uid, owner) => ({ kind: 'Job', metadata: { name, uid, namespace: 'tenant-acme', ...(owner && { ownerReferences: [{ kind: owner }] }) } });
  const elsewhere = { ...pod('x', 'x', 0, 'Job'), metadata: { name: 'x', uid: 'x', namespace: 'argocd' } };
  assert.deepEqual(running([pod('app-1', 'a', 2, 'ReplicaSet'), pod('migrate-1-x', 'b', 0, 'Job'), job('migrate-1', 'c'), job('nightly-1', 'd', 'CronJob'), elsewhere]), ['Job tenant-acme/migrate-1 c', 'Pod tenant-acme/app-1 a restarts 2']);
});

// --- when it may begin --------------------------------------------------------------------------------------------------
const PLACEHOLDER = `sha256:${'5'.repeat(64)}`;
const policy = (name, variables) => ({ metadata: { name }, spec: { variables: variables.map((v) => ({ name: v })) } });
const world = () => ({
  rows: [{ id: 'acme', state: 'ready', movePhase: null, applied: false, purge: false, waits: false, logins: false, pending: false }, { id: 'old', state: 'deleted', movePhase: null, applied: false, purge: false, logins: false }],
  files: [{ path: 'tenants/acme.yaml', text: tenantFile({ id: 'acme', env: 'prod' }) }],
  applications: [{ ...application('tenant-acme', [res(SECRETS)]), spec: { ...application('tenant-acme', []).spec, sources: [source('tenant'), { repoURL: 'oci://charts', helm: { releaseName: 'product' } }] } }],
  projects: ['tenants', 'products', 'default'].map((name) => ({ metadata: { name }, spec: {
    ...(name !== 'default' && { destinationServiceAccounts: [{ server: 's', namespace: '*', defaultServiceAccount: 'x' }] }),
    sourceRepos: ['x', 'oci://charts'], namespaceResourceWhitelist: KINDS.map(({ group, kind }) => ({ group, kind })) } })),
  sets: [{ metadata: { name: 'tenants-prod' }, spec: { template: { spec: { project: 'tenants', sources: [{ repoURL: 'x' }, { repoURL: 'oci://charts', targetRevision: `{{ dig "release" "chart" "${PLACEHOLDER}" . }}`, helm: { releaseName: 'product' } }] } } } }],
  settings: { 'application.sync.impersonation.enabled': 'true', 'application.sync.impersonation.enforced': 'true' },
  accounts: [{ kind: 'ServiceAccount', metadata: { name: 'product-deployer', namespace: 'tenant-acme', annotations: { 'argocd.argoproj.io/sync-options': 'Prune=false,Delete=false' } } },
    { kind: 'RoleBinding', metadata: { name: 'product-deployer', namespace: 'tenant-acme', annotations: { 'argocd.argoproj.io/sync-options': 'Prune=false,Delete=false' } } }],
  service: { placeholder: PLACEHOLDER, productsProject: '', logins: false }, registry: PLACEHOLDER,
  policies: [policy('tenant-fence', ['kind', 'product', 'outlives']), policy('product-fence', ['tenant'])],
});
const refuses = (change, why, direction = 'apply') => { const w = world(); change(w); assert.match(preconditions(w, direction).join('\n'), why); };
test('apply begins when every tenant is at rest and what comes beforehand is there', () => {
  assert.deepEqual(preconditions(world(), 'apply'), []);
  const w = world(); w.rows[0] = { ...w.rows[0], state: 'suspended', applied: true };
  assert.deepEqual(preconditions(w, 'apply'), []);
});
test('apply is refused while a tenant is under way', () => {
  for (const state of ['provisioning', 'migrating', 'deleting', 'failed', 'departing', 'arriving', 'refused']) refuses((w) => { w.rows[0].state = state; }, new RegExp(`acme.*${state}`));
  refuses((w) => { w.rows[0].state = 'suspended'; }, /acme.*not applied/);
  refuses((w) => { w.rows[0].purge = true; }, /acme.*offboarding/);
  for (const [field, value] of [['move', 'standard-to-premium'], ['lifecycle', 'purge'], ['rehearsal', { stop: 1 }], ['accepting', true], ['productWaits', true]]) refuses((w) => { w.files[0].text = tenantFile({ id: 'acme', env: 'prod', [field]: value }); }, new RegExp(`acme.*${field}`));
  refuses((w) => { w.files = []; }, /acme.*no file/);
  refuses((w) => { w.applications = []; }, /acme.*no Application/);
  refuses((w) => { w.applications[0].operation = {}; }, /tenant-acme.*operation/);
  refuses((w) => { w.applications.push(application('tenant-acme--product', [])); }, /tenant-acme--product.*already/);
  refuses((w) => { const r = application('tenant-acme--rehearsal', []); r.metadata.labels = {}; w.applications.push(r); }, /rehearsal/);
});
test('apply is refused until the platform\'s part is prepared, by ordinary syncs', () => {
  refuses((w) => { w.projects = w.projects.filter((p) => p.metadata.name !== 'products'); }, /project products/);
  refuses((w) => { delete w.projects[0].spec.destinationServiceAccounts; }, /project tenants.*destinationServiceAccounts/);
  refuses((w) => { w.projects.push({ metadata: { name: 'other' }, spec: {} }); w.applications.push({ metadata: { name: 'else' }, spec: { project: 'other' } }); }, /project other.*destinationServiceAccounts/);
  refuses((w) => { w.settings = {}; }, /impersonation/);
  refuses((w) => { w.accounts.pop(); }, /tenant-acme.*RoleBinding product-deployer/);
  refuses((w) => { w.accounts[0].metadata.annotations = {}; }, /tenant-acme.*ServiceAccount product-deployer.*marks/);
  // Not earlier than this: an object of a kind that the project does not have would be invisible instead of reported.
  refuses((w) => { w.projects[0].spec.namespaceResourceWhitelist.shift(); }, /project tenants.*ConfigMap/);
  refuses((w) => { w.projects[0].spec.sourceRepos = ['x']; }, /project tenants.*oci:\/\/charts/);
  refuses((w) => { w.service.productsProject = null; }, /productsProject/);
  refuses((w) => { w.service.productsProject = 'products'; }, /productsProject/);
});
test('the new placeholder is in the registry, in the ApplicationSets and in tenant-manager, all three, or apply is refused', () => {
  refuses((w) => { w.registry = null; }, /placeholder.*registry/);
  refuses((w) => { w.service.placeholder = `sha256:${'0'.repeat(64)}`; }, /placeholder.*tenant-manager/);
  refuses((w) => { w.sets[0].spec.template.spec.sources[1].targetRevision = `{{ dig "release" "chart" "sha256:${'0'.repeat(64)}" . }}`; }, /placeholder.*tenants-prod/);
});
test('the fence of the change-over is on the hub: the older one would refuse the new tenant chart, that of the end the product', () => {
  const fence = (w, variables) => { w.policies = [...(variables ? [policy('tenant-fence', variables)] : []), w.policies[1]]; };
  for (const variables of [null, ['kind', 'product'], ['kind', 'outlives']]) refuses((w) => fence(w, variables), /tenant-fence.*one-application\/tenant-fence\.yaml/);
  refuses((w) => { w.policies.pop(); }, /no policy product-fence/);
  // On the way back the product comes into the tenant's Application again.
  for (const direction of ['back', 'back-halfway']) refuses((w) => fence(w, ['kind', 'outlives']), /tenant-fence.*one-application/, direction);
});
const window_ = (applications, more = {}) => ({ kind: 'allow', schedule: '0 8 * * 1-5', duration: '8h', applications, manualSync: true, ...more });
test('a window that holds a tenant holds both of its Applications, or apply is refused and names it', () => {
  const windows = (w, tenants, products) => { w.projects[0].spec.syncWindows = tenants; w.projects[1].spec.syncWindows = products; };
  const passes = (tenants, products) => { const w = world(); windows(w, tenants, products); assert.deepEqual(preconditions(w, 'apply'), []); };
  passes([window_(['tenant-acme'])], [window_(['tenant-acme--product'])]);
  passes([window_(['*'])], [window_(['*'])]); passes([window_(['tenant-acme*'])], [window_(['tenant-acme*'])]);
  passes([window_([], { namespaces: ['tenant-acme'] })], [window_([], { namespaces: ['tenant-acme'] })]);
  passes([window_(['tenant-globex'])], undefined); // of no tenant that is there
  passes([window_(['tenant-acme'], { timeZone: 'UTC' })], [window_(['tenant-acme--product'])]);
  const missing = /acme: the window "allow 0 8 \* \* 1-5 for 8h, UTC, manual sync".*tenant-acme.*project products.*tenant-acme--product/;
  refuses((w) => windows(w, [window_(['tenant-acme'])], [window_(['tenant-acme'])]), missing); // the old name does not hold the new Application
  refuses((w) => windows(w, [window_(['tenant-acme'])], undefined), missing);
  refuses((w) => windows(w, [window_(['tenant-acme'])], [window_(['tenant-acme--product'], { manualSync: false })]), missing);
  refuses((w) => windows(w, [window_(['tenant-acme'])], [window_(['tenant-acme--product'], { duration: '1h' })]), missing);
  refuses((w) => windows(w, [window_(['tenant-*'], { andOperator: true, namespaces: ['tenant-acme'] })], [window_(['tenant-*'], { andOperator: true, namespaces: ['tenant-globex'] })]), missing);
  refuses((w) => windows(w, undefined, [window_(['tenant-acme--product'])]), /acme: the window .*tenant-acme--product.*project tenants.*tenant-acme/);
  refuses((w) => windows(w, [window_(['tenant-[ab]*'])], undefined), /tenant-\[ab\]\*.*only \* and \?/);
});
test('a row that waits, or a commit that is still to be written, is no rest: no file shows it', () => {
  for (const direction of ['apply', 'back', 'back-halfway']) refuses((w) => { w.rows[0].waits = true; }, /acme.*product_waits/, direction);
  for (const direction of ['apply', 'back']) refuses((w) => { w.rows[0].pending = true; }, /acme.*outbox/, direction);
  const w = world(); w.rows[1].pending = true; assert.match(preconditions(w, 'apply').join(), /old.*outbox/, 'also of a tenant that is deleted: its file goes');
});
test('back is refused while a tenant file has productWaits, and names it; also halfway', () => {
  const waits = (w) => { w.files[0].text = tenantFile({ id: 'acme', env: 'prod', productWaits: true }); };
  for (const direction of ['back', 'back-halfway']) refuses(waits, /acme.*productWaits/, direction);
});
test('nothing begins, there or back, while a tenant has logins of its releases: with one Application nobody can make them, nor close the tenant', () => {
  const file = (more) => (w) => { w.files[0].text = tenantFile({ id: 'acme', env: 'prod', ...more }); };
  for (const direction of ['apply', 'back', 'back-halfway']) {
    refuses(file({ logins: ['1.8', 'owner'] }), /acme: its file has logins: .*one Application/, direction);
    refuses(file({ logins: ['owner'], loginsLeave: ['1.7'] }), /acme: its file has loginsLeave/, direction);
    refuses(file({ loginsLeave: ['1.7'] }), /acme: its file has loginsLeave/, direction);
    refuses((w) => { w.rows[0].logins = true; }, /acme: its row has logins/, direction); // asked for, and no file shows it yet
  }
  for (const w of [world(), world()]) { file({})(w); w.rows[0].logins = false; assert.deepEqual(preconditions(w, 'apply'), []); } // control
  assert.doesNotMatch(preconditions(world(), 'back-halfway').join(), /logins/);
  for (const direction of ['apply', 'back', 'back-halfway']) refuses((w) => { delete w.rows[0].logins; }, /acme: nobody can tell whether it has logins/, direction); // not the same as none
});
test('the rows say that a list was asked for, and any commit that waits, also one that changes the logins', () => {
  const sql = readFileSync(new URL('./changeover.sh', import.meta.url), 'utf8');
  assert.match(sql, /'logins', state <> 'deleted' AND to_jsonb\(t\) ->> 'logins' IS NOT NULL/); // a registry from before the column says no
  assert.match(sql, /'pending', EXISTS \(SELECT 1 FROM outbox o WHERE o\.tenant_id = t\.id AND o\.processed_at IS NULL\)/); // of whatever kind
});
test('a hub that takes lists of logins is neither changed over nor taken back, and one that does not say so is not one that takes none', () => {
  for (const direction of ['apply', 'back']) {
    refuses((w) => { w.service.logins = true; }, /tenant-manager takes logins of releases.*logins\.enabled/, direction);
    for (const missing of [null, undefined]) refuses((w) => { w.service.logins = missing; }, /tenant-manager does not know logins\.enabled/, direction);
  }
  assert.deepEqual(withLists(world()), []); const w = world(); w.rows[0].logins = true; assert.match(withLists(w).join(), /acme: its row has logins/); // whatever else is not at rest
});
test('logins are taken only by a hub with two Applications for each tenant and the fence of the end', () => {
  const end = (change = () => {}) => { const w = world(); w.service.productsProject = 'products'; w.policies[0] = policy('tenant-fence', ['kind', 'loginNames']); change(w); return mayTakeLogins(w).join('\n'); };
  assert.equal(end(), '');
  assert.equal(end((w) => { w.service.logins = true; w.rows[0].logins = true; }), ''); // again, on a hub that has it on
  for (const project of ['', null, undefined]) assert.match(end((w) => { w.service.productsProject = project; }), /argocd\.productsProject/);
  assert.match(end((w) => { w.policies[0] = policy('tenant-fence', ['kind', 'product', 'outlives']); }), /tenant-fence.*fence\/tenant-fence\.yaml/); // that of the change-over
  assert.match(end((w) => { w.policies[0] = policy('tenant-fence', ['kind']); }), /tenant-fence/); // one from before the logins
  assert.match(end((w) => { w.policies.shift(); }), /tenant-fence/);
});
test('back asks after a change-over what apply asks; from halfway it asks only what it needs', () => {
  const both = (w) => { const [main] = w.applications; main.spec.sources = [source('tenant')]; w.applications.push(application('tenant-acme--product', [])); w.service.productsProject = 'products'; return w; };
  assert.deepEqual(preconditions(both(world()), 'back'), []);
  refuses((w) => { both(w); w.rows[0].state = 'provisioning'; }, /provisioning/, 'back');
  refuses((w) => { both(w); w.applications[1].status.sync.status = 'OutOfSync'; }, /--product.*OutOfSync/, 'back');
  // After the last step of a change-over the kinds have left the project: they come back first.
  for (const direction of ['back', 'back-halfway']) refuses((w) => { both(w); w.projects[0].spec.namespaceResourceWhitelist = []; }, /project tenants.*Deployment/, direction);
  const w = both(world()); w.applications[0].status.sync.status = 'OutOfSync'; w.applications.pop();
  assert.deepEqual(preconditions(w, 'back-halfway'), []);
});

// --- the list beforehand, before anything is shut -------------------------------------------------------------------------
const git = (dir, ...a) => execFileSync('git', ['-c', 'user.name=t', '-c', 'user.email=t@example.invalid', '-c', 'commit.gpgsign=false', ...a], { cwd: dir, encoding: 'utf8' }).trim();
const repos = {};
const repository = (name, files) => {
  const dir = join(root, 'split', name); mkdirSync(dir, { recursive: true });
  for (const [path, text] of Object.entries(files)) { mkdirSync(join(dir, path, '..'), { recursive: true }); writeFileSync(join(dir, path), text); }
  git(dir, 'init', '-q', '-b', 'main'); git(dir, 'add', '-A'); git(dir, 'commit', '-q', '-m', 'x'); repos[`http://git/${name}.git`] = dir;
};
before(() => {
  build('1.6.1');
  repository('platform', {
    'charts/tenant/Chart.yaml': 'apiVersion: v2\nname: tenant\nversion: 0.1.0\n', 'charts/tenant/values.yaml': 'platform: {name: from-the-chart}\n', 'charts/tenant/values-cluster.yaml': 'platform: {cluster: here}\n',
    'charts/tenant/templates/all.yaml': 'apiVersion: v1\nkind: Namespace\nmetadata: {name: "tenant-{{ .Values.id }}"}\n---\napiVersion: v1\nkind: ServiceAccount\nmetadata: {name: "{{ .Values.platform.name }}-{{ .Values.platform.cluster }}-{{ .Values.expectedId }}", namespace: "tenant-{{ .Values.id }}"}\n',
  });
  repository('tenants', { 'tenants/acme.yaml': tenantFile({ id: 'acme', env: 'prod' }), 'tenants/beta.yaml': tenantFile({ id: 'beta', env: 'prod' }) });
  repository('releases-prod', { 'prod/releases/local/acme.yaml': renderRelease({ env: 'prod', id: 'acme', generation: 1, release: { number: '1.6', build: '1.6.1', commit: COMMIT, chart: builds['1.6.1'].chart, attempt: 1, config: { commit: COMMIT, values: {} } } }) });
});
const whole = (id, chart) => {
  const head = (name) => git(repos[`http://git/${name}.git`], 'rev-parse', 'HEAD');
  const p = (name, value) => ({ name, value, forceString: true });
  const sources = [
    { repoURL: 'http://git/platform.git', targetRevision: 'main', path: 'charts/tenant', helm: { releaseName: 'tenant', valueFiles: [`$tenants/tenants/${id}.yaml`, 'values.yaml', 'values-cluster.yaml'], parameters: [p('expectedId', id)] } },
    { repoURL: 'oci://registry/charts/product', targetRevision: chart, path: '.', helm: { releaseName: 'product', ignoreMissingValueFiles: true, valueFiles: [`$tenants/tenants/${id}.yaml`, `$releases/prod/releases/local/${id}.yaml`, 'values.yaml'], parameters: [p('expectedId', id), p('expectedEnv', 'prod'), p('expectedGeneration', '1'), p('expectedChart', chart)] } },
    { repoURL: 'http://git/tenants.git', targetRevision: 'main', ref: 'tenants', path: '.', directory: { include: 'verify-only.none' } },
    { repoURL: 'http://git/releases-prod.git', targetRevision: 'main', ref: 'releases', path: '.', directory: { include: 'verify-only.none' } }];
  return { metadata: { name: `tenant-${id}`, labels: { 'tenant.cad/id': id } }, spec: { project: 'tenants', sources, destination: { namespace: `tenant-${id}` } }, status: { sync: { revisions: [head('platform'), chart, head('tenants'), head('releases-prod')] }, resources: [] } };
};
test('before anything is shut, who renders what comes from the charts themselves, with Argo CD\'s order of values', async () => {
  const v = await renderedView(whole('acme', builds['1.6.1'].chart), { repos, charts: layout });
  assert.deepEqual([...v.platform].sort(), ['/Namespace:/tenant-acme', '/ServiceAccount:tenant-acme/from-the-chart-here-acme']);
  assert.deepEqual([...v.product].sort(), ['/ConfigMap:tenant-acme/only-in-1.6.1', 'apps/Deployment:tenant-acme/app', 'batch/Job:tenant-acme/migrate-1.6.1-1']);
});
test('a repository that has moved on since Argo CD compared it stops the list', async () => {
  const app = whole('acme', builds['1.6.1'].chart); app.status.sync.revisions[3] = '0'.repeat(40);
  await assert.rejects(renderedView(app, { repos, charts: layout }), /tenant-acme.*releases-prod.*moved on/);
});

// --- the old layout, as test data ----------------------------------------------------------------------------------------
test('the old layout: one Application with both charts, in a project that has the kinds of a product and an entry', () => {
  const data = Object.fromEntries(readdirSync(new URL('./one-application/', import.meta.url)).filter((f) => f.endsWith('.json')).map((f) => [f, JSON.parse(readFileSync(new URL(`./one-application/${f}`, import.meta.url), 'utf8'))]));
  assert.deepEqual(Object.keys(data).sort(), ['appproject.json', 'tenants-nonprod.json', 'tenants-prod.json']);
  const { spec } = data['appproject.json'];
  assert.deepEqual(spec.destinationServiceAccounts, [{ server: 'https://kubernetes.default.svc', namespace: '*', defaultServiceAccount: 'argocd:argocd-application-controller' }]);
  for (const { group, kind } of KINDS) assert.ok(spec.namespaceResourceWhitelist.some((k) => k.group === group && k.kind === kind), kind);
  for (const name of ['tenants-nonprod', 'tenants-prod']) {
    const set = data[`${name}.json`];
    assert.equal(set.metadata.name, name);
    assert.deepEqual(set.spec.template.spec.sources.map((s) => s.helm?.releaseName ?? s.ref), ['tenant', 'product', 'tenants', 'releases']);
    for (const s of set.spec.template.spec.sources) assert.ok(spec.sourceRepos.includes(s.repoURL), s.repoURL);
    assert.match(set.spec.template.spec.sources[1].targetRevision, /__PLACEHOLDER__/);
  }
});
