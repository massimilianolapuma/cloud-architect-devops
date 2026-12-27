// The four checks of a copy of OpenBao against a server that has each fault, one at a time.
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { PARTS, check, transit, revokeOthers } from './openbao-copy.mjs';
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

const T = (id, state = 'ready', generation = 1, more = {}) => ({ id, state, generation, logins: null, loginsLeave: null, ...more });
/** What the registry of the same moment says, and what the archive kept outside. */
const world = async (more = {}) => ({ versionsStored: 4, transit: await outside(), known: [T('acme'), T('globex')], registry: [T('acme'), T('globex')], ...more });
test('a whole copy: everything read, nothing wrong', async () => {
  const r = await check(server().bao, await world());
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
  assert.match(judge(await check(server(change).bao, await world({ versionsStored: stored }))).join(' | '), said);
});
test('the report names no value', async () => {
  const { bao } = server((s) => { s.kv['platform/key'][2] = 'VERY-SECRET'; });
  assert.ok(!JSON.stringify(await check(bao, await world())).includes('VERY-SECRET'));
});
test('every token but the caller\'s is revoked', async () => {
  const { bao, s } = server(); assert.deepEqual(await revokeOthers(bao), { revoked: 2, left: 0 }); assert.deepEqual(Object.keys(s.tokens), ['self']);
});

const without = (id) => (s) => { delete s.keys[`tenant-${id}`]; delete s.kv[`tenants/tenant-${id}/db`]; };
const verdict = async (change, more) => judge(await check(server(change).bao, await world(more))).join(' | ');
test('a tenant purged between the archive and the loss: its key is missing rightly', async () => {
  const r = await check(server(without('globex')).bao, await world({ versionsStored: 3, registry: [T('acme'), T('globex', 'deleted')] }));
  assert.deepEqual(judge(r), []); assert.equal(r.purgedSince, 1);
  assert.match(await verdict(without('globex'), { versionsStored: 3 }), /globex: no key, no credential.*tenant-globex: version 1 is missing/); // the registry calls it ready
});
test('a tenant that the registry calls deleted has nothing left in OpenBao: a purge empties it first', async () => {
  const gone = { registry: [T('acme'), T('globex', 'deleted', 3)] }, halves = [[() => {}, 4, /globex: deleted in the registry, and its key and credential are still in OpenBao.*older than the registry/s], [(s) => { delete s.keys['tenant-globex']; }, 4, /and its credential is still/], [(s) => { delete s.kv['tenants/tenant-globex/db']; }, 3, /and its key is still/]];
  for (const [change, versionsStored, said] of halves) {
    assert.match(await verdict(change, { ...gone, versionsStored }), said);
    assert.match(await verdict(change, { ...gone, versionsStored, known: [T('acme')], transit: { 'transit/tenant-acme': { 1: 1700000001 } } }), said); // not in the archive either
    assert.equal((await check(server(change).bao, await world({ ...gone, versionsStored }))).purgedSince, 0);
  }
});
test('old keys that an earlier recovery left: only a named person lets them pass, for that tenant and generation', async () => {
  const r = await check(server().bao, await world({ registry: [T('acme'), T('globex', 'deleted', 3)] }));
  assert.deepEqual(judge(r, { leftovers: [{ tenant: 'globex', generation: 3, reason: 'x', by: 'Cleo' }] }), []);
  for (const leftovers of [[], undefined, [{ tenant: 'globex', generation: 2 }], [{ tenant: 'acme', generation: 3 }]]) assert.match(judge(r, { incident: 'INC-1', leftovers })[0], /rebuild\.sh INC-1 leftover globex 3 <reason>/);
});
test('a tenant of the archive that the registry does not know is refused', async () => {
  assert.match(await verdict(without('globex'), { versionsStored: 3, registry: [T('acme')] }), /tenant-globex: .*not in the registry/);
  assert.match(await verdict(() => {}, { registry: [T('acme')] }), /globex: in OpenBao and not in the registry/);
});
test('an id used again: another key under the same number is right, a missing one is not', async () => {
  const again = { registry: [T('acme'), T('globex', 'ready', 2)] }, newKey = (s) => { s.keys['tenant-globex'].keys[1] = 1800000000; };
  const r = await check(server(newKey).bao, await world(again)); assert.deepEqual(judge(r), []); assert.equal(r.otherGeneration, 1);
  assert.match(await verdict((s) => { delete s.keys['tenant-globex']; }, again), /globex: no key/);
  assert.match(await verdict(newKey), /tenant-globex: version 1 is another key/); // the same generation
  assert.match(await verdict(newKey, { ...again, known: [T('acme')] }), /does not say of which generation/);
});
test('every living tenant of the registry has both its parts, also one that came after the archive', async () => {
  const more = (state, x) => ({ registry: [T('acme'), T('globex'), T('initech', state, 1, x)] });
  for (const state of ['ready', 'suspended', 'migrating']) assert.match(await verdict(() => {}, more(state)), /initech: no key, no credential/, state);
  for (const state of ['provisioning', 'failed', 'deleting', 'deleted']) assert.equal(await verdict(() => {}, more(state)), '', state);
  assert.equal(await verdict(() => {}, more('suspended', { dataGone: 'gone' })), ''); // its purge had begun when a recovery held it
  assert.match(await verdict(() => {}, more('asleep')), /initech: the registry calls it 'asleep'/);
});
test('an empty platform passes only when the registry has no living tenant', async () => {
  const empty = (s) => { without('acme')(s); without('globex')(s); }, none = { versionsStored: 2, transit: {}, known: [] };
  assert.equal(await verdict(empty, { ...none, transit: { 'transit/signer': { 1: 'P1' } }, registry: [] }), '');
  assert.match(await verdict(empty, { ...none, registry: [T('acme')] }), /acme: no key, no credential/);
});
test('an archive that lost the key of a tenant on its own list says nothing about that key', async () => {
  const transit = await outside(); delete transit['transit/tenant-globex'];
  assert.match(await verdict(() => {}, { transit }), /tenant-globex: .*on the archive's list, and its key is not in the archive/);
});
test('a list or a registry that was not read is not an empty one', async () => {
  for (const k of ['known', 'registry', 'transit']) for (const bad of [undefined, null, 'x']) await assert.rejects(world({ [k]: bad }).then((w) => check(server().bao, w)), /was not read/, k);
});

// --- moves between hubs (ADR 0018) -----------------------------------------------------------------------------
// A row has what rebuild.sh reads of its move beside the state: copyGone, oldCopy, livedAs (the generation of the life before).
const key = (id, at = 1700000009) => (s) => { s.keys[`tenant-${id}`] = { type: 'aes256-gcm96', latest_version: 1, keys: { 1: at } }; };
const credential = (id) => (s) => { s.kv[`tenants/tenant-${id}/db`] = { 1: 'z' }; };
const pair = (id, n, pub = 'PUB') => (s) => { s.keys[`tenant-${id}--move-${n}`] = { type: 'rsa-4096', latest_version: 1, keys: { 1: { public_key: pub } } }; };
const all = (...changes) => (s) => changes.forEach((c) => c(s));
const withRow = (row, more = {}) => ({ registry: [T('acme'), T('globex'), row], ...more });
test('every state that the registry may hold is one that this check knows', () => {
  const sql = readFileSync(new URL('../control-plane/tenant-manager/src/TenantManager.Api/Registry/schema.sql', import.meta.url), 'utf8');
  const states = [...sql.matchAll(/ADD CONSTRAINT tenants_state_check CHECK \(state IN \(([^)]*)\)\)/g)].at(-1)[1].match(/[a-z]+/g);
  assert.ok(states.includes('departed')); assert.deepEqual(Object.keys(PARTS).sort(), states.sort());
});
test('a hub that a tenant has left can be rebuilt: its key opens the backups that stay, its copy waits for the purge', async () => {
  for (const state of ['departing', 'departed']) {
    assert.equal(await verdict(all(key('left'), credential('left')), withRow(T('left', state), { versionsStored: 5 })), '', state);
    assert.match(await verdict(credential('left'), withRow(T('left', state), { versionsStored: 5 })), /left: no key/, state);
    assert.match(await verdict(key('left'), withRow(T('left', state))), /left: no credential/, state);
  }
  // A return removed the copy and was then given up: the credential was seen gone, the key stays.
  const gone = T('left', 'departed', 1, { copyGone: true });
  assert.equal(await verdict(key('left'), withRow(gone)), '');
  assert.match(await verdict(() => {}, withRow(gone)), /left: no key/);
  assert.match(await verdict(all(key('left'), credential('left')), withRow(gone, { versionsStored: 5 })), /left: departed in the registry without a copy here, and its credential is still in OpenBao/);
  assert.equal(await verdict(() => {}, withRow(T('left', 'departed', 1, { dataGone: 'gone' }))), ''); // as for a suspended one: its purge had begun
});
test('a tenant that arrives has its parts, or not yet; one that had lived here has its key', async () => {
  for (const [change, versionsStored] of [[() => {}, 4], [key('new'), 4], [credential('new'), 5], [all(key('new'), credential('new'), pair('new', 5)), 5]])
    assert.equal(await verdict(change, withRow(T('new', 'arriving', 5), { versionsStored })), '');
  const back = T('back', 'arriving', 5, { livedAs: 2, oldCopy: true });
  assert.equal(await verdict(key('back'), withRow(back)), ''); assert.match(await verdict(() => {}, withRow(back)), /back: no key/);
});
test('a refused arrival leaves its key at most; its credential was seen gone, or its removal goes on', async () => {
  const ended = T('no', 'refused', 5, { oldCopy: false });
  assert.equal(await verdict(() => {}, withRow(ended)), ''); assert.equal(await verdict(key('no'), withRow(ended)), '');
  assert.match(await verdict(credential('no'), withRow(ended, { versionsStored: 5 })), /no: refused in the registry without a copy here, and its credential is still/);
  assert.equal(await verdict(credential('no'), withRow(T('no', 'refused', 5, { oldCopy: true }), { versionsStored: 5 })), '');
  assert.match(await verdict(() => {}, withRow(T('no', 'refused', 5, { oldCopy: false, livedAs: 2 }))), /no: no key/);
});
test('the pair of a move belongs to its tenant: there or gone, and the same one if it is in both', async () => {
  const row = withRow(T('new', 'arriving', 5)), kept = { ...await outside(), 'transit/tenant-new--move-5': { 1: 'PUB' } };
  assert.equal(await verdict(pair('new', 5), row), ''); // made since the archive
  assert.equal(await verdict(() => {}, { ...row, transit: kept }), ''); // gone since
  assert.equal(await verdict(pair('new', 5), { ...row, transit: kept }), '');
  assert.match(await verdict(pair('new', 5, 'OTHER'), { ...row, transit: kept }), /tenant-new--move-5: version 1 is another key/);
  assert.equal(await verdict(pair('acme', 3), {}), ''); // accepted, and its Job has not deleted it yet
  assert.equal((await check(server(pair('new', 5)).bao, await world(row))).tenants, 2); // and it is no tenant of its own
});
test('a pair whose tenant the registry does not know is refused, in the copy and in the archive', async () => {
  assert.match(await verdict(pair('stray', 5), {}), /stray: in OpenBao and not in the registry/);
  assert.match(await verdict(() => {}, { transit: { ...await outside(), 'transit/tenant-stray--move-5': { 1: 'P' } } }), /tenant-stray--move-5: in the archive, and the tenant is not in the registry/);
  // What only looks like one is a name of its own.
  for (const name of ['', 'acme--move-', 'acme--move-05', 'acme--move-x', 'acme--x']) assert.match(await verdict(key(name), {}), new RegExp(`(^|[ ;])${name}: in OpenBao and not in the registry`), name);
});
test('the archive beside a tenant that moves: its key may have gone only if it was never its own here', async () => {
  const kept = { ...await outside(), 'transit/tenant-mv': { 1: 1700000009 } }, at = (was, row, change = () => {}, more = {}) => verdict(change, { registry: [T('acme'), T('globex'), row], known: [T('acme'), T('globex'), was], transit: kept, ...more });
  const both = all(key('mv'), credential('mv'));
  assert.equal(await at(T('mv'), T('mv', 'departed'), both, { versionsStored: 5 }), '');
  assert.match(await at(T('mv'), T('mv', 'departed'), all(key('mv', 1), credential('mv')), { versionsStored: 5 }), /tenant-mv: version 1 is another key/);
  // The key of a refused arrival is deleted by a person, whom the comparison told; another one under its name is not.
  for (const state of ['arriving', 'refused']) assert.equal(await at(T('mv', state, 5), T('mv', state, 5, { oldCopy: false })), '', state);
  assert.match(await at(T('mv', 'refused', 5), T('mv', 'refused', 5, { oldCopy: false }), key('mv', 1)), /tenant-mv: version 1 is another key/);
  // Coming back: the key is still that of the life before, so it is compared, and not taken for one of an id used again.
  const back = T('mv', 'arriving', 5, { livedAs: 1, oldCopy: true });
  assert.equal(await at(T('mv', 'departed', 1), back, key('mv')), '');
  assert.match(await at(T('mv', 'departed', 1), back, key('mv', 1)), /tenant-mv: version 1 is another key/);
  // On the archive's list and not in its table: only where a key has to be.
  assert.match(await verdict(both, { registry: [T('acme'), T('globex'), T('mv', 'departed')], known: [T('acme'), T('globex'), T('mv', 'departed')], versionsStored: 5 }), /tenant-mv: the tenant is on the archive's list, and its key is not/);
  assert.equal(await verdict(() => {}, { registry: [T('acme'), T('globex'), T('mv', 'arriving', 5)], known: [T('acme'), T('globex'), T('mv', 'arriving', 5)] }), '');
});

// --- the logins of the releases (ADR 0014) ---------------------------------------------------------------------
// A row has the two columns of the list: `logins`, or null, and `loginsLeave`, null once it is settled. The Job writes one entry, `logins`, beside `db`.
const entry = (id) => (s) => { s.kv[`tenants/tenant-${id}/logins`] = { 1: 'l' }; };
const listed = (state = 'ready', more = {}) => T('list', state, 1, { logins: ['1.8', '1.7'], loginsLeave: null, ...more });
test('`db` and `logins` are two things: neither stands for the other', async () => {
  for (const state of ['ready', 'suspended', 'departing', 'departed']) {
    assert.equal(await verdict(all(key('list'), credential('list'), entry('list')), withRow(listed(state), { versionsStored: 6 })), '', state);
    assert.match(await verdict(all(key('list'), entry('list')), withRow(listed(state), { versionsStored: 5 })), /list: no credential$/, state);
    assert.match(await verdict(all(key('list'), credential('list')), withRow(listed(state), { versionsStored: 5 })), /list: no entry of logins$/, state);
  }
});
test('an entry of logins has to be there only when the registry has seen the list applied, with a release in it', async () => {
  const both = all(key('list'), credential('list'));
  for (const row of [listed('ready', { loginsLeave: [] }), listed('ready', { loginsLeave: ['1.6'] }), listed('ready', { logins: ['owner'] }), listed('ready', { logins: null }), T('list'), listed('provisioning'), listed('failed'), listed('ready', { dataGone: 'gone' })])
    for (const [change, versionsStored] of [[both, 5], [all(both, entry('list')), 6]]) assert.equal(await verdict(change, withRow(row, { versionsStored })), '', JSON.stringify(row));
});
test('an entry of logins that is left is a leftover, or a copy that should be gone', async () => {
  const r = await check(server(entry('list')).bao, await world(withRow(listed('deleted'), { versionsStored: 5 })));
  assert.deepEqual(r.leftovers, [{ tenant: 'list', generation: 1, parts: ['logins'] }]);
  assert.match(await verdict(all(key('list'), entry('list')), withRow(listed('departed', { copyGone: true }), { versionsStored: 5 })), /list: departed in the registry without a copy here, and its entry of logins is still in OpenBao/);
  assert.match(await verdict(entry('list'), withRow(listed('refused', { oldCopy: false }), { versionsStored: 5 })), /list: refused in the registry without a copy here/);
  // The purge of a tenant of the archive took everything: with its logins left it is not counted as whole.
  assert.equal((await check(server(all(without('globex'), entry('globex'))).bao, await world({ versionsStored: 4, registry: [T('acme'), T('globex', 'deleted')] }))).purgedSince, 0);
});
test('a row that does not say its logins is not a tenant without a list', async () => {
  for (const missing of ['logins', 'loginsLeave']) { const row = listed(); delete row[missing]; await assert.rejects(world(withRow(row)).then((w) => check(server(key('list')).bao, w)), /list: the registry does not say its logins/, missing); }
});
