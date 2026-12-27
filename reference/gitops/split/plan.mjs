#!/usr/bin/env node
// The rules of the change-over from one Argo CD Application per tenant to two, and of the way back: what may begin,
// which objects get which mark, and whether Argo CD agrees. changeover.sh collects what the cluster says as JSON files
// in one folder, asks here, and does what comes out. Nothing here reaches a cluster.
//
//   plan.mjs preconditions apply|back|back-halfway <folder>
//   plan.mjs offline <folder> <address of the charts>     the list beforehand; writes plan.json
//   plan.mjs compared split|one <folder>                  has Argo CD compared the Applications as they are now?
//   plan.mjs list split|back <folder>                     the list as it is now; writes now.json
//   plan.mjs same <read list> <folder>                    is it the list that a person read?
//   plan.mjs show|patches <list>                          for a person; for the script
//   plan.mjs again <list> <number> <object>               the patch once more, on a newer version of the same object
//   plan.mjs settled <folder> [<applications before>]
//   plan.mjs pods <folder>
// Exit code 0: yes, or done. 1: no, with the reasons on standard error.
import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { isDeepStrictEqual } from 'node:util';
import { objects } from '../../gitops-promotion/writer/chart.mjs';
import { parseYaml } from '../../gitops-promotion/writer/format.mjs';
import { readChart } from '../../gitops-promotion/writer/oci.mjs';

export const MARK = 'argocd.argoproj.io/tracking-id';
// What a product chart may hold (KINDS of the release writer), with the names that kubectl takes.
export const KINDS = [
  ['', 'ConfigMap', 'configmaps'], ['', 'Service', 'services'], ['', 'ServiceAccount', 'serviceaccounts'], ['apps', 'Deployment', 'deployments.apps'], ['batch', 'Job', 'jobs.batch'],
  ['batch', 'CronJob', 'cronjobs.batch'], ['autoscaling', 'HorizontalPodAutoscaler', 'horizontalpodautoscalers.autoscaling'], ['policy', 'PodDisruptionBudget', 'poddisruptionbudgets.policy'],
].map(([group, kind, resource]) => ({ group, kind, resource }));
const SECOND = '--product';

// An object as Argo CD's mark names it after the Application: <group>/<kind>:<namespace>/<name>.
const keyOf = ({ group, kind, namespace, name }) => `${group ?? ''}/${kind}:${namespace ?? ''}/${name}`;
const kindOf = (key) => { const [type] = key.split(':'); const at = type.indexOf('/'); return KINDS.find((k) => k.group === type.slice(0, at) && k.kind === type.slice(at + 1)); };
const alive = ({ apiVersion, kind, metadata }) => {
  const o = { group: apiVersion.includes('/') ? apiVersion.split('/')[0] : '', kind, namespace: metadata.namespace, name: metadata.name };
  const mark = metadata.annotations?.[MARK] ?? ''; const key = keyOf(o);
  // A mark that names another object was copied: it is not this object's, for Argo CD neither.
  return { ...o, key, uid: metadata.uid, resourceVersion: metadata.resourceVersion, app: mark.endsWith(`:${key}`) ? mark.slice(0, -key.length - 1) : null };
};
const changeOf = (tenant, o, to) => ({ tenant, group: o.group, kind: o.kind, resource: kindOf(o.key).resource, namespace: o.namespace, name: o.name, uid: o.uid, resourceVersion: o.resourceVersion, from: `${o.app}:${o.key}`, to: `${to}:${o.key}` });
const sorted = (changes) => changes.sort((a, b) => (a.from < b.from ? -1 : 1));

/**
 * The objects that get the mark of the second Application: those with the mark of the first one that the tenant chart
 * does not render. Each has to be one of the eight kinds, in the tenant's namespace, and rendered by the product; and
 * everything that the product renders has to be among them. One that does not fit is a stop, and a stop is for all.
 */
export function plan(views, living) {
  const all = living.map(alive); const changes = []; const stops = [];
  for (const v of views) {
    const own = all.filter((o) => o.app === v.app);
    const there = new Set(own.map((o) => o.key));
    for (const key of v.managed) if (!v.platform.has(key) && !kindOf(key)) stops.push(`${v.id}: ${key} is not of the platform's part, and of a kind that no product has`);
    for (const o of own.filter((x) => !v.platform.has(x.key))) {
      if (o.namespace !== v.namespace) stops.push(`${v.id}: ${o.key} is outside the tenant's namespace`);
      else if (!v.product.has(o.key)) stops.push(`${v.id}: ${o.key} has the mark of ${v.app}, and the product does not render it`);
      else changes.push(changeOf(v.id, o, v.app + SECOND));
    }
    for (const key of v.product) {
      if (v.platform.has(key)) stops.push(`${v.id}: ${key} is rendered by both charts`);
      else if (!there.has(key)) stops.push(`${v.id}: ${key} is rendered by the product, and not there with the mark of ${v.app}`);
    }
    for (const o of all) if (o.namespace === v.namespace && o.app && o.app !== v.app) stops.push(`${v.id}: ${o.key} has the mark of ${o.app}`);
  }
  return { changes: sorted(changes), stops: [...new Set(stops)] };
}
/** The way back, from what lives now and not from the file of the change-over: a release may have come since. */
export function back(views, living) {
  const changes = []; const stops = [];
  for (const o of living.map(alive).filter((x) => x.app?.endsWith(SECOND))) {
    const v = views.find((x) => x.app + SECOND === o.app);
    if (!v) stops.push(`${o.key} has the mark of ${o.app}, whose tenant has no Application`);
    else if (o.namespace !== v.namespace) stops.push(`${v.id}: ${o.key} is outside the tenant's namespace`);
    else changes.push(changeOf(v.id, o, v.app));
  }
  return { changes: sorted(changes), stops };
}
/** The list that a person read against the list now. */
export function differs(read, now) {
  const by = (list) => new Map(list.map((c) => [`${c.from} -> ${c.to}`, c])); const [a, b] = [by(read), by(now)];
  return [...[...a].filter(([k]) => !b.has(k)).map(([k]) => `${k}: in the list, and no longer to be changed`), ...[...b].filter(([k]) => !a.has(k)).map(([k]) => `${k}: not in the list`),
    ...[...a].filter(([k, c]) => b.has(k) && b.get(k).uid !== c.uid).map(([k]) => `${k}: the object was made anew since the list`)];
}
/** With the uid and the version, the API server refuses the change on any object but the one that was looked at. */
export const patchOf = ({ uid, resourceVersion, to }) => ({ metadata: { uid, resourceVersion, annotations: { [MARK]: to } } });

// --- what Argo CD says -------------------------------------------------------------------------------------------------
const nameOf = (app) => app.metadata.name;
const isFirst = (app) => app.spec.project === 'tenants' && Boolean(app.metadata.labels?.['tenant.cad/id']);
const isSecond = (app) => app.spec.project === 'products' && Boolean(app.metadata.labels?.['tenant.cad/product-of']);
const rendersProduct = (app) => app.spec.sources.some((s) => s.helm?.releaseName === 'product');
const rendered = (app) => (app.status.resources ?? []).filter((r) => !r.hook && !r.requiresPruning).map(keyOf);
const base = (app) => ({ id: app.metadata.labels['tenant.cad/id'], app: nameOf(app), namespace: app.spec.destination.namespace, managed: (app.status?.resources ?? []).map(keyOf) });
export const view = (first, second) => ({ ...base(first), platform: new Set(rendered(first)), product: new Set(rendered(second)) });

/** `split`: two Applications for each tenant; `one`: one. Each compared by Argo CD with the sources that it has now. */
export function compared(applications, layout) {
  const why = []; const names = new Set(applications.map(nameOf));
  const firsts = applications.filter(isFirst); const seconds = applications.filter(isSecond);
  if (layout === 'split') for (const a of firsts) if (!names.has(nameOf(a) + SECOND)) why.push(`${nameOf(a)}${SECOND}: not there yet`);
  for (const a of firsts) if (rendersProduct(a) !== (layout === 'one')) why.push(`${nameOf(a)}: ${layout === 'one' ? 'does not render the product yet' : 'still renders the product'}`);
  if (layout === 'one') for (const a of seconds) why.push(`${nameOf(a)}: still there`);
  for (const a of [...firsts, ...seconds]) if (!isDeepStrictEqual(a.status?.sync?.comparedTo?.sources, a.spec.sources)) why.push(`${nameOf(a)}: not compared with its present sources yet`);
  return why;
}
// Why an Application is not at rest. After an error the status stays Synced and Healthy, so the conditions count too.
function restless(a) {
  const { sync, health, operationState, conditions = [], resources = [] } = a.status ?? {}; const why = [];
  if (a.metadata.deletionTimestamp) why.push('is being deleted');
  if (a.operation) why.push('has an operation that is asked for');
  if (operationState?.phase && operationState.phase !== 'Succeeded') why.push(`its last operation is ${operationState.phase}`);
  if (sync?.status !== 'Synced' || health?.status !== 'Healthy') why.push(`is ${sync?.status}, ${health?.status}`);
  for (const c of conditions) if (/Error$/.test(c.type) || c.type === 'SharedResourceWarning') why.push(`${c.type}: ${c.message}`);
  const prune = resources.filter((r) => r.requiresPruning).map(keyOf); if (prune.length) why.push(`would prune ${prune.join(', ')}`);
  return why.map((w) => `${nameOf(a)}: ${w}`);
}
/** `before`: when each Application had been compared last, by name. Only a later comparison counts. */
export const settled = (applications, before = {}) => applications.filter((a) => isFirst(a) || isSecond(a)).flatMap((a) => [
  ...(before[nameOf(a)] !== undefined && before[nameOf(a)] === a.status?.reconciledAt ? [`${nameOf(a)}: not compared since`] : []), ...restless(a)]);
/** What must not change: the Pods of the workloads with their restarts, and the Jobs, which show that no migration ran again. */
export const running = (list) => list.filter(({ kind, metadata: m }) => m.namespace?.startsWith('tenant-') && !(m.ownerReferences ?? []).some((o) => o.kind === (kind === 'Pod' ? 'Job' : 'CronJob')))
  .map(({ kind, metadata: m, status }) => `${kind} ${m.namespace}/${m.name} ${m.uid}${kind === 'Pod' ? ` restarts ${(status?.containerStatuses ?? []).reduce((s, c) => s + c.restartCount, 0)}` : ''}`).sort();

// --- when it may begin ---------------------------------------------------------------------------------------------------
const MARKS = ['Prune=false', 'Delete=false'];
const CLOSED = new Set(['deleted', 'departed']); // a row without a file
// The windows of a project that hold an Application, as Argo CD finds them (types.go, SyncWindows.Matches): by the name of
// the Application, by its namespace or its cluster; with `andOperator` by all that are given. A window has no name of its
// own, so it is told by its text.
const glob = (pattern) => {
  if (/[[\]{}\\]/.test(pattern)) throw new Error(`the sync window for ${pattern} cannot be read here: only * and ? are`);
  return new RegExp(`^${pattern.replace(/[.+^$()|]/g, '\\$&').replaceAll('*', '.*').replaceAll('?', '.')}$`, 's');
};
function windowsOf(project, name, { namespace, name: cluster, server }) {
  const any = (patterns, ...texts) => patterns.some((p) => texts.some((t) => t && glob(p).test(t)));
  return (project?.spec.syncWindows ?? []).filter((w) => {
    const found = [[w.applications, name], [w.clusters, cluster, server], [w.namespaces, namespace]].filter(([p]) => p?.length).map(([p, ...texts]) => any(p, ...texts));
    return found.length > 0 && (w.andOperator ? found.every(Boolean) : found.some(Boolean));
  }).map((w) => `"${w.kind} ${w.schedule} for ${w.duration}, ${w.timeZone || 'UTC'}, ${w.manualSync ? 'manual sync' : 'no manual sync'}"`);
}
// A tenant's second Application has another name: a window by name does not hold it unless it says so.
function windowsDiffer(app, tenants, products) {
  const { metadata: { labels }, spec: { destination } } = app; const id = labels['tenant.cad/id']; const [one, two] = [nameOf(app), nameOf(app) + SECOND];
  try {
    const [a, b] = [windowsOf(tenants, one, destination), windowsOf(products, two, destination)];
    const without = (from, all) => [...new Set(from)].filter((w) => !all.includes(w));
    return [...without(a, b).map((w) => `${id}: the window ${w} holds ${one}, and none like it in the project products holds ${two}: put it there under that name`),
      ...without(b, a).map((w) => `${id}: the window ${w} holds ${two}, and none like it in the project tenants holds ${one}: put it there under that name`)];
  } catch (e) { return [`${id}: ${e.message}`]; }
}
const FENCE = 'the one of the change-over goes on the hub first (step 0): reference/gitops/split/one-application/tenant-fence.yaml';
/**
 * The logins of the releases (ADR 0014) need two Applications. The old tenant chart does not know the fields and renders no file with
 * them, and the fence of the change-over refuses the objects of a login, and the owner's role with it: such a tenant could not even be
 * closed. So also before `apply`, which would have no way back if it stopped halfway.
 */
export function withLists({ files, rows }) {
  const cannot = 'with one Application for each tenant nobody can make the logins of the releases, nor close a tenant that has them'; const why = [];
  for (const t of files.map((f) => parseYaml(f.text))) for (const field of ['logins', 'loginsLeave']) if (Object.hasOwn(t, field)) why.push(`${t.id}: its file has ${field}: ${cannot}`);
  for (const r of rows) if (typeof r.logins !== 'boolean') why.push(`${r.id}: nobody can tell whether it has logins: its row does not say`);
    else if (r.logins) why.push(`${r.id}: its row has logins: ${cannot}`);
  return why;
}
/** The last act of a change-over: tenant-manager may take lists of logins, because a tenant that has one can be closed on this hub. */
export function mayTakeLogins(w) {
  const why = []; const fence = w.policies.find((p) => p.metadata.name === 'tenant-fence')?.spec.variables?.map((v) => v.name) ?? [];
  if (!w.service.productsProject) why.push('tenant-manager has no argocd.productsProject: this hub has one Application for each tenant');
  if (!fence.includes('loginNames') || fence.includes('product')) why.push('the policy tenant-fence is not the one of the end, which knows the logins: reference/gitops/fence/tenant-fence.yaml goes on the hub first');
  return why;
}
/** `back`: after a whole change-over. `back-halfway`: after one that stopped, when nothing is at rest. */
export function preconditions(w, direction) {
  const why = []; const files = w.files.map((f) => ({ ...f, tenant: parseYaml(f.text) }));
  const project = (name) => w.projects.find((p) => p.metadata.name === name);
  for (const { tenant: t } of files) if (Object.hasOwn(t, 'productWaits')) why.push(`${t.id}: its file has productWaits: it is being opened, wait until it is ready`);
  // A service with one Application for each tenant does not start on such a row. No file has to show it.
  for (const r of w.rows) if (r.waits) why.push(`${r.id}: its row has product_waits: its product is being opened, or its tier changes; wait until it is ready`);
  why.push(...withLists(w));
  // A service that takes lists would take one while nobody can close its tenant. From halfway it does not run, and starts without them.
  if (direction !== 'back-halfway' && w.service.logins !== false) why.push(w.service.logins === true ? 'tenant-manager takes logins of releases: turn logins.enabled off first' : 'tenant-manager does not know logins.enabled: its new chart and image go first, with the setting off');
  // The fence knows by a variable whether a product may be in the tenant's Application, and by another the marks of the new tenant chart.
  const fence = w.policies.find((p) => p.metadata.name === 'tenant-fence')?.spec.variables?.map((v) => v.name) ?? [];
  if (!fence.includes('product')) why.push(`the policy tenant-fence is not there, or refuses a product in the tenant's Application: ${FENCE}`);
  // Without a kind, an object with the old mark is invisible in that project instead of reported.
  const kinds = project('tenants')?.spec.namespaceResourceWhitelist ?? [];
  for (const { group, kind } of KINDS) if (!kinds.some((k) => k.kind === kind && k.group === group)) why.push(`the project tenants has no ${kind}: the kinds of a product have to be in it, before and on the way back`);
  for (const url of new Set(w.sets.flatMap((s) => s.spec.template.spec.sources.map((x) => x.repoURL)))) if (!project('tenants')?.spec.sourceRepos.includes(url)) why.push(`the project tenants does not have the source ${url}`);
  if (direction === 'back-halfway') return why;

  for (const r of w.rows) if (r.pending) why.push(`${r.id}: a commit of it is still in the outbox of tenant-manager`);
  const first = new Map(w.applications.filter(isFirst).map((a) => [a.metadata.labels['tenant.cad/id'], a]));
  const file = new Map(files.map((f) => [f.tenant.id, f.tenant]));
  for (const { id, state, movePhase, applied, purge } of w.rows.filter((r) => !(CLOSED.has(r.state) && !file.has(r.id)))) {
    if (!['ready', 'suspended'].includes(state) || movePhase) why.push(`${id}: is ${state}${movePhase ? `, phase ${movePhase}` : ''}; every tenant has to be ready or suspended`);
    if (state === 'suspended' && !applied) why.push(`${id}: its suspension is not applied yet`);
    if (purge) why.push(`${id}: its offboarding is approved, a purge may start`);
    const t = file.get(id);
    if (!t) { why.push(`${id}: has no file in the tenants repository`); continue; }
    for (const field of ['move', 'rehearsal', 'accepting']) if (Object.hasOwn(t, field)) why.push(`${id}: its file has ${field}`);
    if (t.lifecycle === 'purge') why.push(`${id}: its file has lifecycle purge`);
    if (!first.has(id)) why.push(`${id}: has no Application`);
  }
  why.push(...settled(w.applications));
  for (const a of w.applications) if (/^tenant-.*--rehearsal$/.test(nameOf(a))) why.push(`${nameOf(a)}: a rehearsal is under way`);
  if (direction === 'back') return why;

  for (const a of w.applications) if (nameOf(a).endsWith(SECOND)) why.push(`${nameOf(a)}: there already`);
  if (fence.includes('product') && !fence.includes('outlives')) why.push(`the policy tenant-fence refuses what the new tenant chart makes: ${FENCE}`);
  if (!w.policies.some((p) => p.metadata.name === 'product-fence')) why.push('there is no policy product-fence: reference/gitops/fence/product-fence.yaml');
  for (const [, a] of first) why.push(...windowsDiffer(a, project('tenants'), project('products')));
  if (!project('products')) why.push('there is no project products');
  for (const name of new Set(['tenants', 'products', ...w.applications.map((a) => a.spec.project)])) if (project(name) && !project(name).spec.destinationServiceAccounts?.length) why.push(`the project ${name} has no destinationServiceAccounts: with impersonation on it does not sync`);
  for (const k of ['enabled', 'enforced']) if (w.settings[`application.sync.impersonation.${k}`] !== 'true') why.push(`argocd-cm: impersonation is not ${k}`);
  for (const [, a] of first) for (const kind of ['ServiceAccount', 'RoleBinding']) {
    const ns = a.spec.destination.namespace; const o = w.accounts.find((x) => x.kind === kind && x.metadata.namespace === ns && x.metadata.name === 'product-deployer');
    if (!o) why.push(`${ns}: no ${kind} product-deployer: the tenant chart that makes it has to be synced first`);
    else if (!MARKS.every((m) => (o.metadata.annotations?.['argocd.argoproj.io/sync-options'] ?? '').split(',').includes(m))) why.push(`${ns}: the ${kind} product-deployer does not have the marks ${MARKS.join(', ')}`);
  }
  // An older service does not know the setting, and would be started with half of the new layout.
  if (w.service.productsProject === null) why.push('tenant-manager does not know argocd.productsProject: its new chart and image go first, with the setting empty');
  else if (w.service.productsProject !== '') why.push(`tenant-manager has argocd.productsProject "${w.service.productsProject}" already`);
  // Without the placeholder that fails beside a release, the first of the two guards of a tier change is missing, and nothing says so.
  if (!w.registry) why.push('the placeholder is not in the registry in its new version');
  else {
    if (w.service.placeholder !== w.registry) why.push(`the placeholder of tenant-manager is ${w.service.placeholder || 'not set'}, the registry's new one is ${w.registry}`);
    for (const s of w.sets) for (const x of s.spec.template.spec.sources) if (x.helm?.releaseName === 'product' && !x.targetRevision.includes(w.registry)) why.push(`the placeholder of ${s.metadata.name} is not the registry's new one, ${w.registry}`);
  }
  return why;
}

// --- the list beforehand -------------------------------------------------------------------------------------------------
const run = (command, args, options = {}) => execFileSync(command, args, { encoding: 'utf8', stdio: ['pipe', 'pipe', 'pipe'], maxBuffer: 1 << 28, ...options });
/**
 * Who renders what, from the charts themselves, for an Application with both: with the sources, the parameters and the
 * order of values that the Application has. `repos`: a clone for each address; `charts`: where readChart finds a digest.
 */
export async function renderedView(app, { repos, charts }) {
  const tmp = mkdtempSync(join(tmpdir(), 'split-')); const { sources, destination: { namespace } } = app.spec;
  try {
    const dirs = sources.map((s, i) => {
      if (s.repoURL.startsWith('oci:')) return null;
      const dir = repos[s.repoURL]; if (!dir) throw new Error(`${nameOf(app)}: no clone of ${s.repoURL}`);
      if (run('git', ['-C', dir, 'rev-parse', 'HEAD']).trim() !== app.status.sync.revisions[i]) throw new Error(`${nameOf(app)}: ${s.repoURL} has moved on since Argo CD compared it: wait, then again`);
      return dir;
    });
    const refs = Object.fromEntries(sources.flatMap((s, i) => (s.ref ? [[s.ref, dirs[i]]] : [])));
    const render = async (releaseName) => {
      const i = sources.findIndex((s) => s.helm?.releaseName === releaseName); if (i < 0) throw new Error(`${nameOf(app)}: no source with the release name ${releaseName}`);
      const { path, helm, targetRevision } = sources[i]; let chart = dirs[i] && join(dirs[i], path);
      if (!chart) { run('tar', ['-xzf', '-', '-C', tmp], { input: await readChart(charts, targetRevision) }); chart = join(tmp, 'product'); }
      const args = ['template', releaseName, chart, '--namespace', namespace];
      for (const f of helm.valueFiles ?? []) {
        const [, ref, rest] = /^\$([^/]+)\/(.*)$/.exec(f) ?? []; const file = ref ? join(refs[ref], rest) : join(chart, f);
        let there = true; try { readFileSync(file); } catch { there = false; }
        if (there) args.push('-f', file); else if (!helm.ignoreMissingValueFiles) throw new Error(`${nameOf(app)}: ${f} is missing`);
      }
      for (const { name, value, forceString } of helm.parameters ?? []) args.push(forceString ? '--set-string' : '--set', `${name}=${value.replace(/,/g, '\\,')}`);
      return new Set(objects(run('helm', args)).map((o) => keyOf({ group: o.apiVersion.includes('/') ? o.apiVersion.split('/')[0] : '', kind: o.kind, name: o.metadata.name, namespace: o.kind === 'Namespace' ? '' : o.metadata.namespace ?? namespace })));
    };
    return { ...base(app), platform: await render('tenant'), product: await render('product') };
  } finally { rmSync(tmp, { recursive: true, force: true }); }
}

// --- command line --------------------------------------------------------------------------------------------------------
async function main([command, ...args]) {
  const json = (path) => JSON.parse(readFileSync(path, 'utf8'));
  const of = (dir) => (name) => { const x = json(join(dir, `${name}.json`)); return x.items ?? x; };
  const no = (reasons) => { if (!reasons.length) return; for (const r of reasons) console.error(`  ${r}`); process.exitCode = 1; };
  const write = (dir, name, { changes, stops }) => { if (stops.length) return no(stops); writeFileSync(join(dir, name), `${JSON.stringify(changes, null, 2)}\n`); return undefined; };
  switch (command) {
    case 'preconditions': {
      const get = of(args[1]); const folder = join(args[1], 'tenants', 'tenants'); const rule = { lists: withLists, logins: mayTakeLogins }[args[0]] ?? preconditions;
      return no(rule({ ...Object.fromEntries(['rows', 'applications', 'projects', 'sets', 'accounts', 'service', 'policies'].map((k) => [k, get(k)])), settings: get('settings').data ?? {}, registry: get('service').registry,
        files: readdirSync(folder).filter((f) => f.endsWith('.yaml')).map((f) => ({ path: `tenants/${f}`, text: readFileSync(join(folder, f), 'utf8') })) }, args[0]));
    }
    case 'offline': {
      const get = of(args[0]); const apps = get('applications').filter(isFirst);
      const repos = Object.fromEntries(apps.flatMap((a) => a.spec.sources.map((s) => s.repoURL)).filter((u) => !u.startsWith('oci:')).map((u) => [u, join(args[0], /([^/]+?)(\.git)?$/.exec(u)[1])]));
      const views = []; for (const a of apps) views.push(await renderedView(a, { repos, charts: args[1] }));
      return write(args[0], 'plan.json', plan(views, get('living')));
    }
    case 'compared': return no(compared(of(args[1])('applications'), args[0]));
    case 'list': {
      const get = of(args[1]); const apps = get('applications'); const firsts = apps.filter(isFirst);
      if (args[0] === 'back') return write(args[1], 'now.json', back(firsts.map(base), get('living')));
      return write(args[1], 'now.json', plan(firsts.map((a) => view(a, apps.find((x) => nameOf(x) === nameOf(a) + SECOND))), get('living')));
    }
    case 'same': return no(differs(json(args[0]), of(args[1])('now')));
    case 'show': for (const c of json(args[0])) console.log(`  ${c.tenant}: ${c.kind} ${c.namespace}/${c.name}, uid ${c.uid}: ${c.from.split(':')[0]} -> ${c.to.split(':')[0]}`); return undefined;
    case 'patches': for (const c of json(args[0])) console.log([c.resource, c.namespace, c.name, JSON.stringify(patchOf(c))].join('\t')); return undefined;
    case 'again': {
      const c = json(args[0])[Number(args[1])]; const o = alive(json(args[2]));
      if (o.uid !== c.uid || ![c.from, c.to].includes(`${o.app}:${o.key}`)) return no([`${c.from}: another object, or another mark, than in the list`]);
      return console.log(JSON.stringify(patchOf({ ...c, resourceVersion: o.resourceVersion })));
    }
    case 'settled': return no(settled(of(args[0])('applications'), args[1] ? Object.fromEntries((json(args[1]).items).map((a) => [nameOf(a), a.status?.reconciledAt])) : {}));
    case 'pods': return console.log(running(of(args[0])('pods')).join('\n'));
    default: return no([`plan.mjs: unknown command ${command}`]);
  }
}
if (process.argv[1] === fileURLToPath(import.meta.url)) await main(process.argv.slice(2)).catch((e) => { console.error(`  ${e.message}`); process.exitCode = 1; });
