// Writes the rules of tenant-fence.yaml that follow from the tenant chart: for each platform object, everything
// beside its metadata has to be one of the forms that the chart renders, whole. Nothing is listed as forbidden:
// a field that the chart does not set makes the object unequal. Not so a Role that has more than one form: see `ownSecrets`.
//   node generate.mjs [--check]      --check: fails if the file is not what would be written
import { readFileSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { FILLED, at, group, listed, made, states, tenant, version } from './lib.mjs';

const ID = 'zz-q'; const SERVER = `tenant-${ID}--inc43`;
// Values that differ between clusters: rendered as these words, written as the platform's parameters.
const WORDS = { sharedDatabaseHost: 'host.zz.', sharedCaSecret: 'ca-of-zz', openbaoAddress: 'https://zz.openbao:8200', openbaoCaSecret: 'bao-ca-zz', openbaoCaBundle: 'Q0EtenotYnVuZGxl', postgresImage: 'zz/postgresql:17.0', apiServerCidr: '192.0.2.77/32', apiServerPort: 64321, backupObjectStore: 'store-zz', backupNamespace: 'ns-zz', backupPort: 64322 };
const PLATFORM = {
  sharedDatabase: { host: WORDS.sharedDatabaseHost, caSecret: WORDS.sharedCaSecret }, openbao: { address: WORDS.openbaoAddress, caSecret: WORDS.openbaoCaSecret, caBundle: WORDS.openbaoCaBundle },
  premium: { image: WORDS.postgresImage }, apiServer: { cidr: WORDS.apiServerCidr, port: WORDS.apiServerPort },
};
const STORE = { objectStore: WORDS.backupObjectStore, storeNamespace: WORDS.backupNamespace, storePort: WORDS.backupPort };

// The logins of the releases: rendered with these numbers. A name with one of them is written with the release that the
// object's own name has; in a list there is one for each login, and the policy's variable has those of this tenant.
const RELEASES = ['7001.7002', '7003.7004', '7005.7006', '7007.7008'];
const isLogin = (v) => typeof v === 'string' && RELEASES.some((r) => v === `tenant_${ID.replace('-', '_')}__r_${r.replace('.', '_')}` || v === `tenant-${ID}--r-${r.replace('.', '-')}-db`);

const quote = (s) => `'${s.replaceAll('\\', '\\\\').replaceAll("'", "\\'").replaceAll('\n', '\\n')}'`;
const PARTS = [[SERVER, 'variables.server'], [`tenant_${ID.replace('-', '_')}`, 'variables.db'], [`tenant-${ID}`, 'variables.tenant'], [ID, 'variables.id'],
  ...RELEASES.flatMap((r) => [[r.replace('.', '-'), 'variables.release'], [r.replace('.', '_'), "variables.release.replace('-', '_')"]]),
  ...Object.entries(WORDS).filter(([, v]) => typeof v === 'string').map(([k, v]) => [v, `string(params.data.${k})`])];
function text(s) {
  const found = PARTS.map(([word, name]) => [s.indexOf(word), word, name]).filter(([i]) => i >= 0).sort((a, b) => a[0] - b[0] || b[1].length - a[1].length)[0];
  if (!found) return s === '' ? [] : [quote(s)];
  const [i, word, name] = found;
  return [...text(s.slice(0, i)), name, ...text(s.slice(i + word.length))];
}
export function literal(v) {
  if (typeof v === 'string') return text(v).join(' + ') || "''";
  if (typeof v === 'number') { const p = Object.entries(WORDS).find(([, w]) => w === v); return p ? `int(params.data.${p[0]})` : String(v); }
  if (v === null || typeof v === 'boolean') return String(v);
  if (Array.isArray(v) && v.some(isLogin)) { const rest = v.filter((x) => !isLogin(x)); return `${rest.length ? `${literal(rest)} + ` : ''}variables.loginNames`; }
  if (Array.isArray(v)) return `[${v.map((x) => `dyn(${literal(x)})`).join(', ')}]`;
  return `{${Object.entries(v).sort(([a], [b]) => (a < b ? -1 : 1)).map(([k, x]) => `${text(k).join(' + ')}: dyn(${literal(x)})`).join(', ')}}`;
}

function forms() {
  const found = new Map();
  for (const text of Object.values({ ...states(ID), ...listed(ID, RELEASES) })) for (const backup of [undefined, STORE]) for (const x of tenant(text, { platform: { ...PLATFORM, ...(backup ? { backup } : {}) } })) {
    if (['Job', 'Pod', 'PersistentVolumeClaim'].includes(x.kind)) continue; // numbers in their names and arguments: written by hand
    const o = made(x);
    const place = o.kind === 'Namespace' ? '' : o.metadata.namespace === `tenant-${ID}` ? 'here' : o.metadata.namespace;
    const name = literal(o.metadata.name);
    const body = Object.fromEntries(Object.entries(o).filter(([k]) => !['apiVersion', 'kind', 'metadata', 'status'].includes(k)));
    const key = `${place}|${group(o)}/${o.kind}`;
    if (!found.has(key)) found.set(key, new Map());
    const names = found.get(key);
    if (!names.has(name)) names.set(name, new Map());
    names.get(name).set(literal(body), body);
  }
  return found;
}
const WHERE = { '': "variables.ns == ''", here: 'variables.here', data: 'variables.inData', provisioning: 'variables.inJobs' };
const rule = (expression, message) => `    - expression: >-\n        ${expression.replaceAll('\n', '\n        ')}\n      reason: Forbidden\n      message: "tenant-fence: ${message}"\n`;

export function generated(operator = version('CNPG_VERSION')) {
  if (FILLED.version !== operator) throw new Error(`cnpg-filled.json is of CloudNativePG ${FILLED.version} and versions.sh says ${operator}: on the cluster the fence could refuse every change of a premium server. Make it again: bash reference/gitops/fence/fill-cnpg.sh, then node reference/gitops/fence/generate.mjs, and read what changed`);
  const out = [];
  for (const [key, names] of [...forms()].sort(([a], [b]) => (a < b ? -1 : 1))) {
    const [place, kind] = key.split('|');
    const on = `variables.skipped || !(${WHERE[place]} && variables.kind == ${quote(kind)})`;
    if (kind === 'postgresql.cnpg.io/Cluster') { out.push(cluster(on, names)); continue; }
    if (kind === '/Namespace') continue; // labels only: written by hand
    const top = [...new Set([...names.values()].flatMap((m) => [...m.values()].flatMap(Object.keys)))].sort();
    const one = ([name, bodies]) => merged(bodies) ? `(variables.name == ${name} && variables.ownSecrets)` : `(variables.name == ${name} && (${[...bodies.values()].map((b) => top.map((k) => (k in b ? `object[?${quote(k)}] == optional.of(dyn(${literal(b[k])}))` : `!has(object.${k})`)).join(' && ')).sort().map((b) => `(${b})`).join('\n  || ')}))`;
    // A Role whose content changes under its name: in between Argo CD writes the old rights and the new ones together.
    const merged = (bodies) => place === 'here' && kind === 'rbac.authorization.k8s.io/Role' && bodies.size > 1;
    out.push(rule(`${on} || (object.all(k, k in ${literal(['apiVersion', 'kind', 'metadata', 'status', ...top]).replaceAll(/dyn\(('[^']*')\)/g, '$1')})\n  && (${[...names].sort(([a], [b]) => (a < b ? -1 : 1)).map(one).join('\n  || ')}))`,
      `a ${kind.split('/')[1]} ${{ here: "in the tenant's namespace", data: 'in data', provisioning: 'in provisioning' }[place]} is not one that the tenant chart makes`));
  }
  return out.join('');
}

// The Cluster: CloudNativePG fills in fields when it is made, and Argo CD sends the bootstrap of a living one
// back as it is (RespectIgnoreDifferences). So: made, it is one whole form; changed, each field is as the chart
// has it, or as it was. What is only compared with the old object is the list in README.md.
function cluster(on, names) {
  const specs = [...names].map(([name, bodies]) => [name, [...bodies.values()].map((b) => b.spec)]);
  const whole = specs.map(([name, list]) => `(variables.name == ${name}${name === 'variables.server' ? " && variables.name != variables.tenant" : ''} && (${list.map((s) => `object.spec == ${literal(s)}`).join('\n  || ')}))`).join('\n  || ');
  const SENT = ['instances', 'imageName', 'enableSuperuserAccess', 'storage', 'resources', 'inheritedMetadata'];
  const all = specs.flatMap(([, list]) => list);
  const set = (get) => [...new Set(all.map((s) => literal(get(s))))];
  const parameters = Object.fromEntries(Object.entries(all[0].postgresql.parameters).filter(([k]) => !(k in FILLED.spec.postgresql.parameters)));
  const same = (k) => `object.spec[?'${k}'] == oldObject.spec[?'${k}']`;
  return rule(`${on} || request.operation != 'CREATE' || ${whole}`, "a premium tenant's server is not made as the tenant chart makes it")
    + rule(`${on} || request.operation != 'UPDATE' || (
  ${SENT.map((k) => `object.spec.${k} in [${set((s) => s[k]).map((v) => `dyn(${v})`).join(', ')}]`).join('\n  && ')}
  && (!has(object.spec.plugins) || object.spec.plugins in [${set((s) => s.plugins ?? []).map((v) => `dyn(${v})`).join(', ')}] || ${same('plugins')})
  && object.spec.all(k, k in [${[...SENT, 'plugins', 'postgresql'].map(quote).join(', ')}] || object.spec[?k] == oldObject.spec[?k])
  && oldObject.spec.all(k, k in object.spec)
  && oldObject.spec.postgresql.all(k, k in object.spec.postgresql) && oldObject.spec.postgresql.parameters.all(k, k in object.spec.postgresql.parameters)
  && object.spec.postgresql.all(k, k == 'parameters' || object.spec.postgresql[?k] == oldObject.spec.postgresql[?k])
  && object.spec.postgresql.parameters.all(k, object.spec.postgresql.parameters[?k] == oldObject.spec.postgresql.parameters[?k]
    || (k in ${literal(parameters)} && object.spec.postgresql.parameters[k] == ${literal(parameters)}[k])))`, "a field of a premium tenant's server is neither the tenant chart's nor what it was");
}

const FILE = at('./tenant-fence.yaml'); const BEGIN = '    # BEGIN generated by generate.mjs\n'; const END = '    # END generated\n';
if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const now = readFileSync(FILE, 'utf8'); const [a, b] = [now.indexOf(BEGIN) + BEGIN.length, now.indexOf(END)];
  const next = now.slice(0, a) + generated() + now.slice(b);
  if (process.argv[2] === '--check') { if (next !== now) { console.error('tenant-fence.yaml is not what the tenant chart asks for: node reference/gitops/fence/generate.mjs'); process.exit(1); } } else { writeFileSync(FILE, next); console.log(`${next.length} characters`); }
}
