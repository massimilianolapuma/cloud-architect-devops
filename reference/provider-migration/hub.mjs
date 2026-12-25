// What move.mjs does at one hub: its API, and the folder of a run through the Pod `carry`.
//
// The file of the hubs (MOVE_HUBS) names for each hub:
//   api         the address of tenant-manager
//   tokens      files of mode 600: reader, operator, and offboarder (two files, of two people)
//   kubectl     the program and its first arguments, for example ["kubectl", "--context", "cad"]
//   exec        the user of the cluster who gets the right to `exec` into one Pod, for the time of one step
//   impersonate true: the calls of `exec` are made as that user, so that they have that right and no other
//   erasures    { "get": [...], "put": [...] }: the programs that read and write this hub's list of erasures in its
//               store. `{id}` in an argument is the tenant. The list goes through standard output and input only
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

const NAME = /^[a-z0-9]([a-z0-9-]*[a-z0-9])?$/;
export const FOLDER = '/move';
const FILES = ['lists', 'sealed', 'dump', 'result', 'erasures.json', 'erasures-of-the-source.json'];

export async function secretFile(path) {
  const { mode } = await stat(path);
  if (mode & 0o077) throw new Usage(`${path} can be read by others: it needs mode 600`);
  return (await readFile(path, 'utf8')).trim();
}

/** Runs a program without a shell. Input and output are streams; what it prints as an error is given back in short. */
export async function run([program, ...args], { input, output } = {}) {
  const child = spawn(program, args, { stdio: ['pipe', 'pipe', 'pipe'] });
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
  constructor(name, settings, { fetch = globalThis.fetch, pause = 2 } = {}) {
    if (!NAME.test(name)) throw new Usage(`${name} is not the name of a hub`);
    for (const key of ['api', 'tokens', 'kubectl', 'exec', 'erasures']) if (!settings?.[key]) throw new Usage(`hub ${name}: ${key} is missing in the file of the hubs`);
    Object.assign(this, { name, ...settings, fetch, pause, namespace: settings.namespace ?? 'provisioning' });
  }

  // ---- the API

  /** Gives the answer, or null for 404 of a question. A refusal keeps the words of the service. */
  async call(method, path, { body, role = 'operator', person = 0, text = false } = {}) {
    const files = [this.tokens[role]].flat();
    if (!files[person]) throw new Usage(`hub ${this.name}: no token for ${role} ${person + 1}`);
    let response;
    try {
      response = await this.fetch(new URL(path, this.api), {
        method, redirect: 'error', signal: AbortSignal.timeout(60_000),
        headers: { authorization: `Bearer ${await secretFile(files[person])}`, ...(body === undefined ? {} : { 'content-type': 'application/json' }) },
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

  tenant(id) { return this.call('GET', `/tenants/${id}`, { role: 'reader' }); }
  post(id, step, body = {}) { return this.call('POST', `/tenants/${id}/move/${step}`, { body }); }
  record(id, generation, name) { return this.call('GET', `/move-records/${id}/${generation}/${name}`, { role: 'reader', text: true }); }
  receive(record) { return this.call('POST', '/move-records', { body: { record } }); }

  /**
   * Waits for a Job of this very stop or rehearsal. One that refuses ends the step with its reason: nothing starts
   * it again. One that failed without a word is made again by the cluster, or by a person.
   */
  async job(id, modes, { generation, number, seconds }) {
    const end = Date.now() + seconds * 1000;
    for (;;) {
      const jobs = ((await this.call('GET', `/tenants/${id}/move/jobs`, { role: 'reader' })) ?? [])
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
   * at the end, also of an action that failed; a killed script leaves it, and the next step of the move removes it.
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
    try {
      const made = await run([...this.kubectl, 'apply', '-f', '-'], { input: JSON.stringify({ apiVersion: 'v1', kind: 'List', items: right }) });
      if (made.code !== 0) throw new NotYet(`${this.name}: the right for ${pod} cannot be made: ${firstLine(made.errors)}`);
      return await action(new Folder(this, pod));
    } finally {
      await this.dropRight(meta.name);
    }
  }

  async dropRight(name) {
    const gone = await run([...this.kubectl, '-n', this.namespace, 'delete', '--ignore-not-found', `rolebinding.rbac.authorization.k8s.io/${name}`, `role.rbac.authorization.k8s.io/${name}`]);
    if (gone.code !== 0) throw new NotYet(`${this.name}: THE RIGHT ${name} IS STILL THERE: ${firstLine(gone.errors)}`);
  }

  // ---- the list of erasures in this hub's store

  async erasuresOf(id) {
    const got = await run(this.erasures.get.map((a) => a.replaceAll('{id}', id)));
    if (got.code !== 0) throw new NotYet(`${this.name}: the list of erasures of ${id} cannot be read. A tenant without erasures has a list without lines`);
    return parseList(got.text, this.name);
  }

  async writeErasures(id, list) {
    const put = await run(this.erasures.put.map((a) => a.replaceAll('{id}', id)), { input: JSON.stringify(list) });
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
