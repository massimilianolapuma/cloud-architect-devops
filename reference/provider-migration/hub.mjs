// What move.mjs does at one hub: its API, and the folder of a run through the Pod `carry`.
//
// The file of the hubs (MOVE_HUBS) names for each hub:
//   api         the address of tenant-manager
//   kubectl     the program and its first arguments, for example ["kubectl", "--context", "cad"]
//   exec        the user of the cluster who gets the right to `exec` into one Pod, for the time of one step
//   impersonate true: the calls of `exec` are made as that user, so that they have that right and no other
//   evidence    { "get": [...], "from": "..." }: the program that prints this hub's evidence record of a build, after it has
//               checked the signature; `{build}` in an argument is the chart's digest. `from`: who brings a missing one
//   images      optional, { "get": [...], "from": "..." }: the program that ends with 0 when this hub's registry has every
//               image of the build `{build}`, asked by digest. Without it a person looks, and step 2 wants their name
//   erasures    { "get": [...], "put": [...] }: the programs that read and write this hub's list of erasures in its
//               store. `{id}` in an argument is the tenant. The list goes through standard output and input only
// No token is in it. MOVE_ME names the file of the one person who runs this step, of mode 600: { "site-a": "<file of
// their token there>", "site-b": "..." }. What needs two people is two runs, each with the file of its own person.
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { readFile, stat } from 'node:fs/promises';
import { Readable, Transform } from 'node:stream';
import { pipeline } from 'node:stream/promises';

/** A service, a Job or a person said no. Nothing is tried again by itself. */
export class Refused extends Error {}
/** Nothing was decided, or something is not there yet. The same step goes on later. */
export class NotYet extends Error {}
/** The call of the script leaves something unsaid. */
export class Usage extends Error {}

/** A build is the digest of its chart. It goes into the arguments of programs, so nothing else passes. */
export function buildOf(value) {
  if (typeof value !== 'string' || !/^sha256:[0-9a-f]{64}$/.test(value)) throw new Refused(`${JSON.stringify(value)?.slice(0, 100)} is not a build: sha256: and 64 digits`);
  return value;
}
/** The arguments of a configured program. By a function: `$&` and the like in a value stay as they are. */
export const withValue = (args, name, value) => args.map((a) => a.replaceAll(`{${name}}`, () => value));

const NAME = /^[a-z0-9]([a-z0-9-]*[a-z0-9])?$/;
export const FOLDER = '/move';
const FILES = ['lists', 'sealed', 'dump', 'result', 'erasures.json', 'erasures-of-the-source.json'];

export async function secretFile(path) {
  const { mode } = await stat(path);
  if (mode & 0o077) throw new Usage(`${path} can be read by others: it needs mode 600`);
  return (await readFile(path, 'utf8')).trim();
}

// ---- what has to end when the script is told to end
const running = new Set(); const rights = new Map(); let ending = false;

/** For INT, TERM and HUP: ends the programs that run, then takes every right away that this process has made. */
export async function endAll() {
  ending = true;
  const all = [...running];
  all.forEach(({ child }) => child.kill('SIGTERM'));
  await Promise.all(all.map(({ closed }) => closed)); // a right that is just being made is made, or is not, before it is taken away
  const left = [];
  for (const [name, hub] of rights) await hub.dropRight(name).catch((e) => left.push(e.message));
  return left;
}

/** Runs a program without a shell. Input and output are streams; what it prints as an error is given back in short. */
export async function run([program, ...args], { input, output, last = false } = {}) {
  if (ending && !last) throw new NotYet('the script was told to end');
  // A group of its own: Ctrl-C reaches this script only, which then ends its programs in the right order.
  const child = spawn(program, args, { stdio: ['pipe', 'pipe', 'pipe'], detached: true });
  const entry = { child, closed: new Promise((r) => { child.once('close', r); child.once('error', r); }) };
  if (!last) { running.add(entry); entry.closed.then(() => running.delete(entry)); }
  let errors = '';
  child.stderr.on('data', (d) => { if (errors.length < 4000) errors += d; });
  const ended = new Promise((resolve, reject) => { child.on('error', reject); child.on('close', resolve); });
  const chunks = [];
  const read = output ? output(child.stdout) : (async () => { for await (const c of child.stdout) chunks.push(c); })();
  const given = input === undefined ? (child.stdin.end(), Promise.resolve())
    : pipeline(input instanceof Readable ? input : Readable.from([input]), child.stdin).catch((e) => { if (e.code !== 'EPIPE') throw e; });
  const code = await ended.catch((e) => { throw new NotYet(`${program} cannot be started: ${e.code ?? e.message}`); });
  await Promise.all([read, given]);
  return { code, text: Buffer.concat(chunks).toString('utf8'), errors: errors.trim() };
}

export class Hub {
  constructor(name, settings, { fetch = globalThis.fetch, pause = 2, token } = {}) {
    if (!NAME.test(name)) throw new Usage(`${name} is not the name of a hub`);
    for (const key of ['api', 'kubectl', 'exec', 'erasures']) if (!settings?.[key]) throw new Usage(`hub ${name}: ${key} is missing in the file of the hubs`);
    if (settings.tokens) throw new Usage(`hub ${name}: the file of the hubs holds no tokens. Each person has a file of their own (MOVE_ME)`);
    Object.assign(this, { name, ...settings, token, fetch, pause, namespace: settings.namespace ?? 'provisioning' });
  }

  // ---- the API

  /** Gives the answer, or null for 404 of a question. A refusal keeps the words of the service. */
  async call(method, path, { body, text = false } = {}) {
    if (typeof this.token !== 'string') throw new Usage(`MOVE_ME has no token for ${this.name}: one file, of the one person who runs this step`);
    let response;
    try {
      response = await this.fetch(new URL(path, this.api), {
        method, redirect: 'error', signal: AbortSignal.timeout(60_000),
        headers: { authorization: `Bearer ${await secretFile(this.token)}`, ...(body === undefined ? {} : { 'content-type': 'application/json' }) },
        ...(body === undefined ? {} : { body: JSON.stringify(body) }),
      });
    } catch (e) {
      if (e instanceof Usage) throw e;
      throw new NotYet(`${this.name} does not answer (${e.cause?.code ?? e.name}): nobody knows whether it did something, so the same step again`);
    }
    const said = await response.text();
    if (response.ok) return text ? said : said ? JSON.parse(said) : {};
    let detail = '';
    try { detail = JSON.parse(said).detail ?? ''; } catch { /* no JSON: the status says enough */ }
    if (response.status === 404 && method === 'GET') return null;
    const line = `${this.name} answers ${response.status}${detail ? `: ${detail}` : ` to ${method} ${path}`}`;
    throw response.status >= 500 ? new NotYet(line) : new Refused(line);
  }

  /** Who runs this step, by the subject of their token. The service checked the signature: it answered a call with it. */
  async subject() {
    if ((await this.call('GET', '/tenants')) === null) throw new NotYet(`${this.name} has no list of tenants`);
    try { const { sub } = JSON.parse(Buffer.from((await secretFile(this.token)).split('.')[1], 'base64url')); if (sub) return sub; } catch { /* said below */ }
    throw new Usage(`the token for ${this.name} names nobody`);
  }

  tenant(id) { return this.call('GET', `/tenants/${id}`); }
  post(id, step, body = {}) { return this.call('POST', `/tenants/${id}/move/${step}`, { body }); }
  record(id, generation, name) { return this.call('GET', `/move-records/${id}/${generation}/${name}`, { text: true }); }
  receive(record) { return this.call('POST', '/move-records', { body: { record } }); }

  /**
   * Waits for a Job of this very stop or rehearsal. One that refuses ends the step with its reason: nothing starts
   * it again. One that failed without a word is made again by the cluster, or by a person.
   */
  async job(id, modes, { generation, number, seconds }) {
    const end = Date.now() + seconds * 1000;
    for (;;) {
      const jobs = ((await this.call('GET', `/tenants/${id}/move/jobs`)) ?? [])
        .filter((j) => modes.includes(j.mode) && j.generation === generation && (number === undefined || j.number === undefined || j.number === null || j.number === number));
      const done = jobs.find((j) => j.succeeded);
      if (done) return done;
      const no = jobs.find((j) => j.refused);
      if (no) throw new Refused(`${this.name}: the Job ${no.name} refused: ${no.refused}`);
      if (Date.now() >= end) throw new NotYet(`${this.name}: no Job \`${modes[0]}\` has ended well after ${seconds} s`);
      await new Promise((r) => setTimeout(r, this.pause * 1000));
    }
  }

  // ---- the folder of a run

  /**
   * The right to `exec` into one Pod, by its name, for one user, while `action` runs (ADR 0008, X4). It is taken away
   * at the end, also of an action that failed and of a script that is told to end (endAll). `kill -9` leaves it: until
   * the next step of the move (dropRights), and at the longest until the Pod goes, for this one user and this one Pod.
   */
  async withFolder(id, claim, { seconds = 300 } = {}, action) {
    const pod = `carry-${id}--${claim}`;
    if (!NAME.test(id) || !/^(out|rehearsal|in|rehearsal-in)-[1-9][0-9]*$/.test(claim)) throw new Usage(`${pod} is not the Pod of a run`);
    const meta = { name: `move-exec-${id}--${claim}`, namespace: this.namespace, labels: { 'cad.piece': 'provider-migration', 'tenant.cad/id': id } };
    const right = [
      { apiVersion: 'rbac.authorization.k8s.io/v1', kind: 'Role', metadata: meta, rules: [
        { apiGroups: [''], resources: ['pods'], resourceNames: [pod], verbs: ['get'] },
        { apiGroups: [''], resources: ['pods/exec'], resourceNames: [pod], verbs: ['get', 'create'] }, // get: exec over WebSocket
      ] },
      { apiVersion: 'rbac.authorization.k8s.io/v1', kind: 'RoleBinding', metadata: meta, roleRef: { apiGroup: 'rbac.authorization.k8s.io', kind: 'Role', name: meta.name },
        subjects: [{ apiGroup: 'rbac.authorization.k8s.io', kind: 'User', name: this.exec }] },
    ];
    const waited = await run([...this.kubectl, '-n', this.namespace, 'wait', '--for=condition=Ready', `pod/${pod}`, `--timeout=${seconds}s`]);
    if (waited.code !== 0) throw new NotYet(`${this.name}: the Pod ${pod} is not there: ${firstLine(waited.errors)}`);
    rights.set(meta.name, this);
    try {
      const made = await run([...this.kubectl, 'apply', '-f', '-'], { input: JSON.stringify({ apiVersion: 'v1', kind: 'List', items: right }) });
      if (made.code !== 0) throw new NotYet(`${this.name}: the right for ${pod} cannot be made: ${firstLine(made.errors)}`);
      return await action(new Folder(this, pod));
    } finally {
      await this.dropRight(meta.name);
    }
  }

  async dropRight(name) {
    const gone = await run([...this.kubectl, '-n', this.namespace, 'delete', '--ignore-not-found', `rolebinding.rbac.authorization.k8s.io/${name}`, `role.rbac.authorization.k8s.io/${name}`], { last: true });
    if (gone.code !== 0) throw new NotYet(`${this.name}: THE RIGHT ${name} IS STILL THERE: ${firstLine(gone.errors)}`);
    rights.delete(name);
  }

  /** What a killed step has left, by label. Gives the names of what was removed. */
  async dropRights(id) {
    if (!NAME.test(id)) throw new Usage(`${id} is not the id of a tenant`);
    const gone = await run([...this.kubectl, '-n', this.namespace, 'delete', 'rolebindings.rbac.authorization.k8s.io,roles.rbac.authorization.k8s.io', '-l', `cad.piece=provider-migration,tenant.cad/id=${id}`, '-o', 'name']);
    if (gone.code !== 0) throw new NotYet(`${this.name}: NOBODY KNOWS WHETHER A RIGHT TO \`exec\` IS LEFT: ${firstLine(gone.errors)}`);
    return gone.text.split('\n').filter(Boolean);
  }

  // ---- what the target needs before a person says go

  async objects(what, ...where) {
    const got = await run([...this.kubectl, 'get', what, ...where, '-o', 'json']);
    if (got.code !== 0) throw new NotYet(`${this.name}: ${what} cannot be read: ${firstLine(got.errors)}`);
    try { return JSON.parse(got.text).items; } catch { throw new NotYet(`${this.name}: the answer about ${what} cannot be read`); }
  }

  /**
   * A completed base backup of the server that holds the tenant's database, begun after the load had ended. Both
   * times are the cluster's: that of the Job `in` of this very stop, and that of the backup.
   */
  async backupAfterLoad(id, generation, stop) {
    const name = `tenant_${id.replaceAll('-', '_')}`;
    const jobs = await this.objects('jobs.batch', '-n', this.namespace, '-l', `tenant.cad/id=${id},tenant.cad/mode=in,tenant.cad/generation=${generation},tenant.cad/stop=${stop}`);
    const loaded = jobs.map((j) => Date.parse(j.status?.completionTime)).filter((t) => !Number.isNaN(t)).sort((x, y) => y - x)[0];
    if (loaded === undefined) throw new NotYet(`${this.name}: nobody knows when the load of stop ${stop} ended: its Job is not there, or has not ended well`);
    const shared = (await this.objects('databases.postgresql.cnpg.io', '-A')).filter((d) => d.spec.name === name && d.spec.ensure !== 'absent').map((d) => [d.metadata.namespace, d.spec.cluster.name]);
    const own = (await this.objects('clusters.postgresql.cnpg.io', '-n', `tenant-${id}`)).filter((c) => c.spec.bootstrap?.initdb?.database === name).map((c) => [c.metadata.namespace, c.metadata.name]);
    const servers = [...shared, ...own];
    if (servers.length !== 1) throw new NotYet(`${this.name}: ${servers.length ? `${servers.map((s) => s.join('/')).join(' and ')} each say that they hold ${name}` : `no server says that it holds ${name}`}`);
    const [[namespace, server]] = servers;
    const good = (await this.objects('backups.postgresql.cnpg.io', '-n', namespace))
      .filter((b) => b.spec.cluster?.name === server && b.status?.phase === 'completed' && Date.parse(b.status.startedAt) > loaded)
      .sort((x, y) => Date.parse(x.status.startedAt) - Date.parse(y.status.startedAt))[0];
    if (!good) throw new NotYet(`${this.name}: no completed base backup of ${namespace}/${server} was begun after the load, which ended at ${new Date(loaded).toISOString()}. Make one and wait for it, or --no-backup "<reason>" if this installation backs up otherwise`);
    return { name: `${namespace}/${good.metadata.name}`, server: `${namespace}/${server}`, begun: good.status.startedAt, ended: good.status.stoppedAt };
  }

  /** Null: nobody told this script how to ask. */
  async hasImages(build) {
    if (!this.images) return null;
    if (!Array.isArray(this.images.get) || !this.images.from) throw new Usage(`hub ${this.name}: images needs get and from in the file of the hubs`);
    const got = await run(withValue(this.images.get, 'build', buildOf(build)));
    if (got.code !== 0) throw new NotYet(`${this.name}: the images of ${build} are not all in its registry, or it did not answer. ${this.images.from} brings them`);
    return true;
  }

  /** The writer of releases reads this record. Without it the accepted tenant gets no product. */
  async evidenceOf(build) {
    if (!Array.isArray(this.evidence?.get) || !this.evidence.from) throw new Usage(`hub ${this.name}: evidence (get, from) is missing in the file of the hubs`);
    const got = await run(withValue(this.evidence.get, 'build', buildOf(build)));
    let record;
    try { record = JSON.parse(got.text); } catch { /* said below */ }
    if (got.code !== 0 || record?.chart !== build || !record.build) throw new NotYet(`${this.name} has no signed evidence record of ${build}, and without it the tenant gets no product. ${this.evidence.from} brings it`);
    return record.build;
  }

  // ---- the list of erasures in this hub's store

  async erasuresOf(id) {
    if (!NAME.test(id)) throw new Usage(`${id} is not the id of a tenant`);
    const got = await run(withValue(this.erasures.get, 'id', id));
    if (got.code !== 0) throw new NotYet(`${this.name}: the list of erasures of ${id} cannot be read. A tenant without erasures has a list without lines`);
    return parseList(got.text, this.name);
  }

  async writeErasures(id, list) {
    if (!NAME.test(id)) throw new Usage(`${id} is not the id of a tenant`);
    const put = await run(withValue(this.erasures.put, 'id', id), { input: JSON.stringify(list) });
    if (put.code !== 0) throw new NotYet(`${this.name}: the list of erasures of ${id} cannot be written`);
  }
}

/** The error texts of kubectl name objects, no data. Those of the erasures' programs are never shown. */
const firstLine = (text) => text.split('\n')[0].slice(0, 300);

class Folder {
  constructor(hub, pod) { Object.assign(this, { hub, pod }); }

  exec(command, streams = {}) {
    const { hub } = this;
    return run([...hub.kubectl, ...(hub.impersonate ? ['--as', hub.exec] : []), '-n', hub.namespace, 'exec', ...(streams.input === undefined ? [] : ['-i']), this.pod, '-c', 'carry', '--', ...command], streams);
  }

  path(name) {
    if (!FILES.includes(name)) throw new Usage(`${name} is not a file of a move`);
    return `${FOLDER}/${name}`;
  }

  async sha256(path) {
    const { code, text } = await this.exec(['sha256sum', path]);
    return code === 0 ? text.split(' ')[0] : null;
  }

  has(name) { return this.exec(['test', '-f', this.path(name)]).then(({ code }) => code === 0); }

  /** Reads a file; `to` takes the stream. The hash is of what arrived, and has to be the one in the Pod. */
  async read(name, to) {
    const hash = createHash('sha256');
    const count = new Transform({ transform(chunk, _, next) { hash.update(chunk); next(null, chunk); } });
    const { code } = await this.exec(['cat', this.path(name)], { output: (stream) => pipeline(stream, count, to) });
    const here = hash.digest('hex');
    if (code !== 0 || here !== (await this.sha256(this.path(name)))) throw new NotYet(`${this.hub.name}: ${name} did not arrive whole from ${this.pod}`);
    return here;
  }

  /** In memory only: for the lists of erasures, which hold personal data. */
  async text(name) {
    const chunks = [];
    await this.read(name, async function (source) { for await (const c of source) chunks.push(c); });
    return Buffer.concat(chunks).toString('utf8');
  }

  /** Writes a file under another name, compares it, and puts it in its place by a rename: a Job may be waiting for it. */
  async write(name, input, sha256) {
    const path = this.path(name);
    await this.exec(['sh', '-c', 'cat > "$1.new"', 'sh', path], { input });
    if ((await this.sha256(`${path}.new`)) !== sha256) throw new NotYet(`${this.hub.name}: ${name} did not arrive whole in ${this.pod}`);
    const { code } = await this.exec(['mv', '-f', `${path}.new`, path]);
    if (code !== 0) throw new NotYet(`${this.hub.name}: ${name} cannot be put in its place in ${this.pod}`);
  }

  writeText(name, text) { return this.write(name, text, createHash('sha256').update(text).digest('hex')); }

  async remove(...names) {
    const paths = names.map((n) => this.path(n));
    await this.exec(['rm', '-f', ...paths, ...paths.map((p) => `${p}.new`)]);
    for (const n of names) if (await this.has(n)) throw new NotYet(`${this.hub.name}: ${n} IS STILL THERE in ${this.pod}`);
  }
}

// ---- lists of erasures (the form of reference/tenant-recovery)

/** No message repeats a line: they are personal data. */
export function parseList(text, whose) {
  let list;
  try { list = JSON.parse(text); } catch { throw new NotYet(`the list of erasures of ${whose} cannot be read`); }
  const good = list && !Number.isNaN(Date.parse(list.since)) && Array.isArray(list.lines) && list.lines.every((l) => ['at', 'table', 'column', 'value'].every((k) => typeof l?.[k] === 'string'));
  if (!good) throw new NotYet(`the list of erasures of ${whose} is not one`);
  return list;
}

const key = (l) => JSON.stringify([l.at, l.table, l.column, l.value]);
export const covers = (ours, theirs) => { const have = new Set(ours.lines.map(key)); return theirs.lines.every((l) => have.has(key(l))); };

/** This hub's list with the lines of the other. `since` stays: it says from when on this hub's list is whole. */
export function merge(ours, theirs) {
  const have = new Set(ours.lines.map(key));
  const lines = [...ours.lines, ...theirs.lines.filter((l) => !have.has(key(l)))];
  return { ...ours, lines: lines.sort((a, b) => Date.parse(a.at) - Date.parse(b.at)) };
}
