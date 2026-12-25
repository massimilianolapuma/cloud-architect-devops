#!/usr/bin/env node
// The backup store, as each of its users, from outside the cluster: the store has to answer while there is none.
//   s3.mjs <user> <command> [arguments]      what an object holds comes and goes on standard input and output
// STORE_URL and STORE_DIR (ca.crt; <user>.json with ak and sk; keys/<server>, 32 bytes in base64) say where.
//   setup                         buckets with their lock (and `scratch` without one), the lasting users and what each may do (as root)
//   put <bucket> <key>            a new object; refused if the name is taken
//   replace <bucket> <key>        the same without asking for that: what an attacker or a mistake would send
//   get <bucket> <key> [version]  ends with 4 when there is none
//   list <bucket> <prefix>        names, one a line
//   versions <bucket> <prefix>    one JSON line for each version, oldest first, with its lock
//   remove <bucket> <key> <version>
//   newest <server>               JSON: the newest complete base backup of a server, its folder and its newest log file
//   lend <name> <server>          a user that reads one server's folder; its keys as JSON (as root)
//   take-back <name>              that user is gone (as root)
import { createHash, createHmac, randomBytes } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { request } from 'node:https';

const sha = (b) => createHash('sha256').update(b).digest('hex');
const mac = (k, s) => createHmac('sha256', k).update(s).digest();
const enc = (s) => encodeURIComponent(s).replace(/[!'()*]/g, (c) => `%${c.charCodeAt(0).toString(16).toUpperCase()}`);

/** The headers of a signed request (Signature Version 4, service s3). */
export function sign({ method, url, headers, body, ak, sk, at = new Date(), region = 'us-east-1' }) {
  const time = at.toISOString().replace(/[-:]|\.\d{3}/g, ''), day = time.slice(0, 8), scope = `${day}/${region}/s3/aws4_request`;
  const all = { ...headers, host: url.host, 'x-amz-content-sha256': sha(body), 'x-amz-date': time };
  const names = Object.keys(all).map((n) => n.toLowerCase()).sort();
  const low = Object.fromEntries(Object.entries(all).map(([n, v]) => [n.toLowerCase(), String(v).trim()]));
  const query = [...url.searchParams].map(([k, v]) => `${enc(k)}=${enc(v)}`).sort().join('&');
  const canonical = [method, url.pathname, query, ...names.map((n) => `${n}:${low[n]}`), '', names.join(';'), low['x-amz-content-sha256']].join('\n');
  const key = ['s3', 'aws4_request'].reduce(mac, mac(mac(`AWS4${sk}`, day), region));
  const signature = createHmac('sha256', key).update(['AWS4-HMAC-SHA256', time, scope, sha(canonical)].join('\n')).digest('hex');
  return { ...low, authorization: `AWS4-HMAC-SHA256 Credential=${ak}/${scope}, SignedHeaders=${names.join(';')}, Signature=${signature}` };
}
const unescape = (s) => s.replace(/&(lt|gt|quot|apos|amp|#(\d+));/g, (_, n, d) => (d ? String.fromCharCode(d) : { lt: '<', gt: '>', quot: '"', apos: "'", amp: '&' }[n]));
/** Every <name> of an answer, as an object of its simple children. */
export const elements = (xml, name) => [...xml.matchAll(new RegExp(`<${name}>(.*?)</${name}>`, 'gs'))]
  .map((m) => Object.fromEntries([...m[1].matchAll(/<(\w+)>([^<]*)<\/\1>/g)].map((c) => [c[1], unescape(c[2])])));

const READ = ['s3:GetObject'], WRITE = ['s3:GetObject', 's3:PutObject', 's3:AbortMultipartUpload', 's3:ListMultipartUploadParts'];
/** A policy: what one user may do in a folder of a bucket. Nobody may delete, shorten a lock or read an old version. */
export function grant(rules) {
  const Statement = [];
  for (const { bucket, prefix = '', rights, list } of rules) {
    const arn = `arn:aws:s3:::${bucket}`;
    if (list === 'bucket') Statement.push({ Effect: 'Allow', Action: ['s3:ListBucket', 's3:GetBucketLocation', 's3:ListBucketMultipartUploads'], Resource: [arn] });
    if (list === 'versions') Statement.push({ Effect: 'Allow', Action: ['s3:ListBucket', 's3:ListBucketVersions', 's3:GetBucketLocation'], Resource: [arn] });
    if (list === 'prefix') {
      Statement.push({ Effect: 'Allow', Action: ['s3:GetBucketLocation'], Resource: [arn] });
      Statement.push({ Effect: 'Allow', Action: ['s3:ListBucket'], Resource: [arn], Condition: { StringLike: { 's3:prefix': [`${prefix}*`] } } });
    }
    Statement.push({ Effect: 'Allow', Action: rights, Resource: [`${arn}/${prefix}*`] });
  }
  return JSON.stringify({ Version: '2012-10-17', Statement });
}
const SERVERS = ['registry', 'openbao-db', 'shared'];
const LOCK_DAYS = 1; // the shortest that a bucket's rule takes; the store goes with down.sh
// A server that archives needs to see the bucket: barman-cloud-check-wal-archive asks for the bucket itself.
export const USERS = {
  ...Object.fromEntries(SERVERS.map((s) => [s, [{ bucket: 'backup', prefix: `${s}/`, rights: WRITE, list: 'bucket' }]])),
  archiver: [{ bucket: 'archive', rights: ['s3:PutObject'] }],
  // Of a name it has to see every version: the first one counts.
  opener: [{ bucket: 'archive', rights: ['s3:GetObject', 's3:GetObjectVersion', 's3:GetObjectRetention'], list: 'versions' }],
  incidents: [{ bucket: 'evidence', prefix: 'incidents/', rights: ['s3:GetObject', 's3:PutObject'], list: 'prefix' }],
};

const env = (n) => process.env[n] || fail(`${n} is not set`);
function fail(why, code = 1) { console.error(why); process.exit(code); }
const cred = (user) => JSON.parse(readFileSync(`${env('STORE_DIR')}/${user}.json`, 'utf8'));
const input = () => readFileSync(0);

function call(user, method, path, { query = {}, headers = {}, body = Buffer.alloc(0), ok = true } = {}) {
  const url = new URL(env('STORE_URL') + path.split('/').map(enc).join('/'));
  for (const [k, v] of Object.entries(query)) url.searchParams.set(k, v);
  const { ak, sk } = typeof user === 'string' ? cred(user) : user;
  return new Promise((done, broken) => {
    const r = request(url, { method, ca: readFileSync(`${env('STORE_DIR')}/ca.crt`), timeout: 30000, headers: { ...sign({ method, url, headers, body, ak, sk }), 'content-length': body.length } }, (a) => {
      const parts = []; a.on('data', (p) => parts.push(p));
      a.on('end', () => {
        const data = Buffer.concat(parts), code = a.statusCode;
        if (ok && code >= 300) broken(Object.assign(new Error(`${method} ${path}: ${code} ${elements(data.toString(), 'Error')[0]?.Code ?? data.toString().slice(0, 120)}`), { code }));
        else done({ code, data, text: data.toString(), headers: a.headers });
      });
    });
    r.on('timeout', () => r.destroy(new Error('the store does not answer'))); r.on('error', broken); r.end(body);
  });
}
const why = (a) => elements(a.text, 'Error')[0]?.Code ?? a.code;
const admin = (method, path, query, body) => call('root', method, `/rustfs/admin/v3/${path}`, { query, body: body && Buffer.from(body) });
async function pages(user, bucket, query, each) {
  let more = {};
  do {
    const { text } = await call(user, 'GET', `/${bucket}`, { query: { ...query, ...more } });
    each(text);
    const tag = (n) => text.match(new RegExp(`<${n}>([^<]*)</${n}>`))?.[1];
    more = tag('IsTruncated') === 'true' ? (query.versions === undefined ? { 'continuation-token': tag('NextContinuationToken') } : { 'key-marker': tag('NextKeyMarker'), 'version-id-marker': tag('NextVersionIdMarker') }) : null;
  } while (more);
}
const encryption = (server) => {
  const key = Buffer.from(readFileSync(`${env('STORE_DIR')}/keys/${server}`, 'utf8'), 'base64');
  const p = 'x-amz-server-side-encryption-customer';
  return { [`${p}-algorithm`]: 'AES256', [`${p}-key`]: key.toString('base64'), [`${p}-key-MD5`]: createHash('md5').update(key).digest('base64') };
};
async function user(name, keys, policy) {
  await admin('PUT', 'add-canned-policy', { name: `pr-${name}` }, policy);
  await admin('PUT', 'add-user', { accessKey: keys.ak }, JSON.stringify({ secretKey: keys.sk, status: 'enabled' }));
  await admin('PUT', 'set-user-or-group-policy', { isGroup: 'false', policyName: `pr-${name}`, userOrGroup: keys.ak });
}
const lent = (name) => (/^rebuild-[a-z0-9-]{1,40}$/.test(name) ? name : fail('not the name of a lent user'));

export const commands = {
  async setup() {
    for (const b of ['backup', 'archive', 'evidence']) {
      if ((await call('root', 'HEAD', `/${b}`, { ok: false })).code === 200) continue;
      await call('root', 'PUT', `/${b}`, { headers: { 'x-amz-bucket-object-lock-enabled': 'true' } });
      const body = Buffer.from(`<ObjectLockConfiguration xmlns="http://s3.amazonaws.com/doc/2006-03-01/"><ObjectLockEnabled>Enabled</ObjectLockEnabled><Rule><DefaultRetention><Mode>COMPLIANCE</Mode><Days>${LOCK_DAYS}</Days></DefaultRetention></Rule></ObjectLockConfiguration>`);
      await call('root', 'PUT', `/${b}`, { query: { 'object-lock': '' }, body, headers: { 'content-md5': createHash('md5').update(body).digest('base64') } });
      console.log(`bucket ${b}: locked ${LOCK_DAYS} day, COMPLIANCE`);
    }
    if ((await call('root', 'HEAD', '/scratch', { ok: false })).code !== 200) await call('root', 'PUT', '/scratch'); // no lock: the control of the lock
    for (const [name, rules] of Object.entries(USERS)) {
      await user(name, cred(name), grant(rules));
      console.log(`user ${name}: ${rules.map((r) => `${r.bucket}/${r.prefix ?? ''}* ${r.rights.map((x) => x.slice(3)).join(' ')}`).join('; ')}`);
    }
  },
  async put(as, bucket, key) { await call(as, 'PUT', `/${bucket}/${key}`, { body: input(), headers: { 'if-none-match': '*' } }); },
  async replace(as, bucket, key) {
    const a = await call(as, 'PUT', `/${bucket}/${key}`, { body: input(), ok: false });
    console.log(a.code < 300 ? `ACCEPTED as version ${a.headers['x-amz-version-id']}` : `REFUSED ${why(a)}`);
  },
  async get(as, bucket, key, version) {
    const a = await call(as, 'GET', `/${bucket}/${key}`, { query: version ? { versionId: version } : {}, ok: false });
    if (a.code === 404) process.exit(4);
    if (a.code >= 300) fail(`GET ${bucket}/${key}: ${why(a)}`);
    process.stdout.write(a.data);
  },
  async list(as, bucket, prefix = '') { await pages(as, bucket, { 'list-type': '2', prefix }, (t) => elements(t, 'Contents').forEach((o) => console.log(o.Key))); },
  async versions(as, bucket, prefix = '') {
    const all = [];
    await pages(as, bucket, { versions: '', prefix }, (t) => { for (const kind of ['Version', 'DeleteMarker']) for (const v of elements(t, kind)) all.push({ kind, key: v.Key, version: v.VersionId, latest: v.IsLatest === 'true', at: v.LastModified }); });
    for (const v of all.sort((a, b) => a.at.localeCompare(b.at))) {
      if (v.kind === 'Version') v.until = (await call(as, 'GET', `/${bucket}/${v.key}`, { query: { retention: '', versionId: v.version }, ok: false })).text.match(/<RetainUntilDate>([^<]*)/)?.[1] ?? null;
      console.log(JSON.stringify(v));
    }
  },
  async remove(as, bucket, key, versionId) {
    const a = await call(as, 'DELETE', `/${bucket}/${key}`, { query: versionId ? { versionId } : {}, ok: false });
    console.log(a.code < 300 ? 'ACCEPTED' : `REFUSED ${why(a)}`);
  },
  async newest(as, server) {
    // A server has a folder for each of its lives: registry/g1/base/..., registry/g1/wals/... The newest base says which.
    const files = [];
    await pages(as, 'backup', { 'list-type': '2', prefix: `${server}/` }, (t) => files.push(...elements(t, 'Contents')));
    let base = null;
    for (const { Key } of files.filter((o) => o.Key.endsWith('/backup.info'))) {
      const text = (await call(as, 'GET', `/backup/${Key}`, { headers: encryption(server) })).text;
      const f = (n) => text.match(new RegExp(`^${n}=(.*)$`, 'm'))?.[1].replace(/^['"]|['"]$/g, '');
      if (f('status') === 'DONE' && (!base || f('end_time') > base.end)) base = { folder: Key.split('/')[1], id: Key.split('/').at(-2), end: f('end_time') };
    }
    const logs = files.filter((o) => base && o.Key.startsWith(`${server}/${base.folder}/wals/`) && /\/[0-9A-F]{24}(\.gz)?$/.test(o.Key)).sort((a, b) => a.LastModified.localeCompare(b.LastModified));
    console.log(JSON.stringify({ folder: base?.folder ?? null, base, log: logs.length ? { file: logs.at(-1).Key.split('/').at(-1), at: logs.at(-1).LastModified } : null, files: files.length }));
  },
  async lend(_, name, server) {
    if (!SERVERS.includes(server)) fail('not a server that has backups');
    const keys = { ak: lent(name), sk: randomBytes(20).toString('hex') };
    await user(name, keys, grant([{ bucket: 'backup', prefix: `${server}/`, rights: READ, list: 'prefix' }]));
    console.log(JSON.stringify(keys));
  },
  async 'take-back'(_, name) {
    const there = async () => Object.keys(JSON.parse((await admin('GET', 'list-users')).text)).includes(lent(name));
    if (await there()) await admin('DELETE', 'remove-user', { accessKey: name });
    if (await there()) fail(`the store's user ${name} is still there`);
    console.log('TAKEN BACK', name);
  },
};
/** The incident files, as incident.mjs uses them. `put` says false when the name is taken, and fails on anything else. */
export const incidents = {
  async list(prefix) { const keys = []; await pages('incidents', 'evidence', { 'list-type': '2', prefix }, (t) => keys.push(...elements(t, 'Contents').map((o) => o.Key))); return keys; },
  async get(name) { return (await call('incidents', 'GET', `/evidence/${name}`)).text; },
  async put(name, text) {
    const a = await call('incidents', 'PUT', `/evidence/${name}`, { body: Buffer.from(text), headers: { 'if-none-match': '*' }, ok: false });
    if (a.code < 300) return true;
    if (a.code === 412 || a.code === 409) return false; // taken, or being taken by somebody else at this moment
    throw new Error(`PUT ${name}: ${why(a)}`);
  },
};
if (process.argv[1]?.endsWith('/s3.mjs')) {
  const [as, name, ...rest] = process.argv.slice(2);
  if (!commands[name]) fail('usage: s3.mjs <user> <command> [arguments]; see the head of this file');
  commands[name](as, ...rest).catch((e) => fail(e.message));
}
