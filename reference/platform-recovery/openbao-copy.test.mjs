// The four checks of a copy of OpenBao against a server that has each fault, one at a time.
import test from 'node:test';
import assert from 'node:assert/strict';
import { check, transit, revokeOthers } from './openbao-copy.mjs';
import { judge } from './rebuild.mjs';

/** A small OpenBao: two tenants, a platform entry with two versions, a Transit key, three tokens. */
function server(change = () => {}) {
  const s = {
    policies: ['default', 'root', 'tenant-credential'], roles: ['provisioner', 'tenant-credential'],
    keys: { signer: { type: 'ed25519', latest_version: 1, keys: { 1: { public_key: 'P1' } } }, 'tenant-acme': { type: 'aes256-gcm96', latest_version: 1, keys: { 1: 1700000001 } }, 'tenant-globex': { type: 'aes256-gcm96', latest_version: 1, keys: { 1: 1700000002 } } },
    kv: { 'platform/key': { 1: 'a', 2: 'b' }, 'tenants/tenant-acme/db': { 1: 'x' }, 'tenants/tenant-globex/db': { 1: 'y' } }, unreadable: [], tokens: { self: true, old: true, orphan: true }, revoked: [],
  };
  change(s);
  const list = (keys) => (keys.length ? { status: 200, body: { data: { keys } } } : { status: 404, body: { errors: [] } });
  const bao = async (method, path, body) => {
    const at = (p) => (path.startsWith(p) ? path.slice(p.length) : null); let x;
    if (path === 'sys/mounts') return { status: 200, body: { data: { 'secret/': { type: 'kv', options: { version: '2' } }, 'transit/': { type: 'transit' }, 'sys/': { type: 'system' } } } };
    if (path === 'auth/token/lookup-self') return { status: 200, body: { data: { accessor: 'self' } } };
    if (path === 'auth/token/accessors') return list(Object.keys(s.tokens));
    if (path === 'auth/token/lookup-accessor') return s.tokens[body.accessor] ? { status: 200, body: { data: {} } } : { status: 403, body: {} };
    if (path === 'auth/token/revoke-accessor') { s.revoked.push(body.accessor); delete s.tokens[body.accessor]; return { status: 204, body: {} }; }
    if (path === 'sys/policies/acl') return list(s.policies);
    if (path === 'auth/kubernetes/role') return list(s.roles);
    if (path === 'transit/keys') return list(Object.keys(s.keys));
    if ((x = at('transit/keys/')) !== null) return { status: 200, body: { data: s.keys[x] } };
    if ((x = at('secret/metadata/')) !== null) {
      if (method === 'LIST') return list([...new Set(Object.keys(s.kv).filter((k) => k.startsWith(x)).map((k) => k.slice(x.length).replace(/\/.*/, '/')))]);
      return { status: 200, body: { data: { versions: Object.fromEntries(Object.keys(s.kv[x]).map((v) => [v, { deletion_time: '', destroyed: false }])) } } };
    }
    if ((x = at('secret/data/')) !== null) { const [k, v] = x.split('?version='); return s.unreadable.includes(k) ? { status: 404, body: {} } : { status: 200, body: { data: { data: { v: s.kv[k][v] } } } }; }
    throw new Error(`not expected: ${method} ${path}`);
  };
  return { bao, s };
}
const outside = async () => transit(server().bao);

test('a whole copy: everything read, nothing wrong', async () => {
  const r = await check(server().bao, { versionsStored: 4, transit: await outside() });
  assert.deepEqual([r.listed, r.read, r.tokens, r.tenants, r.versionsNamed], [3, 3, 3, 2, 4]); assert.deepEqual(judge(r), []);
});
const faults = {
  'a key that is listed and cannot be read': [(s) => s.unreadable.push('tenants/tenant-acme/db'), 4, /1 of 3 keys/],
  'an accessor with no token': [(s) => { s.tokens.orphan = false; }, 4, /1 of 3 tokens/],
  'the policy of all tenants is missing': [(s) => { s.policies = ['default', 'root']; }, 4, /all: no policy/],
  'the sign-in of all tenants is missing': [(s) => { s.roles = ['provisioner']; }, 4, /all: no sign-in/],
  'a tenant without its credential': [(s) => { delete s.kv['tenants/tenant-acme/db']; }, 3, /acme: no credential/],
  'a tenant without its Transit key': [(s) => { delete s.keys['tenant-globex']; }, 4, /globex: no key/],
  'a version that no metadata names': [() => {}, 5, /5 versions are stored, 4 are named/],
  'a signing key with another public key under the same number': [(s) => { s.keys.signer.keys[1].public_key = 'P2'; }, 4, /signer: version 1 is another key/],
  'a version of a key that was lost': [(s) => { s.keys.signer = { type: 'ed25519', latest_version: 0, keys: {} }; }, 4, /signer: version 1 is missing/],
};
for (const [what, [change, stored, said]] of Object.entries(faults)) test(`found: ${what}`, async () => {
  assert.match(judge(await check(server(change).bao, { versionsStored: stored, transit: await outside() })).join(' | '), said);
});
test('the report names no value', async () => {
  const { bao } = server((s) => { s.kv['platform/key'][2] = 'VERY-SECRET'; });
  assert.ok(!JSON.stringify(await check(bao, { versionsStored: 4, transit: {} })).includes('VERY-SECRET'));
});
test('every token but the caller\'s is revoked', async () => {
  const { bao, s } = server(); assert.deepEqual(await revokeOthers(bao), { revoked: 2, left: 0 }); assert.deepEqual(Object.keys(s.tokens), ['self']);
});
