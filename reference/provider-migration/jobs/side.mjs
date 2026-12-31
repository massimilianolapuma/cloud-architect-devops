// One side of K2 to K4: OpenBao, PostgreSQL and the stand-in of a cluster, and the Jobs of a move that run there.
// LABEL, PODMAN_CONNECTION and JOB_IMAGE come from the environment (lib.sh and versions.sh have them).
import { randomBytes } from 'node:crypto';
import { spawn } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';

const env = process.env;
const LABEL = env.LABEL; const PODMAN = ['podman', '--connection', env.PODMAN_CONNECTION];
export const sleep = (s) => new Promise((r) => { setTimeout(r, s * 1000); });
export class Wrong extends Error {}
export const is = (seen, want, what) => { if (JSON.stringify(seen) !== JSON.stringify(want)) throw new Wrong(`${what}: ${JSON.stringify(seen)}, not ${JSON.stringify(want)}`); };

/** Runs podman. `input` is a text or bytes; the environment can hold a value that an option names. */
export function pm(args, { input, env: more, quiet, bytes } = {}) {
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
export async function until(seconds, what, test) {
  const end = Date.now() + seconds * 1000;
  for (;;) { if (await test()) return; if (Date.now() > end) throw new Wrong(`not after ${seconds} s: ${what}`); await sleep(0.3); }
}

const HOST = 'shared-rw.data.svc.cluster.local.';
const BOOTSTRAP = new URL('../../gitops/bootstrap/openbao/', import.meta.url); // the policies of the platform, not copies

/** One side: its containers were started by side_up (side.sh). `work` is the folder with its certificates. */
export class Side {
  constructor(name, work) { Object.assign(this, { name, work, root: null, tokens: {}, passwords: {}, jobs: 0, logs: '' }); }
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
    const ca = readFileSync(join(this.work, `${this.name}-api-ca.crt`), 'utf8');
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
    const bao = ['--openbao-address', 'https://openbao.openbao.svc.cluster.local:8200', '--openbao-ca-file', '/run/secrets/bao-ca', '--openbao-auth-mount', 'kubernetes', '--openbao-role', o.account === 'provisioner' ? 'provisioner' : 'tenant-move', '--kv-mount', 'secret', '--transit-mount', 'transit'];
    const db = ['--tenant-namespace', `tenant-${id}`, '--credential-secret', `data/tenant-${id}-db`, '--db-host', o.host ?? HOST, '--db-name', `tenant_${id}`, '--db-ca-file', '/run/secrets/db-ca'];
    const more = Object.entries(o.more).flatMap(([k, v]) => [`--${k}`, String(v)]);
    const base = ['--mode', mode, '--tenant', id];
    if (mode === 'erasures') return [...base, ...more, '--move-folder', '/move'];
    if (mode === 'pair') return [...base, ...bao, ...more];
    if (o.account === 'provisioner') return [...base, '--tier', 'standard', ...db, ...bao, ...more];
    const wait = mode === 'out' ? ['--pods-wait-seconds', '2'] : []; // 2700 in the chart
    return [...base, ...db, ...bao, ...wait, '--transit-key', `tenant-${id}`, '--move-folder', '/move', '--encrypted-columns', 'public.orders.card', ...more];
  }

  /** Starts a Job, without waiting. As in the chart: no root, nothing writable but /tmp and the folder of the run. */
  async start(mode, o) {
    const account = o.account ?? 'tenant-acme';
    const name = this.c(`job-${++this.jobs}`);
    const S = '/var/run/secrets/kubernetes.io/serviceaccount';
    await pm(['run', '-d', '--name', name, '--label', LABEL, '--network', `cad-pm-${this.name}`, '--read-only', '--tmpfs', '/tmp:rw,size=512m,mode=1777', '--cap-drop', 'all', '--security-opt', 'no-new-privileges', '--memory', '1g',
      '--secret', `cad-pm-${this.name}-sa-${account},target=${S}/token,uid=1654,mode=0400`, '--secret', `cad-pm-${this.name}-api-ca,target=${S}/ca.crt,uid=1654,mode=0400`,
      '--secret', `cad-pm-${o.ca ?? this.name}-db-ca,target=db-ca,uid=1654,mode=0400`, '--secret', `cad-pm-${this.name}-bao-ca,target=bao-ca,uid=1654,mode=0400`, '-e', 'KUBERNETES_SERVICE_HOST=kubernetes.default.svc', '-e', 'KUBERNETES_SERVICE_PORT=8443',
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
  async reaches(job, count = 1) { await until(90, 'the held request', async () => { if ((await this.ctl({ do: 'held' })).held === count) return true; if (!(await this.runs(job))) throw new Wrong(`the Job ended before: ${(await this.end(job)).why}`); return false; }); }
  release(path) { return this.ctl({ do: 'release', path }); } // of one path, or all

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
