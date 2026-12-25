// The twelve steps of a move (ADR 0018). See RUNBOOK.md.
//   move.mjs <move> <step> [options]        the last line begins with OK, REFUSED or NOT YET
// Exit: 0 OK, 1 refused, 2 the call leaves something unsaid, 3 not yet: the same step again.
//
// It decides nothing that a service has to refuse. What it asks for itself is what no service can know: that a named
// person looked, agreed or decided. Nothing here holds a password; tokens are read from files of mode 600.
import { createHash } from 'node:crypto';
import { createReadStream, createWriteStream } from 'node:fs';
import { chmod, mkdir, readFile, rename, rm, stat, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { Hub, NotYet, Refused, Usage, covers, merge, parseList } from './hub.mjs';

export const STEPS = ['open', 'prepare', 'rehearse', 'agree', 'stop', 'copy', 'load', 'decide', 'depart', 'accept', 'open-traffic', 'close'];
const FROM_SOURCE = ['lists', 'sealed', 'dump']; // and `result`, always last

/** What the services do not see (annex K). A person looks at each line before the move is opened. */
export const LOOK_AT = [
  'event triggers, and settings that only a superuser may set: such a tenant does not move this way',
  'extensions that are not trusted: the operator of the database makes them at the target before the load',
  'settings of database and role (ALTER DATABASE, ALTER ROLE): a person sets them at the target, the rehearsal shows a missing one',
  'more objects than the lock table holds; FORCE ROW LEVEL SECURITY',
  'encrypted values inside JSON or a longer text: ask the product\'s team, no program notices them',
  'columns encrypted with the tenant\'s key: all of them are named with --columns; stored columns computed from them',
  'size of the dump, against the volume and the scratch space of the Jobs; sealed fields fit into the memory of the Job',
  'jobs with effects outside; what lives outside the database',
];

export async function openMove(root, name, { fresh = false } = {}) {
  if (!/^[a-z0-9][a-z0-9-]{0,40}$/.test(name ?? '')) throw new Usage('the name of a move has lowercase letters, digits and hyphens');
  await mkdir(root, { recursive: true, mode: 0o700 });
  await chmod(root, 0o700);
  const folder = join(root, name);
  const file = join(folder, 'move.json');
  let data;
  try { data = JSON.parse(await readFile(file, 'utf8')); } catch (e) {
    if (e.code !== 'ENOENT') throw new Usage(`${file} cannot be read`);
    if (!fresh) throw new Usage(`there is no move ${name}: step 1 opens it`);
    await mkdir(folder, { recursive: true, mode: 0o700 });
    data = { move: name, steps: {}, log: [] };
  }
  return {
    folder, file, data,
    async save() {
      await writeFile(`${file}.new`, `${JSON.stringify(data, null, 2)}\n`, { mode: 0o600 });
      await rename(`${file}.new`, file);
    },
  };
}

/** One step of a move at a time. The lock of a script that was killed is taken over. */
async function locked(folder, action) {
  const lock = join(folder, 'lock');
  for (;;) {
    try { await writeFile(lock, String(process.pid), { flag: 'wx', mode: 0o600 }); break; } catch (e) {
      if (e.code !== 'EEXIST') throw e;
      const pid = Number(await readFile(lock, 'utf8').catch(() => ''));
      let alive = false;
      try { if (pid > 0) { process.kill(pid, 0); alive = true; } } catch (x) { alive = x.code === 'EPERM'; }
      if (alive) throw new NotYet(`another step of this move runs, process ${pid}`);
      await rm(lock, { force: true });
    }
  }
  try { return await action(); } finally { await rm(lock, { force: true }); }
}

const need = (o, ...names) => { for (const n of names) if (!o[n] || o[n] === true) throw new Usage(`--${n} is missing`); };
const person = (o, name) => { need(o, name); if (!/\S/.test(o[name])) throw new Usage(`--${name} is the name of a person`); return o[name].trim(); };
const sha256File = async (path) => { const h = createHash('sha256'); for await (const c of createReadStream(path)) h.update(c); return h.digest('hex'); };
const sleep = (seconds) => new Promise((r) => { setTimeout(r, seconds * 1000); });

/** The hashes that the result line names. The Job at the target checks them again; here they only show a file that did not come whole. */
export function hashesOf(line) {
  const found = Object.fromEntries([...line.matchAll(/ ([a-z]+)-sha256=([0-9a-f]{64})/g)].map((m) => [m[1], m[2]]));
  if (!line.startsWith('move-result/1 ') || FROM_SOURCE.some((n) => !found[n])) throw new NotYet('the result of the Job at the source is not whole');
  return found;
}

export class Move {
  constructor(state, hubs, { now = () => new Date(), wait = 3600, pause = 2, say = () => {}, fetch } = {}) {
    Object.assign(this, { state, m: state.data, hubs, now, wait, pause, say, fetch });
  }

  hub(name) {
    if (!Object.hasOwn(this.hubs, name)) throw new Usage(`${name} is not in the file of the hubs`);
    return new Hub(name, this.hubs[name], { fetch: this.fetch, pause: this.pause });
  }

  get source() { return this.hub(this.m.from); }
  get target() { return this.hub(this.m.to); }

  /** Hands a signed record over. The folder keeps a copy: it is no secret, and the services check the signature. */
  async record(kind, from, to) {
    const { tenant, generation } = this.m;
    const text = await from.record(tenant, generation, kind);
    if (!text) throw new NotYet(`${from.name} has no \`${kind}\` of ${tenant}, generation ${generation}, in its store`);
    await writeFile(join(this.state.folder, `${kind}.record`), text, { mode: 0o600 });
    await to.receive(text);
  }

  async files(kind, number) {
    const folder = join(this.state.folder, `${kind}-${number}`);
    await mkdir(folder, { recursive: true, mode: 0o700 });
    return folder;
  }

  // ---- the steps

  /** 1. */
  async open(o) {
    need(o, 'tenant', 'from', 'to', 'accepts');
    if (typeof o.columns !== 'string') throw new Usage('--columns is missing: schema.table.column,... or none');
    const [first, second, looked] = [person(o, 'by'), person(o, 'and'), person(o, 'looked')];
    if (first === second) throw new Usage('a move has two people');
    if (o.from === o.to) throw new Usage('a move has two hubs');
    if (this.m.steps['2'] && (this.m.tenant !== o.tenant || this.m.from !== o.from || this.m.to !== o.to)) throw new Usage('this move is of another tenant or of other hubs: another move gets another name');
    const [source] = [this.hub(o.from), this.hub(o.to)];
    const there = await source.tenant(o.tenant);
    if (!there) throw new Refused(`${o.from} has no tenant ${o.tenant}`);
    const build = there.product?.chart ?? o.build;
    if (!build) throw new Usage(`${o.from} shows no product of ${o.tenant}: --build sha256:...`);
    const { displayName, env, tier, class: kind, ring, state, generation } = there;
    Object.assign(this.m, {
      tenant: o.tenant, from: o.from, to: o.to, people: [first, second], accepts: o.accepts, columns: o.columns === 'none' ? [] : o.columns.split(','), build,
      was: { displayName, env, tier, class: kind, ring, state, generation }, looked: { by: looked, at: this.now().toISOString(), lines: LOOK_AT },
    });
    LOOK_AT.forEach((l) => this.say(`  looked at by ${looked}: ${l}`));
    return `move of ${o.tenant} from ${o.from} to ${o.to}, ${tier}, ${state}, build ${build}; the longest stop that the tenant accepts: ${o.accepts}`;
  }

  /** 2, in two calls: the key pair, then `arrival`. */
  async prepare() {
    const { tenant, from, was, build, columns } = this.m;
    const { source, target } = this;
    if (!this.m.sourceGeneration) {
      // Once: by the time of a second try the source has seen the new generation too.
      const highest = (await source.call('GET', `/tenants/${tenant}/move/highest-generation`, { role: 'reader' }))?.highestGeneration;
      if (!highest) throw new Refused(`${from} has never had ${tenant}`);
      this.m.sourceGeneration = highest;
      await this.state.save();
    }
    const { displayName, env, tier, class: kind, ring } = was;
    // Once `arrival` is said the target waits for the tenant, and the first call has nothing to go on with.
    const there = await target.tenant(tenant);
    const waits = there?.state === 'arriving' && there.generation === this.m.generation && there.move?.record && there.move.hub === from;
    const row = waits ? there : await target.post(tenant, 'arrival', { from, sourceGeneration: this.m.sourceGeneration, build, displayName, env, tier, class: kind, ring, encryptedColumns: columns });
    this.m.generation = row.generation;
    await this.state.save();
    if (!(await target.record(tenant, row.generation, 'arrival'))) {
      await target.job(tenant, ['pair'], { generation: row.generation, seconds: this.wait });
      await target.post(tenant, 'arrival/record');
    }
    await this.record('arrival', target, source);
    return `arriving at ${target.name}, generation ${row.generation}, build ${build}; \`arrival\` is in both stores`;
  }

  /** From the run at the source into the folder of the move. `erasures.json` goes first: the Job waits for it. */
  async fetchFiles(run, number) {
    const { tenant, was } = this.m;
    const { source } = this;
    const folder = await this.files(run, number);
    const erasures = await source.erasuresOf(tenant);
    await source.withFolder(tenant, `${run}-${number}`, { seconds: this.wait }, async (pod) => {
      if (!(await pod.has('result'))) await pod.writeText('erasures.json', JSON.stringify(erasures));
      await source.job(tenant, [run], { generation: was.generation, number, seconds: this.wait });
      const line = await pod.text('result');
      const hashes = hashesOf(line);
      for (const name of FROM_SOURCE) {
        const path = join(folder, name);
        if ((await sha256File(path).catch(() => null)) === hashes[name]) continue; // here already
        if ((await pod.read(name, createWriteStream(path, { mode: 0o600 }))) !== hashes[name]) throw new Refused(`${name} in the folder of ${run} ${number} is not the one that its result names`);
      }
      await writeFile(join(folder, 'result'), line, { mode: 0o600 });
    });
    return folder;
  }

  async bringFiles(run, number, folder) {
    const line = await readFile(join(folder, 'result'), 'utf8').catch(() => { throw new NotYet(`the files of ${run} ${number} are not here: the step that fetches them again`); });
    const hashes = hashesOf(line);
    await this.target.withFolder(this.m.tenant, `${run}-${number}`, { seconds: this.wait }, async (pod) => {
      for (const name of FROM_SOURCE) {
        if ((await pod.sha256(pod.path(name))) !== hashes[name]) await pod.write(name, createReadStream(join(folder, name)), hashes[name]);
      }
      await pod.writeText('result', line); // last: the Job waits for it
    });
  }

  /** 3. The tenant goes on working. */
  async rehearse() {
    const { tenant, generation, to, columns } = this.m;
    const { source, target } = this;
    const at = [this.now()];
    const number = (await source.tenant(tenant))?.move?.rehearsal ?? (await source.post(tenant, 'rehearsal', { generation, encryptedColumns: columns })).move.rehearsal;
    const folder = await this.fetchFiles('rehearsal', number);
    at.push(this.now());
    await source.post(tenant, 'copied', { to, generation, rehearsal: number });
    await this.record(`copied-rehearsal-${number}`, source, target);
    await this.bringFiles('rehearsal-in', number, folder);
    at.push(this.now());
    await target.job(tenant, ['in', 'rehearsal-in'], { generation, number, seconds: this.wait });
    at.push(this.now());
    await source.withFolder(tenant, `rehearsal-${number}`, { seconds: this.wait }, (pod) => pod.remove('erasures.json'));
    await source.call('DELETE', `/tenants/${tenant}/move/rehearsal`);
    await rm(folder, { recursive: true, force: true });
    const [made, carried, loaded] = [1, 2, 3].map((i) => Math.round((at[i] - at[i - 1]) / 1000));
    this.m.rehearsals = [...(this.m.rehearsals ?? []), { number, seconds: { made, carried, loaded } }];
    return `rehearsal ${number}: both lists equal; ${made} s to make the files, ${carried} s to carry them, ${loaded} s to load and compare; the copy was emptied`;
  }

  /** 4. */
  async agree(o) {
    need(o, 'at');
    if (Number.isNaN(Date.parse(o.at)) || !/(Z|[+-]\d\d:\d\d)$/.test(o.at)) throw new Usage('--at is a moment with its offset, 2027-03-01T21:00:00+01:00');
    this.m.agreed = { by: person(o, 'approver'), at: new Date(o.at).toISOString() };
    return `${this.m.agreed.by} agreed to the stop of ${this.m.tenant} on ${this.m.agreed.at}; releases are held from now on`;
  }

  /** 5. */
  async stop(o) {
    if (!this.m.agreed) throw new Usage('nobody has agreed to a moment: step 4');
    const { tenant, generation, columns, from } = this.m;
    const row = await this.source.tenant(tenant);
    if (row?.state === 'departing') {
      this.m.stop = row.move.stop; // a second try: the stop is there
    } else {
      if (o.unsent !== '0') throw new Usage('--unsent 0 --seen-by <name>: the relay has emptied the outbox of the product');
      this.m.unsent = { events: 0, by: person(o, 'seen-by') };
      this.m.stoppedAt = this.now().toISOString();
      this.m.stop = (await this.source.post(tenant, 'stop', { generation, encryptedColumns: columns })).move.stop;
    }
    return `0 events unsent; ${tenant} is stopped at ${from}, stop ${this.m.stop}`;
  }

  /** 6. */
  async copy() {
    const { tenant, generation, stop, to, from } = this.m;
    if (!stop) throw new Usage('there is no stop: step 5');
    const { source } = this;
    await this.fetchFiles('out', stop);
    await source.post(tenant, 'copied', { to, generation, stop });
    if (!(await source.record(tenant, generation, `copied-${stop}`))) throw new NotYet(`${from} has no \`copied-${stop}\` in its store`);
    await source.withFolder(tenant, `out-${stop}`, { seconds: this.wait }, (pod) => pod.remove('erasures.json'));
    return `0 Pods, 0 sessions, login closed; lists, dump and sealed fields are here; \`copied\`, stop ${stop}, is stored`;
  }

  async ended(mode, generation, number) {
    const jobs = (await this.target.call('GET', `/tenants/${this.m.tenant}/move/jobs`, { role: 'reader' })) ?? [];
    return jobs.some((j) => j.mode === mode && j.generation === generation && (j.number ?? number) === number && j.succeeded);
  }

  /** 7. */
  async load() {
    const { tenant, generation, stop } = this.m;
    if (!stop) throw new Usage('there is no stop: step 5');
    const { source, target } = this;
    await this.record(`copied-${stop}`, source, target);
    const folder = join(this.state.folder, `out-${stop}`);
    if (!(await this.ended('in', generation, stop))) await this.bringFiles('in', stop, folder);
    await target.job(tenant, ['in'], { generation, number: stop, seconds: this.wait });
    if (!(await this.ended('erasures', generation, stop))) await this.carryErasures(stop);
    await target.job(tenant, ['erasures'], { generation, number: stop, seconds: this.wait });
    await target.withFolder(tenant, `in-${stop}`, { seconds: this.wait }, (pod) => pod.remove('erasures.json', 'erasures-of-the-source.json'));
    await rm(folder, { recursive: true, force: true });
    return `both lists equal, every encrypted field opens with the key of ${target.name}, and its list of erasures has every line of ${source.name}`;
  }

  /** From the Pod to the store and back, in memory only. */
  async carryErasures(stop) {
    const { tenant, from } = this.m;
    const { target } = this;
    await target.withFolder(tenant, `in-${stop}`, { seconds: this.wait }, async (pod) => {
      if (!(await pod.has('erasures-of-the-source.json'))) throw new NotYet(`${target.name}: \`in\` has ended, and the erasures of ${from} are not in its folder. If a person deleted them: \`in\` has to run again`);
      let list;
      try { ({ list } = JSON.parse(await pod.text('erasures-of-the-source.json'))); } catch (e) { throw e instanceof NotYet ? e : new NotYet(`the erasures of ${from} cannot be read`); }
      const theirs = parseList(JSON.stringify(list ?? null), from);
      const ours = await target.erasuresOf(tenant);
      if (!covers(ours, theirs)) await target.writeErasures(tenant, merge(ours, theirs));
      // Read again: somebody else may write that list at the same time, and the store is what a restore will read.
      const now = await target.erasuresOf(tenant);
      if (!covers(now, theirs) || !covers(now, ours)) throw new NotYet(`${target.name}: the list of erasures was changed by somebody else meanwhile`);
      await pod.writeText('erasures.json', JSON.stringify(now));
    });
  }

  /** 8. */
  async decide(o) {
    const by = person(o, 'by');
    if (!!o.go === !!o.back) throw new Usage('--go or --back');
    this.m.decision = { go: !!o.go, by, at: this.now().toISOString() };
    return o.back ? this.back(o) : `${by} says go, ${this.m.decision.at}`;
  }

  /** The way back, until the acceptance. A person resumes the tenant at the source afterwards. */
  async back(o) {
    const by = person(o, 'by');
    const { tenant, generation, from } = this.m;
    const { source, target } = this;
    const row = await source.tenant(tenant);
    this.m.decision = { go: false, by, at: this.now().toISOString() };
    if (row?.state === 'departed') {
      await target.call('POST', `/tenants/${tenant}/move/refusal`);
      await this.record('refused', target, source);
      await source.call('POST', `/tenants/${tenant}/move/return`);
      this.m.ended = { how: 'refused', by, at: this.now().toISOString() };
      return `${tenant} is back at ${from}, suspended: a person resumes it. Generation ${generation} is used up; another move prepares another`;
    }
    if (row?.state === 'departing') await source.call('DELETE', `/tenants/${tenant}/move/stop`);
    delete this.m.stop;
    delete this.m.stoppedAt;
    return `the stop is called off, ${tenant} stays at ${from}; the arrival at ${target.name} waits for another stop, or is refused there`;
  }

  /** 9. */
  async depart() {
    if (!this.m.decision?.go) throw new Usage('nobody has said go: step 8');
    const { tenant, generation, to, was } = this.m;
    await this.source.post(tenant, 'departure', { to, generation });
    await this.record('departure', this.source, this.target);
    return `departed, generation ${was.generation} to ${generation}; \`departure\` is in both stores`;
  }

  /** 10. No way back from here. */
  async accept() {
    const { tenant, generation, to, build } = this.m;
    const { target } = this;
    if ((await target.tenant(tenant))?.state === 'arriving') await target.call('POST', `/tenants/${tenant}/move/acceptance`);
    const end = Date.now() + this.wait * 1000;
    for (;;) {
      const row = await target.tenant(tenant);
      if (row?.state === 'ready' || row?.state === 'suspended') {
        this.m.acceptedAt ??= this.now().toISOString();
        return `accepted at ${to}, generation ${generation}, ${row.state}; build ${row.product?.chart ?? build}`;
      }
      const no = ((await target.call('GET', `/tenants/${tenant}/move/jobs`, { role: 'reader' })) ?? []).find((j) => j.mode === 'accepted' && j.generation === generation && j.refused);
      if (no) throw new Refused(`${tenant} is ${to}'s and stays closed: the Job ${no.name} refused: ${no.refused}`);
      if (Date.now() >= end) throw new NotYet(`${tenant} is accepted at ${to}, and not ready after ${this.wait} s`);
      await sleep(this.pause);
    }
  }

  /** 11. */
  async 'open-traffic'(o) {
    need(o, 'url');
    this.m.dns = { ...this.m.dns, changedBy: person(o, 'changed-by') };
    let status;
    try { status = (await (this.fetch ?? fetch)(o.url, { redirect: 'manual', signal: AbortSignal.timeout(30_000) })).status; } catch (e) { throw new NotYet(`${o.url} does not answer: ${e.cause?.code ?? e.name}`); }
    if (status >= 400) throw new NotYet(`${o.url} answers ${status}`);
    this.m.dns.firstRequest ??= this.now().toISOString();
    const minutes = this.m.stoppedAt ? Math.round((Date.parse(this.m.dns.firstRequest) - Date.parse(this.m.stoppedAt)) / 6000) / 10 : '?';
    return `the first request was served on ${this.m.dns.firstRequest}; the stop lasted ${minutes} minutes, and the tenant accepts ${this.m.accepts}`;
  }

  /** 12. The two offboarders ask with their own tokens; the service tells them apart. */
  async close(o) {
    const tried = person(o, 'tried-by');
    const { tenant, from } = this.m;
    const { source } = this;
    await this.record('taken', this.target, source);
    const until = async () => (await source.tenant(tenant))?.move?.copyPurgeAfter;
    if (!(await until())) {
      await this.unlessAsked(() => source.call('DELETE', `/tenants/${tenant}`, { role: 'offboarder', person: 0 }));
      await this.unlessAsked(() => source.call('POST', `/tenants/${tenant}/offboarding/approval`, { role: 'offboarder', person: 1 }));
    }
    const day = await until();
    if (!day) throw new NotYet(`${from} shows no date for the purge of the copy: two offboarders ask for it`);
    this.m.ended = { how: 'closed', by: tried, at: this.now().toISOString() };
    return `${tried} tried it; \`taken\` is at ${from}; the last day of the fallback period is ${day}`;
  }

  /** At a hub that the tenant left, the answer to an offboarding is 409 with a note, and the order is written down (ADR 0018). */
  async unlessAsked(call) {
    try { await call(); } catch (e) { if (!(e instanceof Refused) || !/ 409: /.test(e.message)) throw e; this.say(`  ${e.message}`); }
  }

  /** Runs a step, and writes down what it said. A step that did not end well leaves what it knows in the file. */
  async step(name, options) {
    const label = STEPS.includes(name) ? String(STEPS.indexOf(name) + 1) : name;
    if (this.m.ended && name !== 'close') throw new Usage(`this move has ended: ${this.m.ended.how}, ${this.m.ended.at}`);
    if (!this.m.tenant && name !== 'open') throw new Usage('the move is not open: step 1');
    if (!this.m.generation && !['open', 'prepare', 'agree'].includes(name)) throw new Usage('the target is not prepared: step 2');
    const began = this.now();
    const wrote = async (result, text) => {
      const entry = { step: label, name, at: began.toISOString(), seconds: Math.round((this.now() - began) / 1000), result, text };
      this.m.log.push(entry);
      if (result === 'OK') this.m.steps[label] = entry;
      await this.state.save();
    };
    try {
      const text = await this[name](options);
      await wrote('OK', text);
      return text;
    } catch (e) {
      if (!(e instanceof Usage)) await wrote(e instanceof Refused ? 'REFUSED' : 'NOT YET', e instanceof Refused || e instanceof NotYet ? e.message : `the script failed: ${e.name}`);
      throw e;
    }
  }
}

export function parse(argv) {
  const [move, step, ...rest] = argv;
  const name = STEPS[Number(step) - 1] ?? (STEPS.includes(step) || step === 'back' ? step : null);
  if (!move || !name) throw new Usage(`move.sh <move> <step> [options]; steps: ${STEPS.map((s, i) => `${i + 1} ${s}`).join(', ')}, and back`);
  const options = {};
  for (let i = 0; i < rest.length; i++) {
    const flag = /^--([a-z-]+)$/.exec(rest[i])?.[1];
    if (!flag || Object.hasOwn(options, flag)) throw new Usage(`${rest[i]} is not an option, or is there twice`);
    options[flag] = ['go', 'back'].includes(flag) ? true : rest[++i] ?? true;
  }
  return { move, name, options };
}

export async function main(argv, { env = process.env, say = console.log, ...rest } = {}) {
  let label = argv[1] ?? '';
  try {
    const { move, name, options } = parse(argv);
    label = STEPS.includes(name) ? `${STEPS.indexOf(name) + 1} ${name}` : name;
    if (!env.MOVE_HUBS) throw new Usage('MOVE_HUBS is not set: the file of the hubs');
    if ((await stat(env.MOVE_HUBS)).mode & 0o022) throw new Usage('others can write the file of the hubs');
    const hubs = JSON.parse(await readFile(env.MOVE_HUBS, 'utf8'));
    const state = await openMove(env.MOVE_DIR ?? join(tmpdir(), 'cad-move'), move, { fresh: name === 'open' });
    const text = await locked(state.folder, () => new Move(state, hubs, { say, wait: Number(env.MOVE_WAIT ?? 3600), pause: Number(env.MOVE_PAUSE ?? 2), ...rest }).step(name, options));
    say(`OK ${label}: ${text}`);
    return 0;
  } catch (e) {
    const [word, code] = e instanceof Refused ? ['REFUSED', 1] : e instanceof Usage ? ['REFUSED', 2] : ['NOT YET', 3];
    say(`${word} ${label}: ${e instanceof Refused || e instanceof Usage || e instanceof NotYet ? e.message : `the script failed: ${e.stack}`}`);
    return code;
  }
}

if (process.argv[1] === fileURLToPath(import.meta.url)) process.exitCode = await main(process.argv.slice(2));
