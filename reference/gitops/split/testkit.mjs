// A cluster that is a file, for the test of changeover.sh: `call` stands for kubectl and for the parts of helm that
// reach a cluster. It holds what the script reads and writes, and does at every call what the ApplicationSet controller,
// Argo CD and Kubernetes would: Applications from the sets, comparisons by mark, a sync that prunes where no window
// forbids it. What it leaves out the real test shows (check.sh changeover).
// The test's own server answers for it: a program started for each call of kubectl would be most of the test's time.
import { execFileSync } from 'node:child_process';
import { appendFileSync, readFileSync, renameSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { isDeepStrictEqual } from 'node:util';
import { KINDS, MARK } from './plan.mjs';

/** One call. `as`: kubectl or helm; `dir`: the folder with state.json. {ok, text}: standard output, or standard error. */
export function call(as, dir, args, stdin = '') {
let said = ''; let ok = true;
const file = join(dir, 'state.json'); const s = JSON.parse(readFileSync(file, 'utf8'));
const out = (x) => { said = x === undefined ? '' : typeof x === 'string' ? x : JSON.stringify(x); };
const bad = (why) => { said = `${why}\n`; ok = false; };
const list = (items) => ({ kind: 'List', items });
const keyOf = (o) => `${o.apiVersion.includes('/') ? o.apiVersion.split('/')[0] : ''}/${o.kind}:${o.metadata.namespace}/${o.metadata.name}`;
const did = (line) => appendFileSync(join(dir, 'did'), `${line}\n`);

// --- the controllers -------------------------------------------------------------------------------------------------
function controllers() {
  if (s.replicas['argocd/argocd-applicationset-controller'] > 0) for (const set of Object.values(s.sets)) for (const t of s.tenants.filter((x) => set.metadata.name.endsWith(x.env === 'prod' ? '-prod' : '-nonprod'))) {
    const text = JSON.stringify(set.spec.template).replaceAll('{{ .id }}', t.id).replaceAll('{{ .env }}', t.env).replaceAll('{{ .cluster }}', 'in-cluster').replaceAll('{{ .generation }}', '1').replace(/\{\{ dig[^}]*?(sha256:[0-9a-f]+)[^}]*\}\}/g, (_, none) => t.chart ?? none);
    const { metadata, spec } = JSON.parse(text);
    const app = (s.applications[metadata.name] ??= { metadata: { ...metadata, uid: `app-${s.clock += 1}`, namespace: 'argocd' }, status: {} });
    app.spec = spec; app.owner = set.metadata.name;
  }
  const shutIn = (p) => (s.projects[p].spec.syncWindows ?? []).length > 0;
  for (const app of Object.values(s.applications)) {
    const parts = app.spec.sources.map((x) => x.helm?.releaseName).filter(Boolean); const name = app.metadata.name; const ns = app.spec.destination.namespace;
    const target = s.rendered.filter((r) => r.namespace === ns && parts.includes(r.part)).map((r) => r.key);
    const mine = (o) => o.metadata.annotations?.[MARK] === `${name}:${keyOf(o)}`; const split = (k) => { const [, group, kind, namespace, n] = /^(.*?)\/(.*?):(.*?)\/(.*)$/.exec(k); return { group, kind, namespace, name: n }; };
    const extra = s.objects.filter((o) => mine(o) && !target.includes(keyOf(o)));
    if (extra.length && !shutIn(app.spec.project)) { // the sync that the window held back
      did(`PRUNED ${extra.map(keyOf).join(' ')}`); s.objects = s.objects.filter((o) => !extra.includes(o)); s.pods = s.pods.filter((p) => p.metadata.namespace !== ns); extra.length = 0;
    }
    const shared = s.objects.filter((o) => target.includes(keyOf(o)) && o.metadata.annotations?.[MARK] && !mine(o));
    const lost = target.filter((k) => !s.objects.some((o) => keyOf(o) === k));
    app.status = {
      ...app.status, reconciledAt: String(s.clock += 1), health: { status: 'Healthy' },
      sync: { status: extra.length || shared.length || lost.length ? 'OutOfSync' : 'Synced', revisions: app.spec.sources.map((x) => s.heads[x.repoURL] ?? x.targetRevision), comparedTo: { sources: app.spec.sources } },
      resources: [...target.map((k) => ({ ...split(k), status: 'Synced' })), ...extra.map((o) => ({ ...split(keyOf(o)), status: 'OutOfSync', requiresPruning: true }))],
      conditions: shared.map((o) => ({ type: 'SharedResourceWarning', message: `${keyOf(o)} is part of applications ${o.metadata.annotations[MARK].split(':')[0]} and ${name}` })),
    };
  }
}
const merge = (to, from) => { for (const [k, v] of Object.entries(from)) if (v === null) delete to[k]; else if (typeof v === 'object' && !Array.isArray(v)) merge(to[k] ??= {}, v); else to[k] = v; };

// --- the calls ---------------------------------------------------------------------------------------------------------
function kubectl() {
  if (args[0] === 'config') return bad('no context');
  if (args[0] !== '--context' || args[1] !== 'cad') return bad(`a call without the context: ${args.join(' ')}`);
  let rest = args.slice(2); let ns = '';
  if (rest[0] === '-n') { ns = rest[1]; rest = rest.slice(2); }
  const [verb, what, name] = rest; const value = (flag) => rest[rest.indexOf(flag) + 1];
  if (s.failOn && rest.join(' ').includes(s.failOn)) { s.failOn = null; return bad('the connection was lost'); }
  if (verb === 'port-forward') { out(`Forwarding from 127.0.0.1:${s.port} -> 80\n`); return undefined; }
  if (verb === 'exec') return out(s.rows);
  if (verb === 'rollout') return undefined;
  if (verb === 'scale') { const d = what.split('/')[1]; const n = Number(/--replicas=(\d+)/.exec(rest.join(' '))[1]); s.replicas[`${ns}/${d}`] = n; if (d === 'tenant-manager' && n === 0 && s.late) { s.rows = s.late; delete s.late; } return did(`scale ${d} ${n}${d === 'tenant-manager' ? ` productsProject=${s.release.argocd.productsProject}` : ''}`); }
  if (verb === 'apply') {
    const docs = execFileSync('yq', ['-p=yaml', '-o=json', '-I=0', '.'], { input: stdin, encoding: 'utf8' }).split('\n').filter(Boolean).map((l) => JSON.parse(l)).filter(Boolean).flatMap((d) => d.items ?? [d]);
    for (const d of docs) { if (d.kind !== 'ApplicationSet' || d.status || d.metadata.uid) return bad(`not to be applied: ${d.kind} ${Object.keys(d.metadata)}`); s.sets[d.metadata.name] = { ...d, metadata: { ...d.metadata, uid: `set-${s.clock += 1}`, resourceVersion: '1' }, status: {} }; }
    return did(`apply sets ${docs.map((d) => d.metadata.name).sort().join(' ')}`);
  }
  if (verb === 'annotate') return undefined; // the refresh: every call compares anew
  if (verb === 'get') {
    if (what.startsWith('applications.')) return out(list(Object.values(s.applications)));
    if (what.startsWith('applicationsets.')) return out(list(Object.values(s.sets)));
    if (what.startsWith('appprojects.')) return out(list(Object.values(s.projects)));
    if (what.startsWith('validatingadmissionpolicies.')) return out(list(s.policies));
    if (what === 'configmap') return out({ data: s.settings });
    if (what.startsWith('serviceaccounts,rolebindings')) return out(list(s.accounts));
    if (what === 'pods,jobs') return out(list([...s.pods, ...s.objects.filter((o) => o.kind === 'Job')]));
    if (what === 'pods') return out(s.replicas[Object.keys(s.replicas).find((d) => rest.join(' ').includes(d.split('/')[1]))] > 0 ? 'pod/x' : '');
    if (what === 'deployment') return out({ spec: { replicas: s.replicas[`${ns}/${name}`], template: { spec: { containers: [{ env: [{ name: 'Observer__PlaceholderChart', value: s.placeholder }] }] } } } });
    const kinds = what.split(',').map((r) => KINDS.find((k) => k.resource === r)?.kind); const found = s.objects.filter((o) => kinds.includes(o.kind));
    if (kinds.includes(undefined)) return bad(`get ${what}: not known here`);
    return kinds.length > 1 ? out(list(found)) : out(found.find((o) => o.metadata.namespace === ns && o.metadata.name === name));
  }
  if (verb === 'patch') {
    const p = JSON.parse(value('-p'));
    if (what === 'appproject') { merge(s.projects[name], p); return did(`windows ${name} ${(p.spec.syncWindows ?? []).map((w) => w.kind).join(',') || 'open'}`); }
    if (what === 'application') { merge(s.applications[name], p); return did(`finalizers ${name} ${s.applications[name].metadata.finalizers ?? 'none'}`); }
    const o = s.objects.find((x) => x.kind === KINDS.find((k) => k.resource === what).kind && x.metadata.namespace === ns && x.metadata.name === name);
    if (s.touched?.includes(name)) { s.touched = s.touched.filter((x) => x !== name); o.metadata.resourceVersion = String(s.clock += 1); }
    if (!o || p.metadata.uid !== o.metadata.uid || p.metadata.resourceVersion !== o.metadata.resourceVersion) return bad(`Error from server (Conflict): ${name}`);
    merge(o.metadata, { annotations: p.metadata.annotations }); o.metadata.resourceVersion = String(s.clock += 1);
    return did(`mark ${keyOf(o)} ${o.metadata.annotations[MARK].split(':')[0]}`);
  }
  if (verb === 'delete') {
    if (what.startsWith('applicationset')) { if (!rest.includes('--cascade=orphan')) for (const [k, a] of Object.entries(s.applications)) if (a.owner === name) delete s.applications[k]; delete s.sets[name]; return did(`delete set ${name} ${rest.includes('--cascade=orphan') ? 'orphan' : 'CASCADE'}`); }
    const app = s.applications[name]; if (app.metadata.finalizers?.length) { did(`CASCADE ${name}`); s.objects = s.objects.filter((o) => !o.metadata.annotations?.[MARK]?.startsWith(`${name}:`)); }
    delete s.applications[name]; return did(`delete application ${name}`);
  }
  return bad(`not known here: ${rest.join(' ')}`);
}
function helm() {
  if (args[1] !== 'cad') return bad('a call without the context');
  const rest = args.slice(2);
  if (rest[0] === 'get') return out(s.release);
  if (rest.includes('--help')) return out('--force-conflicts');
  if (rest[0] === 'upgrade') {
    if (s.failOn && rest.join(' ').includes(s.failOn)) { s.failOn = null; return bad('the connection was lost'); }
    const set = (name) => new RegExp(`${name.replace('.', '\\.')}=([^\\s,]*)`).exec(rest.join(' '))?.[1]; const line = []; const [project, logins] = [set('argocd.productsProject'), set('logins.enabled')];
    if (project !== undefined) { s.release.argocd.productsProject = project; line.push(`productsProject=${project}`); }
    if (logins !== undefined && String(s.release.logins?.enabled) !== logins) { s.release.logins = { enabled: logins === 'true' }; line.push(`logins=${logins}`); }
    if (s.release.logins?.enabled && !s.release.argocd.productsProject) return bad('logins.enabled needs argocd.productsProject');
    return did(`helm ${line.join(' ')}`);
  }
  return bad(`not known here: helm ${rest.join(' ')}`);
}
const was = structuredClone(s);
if (as === 'helm') helm(); else kubectl();
// Whole or not at all: the test reads the file while a call may run. A port-forward changes nothing, so it writes nothing.
const save = () => { writeFileSync(`${file}.new`, JSON.stringify(s)); renameSync(`${file}.new`, file); };
if (args.includes('port-forward') && s.failOn === was.failOn) { /* nothing to keep */ } else if (ok || s.failOn !== was.failOn) { controllers(); save(); } else if (!isDeepStrictEqual(s.touched, was.touched)) { save(); }
return { ok, text: said };
}
