// What the generator and the checks of the fence share: the schemas of the pinned versions, the defaults that
// the API server and CloudNativePG add, and the tenant chart rendered in every state.
import { execFileSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

export const at = (p) => fileURLToPath(new URL(p, import.meta.url));
const versions = readFileSync(at('../bootstrap/versions.sh'), 'utf8');
export const version = (name) => new RegExp(`^${name}="(.*)"$`, 'm').exec(versions)[1];
export const group = (o) => (o.apiVersion.includes('/') ? o.apiVersion.split('/')[0] : '');
export const yaml = (text) => execFileSync('yq', ['-p=yaml', '-o=json', '-I=0', '.'], { input: text, encoding: 'utf8', maxBuffer: 1 << 28 }).split('\n').filter(Boolean).map((l) => JSON.parse(l)).filter((o) => o?.kind);

// --- schemas: downloaded once for these versions ------------------------------------------------
const CNPG = version('CNPG_VERSION'); const ESO = version('ESO_VERSION'); const K8S = version('K8S_SCHEMA_VERSION');
const cache = join(tmpdir(), `cad-fence-${K8S}-${CNPG}-${ESO}`);
function fetched(name, url) {
  const path = join(cache, name);
  if (!existsSync(path)) {
    mkdirSync(cache, { recursive: true });
    const part = `${path}.${process.pid}`;
    execFileSync('curl', ['-fsSL', '--retry', '3', '-o', part, url]);
    renameSync(part, path);
  }
  return readFileSync(path, 'utf8');
}
const cnpg = (file) => ['crd', `https://raw.githubusercontent.com/cloudnative-pg/cloudnative-pg/${CNPG}/config/crd/bases/postgresql.cnpg.io_${file}.yaml`];
const eso = (file) => ['crd', `https://raw.githubusercontent.com/external-secrets/external-secrets/${ESO}/config/crds/bases/${file}.yaml`];
const own = (file) => ['own', `https://raw.githubusercontent.com/yannh/kubernetes-json-schema/master/v${K8S}-standalone-strict/${file}.json`];
const SOURCES = {
  Cluster: cnpg('clusters'), Database: cnpg('databases'), DatabaseRole: cnpg('databaseroles'),
  ExternalSecret: eso('external-secrets.io_externalsecrets'), SecretStore: eso('external-secrets.io_secretstores'), Password: eso('generators.external-secrets.io_passwords'),
  Namespace: own('namespace-v1'), ServiceAccount: own('serviceaccount-v1'), ResourceQuota: own('resourcequota-v1'), LimitRange: own('limitrange-v1'), Service: own('service-v1'),
  NetworkPolicy: own('networkpolicy-networking-v1'), Role: own('role-rbac-v1'), RoleBinding: own('rolebinding-rbac-v1'), Job: own('job-batch-v1'), Pod: own('pod-v1'), PersistentVolumeClaim: own('persistentvolumeclaim-v1'),
};
const known = {};
export function schemaOf(o) {
  return (known[o.kind] ??= (() => {
    const [kind, url] = SOURCES[o.kind]; const text = fetched(url.split('/').at(-1), url);
    if (kind === 'own') return JSON.parse(text);
    const crd = yaml(text)[0]; return crd.spec.versions.find((v) => v.name === o.apiVersion.split('/')[1]).schema.openAPIV3Schema;
  })());
}
export const isCustom = (o) => SOURCES[o.kind]?.[0] === 'crd' && (o.apiVersion.includes('cnpg.io') || o.apiVersion.includes('external-secrets.io'));

// --- defaults -----------------------------------------------------------------------------------
// As the API server does it for a CRD: into every map that is there.
export function withDefaults(value, schema) {
  if (value === null || typeof value !== 'object' || !schema) return value;
  if (Array.isArray(value)) return value.map((v) => withDefaults(v, schema.items));
  const out = { ...value };
  for (const [k, s] of Object.entries(schema.properties ?? {})) if (out[k] === undefined && s.default !== undefined) out[k] = structuredClone(s.default);
  for (const k of Object.keys(out)) out[k] = withDefaults(out[k], schema.properties?.[k] ?? (typeof schema.additionalProperties === 'object' ? schema.additionalProperties : undefined));
  return out;
}
const under = (base, over) => (over !== null && typeof over === 'object' && !Array.isArray(over) && base !== undefined
  ? Object.fromEntries([...new Set([...Object.keys(base), ...Object.keys(over)])].map((k) => [k, over[k] === undefined ? base[k] : under(base[k], over[k])])) : over);
export const FILLED = JSON.parse(readFileSync(at('./cnpg-filled.json'), 'utf8'));
// The object as admission sees it when it is made.
export function made(x) {
  let o = structuredClone(x);
  if (isCustom(o)) o = withDefaults(o, schemaOf(o));
  if (o.kind === 'Cluster') {
    o.spec = under(FILLED.spec, o.spec);
    for (const how of ['initdb', 'recovery']) if (o.spec.bootstrap[how]) o.spec.bootstrap[how] = under(FILLED[how], o.spec.bootstrap[how]);
    o = withDefaults(o, schemaOf(o));
  }
  return o;
}

// --- Argo CD ----------------------------------------------------------------------------------------
// What `kubectl auth reconcile` writes for a Role or a RoleBinding that is there already, or undefined if it writes nothing. Argo CD runs it before every apply of
// one (gitops-engine/pkg/utils/kube/resource_ops.go, ApplyResource): it adds what is missing, each right as a rule of its own,
// and takes nothing away. It writes nothing if there is nothing to add: no right, no subject, no new label or annotation (tried
// with that code on 2026-12-27). The apply after it makes the object what the chart says. By k8s.io/component-helpers v0.37.0,
// auth/rbac/reconciliation and auth/rbac/validation; without `*`, which no Role of this chart has.
export function reconciled(living, wanted) {
  const o = structuredClone(living); let more = 0;
  for (const k of ['labels', 'annotations']) { o.metadata[k] = { ...wanted.metadata[k], ...living.metadata[k] }; more += Object.keys(o.metadata[k]).length - Object.keys(living.metadata[k] ?? {}).length; }
  if (o.kind === 'RoleBinding') {
    if (JSON.stringify(living.roleRef) !== JSON.stringify(wanted.roleRef)) return structuredClone(wanted); // deleted and made again
    const same = (a, b) => ['kind', 'name', 'namespace'].every((k) => a[k] === b[k]);
    const missing = wanted.subjects.filter((s) => !living.subjects.some((x) => same(s, x)));
    o.subjects.push(...missing); return more + missing.length ? o : undefined;
  }
  const single = wanted.rules.flatMap((r) => r.apiGroups.flatMap((g) => r.resources.flatMap((s) => r.verbs.flatMap((v) => (r.resourceNames ?? [undefined]).map((n) => ({ apiGroups: [g], resources: [s], ...(n && { resourceNames: [n] }), verbs: [v] }))))));
  const covers = (r, x) => ['apiGroups', 'resources', 'verbs'].every((k) => r[k].includes(x[k][0])) && (!r.resourceNames?.length || (x.resourceNames && r.resourceNames.includes(x.resourceNames[0])));
  const missing = single.filter((x) => !living.rules.some((r) => covers(r, x)));
  o.rules.push(...missing); return more + missing.length ? o : undefined;
}

// --- the tenant chart -----------------------------------------------------------------------------
export const CHART = at('../../charts/tenant');
const EXAMPLES = at('../tenants/examples/');
export const examples = Object.fromEntries(readdirSync(EXAMPLES).map((f) => [f.replace('.yaml', ''), readFileSync(join(EXAMPLES, f), 'utf8')]));
// The change that the lists of logins are from: the service writes it with either list, and never without.
export const REQUEST = 'loginsRequest: "5f0c9a3e"\n';
export const file = (over = {}) => Object.entries({ id: 'acme', env: 'prod', generation: 3, tier: 'standard', class: 'customer', cluster: 'in-cluster', ring: 'standard', lifecycle: 'active', ...over }).map(([k, v]) => `${k}: ${JSON.stringify(v)}\n`).join('') + (over.logins || over.loginsLeave ? REQUEST : '');
export const BACKUP = { objectStore: 'backup', storeNamespace: 'backup-store', storePort: 9000 };
// values: more platform values. Argo CD's part is done here: the namespace of the destination, the tracking id.
export function tenant(text, { part = 'tenant', platform, chart = CHART } = {}) {
  const dir = mkdtempSync(join(tmpdir(), 'fence-t-'));
  try {
    writeFileSync(join(dir, 'tenant.yaml'), text);
    writeFileSync(join(dir, 'more.yaml'), JSON.stringify(platform ? { platform } : {}));
    const id = /^id: "?([^"\n]*)/m.exec(text)[1];
    const out = execFileSync('helm', ['template', 't', chart, '-f', join(dir, 'tenant.yaml'), '-f', `${chart}/values.yaml`, '-f', `${chart}/testdata/cluster.yaml`, '-f', join(dir, 'more.yaml'), '--set-string', `expectedId=${id},expectedCluster=in-cluster,platform.part=${part}`], { encoding: 'utf8' });
    return part === 'rehearsal' ? applied(yaml(out), `tenant-${id}--rehearsal`, 'provisioning') : applied(yaml(out), `tenant-${id}`, `tenant-${id}`);
  } finally { rmSync(dir, { recursive: true, force: true }); }
}
export function applied(objects, app, namespace) {
  return objects.map((x) => {
    const o = structuredClone(x);
    if (o.kind !== 'Namespace') o.metadata.namespace ??= namespace;
    o.metadata.annotations = { ...o.metadata.annotations, 'argocd.argoproj.io/tracking-id': `${app}:${group(o)}/${o.kind}:${o.metadata.namespace ?? namespace}/${o.metadata.name}` };
    return o;
  });
}
// Every state that the chart knows, for one id.
export function states(id = 'acme') {
  const mine = (over) => file({ id, ...over });
  const all = Object.fromEntries(Object.entries(examples).map(([k, v]) => [k, v.replace(/^id:.*/m, `id: "${id}"`)]));
  for (const tier of ['standard', 'premium']) for (const lifecycle of ['active', 'suspended', 'purge']) all[`${tier} ${lifecycle}`] = mine({ tier, lifecycle });
  for (const move of ['standard-to-premium', 'standard-to-premium-retire']) for (const lifecycle of ['active', 'suspended', 'purge']) all[`${move} ${lifecycle}`] = mine({ tier: 'premium', move, lifecycle });
  for (const lifecycle of ['active', 'suspended', 'purge']) all[`a recovered server, ${lifecycle}`] = mine({ tier: 'premium', lifecycle, databaseServer: `tenant-${id}--inc43` });
  return all;
}
// The standard tenant's states again, each with lists of logins (ADR 0014): `releases` are the numbers that they name.
export function listed(id = 'acme', releases = ['1.8', '1.7', '1.6', '1.5']) {
  const [a, b, c, d] = releases;
  const LISTS = { 'the first list': [[a, 'owner']], 'a login leaves': [[a, b, c], [d]], 'the owner leaves': [[a, b], ['owner', d]], 'only one that leaves': [undefined, [d]] };
  return Object.fromEntries(Object.entries(states(id)).filter(([, text]) => /^tier: "standard"/m.test(text)).flatMap(([name, text]) => Object.entries(LISTS).map(([what, [logins, leave]]) =>
    [`${name}, ${what}`, `${text}${logins ? `logins: ${JSON.stringify(logins)}\n` : ''}${leave ? `loginsLeave: ${JSON.stringify(leave)}\n` : ''}${REQUEST}`])));
}
