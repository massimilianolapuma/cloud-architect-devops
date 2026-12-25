#!/usr/bin/env node
// What a person does with a copy of OpenBao that has just been opened, with a root token made for it. The copy
// is not good because it opened: one torn on purpose opened without an error (trial T1).
//   openbao-copy.mjs check <versions stored> <file with the Transit keys kept outside>    the four checks
//   openbao-copy.mjs transit                                       names, versions and public keys, to keep outside
//   openbao-copy.mjs revoke-others                                 every token that came with the copy
// BAO is the address; the token is the first line of standard input. Values are read and never printed.
import { readFileSync } from 'node:fs';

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
export async function check(bao, { versionsStored, transit: outside }) {
  const r = { listed: 0, read: 0, tokens: 0, tokensBroken: 0, tenants: 0, tenantsWrong: [], versionsNamed: 0, versionsStored, transit: [], transitCompared: 0 };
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
  // 3: a tenant has all its parts, or none.
  const now = await transit(bao);
  const parts = {
    key: new Set(Object.keys(now).map((n) => n.split('/').at(-1)).filter((n) => n.startsWith('tenant-')).map((n) => n.slice(7))),
    credential: new Set(paths.map(([, p]) => p.match(/^tenants\/tenant-([^/]+)\//)?.[1]).filter(Boolean)),
  };
  const tenants = new Set(Object.values(parts).flatMap((s) => [...s])); r.tenants = tenants.size;
  for (const t of [...tenants].sort()) for (const [part, has] of Object.entries(parts)) if (!has.has(t)) r.tenantsWrong.push(`${t}: no ${part}`);
  // Who may read it hangs on one policy and one role, the same for all.
  if (tenants.size) {
    if (!(await keys(bao, 'sys/policies/acl')).includes('tenant-credential')) r.tenantsWrong.push('all: no policy');
    if (!(await keys(bao, 'auth/kubernetes/role')).includes('tenant-credential')) r.tenantsWrong.push('all: no sign-in');
  }
  // The Transit keys against what was kept outside: the same number may be another key.
  for (const [name, versions] of Object.entries(outside)) for (const [v, k] of Object.entries(versions)) {
    r.transitCompared++;
    if (now[name]?.[v] === undefined) r.transit.push(`${name.split('/').at(-1)}: version ${v} is missing`);
    else if (now[name][v] !== k) r.transit.push(`${name.split('/').at(-1)}: version ${v} is another key`);
  }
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
  const token = readFileSync(0, 'utf8').split('\n')[0], [what, stored, file] = process.argv.slice(2);
  const bao = async (method, path, body) => {
    const r = await fetch(`${process.env.BAO}/v1/${path}`, { method, headers: { 'X-Vault-Token': token, 'content-type': 'application/json' }, body: body && JSON.stringify(body), signal: AbortSignal.timeout(30000) });
    const text = await r.text(); return { status: r.status, body: text ? JSON.parse(text) : {} };
  };
  const run = { check: () => check(bao, { versionsStored: Number(stored), transit: JSON.parse(readFileSync(file, 'utf8')) }), transit: () => transit(bao), 'revoke-others': () => revokeOthers(bao) }[what];
  if (!run) { console.error('usage: openbao-copy.mjs check|transit|revoke-others'); process.exit(2); }
  run().then((r) => console.log(JSON.stringify(r)), (e) => { console.error(e.message); process.exit(1); });
}
