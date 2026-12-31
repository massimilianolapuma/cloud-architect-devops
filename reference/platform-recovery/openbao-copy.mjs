#!/usr/bin/env node
// What a person does with a copy of OpenBao that has just been opened, with a root token made for it. The copy
// is not good because it opened: one torn on purpose opened without an error (trial T1).
//   openbao-copy.mjs check <versions stored> <opened archive> <registry>    the four checks. The registry is of the
//       same moment, as [{id, state, generation, dataGone}]: only it can say that a key is missing rightly
//   openbao-copy.mjs transit                                       names, versions and public keys, to keep outside
//   openbao-copy.mjs revoke-others                                 every token that came with the copy
// BAO is the address and BAO_CA_FILE the CA of its certificate (bao_forward of the bootstrap); the token is the first line of standard input. Values are read and never printed.
import { readFileSync } from 'node:fs';
import { request } from 'node:https';

/** Asks OpenBao through the port-forward on 127.0.0.1, and checks certificate and name as in the cluster: this CA and no other. */
export function client(address, caFile, token) {
  const { protocol, hostname, port } = new URL(address);
  if (protocol !== 'https:') throw new Error(`${address} is not https: OpenBao is asked with TLS only`);
  if (!caFile) throw new Error('BAO_CA_FILE is not set: nothing is sent without the CA of OpenBao');
  const ca = readFileSync(caFile, 'utf8');
  if (!ca.includes('BEGIN CERTIFICATE')) throw new Error(`${caFile} holds no CA`);
  return (method, path, body) => new Promise((resolve, reject) => {
    const r = request({ host: '127.0.0.1', port, servername: hostname, ca, rejectUnauthorized: true, method, path: `/v1/${path}`, headers: { host: `${hostname}:${port}`, 'X-Vault-Token': token, 'content-type': 'application/json' }, signal: AbortSignal.timeout(30000) }, async (got) => {
      try { let text = ''; got.setEncoding('utf8'); for await (const c of got) text += c; resolve({ status: got.statusCode, body: text ? JSON.parse(text) : {} }); } catch (e) { reject(e); }
    });
    r.on('error', reject); r.end(body && JSON.stringify(body));
  });
}
const keys = async (bao, path) => { const r = await bao('LIST', path); if (r.status === 404) return []; if (r.status !== 200) throw new Error(`LIST ${path}: ${r.status}`); return r.body.data.keys; };
async function each(items, f, width = 12) { const todo = [...items]; await Promise.all(Array.from({ length: width }, async () => { while (todo.length) await f(todo.shift()); })); }
const mounts = async (bao, type) => {
  const r = await bao('GET', 'sys/mounts'); if (r.status !== 200) throw new Error(`the mounts cannot be read: ${r.status}`);
  return Object.entries(r.body.data).filter(([, m]) => m?.type === type && (type !== 'kv' || m.options?.version === '2')).map(([path]) => path);
};
async function walk(bao, mount, prefix = '') {
  const found = [];
  for (const k of await keys(bao, `${mount}metadata/${prefix}`)) found.push(...(k.endsWith('/') ? await walk(bao, mount, prefix + k) : [prefix + k]));
  return found;
}
/** Each Transit key with its versions: the public key, or for a symmetric one the time it was made. */
export async function transit(bao) {
  const out = {};
  for (const mount of await mounts(bao, 'transit')) await each(await keys(bao, `${mount}keys`), async (name) => {
    const r = await bao('GET', `${mount}keys/${name}`); if (r.status !== 200) throw new Error(`${mount}keys/${name}: ${r.status}`);
    out[`${mount}${name}`] = Object.fromEntries(Object.entries(r.body.data.keys).map(([v, k]) => [v, typeof k === 'object' ? k.public_key || k.creation_time : k]));
  });
  return out;
}
/** What OpenBao has of a tenant in each state of the registry: `must`, `may` or `not`. The states are those of
 *  `tenants_state_check` in schema.sql; a test compares them.
 *
 *  | State                          | Key `tenant-<id>`                     | Credential `tenants/tenant-<id>/db`          |
 *  |--------------------------------|---------------------------------------|----------------------------------------------|
 *  | ready, suspended, migrating    | must                                  | must                                         |
 *  | provisioning, failed, deleting | may: being made, or being deleted     | may                                          |
 *  | deleted                        | not: a purge empties OpenBao first    | not                                          |
 *  | departing                      | must: the tenant is only stopped      | must: a call-off opens it again              |
 *  | departed                       | must: it opens the backups that stay  | must until the purge; not without a copy     |
 *  | arriving                       | may: made after `arrival` is signed;  | may: being made, or that of the old copy     |
 *  |                                | must if it had lived here before      | being removed                                |
 *  | refused                        | may: nothing deletes it but a person; | may while the removal goes on; not once that |
 *  |                                | must if it had lived here before      | was seen gone                                |
 *
 *  `tenants/tenant-<id>/logins`, the logins of the releases (ADR 0014), is a third part. It must be there where the credential must, if the
 *  registry's list names a release and is settled; it is not there where the credential is not. Otherwise it may: a list that
 *  waits has no entry yet, or an old one, and a tenant without a list may have one that a recovery left.
 *
 *  Without its data (`gone`, `unknown`) a purge had begun: what must be there may then be missing. The pair of a move,
 *  `tenant-<id>--move-<generation>`, belongs to its tenant and is there from the preparation to the end of the move. */
const always = (key, credential) => () => ({ key, credential }), lived = (r) => (Number.isInteger(r.livedAs) ? 'must' : 'may');
export const PARTS = {
  ready: always('must', 'must'), suspended: always('must', 'must'), migrating: always('must', 'must'),
  provisioning: always('may', 'may'), failed: always('may', 'may'), deleting: always('may', 'may'),
  deleted: always('not', 'not'),
  departing: always('must', 'must'), departed: (r) => ({ key: 'must', credential: r.copyGone === true ? 'not' : 'must' }),
  arriving: (r) => ({ key: lived(r), credential: 'may' }), refused: (r) => ({ key: lived(r), credential: r.oldCopy === false ? 'not' : 'may' }),
};
const parts = (row) => {
  const p = { ...(PARTS[row.state]?.(row) ?? { key: 'may', credential: 'may' }) };
  const settled = (row.logins ?? []).some((l) => l !== 'owner') && (row.loginsLeave ?? null) === null;
  p.logins = p.credential === 'must' && !settled ? 'may' : p.credential;
  const lost = ['gone', 'unknown'].includes(row.dataGone ?? row.data);
  return Object.fromEntries(Object.entries(p).map(([k, v]) => [k, lost && v === 'must' ? 'may' : v]));
};
const NAMES = { key: 'key', credential: 'credential', logins: 'entry of logins' };
/** Whose a Transit key is: the tenant's own, or the pair of one of its moves; null for a key of the platform. */
const owner = (name) => { const m = /^tenant-([^]*?)(--move-[1-9]\d*)?$/.exec(name); return m && { id: m[1], pair: Boolean(m[2]) }; };
export async function check(bao, { versionsStored, transit: outside, known, registry }) {
  for (const [what, list] of Object.entries({ "the archive's list": known, 'the registry': registry })) if (!Array.isArray(list)) throw new Error(`${what} was not read`);
  if (typeof outside !== 'object' || !outside) throw new Error("the archive's table of Transit keys was not read");
  const r = { listed: 0, read: 0, tokens: 0, tokensBroken: 0, tenants: 0, tenantsWrong: [], versionsNamed: 0, versionsStored, transit: [], transitCompared: 0, living: 0, purgedSince: 0, otherGeneration: 0, leftovers: [] };
  const rows = new Map(registry.map((t) => [t.id, t])), before = new Map(known.map((t) => [t.id, t]));
  const paths = [];
  // 1 and 4: every key that is listed is read, in every version that its metadata names.
  for (const mount of await mounts(bao, 'kv')) for (const path of await walk(bao, mount)) paths.push([mount, path]);
  r.listed = paths.length;
  await each(paths, async ([mount, path]) => {
    const meta = await bao('GET', `${mount}metadata/${path}`); let whole = meta.status === 200;
    for (const [v, m] of Object.entries(meta.body?.data?.versions ?? {})) {
      if (!m.destroyed) r.versionsNamed++;
      if (!m.destroyed && !m.deletion_time && (await bao('GET', `${mount}data/${path}?version=${v}`)).body?.data?.data == null) whole = false;
    }
    if (whole) r.read++;
  });
  // 2: every accessor has its token.
  const accessors = await keys(bao, 'auth/token/accessors'); r.tokens = accessors.length;
  await each(accessors, async (accessor) => { if ((await bao('POST', 'auth/token/lookup-accessor', { accessor })).status !== 200) r.tokensBroken++; });
  // 3: every living tenant of the registry has both its parts, and OpenBao knows nobody that the registry does not.
  const now = await transit(bao);
  const owners = Object.keys(now).map((n) => owner(n.split('/').at(-1))).filter(Boolean);
  const has = {
    key: new Set(owners.filter((o) => !o.pair).map((o) => o.id)),
    credential: new Set(paths.map(([, p]) => p.match(/^tenants\/tenant-([^/]+)\/db$/)?.[1]).filter(Boolean)),
    logins: new Set(paths.map(([, p]) => p.match(/^tenants\/tenant-([^/]+)\/logins$/)?.[1]).filter(Boolean)),
  };
  const tenants = new Set(Object.values(has).flatMap((s) => [...s])); r.tenants = tenants.size;
  for (const t of [...new Set([...tenants, ...owners.map((o) => o.id)])].sort()) if (!rows.has(t)) r.tenantsWrong.push(`${t}: in OpenBao and not in the registry of the same moment`);
  for (const row of registry) {
    if (row.logins === undefined || row.loginsLeave === undefined) throw new Error(`${row.id}: the registry does not say its logins`); // null is none, and a backup from before the columns says null
    if (!Object.hasOwn(PARTS, row.state)) r.tenantsWrong.push(`${row.id}: the registry calls it '${row.state}'`);
    // A purge takes both parts out of OpenBao before the registry says deleted. The judge decides what one that is left means.
    const left = Object.entries(has).filter(([, ids]) => ids.has(row.id)).map(([part]) => part), want = parts(row);
    if (row.state === 'deleted' && left.length) r.leftovers.push({ tenant: row.id, generation: row.generation, parts: left });
    else for (const part of left) if (want[part] === 'not') r.tenantsWrong.push(`${row.id}: ${row.state} in the registry without a copy here, and its ${NAMES[part]} is still in OpenBao`);
    if (want.key === 'must' && want.credential === 'must') r.living++;
    const missing = Object.entries(has).filter(([part, ids]) => want[part] === 'must' && !ids.has(row.id)).map(([part]) => `no ${NAMES[part]}`);
    if (missing.length) r.tenantsWrong.push(`${row.id}: ${missing.join(', ')}`);
  }
  // Who may read it hangs on one policy and one role, the same for all.
  if (tenants.size || r.living) {
    if (!(await keys(bao, 'sys/policies/acl')).includes('tenant-credential')) r.tenantsWrong.push('all: no policy');
    if (!(await keys(bao, 'auth/kubernetes/role')).includes('tenant-credential')) r.tenantsWrong.push('all: no sign-in');
  }
  // The Transit keys against what was kept outside: the same number may be another key. The archive is of another
  // hour than the copy, so a tenant's key is judged by what the registry says has become of the tenant.
  for (const [name, versions] of Object.entries(outside)) {
    const key = name.split('/').at(-1), of = owner(key), id = of?.id;
    if (of) {
      const row = rows.get(id), was = before.get(id);
      if (!row) { r.transit.push(`${key}: in the archive, and the tenant is not in the registry. If the archive is younger than the moment, name a later moment or an older archive`); continue; }
      // The pair of a move: deleted when that ended. Its name has the generation, so it is never made again.
      if (of.pair && now[name] === undefined) continue;
      if (!of.pair && row.state === 'deleted') { if (!Object.values(has).some((ids) => ids.has(id))) r.purgedSince++; continue; }
      // Being purged; or of an arrival, whose key a person deletes after a refusal.
      if (row.state === 'deleting' && now[name] === undefined) continue;
      if (['arriving', 'refused'].includes(row.state) && parts(row).key !== 'must' && now[name] === undefined) continue;
      if (!of.pair && (!Number.isInteger(was?.generation) || !Number.isInteger(row.generation))) { r.transit.push(`${key}: the archive's list does not say of which generation its key is`); continue; }
      // The id was used again: the archive holds the key of the other one. That the current one is there: check 3.
      // One that is coming back still has the key of the life before.
      if (!of.pair && was.generation !== row.generation && was.generation !== row.livedAs) { r.otherGeneration++; continue; }
    }
    for (const [v, k] of Object.entries(versions)) {
      r.transitCompared++;
      if (now[name]?.[v] === undefined) r.transit.push(`${key}: version ${v} is missing`);
      else if (now[name][v] !== k) r.transit.push(`${key}: version ${v} is another key`);
    }
  }
  const kept = new Set(Object.keys(outside).map((n) => n.split('/').at(-1)));
  for (const t of known) if (parts(t).key === 'must' && !kept.has(`tenant-${t.id}`)) r.transit.push(`tenant-${t.id}: the tenant is on the archive's list, and its key is not in the archive`);
  return r;
}
export async function revokeOthers(bao) {
  const self = (await bao('GET', 'auth/token/lookup-self')).body.data.accessor; let revoked = 0;
  for (const accessor of await keys(bao, 'auth/token/accessors')) if (accessor !== self) {
    const { status } = await bao('POST', 'auth/token/revoke-accessor', { accessor });
    if (status === 204 || status === 200) revoked++;
  }
  return { revoked, left: (await keys(bao, 'auth/token/accessors')).filter((a) => a !== self).length };
}

if (process.argv[1]?.endsWith('/openbao-copy.mjs')) {
  const token = readFileSync(0, 'utf8').split('\n')[0], [what, stored, archive, registry] = process.argv.slice(2), json = (file) => JSON.parse(readFileSync(file, 'utf8'));
  const bao = client(process.env.BAO, process.env.BAO_CA_FILE, token);
  const run = { check: () => check(bao, { versionsStored: Number(stored), transit: json(`${archive}/transit.json`), known: json(`${archive}/known-list.json`).tenants, registry: json(registry) }), transit: () => transit(bao), 'revoke-others': () => revokeOthers(bao) }[what];
  if (!run) { console.error('usage: openbao-copy.mjs check|transit|revoke-others'); process.exit(2); }
  run().then((r) => console.log(JSON.stringify(r)), (e) => { console.error(e.message); process.exit(1); });
}
