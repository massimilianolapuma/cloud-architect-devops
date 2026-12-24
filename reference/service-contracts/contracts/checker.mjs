// E1 and our half of E2: compares the contract files of a build with those of the release before and of the last six.
//   A tree is a Map of path to text, as it stands at a release tag. Nothing here reads a file or runs a command.
import matter from 'gray-matter';
import { breaking, problems, unreadable } from './schema.mjs';

const yaml = (text) => matter.engines.yaml.parse(text);
const NAME = '[a-z][a-z0-9-]{0,39}'; const MAJOR = 'v[1-9][0-9]{0,2}';
const FILE = new RegExp(`^components/(${NAME})/contract/(?:(sends)/(${NAME}\\.${MAJOR})\\.json|(accepts)/(${NAME}\\.${NAME}\\.${MAJOR})\\.json|(ignores|calls|openapi)\\.yaml)$`);
const TYPE = new RegExp(`^${NAME}\\.${NAME}\\.${MAJOR}$`);
const BUILD = /^(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})$/;
export const KEEP = 6; // releases whose messages must still be read: after a withdrawal the fleet can hold six (ADR 0009)

/** A tree as contracts: per service what it sends, accepts, ignores, calls and offers; `bad` is what could not be read. */
export function parse(tree) {
  const services = new Map(); const bad = [];
  for (const [path, text] of tree) {
    if (!/^components\/[^/]*\/contract\//.test(path)) continue;
    const m = FILE.exec(path);
    if (!m) { bad.push(`${JSON.stringify(path)}: not the name of a contract file`); continue; }
    const service = m[1]; const kind = m[2] ?? m[4] ?? m[6]; const id = m[2] ? `${service}.${m[3]}` : m[5];
    if (!services.has(service)) services.set(service, { sends: new Map(), accepts: new Map(), ignores: new Set(), calls: [], receives: false });
    const s = services.get(service);
    try {
      if (kind === 'sends' || kind === 'accepts') {
        const schema = JSON.parse(text); const p = problems(schema);
        if (p.length) bad.push(...p.map((x) => `${path}: ${x}`)); else s[kind].set(id, schema);
        if (kind === 'accepts') s.receives = true;
      } else if (kind === 'ignores') {
        s.receives = true;
        for (const t of yaml(text) ?? []) { if (typeof t === 'string' && TYPE.test(t)) s.ignores.add(t); else bad.push(`${path}: ${JSON.stringify(t)} is not the name of a type`); }
      } else if (kind === 'calls') {
        for (const c of yaml(text) ?? []) { if (/^[a-z]+$/.test(c?.method) && typeof c.path === 'string' && typeof c.service === 'string') s.calls.push(c); else bad.push(`${path}: an entry needs service, method and path`); }
      } else {
        const api = yaml(text); const { parts, twice } = nodes(api); s.api = api;
        // oasdiff gets what was read here, written again as JSON: another reader could see something else in the text.
        if (twice) bad.push(`${path}: an alias of YAML, which is not read`); else s.apiText = JSON.stringify(api);
        if (parts.some((x) => Object.hasOwn(x, 'callbacks'))) bad.push(`${path}: has callbacks, which oasdiff does not compare`);
        if (parts.some((x) => Object.hasOwn(x, '$ref') && !(typeof x.$ref === 'string' && x.$ref.startsWith('#/')))) bad.push(`${path}: a $ref leads out of the file, where a change is not seen`);
      }
    } catch (e) { bad.push(`${path}: ${e.message.split('\n')[0]}`); }
  }
  return { services, bad };
}
/** Every object in a document, each once, and whether an alias of YAML names one twice: aliases can multiply without end. */
function nodes(root) {
  const all = new Set(); let twice = false; const see = (x) => { if (x === null || typeof x !== 'object') return; if (all.has(x)) twice = true; all.add(x); };
  see(root); for (const x of all) Object.values(x).forEach(see); return { parts: [...all], twice };
}

/** Which builds to compare with: `previous`, where a tenant can go back to, and `sent`, whose messages can still arrive. */
export function neighbours(manifest, build) {
  for (const b of Object.keys(manifest)) if (!BUILD.test(b)) throw new Error(`${JSON.stringify(b)} is not the name of a build`);
  if (!Object.hasOwn(manifest, build)) throw new Error(`${build} is not in the manifest`);
  const n = (v) => v.split('.').map(Number); const less = (a, b) => { for (const i of [0, 1, 2]) if ((a[i] ?? 0) !== (b[i] ?? 0)) return (a[i] ?? 0) < (b[i] ?? 0); return false; };
  const all = Object.keys(manifest).toSorted((a, b) => (less(n(a), n(b)) ? -1 : 1));
  const release = (b) => manifest[b].release; const mine = all.filter((b) => less(n(b), n(build)));
  const { previous } = manifest[build]; const back = all.filter((b) => release(b) === previous);
  if (previous !== null && !back.length) throw new Error(`${build} goes back to ${previous}, which is not in the manifest`);
  const older = [...new Set(mine.map(release))].filter((r) => r !== release(build)); const six = older.slice(-KEEP);
  if (six.length < KEEP && all.length && manifest[all[0]].previous !== null) throw new Error(`the manifest does not reach back to the last six releases before ${build}`);
  // Earlier builds of the same release are senders too.
  return { previous: back, sent: mine.filter((b) => six.includes(release(b)) || release(b) === release(build)) };
}

function readable(sender, receiver, bad) { // every type that `sender` sends, for every receiver of `receiver`
  for (const [from, s] of sender.c.services) for (const [type, schema] of s.sends) for (const [to, r] of receiver.c.services) {
    if (to === from || !r.receives || r.ignores.has(type)) continue;
    const reads = r.accepts.get(type); const who = `${type}, sent by ${sender.build}, read by ${to} ${receiver.build}`;
    if (!reads) bad.add(`${who}: ${to} neither accepts nor ignores it`);
    else for (const p of unreadable(schema, reads)) bad.add(`${who}: ${p}`);
  }
}
const METHODS = new Set(['get', 'put', 'post', 'delete', 'options', 'head', 'patch', 'trace']); const own = (o, k) => (o && Object.hasOwn(o, k) ? o[k] : undefined);
const offers = (services, { service, method, path }) => METHODS.has(method) && Boolean(own(own(services.get(service)?.api?.paths, path), method));

/** Every reason to refuse the build. `current` is { build, tree }, `previous` and `sent` are lists of the same. */
export function check({ current, previous, sent }) {
  const bad = new Set(); const seen = new Map();
  const read = (x) => { if (!seen.has(x.build)) { const c = parse(x.tree); seen.set(x.build, { build: x.build, c }); for (const b of c.bad) bad.add(`${x.build}: ${b}`); } return seen.get(x.build); };
  const me = read(current); const feeds = new Map();
  readable(me, me, bad);
  for (const x of previous) {
    const p = read(x); readable(me, p, bad);
    for (const [name, was] of p.c.services) {
      const is = me.c.services.get(name);
      if (was.receives && is && !is.receives) bad.add(`${name}: received events in ${x.build} and no longer says what it accepts or ignores`);
      for (const [type, schema] of was.sends) { const now = is?.sends.get(type); if (now) for (const b of breaking(schema, now)) bad.add(`${type}, since ${x.build}: ${b}: this needs a new major version`); }
    }
  }
  for (const x of sent) readable(read(x), me, bad);
  for (const [name, s] of me.c.services) {
    for (const [type, schema] of s.accepts) if (schema['x-feeds'] !== undefined) {
      const key = `${name}: ${schema['x-feeds']} (${type.split('.').at(-1)})`; const fields = (schema.required ?? []).toSorted().join(', ');
      if (!feeds.has(key)) feeds.set(key, [type, fields]);
      else if (feeds.get(key)[1] !== fields) bad.add(`${key} is fed by files that require different fields: ${feeds.get(key)[0]} requires ${feeds.get(key)[1]}; ${type} requires ${fields}`);
    }
    for (const c of s.calls) for (const x of [current, ...previous]) if (!offers(read(x).c.services, c)) bad.add(`${name} calls ${c.method.toUpperCase()} ${c.path} of ${c.service}, which ${x.build} does not offer`);
  }
  return [...bad];
}
