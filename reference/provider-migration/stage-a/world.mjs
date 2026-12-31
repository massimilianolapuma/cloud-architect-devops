// Two hubs for stage A: the real tenant-manager twice, two registries, two record stores with their hook, real GnuPG
// keys, and a stand-in for each cluster (Hub/). Everything of a run is in one folder of mode 700, and `down` removes it.
//
// Where registry and store are is said by the caller: files here (the check without a machine), or the PostgreSQL and
// Git containers that records.sh started (the proof).
import { spawn, spawnSync } from 'node:child_process';
import { createHash, createHmac, generateKeyPairSync, randomBytes, randomUUID } from 'node:crypto';
import { chmodSync, copyFileSync, createWriteStream, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

export const HERE = fileURLToPath(new URL('.', import.meta.url));
export const BUILD = `sha256:${'1'.repeat(64)}`;
export const COLUMNS = ['public.orders.card'];
export const sleep = (ms) => new Promise((r) => { setTimeout(r, ms); });
const sha = (text) => `sha256:${createHash('sha256').update(text).digest('hex')}`;

export function sh(program, args, { env, input, quiet } = {}) {
  const r = spawnSync(program, args, { encoding: 'utf8', input, env: env ? { ...process.env, ...env } : process.env, maxBuffer: 1 << 26 });
  if (r.error) throw new Error(`${program}: ${r.error.code}`);
  if (r.status !== 0 && !quiet) throw new Error(`${program} ${args[0]} ended with ${r.status}: ${r.stderr.trim().split('\n').slice(-3).join(' | ')}`);
  return r;
}

const freePort = () => new Promise((resolve, reject) => {
  const s = createServer();
  s.once('error', reject);
  s.listen(0, '127.0.0.1', () => { const { port } = s.address(); s.close(() => resolve(port)); });
});

/** Each hub has a GnuPG home of its own: its own secret key, and the public keys of the other and of the emergency. */
export class Keys {
  constructor(root) {
    this.root = root;
    this.home = {};
    this.of = {};
  }

  make(name, uid = `${name} <${name}@cad.local>`) {
    const home = join(this.root, `g-${name}`); // short: the socket of the agent lives here
    mkdirSync(home, { mode: 0o700 });
    this.home[name] = home;
    sh('gpg', ['--homedir', home, '--batch', '--pinentry-mode', 'loopback', '--passphrase', '', '--quick-gen-key', uid, 'ed25519', 'sign', 'never']);
    this.of[name] = sh('gpg', ['--homedir', home, '--batch', '--with-colons', '--list-secret-keys']).stdout.split('\n').find((l) => l.startsWith('fpr:')).split(':')[9];
  }

  publicKey(whose) { return sh('gpg', ['--homedir', this.home[whose], '--batch', '--armor', '--export', this.of[whose]]).stdout; }
  trust(at, whose) { sh('gpg', ['--homedir', this.home[at], '--batch', '--import'], { input: this.publicKey(whose) }); }

  /** The public key of a hub that is elsewhere. It has to be the one of the fingerprint that was given. */
  given(at, { name, fingerprint, publicKey }) {
    sh('gpg', ['--homedir', this.home[at], '--batch', '--import'], { input: publicKey });
    const there = sh('gpg', ['--homedir', this.home[at], '--batch', '--with-colons', '--list-keys']).stdout.split('\n').filter((l) => l.startsWith('fpr:')).map((l) => l.split(':')[9]);
    if (!/^[0-9A-F]{40}$/.test(fingerprint) || !there.includes(fingerprint)) throw new Error(`the public key given for ${name} is not the one of its fingerprint`);
    this.of[name] = fingerprint;
  }

  /** The text, then one armored signature, as the service writes a record. */
  sign(text, whose) {
    const signature = sh('gpg', ['--homedir', this.home[whose], '--batch', '--pinentry-mode', 'loopback', '--passphrase', '', '--armor', '--local-user', this.of[whose], '--detach-sign'], { input: text }).stdout;
    return text + signature;
  }

  down() { for (const home of Object.values(this.home)) sh('gpgconf', ['--homedir', home, '--kill', 'all'], { quiet: true }); }
}

/** A record store as a folder: the repository, with the real hook behind one that can refuse a write, or hold it. */
class LocalStore {
  constructor(root, hub) {
    this.repo = join(root, `${hub}-records.git`);
    this.remote = this.repo;
    sh('sh', [join(HERE, '..', 'store', 'init.sh'), this.repo, hub]);
    renameSync(join(this.repo, 'hooks', 'pre-receive'), join(this.repo, 'hooks', 'pre-receive.real'));
    for (const h of ['pre-receive', 'post-receive']) { copyFileSync(join(HERE, 'store', h), join(this.repo, 'hooks', h)); chmodSync(join(this.repo, 'hooks', h), 0o755); }
  }

  set(flag) { writeFileSync(join(this.repo, flag), ''); }
  clear(flag) { rmSync(join(this.repo, flag), { force: true }); }
  has(flag) { return existsSync(join(this.repo, flag)); }
  names() { return sh('git', ['-C', this.repo, 'ls-tree', '-r', '--name-only', 'main']).stdout.split('\n').filter((n) => n && n !== '_store'); }
}

/** The same in the container that records.sh started. Its flags are files there. */
export class ContainerStore {
  constructor({ podman, container, repo, remote, hand }) { Object.assign(this, { podman, container, repo, remote, handRemote: hand.remote, handEnv: hand.env }); }
  run(...args) { return sh(this.podman[0], [...this.podman.slice(1), 'exec', this.container, ...args], { quiet: true }); }
  set(flag) { this.run('touch', `${this.repo}/${flag}`); }
  clear(flag) { this.run('rm', '-f', `${this.repo}/${flag}`); }
  has(flag) { return this.run('test', '-e', `${this.repo}/${flag}`).status === 0; }
  names() { return this.run('git', '-C', this.repo, 'ls-tree', '-r', '--name-only', 'main').stdout.split('\n').filter((n) => n && n !== '_store'); }
}

export class World {
  /**
   * `places[hub]`: { registry: { env, save(name), restore(name) }, store } from the caller; files here if it is left out.
   * With `local` (site-a or site-b) and `peer` ({ name, fingerprint, publicKey }) only that hub is made, as `a` or `b`; the
   * other one is elsewhere, and needs `keys.publicKey(local)`.
   */
  static async up({ say = () => {}, places, local, peer } = {}) {
    const w = new World();
    w.say = say;
    w.root = mkdtempSync(join(tmpdir(), 'pma-'));
    chmodSync(w.root, 0o700);
    w.keys = new Keys(w.root);
    w.token = { key: randomBytes(32), issuer: 'stage-a', audience: 'tenant-manager' };
    try {
      const hubs = ['site-a', 'site-b'].filter((h) => !local || h === local);
      if (local && (hubs.length !== 1 || !peer || peer.name === local)) throw new Error('one local hub, site-a or site-b, needs a peer with another name');
      for (const k of [...hubs, 'emergency', 'stranger', 'rita', 'sara']) w.keys.make(k);
      if (local) w.keys.given(local, peer);
      for (const hub of hubs) for (const other of [...hubs, 'emergency', 'rita', 'sara']) if (other !== hub) w.keys.trust(hub, other);
      sh('dotnet', ['build', join(HERE, 'Hub'), '-v', 'quiet', '-nologo']);
      for (const hub of hubs) w[hub.slice(-1)] = new HubProcess(w, hub, peer?.name ?? ['site-a', 'site-b'].find((h) => h !== hub), places?.[hub]);
      await Promise.all(hubs.map((hub) => w[hub.slice(-1)].start()));
      return w;
    } catch (e) {
      await w.down();
      throw e;
    }
  }

  jwt(role, sub) {
    const now = Math.floor(Date.now() / 1000);
    const b = (o) => Buffer.from(JSON.stringify(o)).toString('base64url');
    const text = `${b({ alg: 'HS256', typ: 'JWT' })}.${b({ iss: this.token.issuer, aud: this.token.audience, sub, role, iat: now, nbf: now - 5, exp: now + 7200 })}`;
    return `${text}.${createHmac('sha256', this.token.key).update(text).digest('base64url')}`;
  }

  async down() {
    await Promise.all([this.a?.kill(), this.b?.kill()]);
    this.keys?.down();
    rmSync(this.root, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 });
  }
}

export class HubProcess {
  constructor(world, name, peer, place) {
    Object.assign(this, { world, name, peer });
    this.dir = join(world.root, name);
    mkdirSync(join(this.dir, 'observed'), { recursive: true, mode: 0o700 });
    this.store = place?.store ?? new LocalStore(this.dir, name);
    const file = join(this.dir, 'registry.json');
    this.registry = place?.registry ?? {
      env: { HUB_MEMORY: file },
      save: (as) => { if (existsSync(file)) copyFileSync(file, join(this.dir, `${as}.saved`)); },
      restore: (as) => { rmSync(file, { force: true }); if (existsSync(join(this.dir, `${as}.saved`))) copyFileSync(join(this.dir, `${as}.saved`), file); },
    };
    this.cluster = { down: false, build: BUILD, jobs: [], arrivalIsGone: [], oldCopyIsGone: [] };
    this.say();
  }

  /** What the cluster is said to be, whole at every moment. */
  say() { const f = join(this.dir, 'cluster.json'); writeFileSync(`${f}.new`, JSON.stringify(this.cluster)); renameSync(`${f}.new`, f); }

  env(extra) {
    const { keys, token } = this.world;
    return {
      ...process.env, DOTNET_ENVIRONMENT: 'Production', Logging__LogLevel__Default: 'Warning',
      Auth__SigningKey: token.key.toString('base64'), Auth__Issuer: token.issuer, Auth__Audience: token.audience,
      Placement__StandardCluster: `pool-${this.name.slice(-1)}`, Registry__ApplySchema: 'true',
      Logins__Enabled: 'true', Observer__ProductsProject: 'products', // an arrival with a list is taken (ADR 0014)
      Moves__Hub: this.name, Moves__OnboardsFirst: 'site-a', Moves__SigningKey: keys.of[this.name], Moves__EmergencyKey: keys.of.emergency, Moves__GnupgHome: keys.home[this.name],
      Moves__Peers__0__Name: this.peer, Moves__Peers__0__Fingerprint: keys.of[this.peer], Moves__StoreRemote: this.store.remote, Moves__StoreWorkDir: join(this.dir, 'store-clone'),
      HUB_CLUSTER: join(this.dir, 'cluster.json'), HUB_OBSERVED: join(this.dir, 'observed'), ...this.registry.env, ...extra,
    };
  }

  /** Settings go through the environment, so no secret is in an argument. */
  async start(extra = {}) {
    this.port ??= await freePort();
    this.url = `http://127.0.0.1:${this.port}`;
    const log = createWriteStream(join(this.dir, 'log'), { flags: 'a', mode: 0o600 });
    this.child = spawn('dotnet', [join(HERE, 'Hub', 'bin', 'Debug', 'net11.0', 'Hub.dll')], { env: this.env({ ASPNETCORE_URLS: this.url, ...extra }), cwd: this.dir, stdio: ['ignore', 'pipe', 'pipe'] });
    this.child.stdout.pipe(log); this.child.stderr.pipe(log);
    this.gone = new Promise((r) => { this.child.once('exit', r); });
    for (let i = 0; i < 300; i++) {
      if (this.child.exitCode !== null) break;
      try { if ((await fetch(`${this.url}/tenants/none`)).status === 401) return; } catch { /* not yet */ }
      await sleep(100);
    }
    throw new Error(`${this.name} does not start: ${readFileSync(join(this.dir, 'log'), 'utf8').split('\n').filter(Boolean).slice(-4).join(' | ')}`);
  }

  /** SIGKILL: nothing is written any more, and nobody is told. */
  async kill() { if (this.child && this.child.exitCode === null && this.child.signalCode === null) { this.child.kill('SIGKILL'); await this.gone; } }
  async restart(extra) { await this.kill(); await this.start(extra); }

  async ask(method, path, body, role = 'operator', who = 'omar') {
    const r = await fetch(this.url + path, { method, headers: { authorization: `Bearer ${this.world.jwt(role, who)}`, ...(body ? { 'content-type': 'application/json' } : {}) }, body: body ? JSON.stringify(body) : undefined });
    const text = await r.text();
    let json = null;
    try { json = JSON.parse(text); } catch { /* a record is text */ }
    return { status: r.status, text, json, detail: json?.detail ?? '' };
  }

  post(id, step, body = {}, role, who) { return this.ask('POST', `/tenants/${id}/move/${step}`, body, role, who); }
  async row(id) { const r = await this.ask('GET', `/tenants/${id}`, null, 'reader'); return r.status === 404 ? null : r.json; }
  async record(id, generation, name) { const r = await this.ask('GET', `/move-records/${id}/${generation}/${name}`, null, 'reader'); return r.status === 200 ? r.text : null; }
  receive(record) { return this.ask('POST', '/move-records', { record }); }

  /** The service's own observer would write this once the cluster is as the file says. */
  async becomes(id, state, kind = state) {
    const name = `${Date.now()}-${randomUUID()}`;
    const at = join(this.dir, 'observed', name);
    writeFileSync(`${at}.new`, JSON.stringify({ id, state, kind })); renameSync(`${at}.new`, `${at}.json`);
    for (let i = 0; i < 100; i++) {
      if (existsSync(`${at}.done`)) return;
      if (existsSync(`${at}.refused`)) throw new Error(`${this.name}: ${id} did not become ${state}`);
      await sleep(50);
    }
    throw new Error(`${this.name}: nobody wrote that ${id} is ${state}`);
  }

  async onboard(id) {
    const r = await this.ask('POST', '/tenants', { id, displayName: `Test ${id}`, env: 'prod', tier: 'standard' });
    if (r.status !== 202) throw new Error(`${this.name}: ${id} is not onboarded: ${r.status} ${r.detail}`);
    await this.becomes(id, 'ready');
  }

  // ---- what the Jobs of the cluster would say. Real files and real keys are the matter of K2 to K4.

  job(id, generation, mode, number, result, succeeded = true) {
    this.cluster.jobs.push({ name: `move-${id}--${mode}-${this.cluster.jobs.length}`, tenant: id, generation, mode, number: number ?? null, succeeded, result });
    this.say();
  }

  madePair(id, generation) { this.job(id, generation, 'pair', null, { publicKey: (HubProcess.publicKey ??= newPublicKey()) }); }

  static line(id, generation, stop, data) {
    const h = (of) => sha(`${of} of ${data}`).slice(7);
    return `move-result/1 purpose=${stop ? `stop:${stop}` : 'rehearsal'} tenant=${id} generation=${generation} dump-sha256=${h('dump')} erasures-sha256=${h('erasures')} lists-sha256=${h('lists')} sealed-sha256=${h('sealed')}`;
  }

  ranOut(id, generation, stop, data = 'data') { this.job(id, generation, 'out', stop, { line: HubProcess.line(id, generation, stop, data) }); }
  rehearsed(id, generation, number, data = 'data') { this.job(id, generation, 'rehearsal', number, { line: HubProcess.line(id, generation, null, data) }); }

  loaded(id, generation, stop, line, { data = 'data', open = true, erasures = true } = {}) {
    const gone = sha(`erasures file of ${data}`);
    this.job(id, generation, 'in', stop, { source: sha(line), lists: sha(`lists of ${data}`), fieldsOpen: open, erasures: gone });
    if (erasures) this.job(id, generation, 'erasures', stop, { source: sha(line), erasures: gone, erasuresAdded: true });
  }

  forget(id) { this.cluster.jobs = this.cluster.jobs.filter((j) => j.tenant !== id); this.say(); }
  /** Of a refused arrival: the database that it had, and then its pair. */
  copyIsGone(id, generation) { this.cluster.oldCopyIsGone.push(id); this.cluster.arrivalIsGone.push(`${id}/${generation}`); this.say(); }
  log() { return readFileSync(join(this.dir, 'log'), 'utf8'); }
}

function newPublicKey() { return generateKeyPairSync('rsa', { modulusLength: 4096 }).publicKey.export({ type: 'spki', format: 'der' }).toString('base64'); }
export const leftovers = (root) => (existsSync(root) ? readdirSync(root) : []);
