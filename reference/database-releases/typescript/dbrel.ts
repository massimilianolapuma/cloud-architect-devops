// TypeScript with MongoDB: the same verbs and exit codes as python/dbrel.py, around migrate-mongo.
// Node runs this file as it is (types are stripped). Packages come from DR_MODULES.
import { createHash, randomUUID } from 'node:crypto';
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { createInterface } from 'node:readline';
import { pathToFileURL } from 'node:url';
import type { ClientSession, Db, MongoClient as Client } from 'mongodb';
import * as names from './names.ts';
import { options } from './tls.ts';

type Build = { release: string; previous: string | null; shape: string; migrations: string[]; asks_owner_mark?: boolean; backfill?: string; needs_backfill?: string[]; removes?: string[] };
type Query = Record<string, any>;
const env = (n: string, d = ''): string => process.env[n] || d;
const MODULES = env('DR_MODULES'); const load = createRequire(join(MODULES, 'x.js'));
const { MongoClient, Timestamp } = load('mongodb') as typeof import('mongodb');
const ROOT = env('DR_ROOT'); const json = (f: string) => JSON.parse(readFileSync(join(ROOT, f), 'utf8'));
const BUILDS: Record<string, Build> = json('builds.json'); const MIGRATIONS: Record<string, { file: string }> = json('migrations.json');
const BUILD = env('DR_BUILD'); const me = BUILDS[BUILD]!; const ATTEMPT = Number(env('DR_ATTEMPT', '1'));
const DB = env('DR_DB'); const BREAK = new Set(env('DR_BREAK').split(',')); const SHARED = env('DR_SHARED') === '1';
const sleep = (ms: number) => new Promise<void>((r) => { setTimeout(r, ms); });
const M = { maxTimeMS: 5000 }; const MAJORITY = { writeConcern: { w: 'majority' as const, wtimeoutMS: 5000 } }; const WC = { w: 'majority', wtimeout: 5000 };

class Stop extends Error { code: number; constructor(code: number, why: string) { super(why); this.code = code; } }
const refuse = (why: string): never => { throw new Stop(11, `refused: ${why}`); };
const say = (s: string) => { process.stdout.write(`${s}\n`); };
const pause = async (point: string) => { if (env('DR_PAUSE') === point) { say(`PAUSED ${point}`); await sleep(600_000); } };
const login = (r: string) => names.login(DB, r); const releaseOf = (l: string) => names.releaseOf(DB, l);
const compare = (a: string, b: string) => { const [x, y] = [a, b].map((v) => v.split('.').map(Number)); for (let i = 0; i < 3; i += 1) if ((x![i] ?? 0) !== (y![i] ?? 0)) return (x![i] ?? 0) - (y![i] ?? 0); return 0; };
const connect = (user = env('DR_USER'), source = DB, more = {}): Promise<Client> => {
  const host = env('DR_HOST', '127.0.0.1');
  return MongoClient.connect(`mongodb://${host.includes(':') ? `[${host}]` : host}:${env('DR_PORT', '27017')}/?directConnection=true&retryWrites=false&retryReads=false`,
    { ...options(host, env('DR_DB_CA')), auth: { username: user, password: env('DR_PASSWORD') }, authSource: source, serverSelectionTimeoutMS: 8000, maxPoolSize: 2, ...more });
};
const set = (s: Iterable<string>) => `[${[...s].sort().join(', ')}]`;

// --- facts --------------------------------------------------------------------------------------------
async function read(db: Db, session?: ClientSession) {
  const o = { session, ...M }; const s: any = await db.collection<any>('release_state').findOne({ _id: 1 }, o);
  const last = await db.collection('release_log').find({ result: 0 }, o).sort({ at: -1, _id: -1 }).limit(1).toArray();
  const all = async (c: string, f: string) => new Set((await db.collection(c).find({}, o).toArray()).map((x) => x[f] as string));
  const files = await all('changelog', 'fileName'); const id = (f: string) => Object.keys(MIGRATIONS).find((k) => `${MIGRATIONS[k]!.file}.ts` === f) ?? f;
  return { newest: s?.newest ?? null, previous: s?.previous ?? null, newestBuild: s?.newestBuild ?? null, isNew: s?.isNew ?? false, mark: s?.ownerMark ?? false, last: (last[0]?.release ?? null) as string | null,
    list: new Set([...files].map(id)), shut: await all('release_shut', '_id'), started: await all('release_started', 'login'),
    backfill: Object.fromEntries((await db.collection('release_backfill').find({}, o).toArray()).map((b) => [String(b._id), b.status as string])) };
}
type Facts = Awaited<ReturnType<typeof read>>;
const log = (db: Db, direction: string, result: number) => db.collection<any>('release_log').insertOne({ at: new Date(), release: me.release, build: BUILD, attempt: ATTEMPT, direction, result }, MAJORITY);
const users = async (db: Db) => ((await db.command({ usersInfo: 1, ...M })).users as { user: string; roles: { role: string }[] }[]).filter((u) => releaseOf(u.user));
const collections = async (db: Db) => (await db.listCollections({ type: 'collection' }, { nameOnly: true, ...M }).toArray()).map((c) => c.name).filter((n) => !n.startsWith('release_') && !n.startsWith('changelog') && !n.startsWith('system.'));

// One document with a lease and an owner. A killed migrator's lock is free when its lease ends.
async function takeLock(db: Db, seconds: number) {
  const owner = randomUUID(); const lease = Number(env('DR_LEASE_SECONDS', '30')) * 1000; const lock = db.collection<any>('release_lock'); const end = Date.now() + seconds * 1000;
  const until = { $add: ['$$NOW', lease] };
  try { await lock.insertOne({ _id: 'migrator', owner: null, until: new Date(0) }, MAJORITY); } catch (e: any) { if (e.code !== 11000) throw e; }
  for (;;) {
    if ((await lock.updateOne({ _id: 'migrator', $expr: { $lt: ['$until', '$$NOW'] } }, [{ $set: { owner, until } }], MAJORITY)).matchedCount) break;
    if (Date.now() > end) throw new Stop(12, "busy: another migrator has the tenant's lock");
    await sleep(200);
  }
  const renew = setInterval(() => { lock.updateOne({ _id: 'migrator', owner }, [{ $set: { until } }], MAJORITY).then((r) => { if (!r.matchedCount) { say('busy: the lease was lost'); process.exit(12); } }, () => process.exit(12)); }, lease / 3);
  return async () => { clearInterval(renew); await lock.updateOne({ _id: 'migrator', owner }, { $set: { until: new Date(0) } }, MAJORITY); };
}
// Asked before the first of the steps that end with the rights: here no transaction undoes them.
async function receivers(db: Db, releases: (string | null)[]) {
  return names.receivers(DB, me.release, releases, (await users(db)).map((u) => u.user)) ?? (() => { throw new Stop(12, `busy: the login of ${me.release} does not exist yet: no rights given`); })();
}
async function giveRights(db: Db, releases: (string | null)[]) {
  const { give, lacking } = await receivers(db, releases); for (const r of lacking) say(`login of ${r} does not exist: no rights given`);
  for (const n of give) await db.command({ grantRolesToUser: n, roles: ['app_rw'], writeConcern: WC });
}
async function takeRights(db: Db, names: string[]) { for (const n of names) await db.command({ revokeRolesFromUser: n, roles: ['app_rw'], writeConcern: WC }); }

// On a server of one tenant its sessions are ended; on a shared one `collMod` waits for a lock on every collection.
async function endOrBarrier(client: Client, db: Db, names: string[]) {
  if (BREAK.has('keep-sessions')) return;
  if (!SHARED) { if (names.length) await client.db('admin').command({ killAllSessions: names.map((user) => ({ user, db: DB })) }); return; }
  for (const c of await collections(db)) {
    try { await db.command({ collMod: c, maxTimeMS: Number(env('DR_LOCK_SECONDS', '5')) * 1000 }); } catch (e: any) { if (e.code === 50) refuse(`the barrier on ${c} waited for an open transaction until its limit; nothing was migrated`); throw e; }
  }
}

// --- the migrator -----------------------------------------------------------------------------------------
async function tool(client: Client, db: Db) {
  const mm = await import(pathToFileURL(join(MODULES, 'node_modules/migrate-mongo/lib/migrate-mongo.js')).href); const dir = mkdtempSync(join(tmpdir(), 'dbrel-'));
  try {
    writeFileSync(join(dir, 'package.json'), '{"type":"module"}'); mkdirSync(join(dir, 'm'));
    for (const m of me.migrations) copyFileSync(join(ROOT, 'typescript/migrations', `${MIGRATIONS[m]!.file}.ts`), join(dir, 'm', `${MIGRATIONS[m]!.file}.ts`));
    mm.config.set({ mongodb: { url: '', databaseName: DB, options: {} }, migrationsDir: join(dir, 'm'), changelogCollectionName: 'changelog', lockCollectionName: 'changelog_lock', lockTtl: 0, migrationFileExtension: '.ts', useFileHash: false, moduleSystem: 'esm' });
    const tries = Number(env('DR_LOCK_TRIES', '5'));
    for (let i = 1; ; i += 1) {
      try { await mm.up(db, client); return; } catch (e: any) {
        if (!/time limit|MaxTimeMSExpired/i.test(e.message)) throw e;
        say(`limit reached, try ${i} of ${tries}`); if (i === tries) throw new Stop(12, 'busy: a collection stayed locked'); await sleep(Number(env('DR_LOCK_PAUSE', '10')) * 1000);
      }
    }
  } finally { rmSync(dir, { recursive: true, force: true }); }
}
async function back(db: Db, f: Facts) {
  if (me.release !== f.newest && me.release !== f.previous) refuse(`${me.release} is not one of the two releases of this database (${f.newest}, ${f.previous})`);
  const lacks = me.migrations.filter((m) => !f.list.has(m)); if (lacks.length) refuse(`the database lacks ${set(lacks)}`);
  await receivers(db, []);
  // Several steps here. A backfill that this release would make stale starts again before it gets its rights.
  for (const b of await db.collection<any>('release_backfill').find({}, M).toArray()) if (compare(b.release, me.release) > 0) await db.collection<any>('release_backfill').updateOne({ _id: b._id }, { $set: { status: 'open', position: 0, differences: 0 } }, MAJORITY);
  await db.collection<any>('release_shut').deleteOne({ _id: me.release }, MAJORITY); f.shut.delete(me.release);
  await giveRights(db, [f.newest, f.previous].filter((r) => r && !f.shut.has(r))); await log(db, 'back', 0); say(`back to ${BUILD}: rights given, the tool is not called`);
}
function checkForward(f: Facts) {
  const lacks = [...f.list].filter((m) => !me.migrations.includes(m)); if (lacks.length) refuse(`this build lacks ${set(lacks)}, which the database has`);
  if (f.isNew) return;
  if (f.last !== me.release) {
    if (f.last !== me.previous) refuse(`the last run was of ${f.last}, not of ${me.previous}: no release is skipped`);
    if (!f.started.has(login(me.previous!))) refuse(`${me.previous} has never started on this tenant`);
  }
  if (me.asks_owner_mark && !f.mark) refuse("the owner's password was not changed after the adoption");
  for (const b of me.needs_backfill ?? []) if (f.backfill[b] !== 'complete') refuse(`the backfill ${b} is ${f.backfill[b] ?? 'missing'}, not complete`);
}
async function migrate(untilShut: boolean) {
  const client = await connect(); const db = client.db(DB); const state = db.collection<any>('release_state');
  const free = await takeLock(db, Number(env('DR_LOCK_WAIT', '5')));
  try {
    if (!(await state.findOne({ _id: 1 }, M))) { if ((await collections(db)).length) refuse('collections and no record of releases: a person adopts this database, once'); await state.insertOne({ _id: 1, newest: null, previous: null, newestBuild: null, isNew: true, ownerMark: true }, MAJORITY); } // nobody has worked in an empty database as the owner
    const f = await read(db);
    if (f.newestBuild && compare(BUILD, f.newestBuild) < 0) return await back(db, f);
    checkForward(f);
    // The pair, then the rights, then the sessions: a crash between them is made good by the next run.
    const previous = f.isNew ? null : me.previous; const keep = new Set([me.release, previous].filter((r): r is string => !!r && !f.shut.has(r)).map(login));
    for (const r of env('DR_OUT').split(',').filter(Boolean)) keep.delete(login(r)); // the proof repeats one shut-out
    const out = (await users(db)).map((u) => u.user).filter((u) => !keep.has(u));
    await state.updateOne({ _id: 1 }, { $set: { newest: me.release, previous, newestBuild: BUILD } }, MAJORITY);
    await takeRights(db, out); say('rights taken'); await pause('after-rights'); await endOrBarrier(client, db, out); await state.updateOne({ _id: 1 }, { $set: { shutOutAt: new Date() } }, MAJORITY); say(`pair (${me.release}, ${previous}); shut out: ${set(out)}`);
    if (untilShut) return say('shut out; the copy comes next');
    if (!f.isNew && !f.list.has('remove')) for (const o of me.removes ?? []) {
      const [c] = await db.collection('release_copies').find({ object: o, build: BUILD, attempt: ATTEMPT }, M).sort({ at: -1 }).limit(1).toArray(); if (!c) refuse(`no compared copy of ${o} from this run`);
      const p = join(env('DR_COPIES', '/copies'), c!.place); if (!existsSync(p) || createHash('sha256').update(readFileSync(p)).digest('hex') !== c!.sha256) refuse(`the copy of ${o} is gone or has changed: ${c!.place}`);
    }
    await pause('before-tool');
    if (me.migrations.some((m) => !f.list.has(m))) try { await tool(client, db); } catch (e: any) {
      if (e instanceof Stop) throw e;
      if (/ECONN|connection|topology|not primary/i.test(e.message)) throw new Stop(12, `busy: ${e.message}`);
      await log(db, 'forward', 10); throw new Stop(10, `the migration is wrong: ${e.message}`);
    }
    const now = await read(db); const missing = me.migrations.filter((m) => !now.list.has(m)); if (missing.length) throw new Stop(10, `the tool ended well and ${set(missing)} is not in the list`);
    await pause('before-rights'); await receivers(db, []);
    for (const [b, r, status] of [...(me.backfill ? [[me.backfill, me.release, f.isNew ? 'complete' : 'open']] : []), ...(f.isNew ? (me.needs_backfill ?? []).map((x) => [x, '1.6', 'complete']) : [])])
      await db.collection<any>('release_backfill').updateOne({ _id: b }, { $setOnInsert: { release: r, status, position: 0, differences: 0 } }, { upsert: true, ...MAJORITY });
    await giveRights(db, [now.newest, now.previous].filter((r) => r && !now.shut.has(r)));
    await state.updateOne({ _id: 1 }, { $set: { isNew: false } }, MAJORITY); await log(db, 'forward', 0); say(`${BUILD} done`);
  } finally { await free(); await client.close(); }
}

// --- the backfill --------------------------------------------------------------------------------------------
const toNumber = (code: unknown): number | null => (typeof code === 'string' && /^\d+$/.test(code) ? Number(code) : null);
const toCode = (n: number | null): string | null => (n === null ? null : String(n).padStart(4, '0'));
const exact = (code: unknown) => toNumber(code) !== null && toCode(toNumber(code)) === code;

async function backfill() {
  const client = await connect(); const db = client.db(DB); const name = me.backfill!; const batch = Number(env('DR_BATCH', '1000')); const end = Date.now() + Number(env('DR_RUN_SECONDS', '240')) * 1000;
  const fills = db.collection<any>('release_backfill'); const kept = db.collection<any>('release_kept'); const item = db.collection<any>('item');
  // The state is written in the transaction of the batch, so a slice and a return to R0 cannot both go on.
  const tx = <T>(run: (session: ClientSession) => Promise<T>) => client.withSession((s) => s.withTransaction(() => run(s), { readConcern: { level: 'snapshot' }, writeConcern: { w: 'majority' }, maxCommitTimeMS: 5000 })) as Promise<T>;
  try {
    while (Date.now() < end) {
      const r = await tx(async (session) => {
        const b = await fills.findOneAndUpdate({ _id: name }, { $inc: { slices: 1 } }, { session, ...M }); const f = await read(db, session);
        if (!f.mark) refuse("the owner's password was not changed after the adoption");
        if (!b || f.last !== me.release || b.status === 'complete') return { stop: `nothing to do: last run of ${f.last}, backfill ${b?.status ?? 'missing'}` };
        const rows = await item.find({ _id: { $gt: b.position } }, { session, ...M }).sort({ _id: 1 }).limit(batch).toArray(); let diff = b.differences;
        for (const x of rows) {
          if (BREAK.has('fill-gaps') && x.number != null) continue;
          if (!exact(x.code)) await kept.updateOne({ item: x._id, value: x.code }, { $set: { settled: false } }, { upsert: true, session, ...M });
          if ((x.number ?? null) !== toNumber(x.code)) { await item.updateOne({ _id: x._id }, { $set: { number: toNumber(x.code) } }, { session, ...M }); diff += 1; }
        }
        if (rows.length) await fills.updateOne({ _id: name }, { $set: { position: rows.at(-1)!._id, differences: diff } }, { session, ...M });
        return { rows: rows.length, status: b.status as string, diff };
      });
      if (r.stop) return say(r.stop);
      if (r.rows) { await pause('after-batch'); continue; }
      if (r.status === 'open') { await beginFinal(client, db, name); continue; }
      const open = await kept.countDocuments({ settled: false }, M); const rights = (await users(db)).some((u) => u.user === login(me.previous!) && u.roles.length > 0);
      const good = await tx(async (session) => {
        const b = await fills.findOne({ _id: name }, { session, ...M }); const f = await read(db, session); const ok = r.diff === 0 && open === 0 && f.shut.has(me.previous!) && !rights && b.status === 'final' && f.last === me.release;
        await fills.updateOne({ _id: name }, { $set: { status: ok ? 'complete' : 'open', position: 0, differences: 0 } }, { session, ...M }); return ok;
      });
      if (good) return say('complete');
      say(`not complete: ${r.diff} differences, ${open} values that a person has to settle`); if (open) return undefined;
    }
    return say('time is over: the next run goes on');
  } finally { await client.close(); }
}
async function beginFinal(client: Client, db: Db, name: string) {
  const free = await takeLock(db, 5);
  try {
    if ((await read(db)).last !== me.release) return;
    await db.collection<any>('release_shut').updateOne({ _id: me.previous }, { $set: { at: new Date() } }, { upsert: true, ...MAJORITY });
    const out = (await users(db)).map((u) => u.user).filter((u) => u === login(me.previous!)); await takeRights(db, out); await endOrBarrier(client, db, out); await pause('before-final');
    await db.collection<any>('release_backfill').updateOne({ _id: name, status: 'open' }, { $set: { status: 'final', position: 0, differences: 0 } }, MAJORITY); say(`final pass: ${me.previous} is shut out`);
  } finally { await free(); }
}

// --- the application --------------------------------------------------------------------------------------------
async function app() {
  if (env('DR_USER') !== login(me.release)) throw new Stop(3, `this build is ${me.release} and got the credential of ${env('DR_USER')}`);
  const client = await connect(undefined, undefined, { maxPoolSize: 1 }); const db = client.db(DB); const item = db.collection<any>('item'); const shape = me.shape; let session: ClientSession | undefined;
  const statuses = (write: boolean) => new Set(['active', 'held', ...(shape === 'R3' || shape === 'R4' || (shape === 'R2' && (!write || BREAK.has('new-value-early'))) ? ['paused'] : [])]);
  const put = async (q: Query) => {
    const code = q.code ?? toCode(q.number ?? null); const number = q.number ?? toNumber(code); const status = q.status ?? 'active';
    if (shape === 'R0') { if (typeof code !== 'string' || code.length > 8) throw new Error('refused: not a code'); } else if (shape !== 'R4' && !(exact(code) && code.length <= 8 && toNumber(code) === number)) throw new Error('refused: from R1 until R4 only values that both shapes hold exactly');
    if (!statuses(true).has(status)) throw new Error(`refused: ${me.release} does not write status ${status}`);
    const doc = { label: q.label ?? null, status, ...(['R0', 'R1', 'R2'].includes(shape) ? { code } : {}), ...(shape !== 'R0' ? { number } : {}) };
    // Only the fields that it knows. Replacing the document would erase what a newer release stored.
    if (BREAK.has('replace-record')) await item.replaceOne({ _id: q.id }, doc, { upsert: true, session });
    else await item.updateOne({ _id: q.id, ...(q.slow ? { $where: 'function () { sleep(4000); return true; }' } : {}) }, { $set: doc }, { upsert: !q.slow, session });
    return 'stored';
  };
  return async (q: Query): Promise<unknown> => {
    switch (q.op) {
      case 'freeze-put': process.kill(process.pid, 'SIGSTOP'); await sleep(50); return put(q);
      case 'put': return put(q);
      case 'start': await db.collection('release_started').insertOne({ login: login(me.release), build: BUILD, at: new Date() }, MAJORITY); return 'started';
      case 'del': return (await item.deleteOne({ _id: q.id }, { session })).deletedCount;
      case 'raw': return db.command(q.cmd);
      case 'begin': session = client.startSession(); session.startTransaction(); return 'begun';
      case 'commit': try { await session!.commitTransaction(); return 'committed'; } finally { await session!.endSession(); session = undefined; }
      case 'rows': {
        const old = (shape === 'R0' || shape === 'R1') && !BREAK.has('move-both'); const out: Query = {};
        for (const x of await item.find({}, { session }).sort({ _id: 1 }).toArray()) {
          if (!statuses(false).has(x.status)) throw new Error(`cannot read status ${x.status} of item ${x._id}`);
          const number = old ? toNumber(x.code) : x.number ?? null; out[x._id] = { label: x.label, number, code: old ? x.code : toCode(number), status: x.status };
        }
        return out;
      }
      default: throw new Error(`no operation ${q.op}`);
    }
  };
}

// --- the platform's part and a view of the facts, for the proof ----------------------------------------------------
async function admin() {
  const client = await connect(env('DR_ADMIN'), 'admin'); const db = client.db(DB); const moment = client.db(`moment_${DB}`); let held: ClientSession | undefined; const item = db.collection<any>('item');
  const copy = async (from: Db, to: Db) => {
    await to.dropDatabase();
    for (const { name } of await from.listCollections({ type: 'collection' }).toArray()) { if (name === 'release_lock' || name.startsWith('system.')) continue; const docs = await from.collection(name).find().toArray(); await to.createCollection(name); if (docs.length) await to.collection(name).insertMany(docs); for (const { v, ns, key, ...o } of await from.collection(name).indexes() as any[]) if (o.name !== '_id_') await to.collection(name).createIndex(key, o); }
  };
  const make = (user: string, roles: any[]) => db.command({ createUser: user, pwd: env('DR_PASSWORD'), roles, writeConcern: WC });
  const ops: Record<string, (q: Query) => Promise<unknown>> = {
    async reset() {
      await db.dropDatabase(); await db.command({ dropAllUsersFromDatabase: 1 }); await db.command({ dropAllRolesFromDatabase: 1 });
      const on = (collection: string, ...actions: string[]) => ({ resource: { db: DB, collection }, actions });
      await db.command({ createRole: 'app_rw', roles: [], privileges: [on('item', 'find', 'insert', 'update', 'remove'), ...['release_state', 'changelog', 'release_backfill', 'release_copies'].map((c) => on(c, 'find')), on('release_started', 'insert')] });
      // For the whole server, so only where the server is the tenant's own.
      if (!(await client.db('admin').command({ rolesInfo: 'end_sessions' })).roles.length) await client.db('admin').command({ createRole: 'end_sessions', roles: [], privileges: [{ resource: { cluster: true }, actions: ['killAnySession'] }] });
      await make(DB, ['dbOwner', ...(SHARED ? [] : [{ role: 'end_sessions', db: 'admin' }])]); await make(`backup_${DB}`, ['readWrite', { role: 'dbOwner', db: `scratch_${DB}` }]); return 'ready';
    },
    async names() { return (await users(db)).map((u) => u.user).sort(); }, // the logins of this tenant's releases
    async holds(q) { return (await users(db)).filter((u) => u.user === login(q.release)).flatMap((u) => u.roles.map((r) => r.role)); },
    'drop-login': (q) => db.command({ dropUser: login(q.release), writeConcern: WC }).then(() => 'dropped'),
    async remove() { await db.dropDatabase(); await db.command({ dropAllUsersFromDatabase: 1 }); await db.command({ dropAllRolesFromDatabase: 1 }); return 'gone'; },
    async logins(q) { for (const r of q.releases) { if ((await db.command({ usersInfo: login(r) })).users.length) await db.command({ updateUser: login(r), pwd: env('DR_PASSWORD') }); else await make(login(r), []); } return 'made'; },
    unmark: () => db.collection<any>('release_state').updateOne({ _id: 1 }, { $set: { ownerMark: false } }), // as in a database that a person has adopted
    mark: () => db.collection<any>('release_state').updateOne({ _id: 1 }, { $set: { ownerMark: true } }),
    async facts() {
      if (!(await db.collection<any>('release_state').findOne({ _id: 1 }))) return null; const f = await read(db); const [b] = await db.collection('release_backfill').find().toArray(); const there = (await collections(db)).includes('item');
      return { pair: [f.newest, f.previous], newestBuild: f.newestBuild, isNew: f.isNew, last: f.last, list: [...f.list].sort(), shut: [...f.shut].sort(), rights: (await users(db)).filter((u) => u.roles.some((r) => r.role === 'app_rw')).map((u) => releaseOf(u.user)).sort(),
        backfill: b?.status ?? null, position: b?.position ?? null, columns: there ? [...new Set((await item.find().toArray()).flatMap((x) => Object.keys(x)))].sort() : [], indexes: there ? (await item.indexes()).map((i) => i.name).sort() : [],
        copies: await db.collection('release_copies').countDocuments(), kept: (await db.collection('release_kept').find().sort({ item: 1 }).toArray()).map((k) => [k.item, k.value, k.settled]) };
    },
    async rows() { return Object.fromEntries((await item.find().sort({ _id: 1 }).toArray()).map(({ _id, ...x }) => [_id, x])); },
    seed: (q) => item.insertMany(q.rows.map(([_id, code]: [number, string]) => ({ _id, label: 'seed', code, status: 'active' }))).then(() => 'seeded'),
    async settle(q) { await item.updateOne({ _id: q.id }, { $set: { code: q.code } }); return (await db.collection('release_kept').updateMany({ item: q.id }, { $set: { settled: true } })).modifiedCount; },
    number: (q) => item.updateOne({ _id: q.id }, { $set: { number: q.number } }), // behind the application's back
    async hold(q) { held = client.startSession(); held.startTransaction(); await item.updateOne({ _id: q.id }, { $set: { held: 1 } }, { session: held }); return 'held'; },
    async unhold() { await held!.abortTransaction(); return 'free'; },
    give: (q) => db.command({ grantRolesToUser: login(q.release), roles: ['app_rw'], writeConcern: WC }),
    async clock() { return (await client.db('local').collection<any>('oplog.rs').find().sort({ $natural: -1 }).limit(1).toArray())[0].ts.toString(); },
    async oplog(q) { // in the server's own order: the late write, and the first write of the migrator after the barrier
      const from = Timestamp.fromString(q.from, 10); const all = await client.db('local').collection<any>('oplog.rs').find({ ts: { $gt: from } }).sort({ $natural: 1 }).toArray(); const text = (e: any) => JSON.stringify(e.o);
      return all.flatMap((e) => (e.ns === `${DB}.item` && /LATE/.test(text(e)) ? ['late'] : e.ns === `${DB}.release_state` && /shutOutAt/.test(text(e)) ? ['barrier'] : []));
    },
    snapshot: () => copy(db, moment).then(() => 'kept'),
    async restore() { await copy(moment, db); await moment.dropDatabase(); for (const u of await users(db)) await db.command({ updateUser: u.user, roles: [] }); return 'restored'; },
    'keep-unique-code': () => item.createIndex({ code: 1 }, { name: 'ux_code_if_present', unique: true, partialFilterExpression: { code: { $type: 'string' } } }),
    'drop-unique-code': () => item.dropIndex('ux_code_if_present'),
  };
  return (q: Query) => ops[q.op]!(q);
}
async function lines(run: (q: Query) => Promise<unknown>) {
  for await (const line of createInterface({ input: process.stdin })) { let out: unknown; try { out = { ok: (await run(JSON.parse(line))) ?? null }; } catch (e: any) { out = { error: `${e.code ?? e.name}: ${e.message}` }; } say(JSON.stringify(out)); }
}
const verb = process.argv[2];
try {
  if (verb === 'migrate') await migrate(process.argv.includes('--until-shut'));
  else if (verb === 'backfill') await backfill();
  else if (verb === 'tool-alone') { const c = await connect(); await tool(c, c.db(DB)); say('the tool ended without an error'); }
  else if (verb === 'app') await lines(await app());
  else if (verb === 'admin') await lines(await admin());
  else throw new Stop(2, 'unknown command');
  process.exit(0);
} catch (e: any) { say(e instanceof Stop ? e.message : `busy: ${e.code ?? e.name}: ${e.message}`); process.exit(e instanceof Stop ? e.code : 12); }
