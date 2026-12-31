// Every AppProject of the repository says as whom Argo CD writes, and the project of the products has the rights that
// the release writer's list of kinds needs, no more. Without a cluster; part of `task release-files:check`.
//
// With impersonation on, Argo CD takes the account from the first entry of `destinationServiceAccounts` that matches the
// destination of the Application. Without a match a sync fails, but **a deletion runs with the controller's full
// rights**, without a word (trial T6, 2026-12-26). So a project without an entry is not only a sync that stops.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { KINDS } from '../gitops-promotion/writer/chart.mjs';

const ROOT = fileURLToPath(new URL('../..', import.meta.url));
const yaml = (path) => execFileSync('yq', ['-p=yaml', '-o=json', '-I=0', '.'], { input: readFileSync(ROOT + path, 'utf8'), encoding: 'utf8' }).split('\n').filter(Boolean).map((l) => JSON.parse(l)).filter((o) => o?.kind);
const files = execFileSync('git', ['grep', '--untracked', '-l', '-E', '^kind: AppProject', '--', 'reference'], { cwd: ROOT, encoding: 'utf8' }).trim().split('\n');
const projects = Object.fromEntries(files.flatMap(yaml).filter((o) => o.kind === 'AppProject').map((o) => [o.metadata.name, o.spec]));
const HUB = 'https://kubernetes.default.svc';
const CONTROLLER = 'argocd:argocd-application-controller';

test('the projects of the reference', () => {
  assert.deepEqual(Object.keys(projects).sort(), ['gitops-promotion', 'products', 'tenant-recovery', 'tenant-releases', 'tenants']);
});
/** Does the entry take every namespace that the destination allows? Both may end in a star. */
const covers = (entry, destination) => entry.server === destination.server
  && (entry.namespace.endsWith('*') ? destination.namespace.startsWith(entry.namespace.slice(0, -1)) : entry.namespace === destination.namespace);
test('the comparison of an entry with a destination', () => {
  const c = (e, d) => covers({ server: HUB, namespace: e }, { server: HUB, namespace: d });
  assert.deepEqual([c('*', 'data'), c('tenant-*', 'tenant-*'), c('tenant-*', 'tenant-gp-*'), c('data', 'data'), c('tenant-*', 'data'), c('tenant-gp-*', 'tenant-*'), c('data', 'data-2')], [true, true, true, true, false, false, false]);
  assert.equal(covers({ server: 'x', namespace: '*' }, { server: HUB, namespace: 'data' }), false);
});
for (const [name, spec] of Object.entries(projects)) test(`${name}: each destination has an entry, and every entry the account of this project`, () => {
  assert.ok(spec.destinations.length > 0);
  for (const d of spec.destinations) assert.ok((spec.destinationServiceAccounts ?? []).some((e) => covers(e, d)), `no entry for ${d.namespace}: a deletion there would run with the controller's rights, and a sync fail`);
  // Its own Applications go to several namespaces and have to write in all: only the products' go to one.
  assert.deepEqual(spec.destinationServiceAccounts, [name === 'products' ? { server: HUB, namespace: 'tenant-*', defaultServiceAccount: 'product-deployer' } : { server: HUB, namespace: '*', defaultServiceAccount: CONTROLLER }]);
});

// --- the project of the products -------------------------------------------------------------------------------
const git = (name) => `http://git.gitops.svc.cluster.local.:8080/git/${name}.git`;
test('products: the tenant\'s namespace, the files and the charts, and nothing of the platform', () => {
  const p = projects.products;
  assert.deepEqual(p.destinations, [{ server: HUB, namespace: 'tenant-*' }]);
  assert.deepEqual([...p.sourceRepos].sort(), [git('releases'), git('releases-prod'), git('tenants'), 'oci://registry.gitops.svc.cluster.local.:5000/charts/product'].sort());
  assert.deepEqual(p.clusterResourceWhitelist, []);
});
test('tenants: the platform\'s repository and the tenant files, and nothing of a product', () => {
  const t = projects.tenants;
  assert.deepEqual([...t.sourceRepos].sort(), [git('platform'), git('tenants')]);
  const both = t.namespaceResourceWhitelist.map((k) => `${k.group}/${k.kind}`).filter((k) => projects.products.namespaceResourceWhitelist.some((x) => `${x.group}/${x.kind}` === k)).sort();
  assert.deepEqual(both, ['/ServiceAccount', 'batch/Job'], 'the platform has these two as well');
});
test('each project verifies every repository of files that it reads from, but the platform\'s; the tenant files with the same key in both', () => {
  const policies = (name) => projects[name].sourceIntegrity.git.policies; const urls = (name) => policies(name).flatMap((x) => x.repos.map((r) => r.url)).sort();
  assert.deepEqual(urls('tenants'), [git('tenants')]);
  assert.deepEqual(urls('products'), projects.products.sourceRepos.filter((r) => r.startsWith('http')).sort());
  assert.equal(policies('products').length, 3);
  assert.deepEqual(policies('tenants')[0], policies('products').find((x) => x.repos[0].url === git('tenants')));
  for (const name of ['tenants', 'products']) for (const p of policies(name)) assert.equal(p.gpg.mode, 'strict');
});
// The group of each kind that the writer lets through, and the word that a right has for it.
const NAMES = { ConfigMap: ['', 'configmaps'], Service: ['', 'services'], ServiceAccount: ['', 'serviceaccounts'], Deployment: ['apps', 'deployments'], Job: ['batch', 'jobs'], CronJob: ['batch', 'cronjobs'], HorizontalPodAutoscaler: ['autoscaling', 'horizontalpodautoscalers'], PodDisruptionBudget: ['policy', 'poddisruptionbudgets'] };
const access = Object.fromEntries(yaml('reference/gitops/bootstrap/manifests/tenant-access.yaml').map((o) => [`${o.kind}/${o.metadata.name}`, o]));
test('the kinds are the release writer\'s, in the project and in the account\'s right, no more and no less', () => {
  assert.deepEqual(Object.keys(NAMES).sort(), [...KINDS].sort());
  const sorted = (list) => list.map((x) => x.join('/')).sort();
  assert.deepEqual(sorted(projects.products.namespaceResourceWhitelist.map((k) => [k.group, k.kind])), sorted(Object.entries(NAMES).map(([kind, [group]]) => [group, kind])));
  const { rules } = access['ClusterRole/tenant-product-deployer'];
  assert.deepEqual(sorted(rules.flatMap((r) => r.apiGroups.flatMap((g) => r.resources.map((x) => [g, x])))), sorted(Object.values(NAMES)));
  // T1: Replace and hooks need no `list` or `watch` either.
  for (const r of rules) { assert.deepEqual([...r.verbs].sort(), ['create', 'delete', 'get', 'patch', 'update']); assert.deepEqual(Object.keys(r).sort(), ['apiGroups', 'resources', 'verbs']); }
});
test('the service lists Pods, and nothing binds either right for the whole cluster', () => {
  assert.deepEqual(access['ClusterRole/tenant-pods-reader'].rules, [{ apiGroups: [''], resources: ['pods'], verbs: ['list'] }]);
  assert.deepEqual(Object.keys(access).sort(), ['ClusterRole/tenant-pods-reader', 'ClusterRole/tenant-product-deployer']);
  // A label would add the right to a role of Kubernetes that collects others.
  for (const o of Object.values(access)) { assert.equal(o.metadata.labels, undefined); assert.equal(o.aggregationRule, undefined); }
});
