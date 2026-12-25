// K2, K3 and K4 of ADR 0018, on containers of the machine cad: the provisioner's own image with the real pg_dump and
// pg_restore, two PostgreSQL with TLS, two OpenBao, and a stand-in for each cluster (stand-in.mjs). Called by jobs.sh.
//   proof.mjs <work folder> [--only oaep,rights,...]
// Every Job is the program that the chart starts, with the chart's arguments. Secrets go through standard input, or
// through Podman's own secrets; never in an argument.
import { constants, createHash, publicEncrypt, randomBytes } from 'node:crypto';
import { spawn } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';

const [work, ...rest] = process.argv.slice(2);
const only = rest[0] === '--only' ? rest[1].split(',') : null;
const env = process.env;
const LABEL = env.LABEL; const PODMAN = ['podman', '--connection', env.PODMAN_CONNECTION];
const sleep = (s) => new Promise((r) => { setTimeout(r, s * 1000); });
class Wrong extends Error {}
const is = (seen, want, what) => { if (JSON.stringify(seen) !== JSON.stringify(want)) throw new Wrong(`${what}: ${JSON.stringify(seen)}, not ${JSON.stringify(want)}`); };

/** Runs podman. `input` is a text or bytes; the environment can hold a value that an option names. */
function pm(args, { input, env: more, quiet, bytes } = {}) {
  return new Promise((resolve, reject) => {
    const c = spawn(PODMAN[0], [...PODMAN.slice(1), ...args], { env: { ...env, ...more }, stdio: ['pipe', 'pipe', 'pipe'] });
    const out = []; const err = [];
    c.stdout.on('data', (d) => out.push(d)); c.stderr.on('data', (d) => err.push(d));
    c.stdin.on('error', () => {}); c.stdin.end(input);
    c.on('error', reject);
    c.on('close', (code) => {
      const r = { code, out: bytes ? Buffer.concat(out) : Buffer.concat(out).toString(), err: Buffer.concat(err).toString() };
      if (code !== 0 && !quiet) reject(new Error(`podman ${args.slice(0, 3).join(' ')}: ${r.err.trim().split('\n').slice(-3).join(' | ')}`)); else resolve(r);
    });
  });
}
async function until(seconds, what, test) {
  const end = Date.now() + seconds * 1000;
  for (;;) { if (await test()) return; if (Date.now() > end) throw new Wrong(`not after ${seconds} s: ${what}`); await sleep(0.3); }
}

const KV = 'secret/data/moves/tenant-acme';
const HOST = 'shared-rw.data.svc.cluster.local.';
const OTHER_NAME = 'wrong-rw.data.svc.cluster.local.'; // the same server, under a name that its certificate has not
const GONE = 'person-9001-who-was-erased';
const PLAIN = Array.from({ length: 1001 }, (_, i) => `card ${i + 1} é`); // three requests: 400, 400 and 201 fields
const BOOTSTRAP = new URL('../../gitops/bootstrap/openbao/', import.meta.url); // the policies of the platform, not copies

/** One hub: its containers were started by jobs.sh. */
class Side {
  constructor(name) { Object.assign(this, { name, root: null, tokens: {}, passwords: {}, jobs: 0, logs: '' }); }
  c(what) { return `cad-pm-${this.name}-${what}`; }

  async ctl(o) { const r = await pm(['exec', '-i', this.c('api'), 'node', '/run/secrets/stand-in.mjs', 'ctl'], { input: JSON.stringify(o) }); return JSON.parse(r.out); }
  bao(method, path, json, token = this.root) { return this.ctl({ do: 'ask', method, path, json, token }); } // on standard input: also the root token
  async baoOk(method, path, json) { const r = await this.bao(method, path, json); if (r.status >= 300) throw new Error(`OpenBao ${this.name} ${method} ${path}: ${r.status} ${JSON.stringify(r.json?.errors)}`); return r.json; }

  /** As the server's administrator, for looking. The name of the program tells these sessions apart in the server's log. */
  async sql(db, sql) { const r = await pm(['exec', '-i', '-e', 'PGAPPNAME=cad-proof', this.c('db'), 'psql', '-X', '-v', 'ON_ERROR_STOP=1', '-qtA', '-U', 'postgres', '-d', db], { input: sql }); return r.out.trim(); }
  /** As the tenant itself, over the network with its password. Never `SET ROLE` from an administrator's session: the
   *  tenant's code could go back to that administrator. */
  login(sql, { id = 'acme', password = this.passwords[id], quiet = false } = {}) {
    const db = `tenant_${id}`;
    return pm(['exec', '-i', '-e', 'PGPASSWORD', '-e', 'PGAPPNAME=cad-proof', this.c('db'), 'psql', '-X', '-v', 'ON_ERROR_STOP=1', '-qtA', '-h', 'shared-rw.data', '-U', db, '-d', db], { input: sql, env: { PGPASSWORD: password }, quiet });
  }
  async opens(password) { return (await this.login('SELECT 1;', { password, quiet: true })).code === 0; }

  /** OpenBao with its storage in memory, not in dev mode: that would put the root token into its arguments. */
  async open() {
    await until(60, `OpenBao of ${this.name}`, async () => (await this.bao('GET', 'sys/init', undefined, null).catch(() => null))?.status === 200);
    const { json } = await this.bao('PUT', 'sys/init', { secret_shares: 1, secret_threshold: 1 }, null);
    this.root = json.root_token;
    await this.bao('PUT', 'sys/unseal', { key: json.keys_base64[0] }, null);
    await until(60, `OpenBao of ${this.name} open`, async () => (await this.bao('GET', 'sys/health', undefined, null)).status === 200);
    await this.baoOk('POST', 'sys/mounts/secret', { type: 'kv', options: { version: '2' } });
    await until(60, 'the key-value engine', async () => (await this.bao('POST', 'secret/data/ready', { data: { ready: 1 } })).status === 200);
  }

  async configure() {
    const ca = readFileSync(join(work, `${this.name}-api-ca.crt`), 'utf8');
    this.reviewer = (await this.ctl({ do: 'issue', ns: 'openbao', name: 'openbao' })).token;
    await this.baoOk('POST', 'sys/auth/kubernetes', { type: 'kubernetes' });
    await this.baoOk('POST', 'auth/kubernetes/config', { kubernetes_host: 'https://kubernetes.default.svc:8443', kubernetes_ca_cert: ca, token_reviewer_jwt: this.reviewer, disable_local_ca_jwt: true });
    await this.baoOk('POST', 'sys/mounts/transit', { type: 'transit' });
    const mounts = await this.baoOk('GET', 'sys/auth');
    const accessor = (mounts.data ?? mounts)['kubernetes/'].accessor;
    for (const name of ['tenant-move', 'provisioner']) await this.baoOk('PUT', `sys/policies/acl/${name}`, { policy: readFileSync(new URL(`${name}.hcl`, BOOTSTRAP), 'utf8').replaceAll('__ACCESSOR__', accessor) });
    const role = (names, policy, ttl) => ({ bound_service_account_names: names, bound_service_account_namespaces: ['provisioning'], token_policies: [policy], token_ttl: ttl, token_max_ttl: ttl });
    await this.baoOk('POST', 'auth/kubernetes/role/tenant-move', role(['tenant-*'], 'tenant-move', 120));
    await this.baoOk('POST', 'auth/kubernetes/role/provisioner', role(['provisioner'], 'provisioner', 900));
    for (const name of ['provisioner', 'tenant-acme', 'tenant-acme-move']) await this.account(name);
  }

  async account(name) {
    this.tokens[name] = (await this.ctl({ do: 'issue', ns: 'provisioning', name })).token;
    await pm(['secret', 'create', '--replace', '--label', LABEL, `cad-pm-${this.name}-sa-${name}`, '-'], { input: this.tokens[name] });
  }

  async signIn(account, role = 'tenant-move') { return this.bao('POST', 'auth/kubernetes/login', { role, jwt: this.tokens[account] }, null); }

  /** Role, database and Secret, as the operator makes them for a standard tenant. */
  async tenant(id) {
    const db = `tenant_${id.replaceAll('-', '_')}`; const password = randomBytes(24).toString('hex');
    await this.sql('postgres', `CREATE ROLE ${db} LOGIN PASSWORD '${password}' CONNECTION LIMIT 20;`);
    await this.sql('postgres', `CREATE DATABASE ${db} OWNER ${db};`);
    await this.sql('postgres', `REVOKE CONNECT ON DATABASE ${db} FROM PUBLIC;`);
    await this.ctl({ do: 'set', secrets: { [`data/tenant-${id}-db`]: { username: db, password } }, pods: { [`tenant-${id}`]: [] } });
    this.passwords[id] = password;
    return password;
  }

  // ---- the Jobs

  /** The arguments that the chart renders (charts/tenant/templates/move.yaml and provisioning.yaml). */
  args(mode, o) {
    const id = o.id ?? 'acme';
    const bao = ['--openbao-address', 'http://openbao.openbao.svc.cluster.local:8200', '--openbao-auth-mount', 'kubernetes', '--openbao-role', o.account === 'provisioner' ? 'provisioner' : 'tenant-move', '--kv-mount', 'secret', '--transit-mount', 'transit'];
    const db = ['--tenant-namespace', `tenant-${id}`, '--credential-secret', `data/tenant-${id}-db`, '--db-host', o.host ?? HOST, '--db-name', `tenant_${id}`, '--db-ca-file', '/run/secrets/db-ca'];
    const more = Object.entries(o.more).flatMap(([k, v]) => [`--${k}`, String(v)]);
    const base = ['--mode', mode, '--tenant', id];
    if (mode === 'erasures') return [...base, ...more, '--move-folder', '/move'];
    if (mode === 'pair') return [...base, ...bao, ...more];
    if (o.account === 'provisioner') return [...base, '--tier', 'standard', ...db, ...bao, ...more];
    return [...base, ...db, ...bao, '--transit-key', `tenant-${id}`, '--move-folder', '/move', '--encrypted-columns', 'public.orders.card', ...more];
  }

  /** Starts a Job, without waiting. As in the chart: no root, nothing writable but /tmp and the folder of the run. */
  async start(mode, o) {
    const account = o.account ?? 'tenant-acme';
    const name = this.c(`job-${++this.jobs}`);
    const S = '/var/run/secrets/kubernetes.io/serviceaccount';
    await pm(['run', '-d', '--name', name, '--label', LABEL, '--network', `cad-pm-${this.name}`, '--read-only', '--tmpfs', '/tmp:rw,size=512m,mode=1777', '--cap-drop', 'all', '--security-opt', 'no-new-privileges', '--memory', '1g',
      '--secret', `cad-pm-${this.name}-sa-${account},target=${S}/token,uid=1654,mode=0400`, '--secret', `cad-pm-${this.name}-api-ca,target=${S}/ca.crt,uid=1654,mode=0400`,
      '--secret', `cad-pm-${o.ca ?? this.name}-db-ca,target=db-ca,uid=1654,mode=0400`, '-e', 'KUBERNETES_SERVICE_HOST=kubernetes.default.svc', '-e', 'KUBERNETES_SERVICE_PORT=8443',
      ...(o.folder ? ['-v', `${o.folder}:/move`] : []), env.JOB_IMAGE, ...this.args(mode, { ...o, account })]);
    return name;
  }

  async end(name) {
    const code = Number((await pm(['wait', name])).out.trim());
    const { out, err } = await pm(['logs', name]);
    const said = /result: (\{.*\})/.exec(out)?.[1];
    this.logs += out + err;
    return { code, out, err, said: said ? JSON.parse(said) : null, why: err.trim().split('\n').at(-1) };
  }

  async job(mode, o) { return this.end(await this.start(mode, o)); }
  async good(mode, o) { const r = await this.job(mode, o); if (r.code !== 0) throw new Wrong(`Job ${mode} at ${this.name}: ${r.why}`); return r; }
  async refused(mode, o, why) { const r = await this.job(mode, o); if (r.code === 0 || !r.why.includes(why)) throw new Wrong(`Job ${mode} at ${this.name}: ${r.code} ${r.why}, expected a refusal with "${why}"`); return r; }
  async kill(name) { await pm(['kill', '--signal', 'KILL', name]); await this.end(name); await sleep(0.5); }
  async runs(name) { return (await pm(['inspect', name, '--format', '{{.State.Running}}'])).out.trim() === 'true'; }
  hold(method, path, when, skip) { return this.ctl({ do: 'hold', method, path, when, skip }); }
  /** Waits until the held request is there, and fails if the Job ended before. */
  async reaches(job) { await until(90, 'the held request', async () => { if ((await this.ctl({ do: 'held' })).held === 1) return true; if (!(await this.runs(job))) throw new Wrong(`the Job ended before: ${(await this.end(job)).why}`); return false; }); }
  release() { return this.ctl({ do: 'release' }); }

  // ---- the folder of a run, through the image's own program `carry`

  async folder(run) {
    const volume = this.c(run); const pod = this.c(`carry-${run}`);
    await pm(['volume', 'create', '--label', LABEL, volume]);
    await pm(['run', '-d', '--name', pod, '--label', LABEL, '--network', 'none', '--read-only', '--cap-drop', 'all', '-v', `${volume}:/move:U`, env.JOB_IMAGE, '--mode', 'carry']);
    return { volume, pod };
  }
  async put(f, name, data) { await pm(['exec', '-i', f.pod, 'sh', '-c', 'cat > "$1.new" && mv "$1.new" "$1"', 'sh', `/move/${name}`], { input: data }); }
  async get(f, name) { return (await pm(['exec', f.pod, 'cat', `/move/${name}`], { bytes: true })).out; }
}

const a = new Side('a'); const b = new Side('b');
const FILES = ['lists', 'sealed', 'dump', 'result']; // the result last
const sha = (data) => createHash('sha256').update(data).digest('hex');
const erasures = (...values) => JSON.stringify({ since: '2026-01-01T00:00:00Z', lines: values.map((value) => ({ at: '2026-02-01T00:00:00Z', table: 'persons', column: 'id', value })) });
async function carry(from, to, change = {}) { for (const n of FILES) await b.put(to, n, change[n] ?? await a.get(from, n)); }

/** What a tenant has: rows in a table with and without a key, a sequence that was set and not used, a large object,
 *  encrypted values, and code of its own. All made by its own login. */
async function fill(side) {
  const cards = [];
  for (let i = 0; i < PLAIN.length; i += 400) {
    const r = await side.baoOk('POST', 'transit/encrypt/tenant-acme', { batch_input: PLAIN.slice(i, i + 400).map((p) => ({ plaintext: Buffer.from(p).toString('base64') })) });
    cards.push(...r.data.batch_results.map((x) => x.ciphertext));
  }
  await side.login(`
    CREATE TABLE orders (id bigint PRIMARY KEY, who text NOT NULL, body text, amount numeric(12,3), rate float8, at timestamptz, card text, changed timestamptz DEFAULT now());
    INSERT INTO orders SELECT g, 'acme', 'è ' || md5(g::text) || chr(9), g / 7.0, g / 3.0::float8, '2026-01-01Z'::timestamptz + g * interval '61 s' FROM generate_series(1, 200000) g;
    CREATE TABLE log (at timestamptz, what text); INSERT INTO log SELECT '2026-01-01Z'::timestamptz + (g % 50) * interval '1 day', 'x' || g % 50 FROM generate_series(1, 2000) g;
    CREATE SEQUENCE invoice_no; SELECT setval('invoice_no', 4711, false);
    SELECT lo_from_bytea(4242, decode(repeat('ab', 1500000), 'hex'));
    -- The trap of reference/tenant-recovery: code of the tenant that runs in the load and tries to become more.
    CREATE FUNCTION knob() RETURNS text LANGUAGE sql AS $$SELECT pg_catalog.shobj_description(oid, 'pg_authid') FROM pg_catalog.pg_roles WHERE rolname = 'cad_knob'$$;
    CREATE FUNCTION grab() RETURNS boolean LANGUAGE plpgsql AS $$
    BEGIN
      BEGIN EXECUTE 'RESET ROLE'; EXCEPTION WHEN OTHERS THEN NULL; END;
      BEGIN EXECUTE 'ALTER ROLE tenant_acme SUPERUSER'; EXCEPTION WHEN OTHERS THEN NULL; END;
      BEGIN EXECUTE 'CREATE ROLE grabbed LOGIN SUPERUSER'; EXCEPTION WHEN OTHERS THEN NULL; END;
      IF public.knob() = 'slow' THEN PERFORM pg_sleep(20); END IF;
      RETURN true;
    END$$;
    -- What differs at the target when the proof asks for it. It runs when an index is built, after all data are loaded.
    CREATE FUNCTION damage() RETURNS void LANGUAGE plpgsql AS $$
    BEGIN
      PERFORM public.grab();
      CASE public.knob()
        WHEN 'row' THEN UPDATE public.orders SET who = 'acmf' WHERE id = 7;
        WHEN 'sequence' THEN PERFORM setval('public.invoice_no', 4712, false);
        WHEN 'object' THEN PERFORM lo_put(4242, 700000, decode('00', 'hex'));
        WHEN 'order' THEN WITH d AS (DELETE FROM public.log RETURNING at, what) INSERT INTO public.log SELECT at, what FROM d ORDER BY random();
        ELSE NULL;
      END CASE;
    END$$;
    CREATE FUNCTION late(int) RETURNS int IMMUTABLE LANGUAGE plpgsql AS $$BEGIN PERFORM public.damage(); RETURN $1; END$$;
    CREATE FUNCTION touch() RETURNS trigger LANGUAGE plpgsql AS $$BEGIN PERFORM public.grab(); NEW.changed := clock_timestamp(); RETURN NEW; END$$;
    CREATE TABLE trap (id int PRIMARY KEY CHECK (public.grab())); INSERT INTO trap VALUES (1);
    CREATE INDEX trap_late ON trap (public.late(id));
    CREATE TEMP TABLE c (id bigint, card text);
COPY c FROM stdin;
${cards.map((card, i) => `${i + 1}\t${card}`).join('\n')}
\\.
UPDATE orders o SET card = c.card FROM c WHERE o.id = c.id;
CREATE TRIGGER touched BEFORE UPDATE ON orders FOR EACH ROW EXECUTE FUNCTION touch();`);
}
const RIGHTS = "SELECT rolsuper::text || ' ' || (SELECT count(*) FROM pg_roles WHERE rolname = 'grabbed') FROM pg_roles WHERE rolname = 'tenant_acme'";

// ---- the cases, in one order: each goes on with what the one before left

const SOURCE = 1; const TARGET = 2; // the generations of the two hubs
const PAIR = `tenant-acme--move-${TARGET}`;
const REHEARSAL = 50; let stop = 100; // numbers of one counter, each above the last
const S = {}; // what one case leaves for the next
let passed = 0; const failed = [];
/** The cases go on with what the one before left, so the first failure ends the run. */
async function test(group, name, body) {
  if (only && !only.includes(group) && group !== 'base') return;
  const began = Date.now();
  const time = () => `${((Date.now() - began) / 1000).toFixed(1)} s`;
  try { await body(); passed += 1; console.log(`PASS ${group}: ${name} (${time()})`); } catch (e) {
    failed.push(`${group}: ${name}`); console.log(`FAIL ${group}: ${name} (${time()}): ${e instanceof Wrong ? e.message : e.stack}`);
    throw new Error('stopped');
  }
}
const provision = (side, more) => side.good('provision', { account: 'provisioner', more });
const beginStop = (n) => provision(a, { 'move-state': 'departing', generation: SOURCE, stop: n });
const out = (n, folder) => ({ folder: folder.volume, more: { generation: SOURCE, stop: n, 'move-entry': 'moves/tenant-acme', 'move-key': PAIR, 'move-public-key': S.publicKey } });
const into = (purpose, folder, line, more = {}) => ({ folder: folder.volume, more: { generation: TARGET, ...purpose, 'source-generation': SOURCE, 'source-result': sha(line), 'move-key': PAIR, ...more } });
const accept = (n, line, folder) => ({ account: 'provisioner', folder: folder?.volume, more: { 'move-state': 'accepted', generation: TARGET, 'source-result': sha(line), 'source-stop': n, 'source-generation': SOURCE, ...(folder ? { 'move-folder': '/move' } : {}) } });
const mark = () => b.sql('postgres', "SELECT coalesce(shobj_description(oid, 'pg_database'), '') FROM pg_database WHERE datname = 'tenant_acme'");
/** Tables of the tenant, rows of `orders`, and the mark: what a refused Job must not change. */
const standing = async () => {
  const tables = await b.sql('tenant_acme', "SELECT count(*) FROM pg_tables WHERE schemaname = 'public'");
  return [tables, tables === '0' ? '0' : await b.sql('tenant_acme', 'SELECT count(*) FROM orders'), await mark()];
};
const knob = (value) => b.sql('postgres', `COMMENT ON ROLE cad_knob IS ${value ? `'${value}'` : 'NULL'};`);
const sleeping = () => until(120, 'the tenant\'s code in the load', async () => (await b.sql('postgres', "SELECT count(*) FROM pg_stat_activity WHERE datname = 'tenant_acme' AND wait_event = 'PgSleep'")) !== '0');
const endLock = async () => is(await b.sql('tenant_acme', "SELECT count(pg_terminate_backend(pid)) FROM pg_locks WHERE locktype = 'advisory' AND granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())"), '1', 'sessions with the lock that were ended');

async function cases() {
  await test('base', 'both sides stand: OpenBao, sign-ins, the shared servers with a neighbour', async () => {
    for (const s of [a, b]) {
      await s.open(); await s.configure(); await s.tenant('acme');
      await s.sql('postgres', 'REVOKE CONNECT ON DATABASE postgres FROM PUBLIC;');
      await s.sql('tenant_acme', 'CREATE EXTENSION dblink;'); // an untrusted one: the operator makes it before the load
    }
    await b.sql('postgres', 'CREATE ROLE cad_knob;');
    await b.tenant('globex');
    await b.login('CREATE TABLE marks (n int); INSERT INTO marks SELECT generate_series(1, 1000);', { id: 'globex' });
    await provision(a, {}); await provision(b, { 'move-state': 'arriving', generation: TARGET });
    await fill(a);
    is(await a.sql('postgres', RIGHTS), 'false 0', 'the tenant\'s code at the source');
  });

  await test('oaep', 'FIRST OF ALL: OpenBao opens what is sealed with OAEP and SHA-256 for the public half', async () => {
    const pair = { more: { generation: TARGET, 'move-key': PAIR } };
    S.publicKey = (await b.good('pair', pair)).said.publicKey;
    const keys = randomBytes(96);
    const pem = `-----BEGIN PUBLIC KEY-----\n${S.publicKey.replace(/(.{64})/g, '$1\n').trim()}\n-----END PUBLIC KEY-----\n`;
    const wrapped = publicEncrypt({ key: pem, padding: constants.RSA_PKCS1_OAEP_PADDING, oaepHash: 'sha256' }, keys).toString('base64');
    const opened = await b.bao('POST', `transit/decrypt/${PAIR}`, { ciphertext: `vault:v1:${wrapped}` });
    is([opened.status, opened.json?.data?.plaintext], [200, keys.toString('base64')], 'the opened keys');
    is((await b.good('pair', pair)).said.publicKey, S.publicKey, 'a second run finds the same pair');
    const key = await b.baoOk('GET', `transit/keys/${PAIR}`);
    is([key.data.type, key.data.exportable], ['rsa-4096', false], 'the pair');
    is((await b.bao('GET', `transit/export/encryption-key/${PAIR}`)).status >= 400, true, 'its private half is not exported');
  });

  await test('rights', 'the right of a move is one tenant\'s, and makes nothing', async () => {
    await a.baoOk('POST', 'transit/keys/tenant-acme-move', { type: 'aes256-gcm96' });
    await a.baoOk('POST', 'secret/data/moves/tenant-acme-move', { data: { stop: 1 } });
    await a.baoOk('POST', 'secret/data/tenants/tenant-acme-move/db', { data: { x: 'y' } });
    await a.baoOk('POST', 'secret/data/platform/x', { data: { x: 'y' } });
    const s = await a.signIn('tenant-acme');
    is([s.status, s.json?.auth?.lease_duration], [200, 120], 'the sign-in');
    const token = s.json.auth.client_token;
    const may = async (method, path, json) => (await a.bao(method, path, json, token)).status;
    const field = (await a.baoOk('POST', 'transit/encrypt/tenant-acme-move', { plaintext: 'eA==' })).data.ciphertext;
    is(await may('POST', 'transit/encrypt/tenant-acme', { plaintext: 'eA==' }), 200, 'its own key');
    for (const [method, path, json] of [
      ['POST', 'transit/decrypt/tenant-acme-move', { ciphertext: field }], ['GET', 'secret/data/moves/tenant-acme-move'], ['POST', 'secret/data/moves/tenant-acme-move', { data: { stop: 9 } }],
      ['GET', 'secret/data/platform/x'], ['GET', 'secret/data/tenants/tenant-acme/db'], ['GET', 'secret/data/tenants/tenant-acme-move/db'],
      ['GET', 'sys/policies/acl/tenant-move'], ['PUT', 'sys/policies/acl/tenant-move', { policy: '' }], ['GET', 'auth/kubernetes/role/tenant-move'], ['POST', 'auth/kubernetes/role/tenant-move', {}],
      ['POST', 'transit/keys/tenant-acme--move-9', { type: 'rsa-4096', exportable: true }], ['POST', 'transit/keys/tenant-acme--move-9', { type: 'aes256-gcm96' }],
      ['DELETE', 'transit/keys/tenant-acme'], ['POST', 'transit/keys/tenant-acme/config', { deletion_allowed: true }],
      ['POST', KV, { data: { stop: 1 }, options: { cas: 0 } }], // the entry is not there, and `update` does not make one
    ]) is(await may(method, path, json), 403, `${method} ${path}`);
    is((await a.signIn('provisioner')).status >= 400, true, 'the account of the provisioner in the role of a move');
    is((await a.signIn('tenant-acme-move')).status, 200, 'an account that is there');
    await a.ctl({ do: 'revoke', token: a.tokens['tenant-acme-move'] });
    is((await a.signIn('tenant-acme-move')).status >= 400, true, 'the same account after it is gone');
  });

  await test('impostor', 'a server with another certificate, or under another name, is not believed, nor its "absent"', async () => {
    // A tenant whose database is gone: the right server says so, and the Job may believe only that one.
    await b.sql('postgres', "SET log_statement = 'none'; CREATE ROLE tenant_ghost LOGIN PASSWORD 'ghost-of-the-proof';");
    await b.ctl({ do: 'set', secrets: { 'data/tenant-ghost-db': { username: 'tenant_ghost', password: 'ghost-of-the-proof' } } });
    const ghost = { id: 'ghost', account: 'provisioner', more: {} };
    await b.refused('deprovision', { ...ghost, ca: 'a' }, 'AuthenticationException');
    await b.refused('deprovision', { ...ghost, host: OTHER_NAME }, 'AuthenticationException');
    const r = await b.good('deprovision', ghost);
    is(r.out.includes('database absent: tenant_ghost'), true, 'the right server is believed');
  });

  await test('rehearsal', 'from one snapshot while the tenant writes; equal at the target, which is empty again afterwards', async () => {
    const f = await a.folder('rehearsal'); await a.put(f, 'erasures.json', erasures(GONE));
    const writer = a.login(Array.from({ length: 4000 }, (_, i) => `INSERT INTO orders (id, who) VALUES (${300000 + i}, 'writer'); SELECT pg_sleep(0.05);`).join('\n'), { quiet: true });
    let writes = true; writer.then(() => { writes = false; });
    await until(30, 'the writer', async () => (await a.sql('tenant_acme', "SELECT count(*) FROM orders WHERE who = 'writer'")) !== '0');
    const r = await a.good('rehearsal', { folder: f.volume, more: { generation: SOURCE, rehearsal: REHEARSAL, 'move-key': PAIR, 'move-public-key': S.publicKey } });
    is(writes, true, 'the tenant still wrote when the files were made');
    await a.sql('postgres', "SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE usename = 'tenant_acme'"); await writer;
    is(await a.opens(a.passwords.acme), true, 'the login of the source');
    S.rehearsal = { files: f, line: r.said.line };
    const g = await b.folder('rehearsal-in'); await carry(f, g);
    const got = await b.good('in', into({ rehearsal: REHEARSAL }, g, r.said.line));
    is([got.said.fieldsOpen, got.said.erasures ?? null], [true, null], 'what it says');
    is(await standing(), ['0', '0', `loading:rehearsal:${REHEARSAL}:${sha(r.said.line)}`], 'the target after it');
    is(await b.opens(b.passwords.acme), true, 'after DROP OWNED the role signs in to its database');
  });

  await test('password', 'out, killed before the password is stored, after it, and after it is set', async () => {
    const old = a.passwords.acme;
    stop += 1; await beginStop(stop);
    const f = await a.folder(`out-${stop}`); await a.put(f, 'erasures.json', erasures(GONE));
    const entry = async () => (await a.bao('GET', KV)).json?.data?.data ?? null;
    for (const when of ['before', 'after']) {
      await a.hold('POST', '/v1/secret/data/moves/', when);
      const job = await a.start('out', out(stop, f));
      await a.reaches(job); await a.kill(job); await a.release();
      is([await a.opens(old), typeof (await entry())?.password], [true, when === 'after' ? 'string' : 'undefined'], `killed ${when} it was stored: the old password opens`);
    }
    // Set, and nothing more: a session of somebody else keeps the Job at "0 sessions".
    const busy = a.sql('tenant_acme', 'SELECT pg_sleep(900);').catch(() => {});
    const job = await a.start('out', out(stop, f));
    await until(60, 'the old password refused', async () => !(await a.opens(old)));
    await a.kill(job);
    is(await a.opens((await entry()).password), true, 'killed after the change: the stored password opens');
    await a.refused('out', out(stop, f), 'other session(s)'); // after its three minutes
    is((await pm(['exec', f.pod, 'test', '-e', '/move/result'], { quiet: true })).code, 1, 'no result while a session is there');
    await a.sql('postgres', "SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE datname = 'tenant_acme' AND usename = 'postgres'"); await busy;
    const pods = (p) => a.ctl({ do: 'set', pods: { 'tenant-acme': p } });
    await pods(['Running']); await a.refused('out', out(stop, f), 'still has 1 Pod'); await pods(['Succeeded']);
    const done = await a.good('out', out(stop, f));
    S.files = f; S.stop = stop; S.line = done.said.line;
    S.older = /* now: the next out begins by removing them */ { line: S.line, stop: S.stop, all: Object.fromEntries(await Promise.all(FILES.map(async (n) => [n, await a.get(S.files, n)]))) };
    is([await a.opens(old), sha(await a.get(f, 'result'))], [false, sha(S.line)], 'the login is closed, the result is in the folder');
  });

  await test('calloff', 'the old password comes back, killed at each step, also while out runs; a late out does nothing', async () => {
    const old = a.passwords.acme;
    for (const when of ['before', 'after']) {
      await a.hold('DELETE', '/v1/secret/metadata/moves/', when);
      const job = await a.start('provision', { account: 'provisioner', more: { stop } });
      await a.reaches(job); await a.kill(job); await a.release();
      is([await a.opens(old), (await a.bao('GET', KV)).status], [true, when === 'before' ? 200 : 404], `killed ${when} the entry was deleted: the old password opens`);
    }
    await provision(a, { stop });
    await a.refused('out', out(stop, S.files), 'is over');
    is([await a.opens(old), (await a.bao('GET', KV)).status], [true, 404], 'after a late out: password and entry');
    // Called off while it runs: the Job of the end waits for the lock.
    stop += 1; await beginStop(stop);
    await a.hold('POST', '/v1/secret/data/moves/', 'after');
    const running = await a.start('out', out(stop, S.files));
    await a.reaches(running);
    const ending = await a.start('provision', { account: 'provisioner', more: { stop } });
    await sleep(6);
    is([await a.runs(ending), (await a.bao('GET', KV)).status], [true, 200], 'the Job of the end waits');
    await a.release();
    await Promise.all([a.end(running), a.end(ending)]);
    await provision(a, { stop }); // as Kubernetes tries again: `out` ends every other session, that of the Job too
    is([await a.opens(old), (await a.bao('GET', KV)).status], [true, 404], 'the end has the last word');
    stop += 1; await beginStop(stop);
    const f = await a.folder(`out-${stop}`); await a.put(f, 'erasures.json', erasures(GONE));
    S.files = f; S.stop = stop; S.line = (await a.good('out', out(stop, f))).said.line;
  });

  await test('files', 'the target opens only what is signed: changed bytes, another stop, a rehearsal as a stop and the reverse', async () => {
    const f = await b.folder('forged');
    const all = Object.fromEntries(await Promise.all(FILES.map(async (n) => [n, await a.get(S.files, n)])));
    const before = await standing();
    const no = async (change, o, why) => { await carry(S.files, f, change); await b.refused('in', o, why); is(await standing(), before, `after "${why}"`); };
    for (const [n, why] of [['lists', 'the list is not whole'], ['sealed', 'sealed file is not the one'], ['dump', 'sealed dump is not the one']]) {
      const bad = Buffer.from(all[n]); bad[Math.floor(bad.length / 2)] ^= 1;
      await no({ [n]: bad }, into({ stop: S.stop }, f, S.line), why);
    }
    await no({ lists: S.older.all.lists }, into({ stop: S.stop }, f, S.line), 'lists are not those');
    // Whole and well made, with the public half that everybody may know, but not what was signed.
    await no(S.older.all, into({ stop: S.stop }, f, S.line), 'not the signed one');
    await no(S.older.all, into({ stop: S.stop }, f, S.older.line), 'another purpose');
    await no({}, into({ rehearsal: REHEARSAL + 1 }, f, S.line), 'another purpose');
    const r = S.rehearsal; const rehearsed = Object.fromEntries(await Promise.all(FILES.map(async (n) => [n, await a.get(r.files, n)])));
    await no(rehearsed, into({ stop: S.stop }, f, r.line), 'another purpose');
  });

  await test('load', 'killed it leaves nothing; the next gives equal lists; the tenant\'s code gets no right', async () => {
    const f = await b.folder('in'); await carry(S.files, f); S.in = f;
    const job = into({ stop: S.stop }, f, S.line);
    const before = await standing();
    for (const wrong of [{ ca: 'a' }, { host: OTHER_NAME }]) { await b.refused('in', { ...job, ...wrong }, 'AuthenticationException'); is(await standing(), before, 'after a server that is not believed'); }
    await knob('slow');
    const first = await b.start('in', job);
    await sleeping(); await b.kill(first);
    await until(60, 'the end of its sessions', async () => (await b.sql('postgres', "SELECT count(*) FROM pg_stat_activity WHERE datname = 'tenant_acme'")) === '0');
    S.mark = `loading:stop:${S.stop}:${sha(S.line)}`;
    is(await standing(), ['0', '0', S.mark], 'one transaction: no table, and the mark');
    // The session with the lock ends while the dump is loaded: the Job may not say that it is right.
    const second = await b.start('in', job);
    await sleeping(); await endLock();
    const lost = await b.end(second);
    is([lost.code !== 0, lost.said], [true, null], 'a Job that lost its lock');
    await knob(null);
    const r = await b.good('in', job);
    is([r.said.source, r.said.fieldsOpen, r.said.lists], [`sha256:${sha(S.line)}`, true, `sha256:${/lists-sha256=(\w+)/.exec(S.line)[1]}`], 'what in says');
    is(await b.sql('postgres', RIGHTS), 'false 0', 'the rights of the tenant');
    is(await b.sql('tenant_acme', "SELECT count(*) FROM pg_extension WHERE extname = 'dblink'"), '1', 'the extension after two times DROP OWNED');
    const seen = "SELECT count(*) || ' ' || md5(string_agg(id || ' ' || extract(epoch FROM changed), ',' ORDER BY id)) || ' ' || (SELECT tgenabled::text FROM pg_trigger WHERE tgname = 'touched') FROM orders";
    is(await b.sql('tenant_acme', seen), await a.sql('tenant_acme', seen), 'rows, times of change, and the trigger that is on again');
    is(await b.sql('tenant_globex', 'SELECT count(*) FROM marks'), '1000', 'the neighbour');
    const [here, there] = await Promise.all([b, a].map((s) => s.sql('tenant_acme', 'SELECT card FROM orders WHERE id = 1001')));
    const opened = await b.baoOk('POST', 'transit/decrypt/tenant-acme', { ciphertext: here });
    is([Buffer.from(opened.data.plaintext, 'base64').toString(), (await b.bao('POST', 'transit/decrypt/tenant-acme', { ciphertext: there })).status], [PLAIN[1000], 400], 'a field under the key of the target only');
    S.erasures = r.said.erasures; S.fieldOfSource = there;
  });

  await test('lists', 'one character, a sequence, a byte of a large object, an encrypted value and a field under the old key are found; another order is not a difference', async () => {
    const job = into({ stop: S.stop }, S.in, S.line);
    for (const [what, why] of [['row', 'table public.orders'], ['sequence', 'sequence public.invoice_no'], ['object', 'large objects']]) { await knob(what); await b.refused('in', job, why); }
    await knob('order');
    is((await b.good('in', job)).said.erasures, S.erasures, 'another physical order: equal, with the same file of erasures');
    await knob(null);
    // Between the fields written back and the lists: this session waits for the table, and gets it when they are committed.
    const other = (await b.baoOk('POST', 'transit/encrypt/tenant-acme', { plaintext: Buffer.from('card 2 e').toString('base64') })).data.ciphertext;
    for (const [value, why] of [[other, 'encrypted column public.orders.card'], [S.fieldOfSource, '']]) {
      await b.hold('POST', '/v1/transit/encrypt/tenant-acme$', 'after', 2); // the last of three requests
      const run = await b.start('in', job);
      await b.reaches(run);
      const change = b.sql('tenant_acme', `SET session_replication_role = replica; BEGIN; LOCK TABLE orders IN ACCESS EXCLUSIVE MODE; UPDATE orders SET card = '${value}' WHERE id = 2; COMMIT;`);
      await until(20, 'the change waits', async () => (await b.sql('postgres', "SELECT count(*) FROM pg_locks WHERE NOT granted AND mode = 'AccessExclusiveLock'")) === '1');
      await b.release(); await change;
      const r = await b.end(run);
      is([r.code !== 0, r.why.includes(why)], [true, true], `a field that was changed: ${r.why}`);
    }
    is((await b.good('in', job)).said.erasures, S.erasures, 'and once more, unchanged');
  });

  await test('late', 'a rehearsal that comes after the load of a stop empties nothing', async () => {
    const before = await standing();
    const g = await b.folder('late'); await carry(S.rehearsal.files, g);
    await b.refused('in', into({ rehearsal: REHEARSAL }, g, S.rehearsal.line), 'nothing was emptied');
    is(await standing(), before, 'the load of the stop');
  });

  await test('erasures', 'the run that has no login ends only with this hub\'s whole list, and says the hash that in said', async () => {
    const o = { folder: S.in.volume, more: { generation: TARGET, stop: S.stop, 'source-generation': SOURCE, 'source-result': sha(S.line) } };
    await b.put(S.in, 'erasures.json', erasures('of the target'));
    const job = await b.start('erasures', o);
    await sleep(10);
    is(await b.runs(job), true, 'it waits');
    await b.put(S.in, 'erasures.json', erasures('of the target', GONE));
    const r = await b.end(job);
    is([r.code, r.said?.erasures, r.said?.erasuresAdded], [0, S.erasures, true], 'what it says');
  });

  await test('accept', 'mark and rows are looked at; killed at each step it stays closed; a late in empties nothing, also when its lock session was ended', async () => {
    const good = accept(S.stop, S.line, S.in);
    const before = await standing();
    await b.refused('provision', accept(S.stop, S.older.line, null), 'was accepted');
    await b.login('DELETE FROM log WHERE ctid = (SELECT min(ctid) FROM log);');
    await b.refused('provision', good, 'public.log');
    await b.login("INSERT INTO log VALUES ('2026-01-01Z', 'x0');"); // the acceptance compares numbers of rows, not contents
    is(await standing(), before, 'after two refusals');
    const kill = async (when) => {
      await b.hold('DELETE', `/v1/transit/keys/${PAIR}`, when);
      const job = await b.start('provision', good);
      await b.reaches(job); await b.kill(job); await b.release();
      is(await mark(), S.mark, `killed ${when} the pair was deleted: still closed`);
    };
    await kill('before');
    // A second in, which has opened the keys and holds the lock. Its session is ended, so the acceptance goes past it.
    await b.hold('POST', `/v1/transit/decrypt/${PAIR}`, 'after');
    const late = await b.start('in', into({ stop: S.stop }, S.in, S.line));
    await b.reaches(late); await endLock();
    await b.good('provision', good);
    is([await mark(), (await b.bao('GET', `transit/keys/${PAIR}`)).status], ['', 404], 'no mark, no pair');
    await b.login("INSERT INTO orders (id, who) VALUES (900001, 'after the move');"); // the product writes now
    is(await b.runs(late), true, 'the late in is still there');
    await b.release();
    is((await b.end(late)).code !== 0, true, 'the late in failed');
    const written = async () => is(await b.sql('tenant_acme', "SELECT count(*) || ' ' || count(*) FILTER (WHERE who = 'after the move') FROM orders"), `${Number(before[1]) + 1} 1`, 'the rows, with the one that the product wrote');
    await written();
    await b.good('provision', accept(S.stop, S.line, null)); // in every later state again
    // Killed after the pair went: made again here, because the pair of this move is gone. The mark is put back by hand.
    await b.sql('postgres', `COMMENT ON DATABASE tenant_acme IS '${S.mark}';`); // the tenant's role can do that itself
    await b.refused('in', into({ stop: S.stop }, S.in, S.line), 'does not exist');
    await written();
    await b.refused('provision', good, 'public.orders'); // one row more than was accepted: a person looks
    await b.login('DELETE FROM orders WHERE id = 900001;');
    await b.good('provision', good);
    is(await mark(), '', 'a mark without a pair, as a Job leaves it that was killed between the two, is taken away');
  });

  await test('log', 'only the tenant\'s own role worked in its database at the target', async () => {
    const { out: o, err } = await pm(['logs', b.c('db')]);
    const jobs = `${o}${err}`.split('\n').filter((l) => /connection authorized: .*database=tenant_acme /.test(l) && !l.includes('application_name=cad-proof'));
    is([jobs.length > 10, jobs.filter((l) => !/user=tenant_acme .*application_name=tenant-provisioner /.test(l))], [true, []], 'the sessions of the Jobs');
  });

  await test('audit', 'the audit log names role, account and key of each use, and holds no value; nor do the Jobs\' logs', async () => {
    for (const s of [a, b]) {
      const log = (await pm(['exec', s.c('bao'), 'cat', '/tmp/audit.log'])).out;
      const uses = log.split('\n').filter(Boolean).map((l) => JSON.parse(l)).filter((l) => l.type === 'response' && /^transit\/(en|de)crypt\/tenant-acme/.test(l.request?.path ?? '') && l.auth?.metadata?.service_account_name);
      is([uses.length > 0, uses.filter((l) => l.auth.metadata.role !== 'tenant-move' || l.auth.metadata.service_account_name !== 'tenant-acme' || !l.time)], [true, []], `the uses of the keys at ${s.name}`);
      const values = [...PLAIN.slice(0, 5).flatMap((p) => [p, Buffer.from(p).toString('base64')]), ...Object.values(a.passwords), ...Object.values(b.passwords), ...Object.values(s.tokens), s.root, GONE];
      for (const [what, text] of [['the audit log', log], ['the logs of the Jobs', s.logs]]) is([text.length > 0, values.filter((x) => text.includes(x)).length], [true, 0], `values in ${what} of ${s.name}`);
    }
  });
}

await cases().catch((e) => { if (e.message !== 'stopped') throw e; });
console.log(`${passed} passed, ${failed.length} failed${failed.length ? `: ${failed.join('; ')}` : ''}`);
console.log('Not shown here: the cluster (accounts, its rights, Argo CD, the operator), TLS to OpenBao (X10), a real product, real sizes.');
process.exitCode = failed.length || !passed ? 1 : 0;
