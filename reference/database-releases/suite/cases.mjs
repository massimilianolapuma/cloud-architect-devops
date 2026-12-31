// E0 and E2 to E7: the same cases for every engine and tool. Each returns after its assertions or throws.
import assert from 'node:assert/strict';
import { existsSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { Lines, Stack, sleep } from './harness.mjs';

const eq = assert.deepEqual;
const error = (a, why = /./) => { assert.ok('error' in a, `expected an error, got ${JSON.stringify(a)}`); assert.match(a.error, why); };
const R = (label, n, status = 'active') => ({ label, number: n, code: String(n).padStart(4, '0'), status });
const seed = (n) => ({ op: 'seed', rows: Array.from({ length: n }, (_, i) => [i + 1, String(i + 1).padStart(4, '0')]) });

export class World {
  constructor(stack, note) { this.s = stack; this.note = note; this.apps = []; this.admin = new Lines(stack.start('admin')); }
  do(op, more = {}) { return this.admin.ok({ op, ...more }); }
  logins(...releases) { return this.do('logins', { releases }); }
  async facts() { return { ...(await this.do('facts')), sessions: undefined }; }
  rows() { return this.do('rows'); }
  async empty(...releases) { await this.stopApps(); await this.do('reset'); await this.logins(...releases); }
  async fresh() { await this.empty('1.5'); await this.go('1.5.1'); }
  async stopApps() { await Promise.all(this.apps.splice(0).map((a) => a.end())); }
  async exit(code, build, more, args) { const r = await this.s.migrate(build, more, args); assert.equal(r.code, code, `${build}: exit ${r.code}, expected ${code}: ${r.out}`); return r; }
  async app(build, more) { const a = this.s.app(build, more); this.apps.push(a); return a.start(); }
  paused(verb, build, point, more = {}) { const run = this.s.start(verb, { DR_BUILD: build, DR_USER: this.s.owner(), DR_PAUSE: point, ...more }); return run.until(/PAUSED/).then(() => run); }
  async killed(run) { const r = await run.kill(); await this.s.unlock?.(this); return r; }
  // One release forward or back as the platform does it: the login, the migrator, the application.
  async go(build) {
    await this.logins(build.split('.').slice(0, 2).join('.'));
    if (build === '1.9.1') { const c = await this.gate('1'); assert.equal(c.code, 0, c.out); }
    await this.exit(0, build);
    return this.app(build);
  }
  async fill(more) { const r = await this.s.backfill(more); assert.equal(r.code, 0, r.out); return r; }
  async complete() { const r = await this.fill(); assert.equal((await this.facts()).backfill, 'complete', r.out); }
  // Forward, one build after the other, each application left running.
  async upTo(...builds) { const out = {}; for (const b of builds) { if (!b.startsWith('1.6') && (await this.facts()).last === '1.6') await this.complete(); out[b] = await this.go(b); } return out; }
  store() { return (this.dir ??= mkdtempSync(join(tmpdir(), 'cad-dbrel-copies-'))); }
  async gate(attempt, more = {}) { await this.exit(0, '1.9.1', { DR_ATTEMPT: attempt }, ['--until-shut']); return this.s.copy('1.9.1', attempt, this.store(), more); }
  async unchanged(build, why, more) { const before = await this.facts(); const r = await this.exit(11, build, more); assert.match(r.out, why); eq(await this.facts(), before, `${build}: a refusal changed something`); }
  async close() { await this.stopApps(); await this.admin.end(); if (this.dir) rmSync(this.dir, { recursive: true, force: true }); }
}

const reset = async (w, more, change = {}) => { const s = Object.assign(Object.create(Object.getPrototypeOf(w.s)), w.s, change); const a = new Lines(s.start('admin', more)); const r = await a.send({ op: 'reset' }); await a.end(); return r; };
const CERTS = process.env.DR_CERTS;
export const cases = {
  'E0 the server is verified: its own CA is accepted, another CA and a name that is not loopback are refused': async (w) => {
    const at = (DR_HOST, ca = '') => ({ DR_HOST, DR_DB_CA: ca && join(CERTS, ca) });
    eq(Object.keys(await reset(w, at('127.0.0.1'))), ['ok']);
    const refused = async (what, more, change) => { const a = await reset(w, more, change); error(a, w.s.untrusted); w.note(`${what}: ${a.error.split('\n')[0].slice(0, 160)}`); };
    await refused('the same server as "localhost.", no CA file', at('localhost.'));
    if (!w.s.linux) {
      eq(Object.keys(await reset(w, at('127.0.0.1', 'ca.crt'))), ['ok']);
      await refused('another CA', at('127.0.0.1', 'other.crt')); return;
    }
    // SqlClient takes no CA file: on Linux .NET reads SSL_CERT_FILE. The same program in a container beside the server.
    const linux = (ca, host = 'db.cad.test') => ({ argv: w.s.linux(CERTS, { SSL_CERT_FILE: `/certs/${ca}`, DR_HOST: host }), env: w.s.env });
    eq(Object.keys(await reset(w, {}, linux('ca.crt'))), ['ok']);
    await refused('on Linux, another CA', {}, linux('other.crt'));
    await refused('on Linux, the right CA and a name that is not in the certificate', {}, linux('ca.crt', '127.0.0.2'));
  },
  'E0 tenants whose names begin alike: tenant_acme moves, shuts out and is made again; tenant_acme_corp and tenant_acme_1_6 notice nothing': async (w) => {
    const of = (db) => { const env = { ...w.s.env, DR_DB: db }; const v = new World(new Stack(w.s.name, w.s.argv, env, { ...w.s, env }), () => {}); return v; };
    const acme = of('tenant_acme'); const others = [of('tenant_acme_corp'), of('tenant_acme_1_6')]; const all = [acme, ...others];
    try {
      for (const v of all) { await v.do('reset'); await v.logins('1.5'); await v.go('1.5.1'); await v.apps[0].ok({ op: 'put', id: 1, label: v.s.owner(), code: '0001' }); }
      const before = await Promise.all(others.map((v) => v.facts()));
      const same = async (when) => { for (const [i, v] of others.entries()) { eq(await v.facts(), before[i], `${v.s.owner()} ${when}`); await v.apps[0].ok({ op: 'put', id: 2, label: when, code: '0002' }); } }; // on the session of the beginning
      await acme.upTo('1.6.1', '1.7.1'); eq((await acme.facts()).rights, ['1.6', '1.7']); await same('after the moves');
      const names = await acme.do('names'); eq(names, ['tenant_acme__r_1_5', 'tenant_acme__r_1_6', 'tenant_acme__r_1_7']); eq(await others[1].do('names'), ['tenant_acme_1_6__r_1_5']);
      // The owner of tenant_acme_1_6 has the name that the login of 1.6 of tenant_acme once had.
      const r = await w.s.run('tool-alone', { DR_BUILD: '1.7.1', DR_DB: 'tenant_acme', DR_USER: 'tenant_acme_1_6' }); assert.notEqual(r.code, 0); assert.match(r.out, /permission denied for database|4060|Authentication failed/, 'refused at the door, not later'); w.note(`tenant_acme_1_6 in the database of tenant_acme: ${r.out.split('\n')[0].slice(0, 140)}`);
      await acme.stopApps(); await acme.do('reset'); await same('after a new start of tenant_acme'); eq(await acme.do('names'), []);
    } finally { for (const v of all) { await v.stopApps(); await v.do('remove').catch(() => {}); await v.close(); } }
  },
  'E2 an old release is out in every state of its connection: idle, frozen, in a statement, in a transaction, reconnecting': async (w) => {
    await w.fresh(); const { '1.6.1': r1 } = await w.upTo('1.6.1', '1.7.1');
    for (let i = 1; i <= 6; i += 1) await r1.ok({ op: 'put', id: i, label: 'before', number: i });
    const [idle, frozen, busy, tx, txFrozen] = await Promise.all(Array.from({ length: 5 }, () => w.app('1.6.1')));
    const before = await w.rows();
    const waiting = frozen.send({ op: 'freeze-put', id: 2, label: 'LATE', number: 2 });
    await tx.ok({ op: 'begin' }); await tx.ok({ op: 'put', id: 4, label: 'LATE', number: 4 });
    await txFrozen.ok({ op: 'begin' }); await txFrozen.ok({ op: 'put', id: 5, label: 'LATE', number: 5 });
    const txWaiting = txFrozen.send({ op: 'freeze-put', id: 6, label: 'LATE', number: 6 });
    const running = busy.send({ op: 'put', id: 3, label: 'LATE', number: 3, slow: true }); await sleep(700);
    await w.logins('1.8'); await w.exit(0, '1.8.1');
    error(await running); error(await tx.send({ op: 'commit' }));
    frozen.wake(); txFrozen.wake(); error(await waiting); error(await txWaiting);
    for (const a of [idle, frozen, busy, tx, txFrozen]) { error(await a.send({ op: 'put', id: 1, label: 'LATE', number: 1 })); error(await a.send({ op: 'put', id: 1, label: 'LATE', number: 1 }), w.s.denied); }
    eq(await w.rows(), before); eq((await w.facts()).rights, ['1.7', '1.8']);
  },
  'E2 broken: rights taken and sessions left, one write gets through': async (w) => {
    await w.fresh(); const { '1.6.1': r1 } = await w.upTo('1.6.1', '1.7.1'); await r1.ok({ op: 'put', id: 1, label: 'before', number: 1 });
    await r1.ok({ op: 'begin' }); await r1.ok({ op: 'put', id: 1, label: 'LATE', number: 1 });
    const r = await w.s.migrate('1.8.1', { DR_BREAK: 'keep-sessions', DR_LOCK_SECONDS: '1', DR_LOCK_TRIES: '1' }); w.note(`the migrator without the end of the sessions: exit ${r.code}`);
    await r1.ok({ op: 'commit' });
    assert.equal((await w.rows())[1].label, 'LATE', 'the control has to see the write');
    error(await r1.send({ op: 'put', id: 1, label: 'LATE2', number: 1 }), w.s.denied);
  },
  'E2 R1, R2, back to R1: R0 is refused; nothing changed': async (w) => {
    await w.fresh(); await w.upTo('1.6.1', '1.7.0'); await w.go('1.6.1');
    eq((await w.facts()).pair, ['1.7', '1.6']); await w.unchanged('1.5.1', /not one of the two releases/);
  },
  'E2 a login that was shut out can be dropped': async (w) => {
    await w.fresh(); await w.upTo('1.6.1', '1.7.1'); eq((await w.facts()).rights, ['1.6', '1.7']);
    // The platform takes back the right to connect, which it gave, and drops the login. All the rest is the migrator's.
    const drop = (release) => w.admin.send({ op: 'drop-login', release }); const holds = (release) => w.do('holds', { release }); const names = (...r) => r.map((x) => w.s.login(x));
    const left = await holds('1.5'); const out = await drop('1.5');
    assert.ok('ok' in out, `the login of 1.5 was not dropped: ${out.error}; it still holds: ${left.join(', ')}`);
    eq(left, []); eq(await w.do('names'), names('1.6', '1.7'));
    // The control: 1.6 has its rights. Only PostgreSQL refuses to drop it, so elsewhere what the login holds is the proof, not the drop.
    assert.ok((await holds('1.6')).length > 0, 'the control has to see the rights of 1.6');
    await w.stopApps(); // SQL Server refuses to drop a login with an open session, which would say nothing about rights
    const kept = await drop('1.6');
    if (w.s.keepsHolder) { error(kept, w.s.keepsHolder); eq(await w.do('names'), names('1.6', '1.7')); eq((await w.facts()).rights, ['1.6', '1.7']); } else { assert.ok('ok' in kept, `the login of 1.6 was not dropped: ${kept.error}`); eq(await w.do('names'), names('1.7')); w.note('this engine drops a login that still has its rights too'); }
  },
  'E2 the application as a Pod runs it: ready after its start row, a write every second, and a good end on SIGTERM': async (w) => {
    const ready = '/tmp/ready'; rmSync(ready, { force: true }); await w.fresh(); const run = w.s.start('serve', { DR_BUILD: '1.5.1', DR_USER: w.s.login('1.5') });
    try {
      await run.until(/1\.5\.1 started as /); const code = async () => (await w.rows())[1005]?.code; const end = Date.now() + 20000; const seen = new Set();
      while (seen.size < 2) { assert.ok(Date.now() < end, `two different values did not come: ${[...seen]}: ${run.out}`); const c = await code(); if (c) seen.add(c); await sleep(200); }
      assert.ok(existsSync(ready), 'the probe of the Pod looks for this file'); run.p.kill('SIGTERM'); assert.equal((await run.done).code, 0, run.out);
    } finally { await run.kill(); rmSync(ready, { force: true }); }
  },
  'E2 the application against each fact: every write is refused, its own start row is accepted': async (w) => {
    await w.fresh(); const { '1.6.1': a } = await w.upTo('1.6.1'); const before = await w.facts();
    for (const [what, q] of Object.entries(w.s.tamper)) { const r = await a.send(q); assert.ok('error' in r, `${what}: accepted: ${JSON.stringify(r)}`); assert.match(r.error, w.s.tamperDenied ?? w.s.denied, what); }
    for (const q of w.s.reads) await a.ok(q);
    await a.ok({ op: 'start' }); eq(await w.facts(), before);
    const wrong = await w.s.app('1.6.1', { DR_USER: w.s.login('1.5') }).run.done; assert.equal(wrong.code, 3, wrong.out);
  },
  'E3 1.6.2 to a 1.7.0 without its migration is refused, to 1.7.1 it runs': async (w) => {
    await w.fresh(); await w.upTo('1.6.1', '1.6.2'); await w.complete(); await w.logins('1.7');
    await w.unchanged('1.7.0', /lacks.*fix/); await w.exit(0, '1.7.1');
    assert.ok((await w.facts()).list.includes('note'));
  },
  'E3 a 1.7.0 back to a 1.6.2 with a migration of its own is refused, to 1.6.1 it runs': async (w) => {
    await w.fresh(); await w.upTo('1.6.1', '1.7.0'); await w.unchanged('1.6.2', /lacks.*fix/); await w.exit(0, '1.6.1');
  },
  'E3 R1 to R3 is refused; so is R3 when R2 was migrated and never started': async (w) => {
    await w.fresh(); await w.upTo('1.6.1'); await w.complete(); await w.logins('1.7', '1.8');
    await w.unchanged('1.8.1', /no release is skipped/);
    await w.exit(0, '1.7.1'); await w.unchanged('1.8.1', /never started/); await w.app('1.7.1'); await w.exit(0, '1.8.1');
  },
  'E3 R1 is refused until the owner\'s password was changed': async (w) => {
    await w.fresh(); await w.logins('1.6'); await w.do('unmark'); await w.unchanged('1.6.1', /owner's password/); await w.do('mark'); await w.go('1.6.1');
  },
  'E3 a new tenant starts with 1.6.1: a patch and the backfill are accepted, for no release has worked there as the owner': async (w) => {
    await w.empty('1.6'); await w.exit(0, '1.6.1'); await w.exit(0, '1.6.2'); assert.match((await w.fill()).out, /nothing to do/);
  },
  'E3 a new tenant whose list names a second release already: the first run gives rights to its own login only': async (w) => {
    await w.empty('1.5', '1.6'); await w.exit(0, '1.5.1'); eq((await w.facts()).rights, ['1.5']); eq(await w.do('holds', { release: '1.6' }), []);
  },
  'E3 its own login is missing: exit 12 and nothing given; made: exit 0': async (w) => {
    const busy = async (build, release) => assert.match((await w.exit(12, build)).out, new RegExp(`busy: the login of ${release} does not exist`));
    // A new tenant.
    await w.empty(); await busy('1.5.1', '1.5'); let f = await w.facts(); eq([f.isNew, f.last, f.rights], [true, null, []]);
    await w.logins('1.5'); await w.exit(0, '1.5.1'); eq((await w.facts()).rights, ['1.5']); const old = await w.app('1.5.1');
    // Forward: the release before keeps working, and the next run completes.
    await busy('1.6.1', '1.6'); f = await w.facts(); eq([f.pair, f.last, f.rights, f.backfill], [['1.6', '1.5'], '1.5', ['1.5'], null]);
    await old.ok({ op: 'put', id: 1, label: 'still served', number: 1 }); await w.logins('1.6'); await w.go('1.6.1'); eq((await w.facts()).rights, ['1.5', '1.6']);
    // Back to a release that was shut out and whose login has gone: it stays shut out, and the backfill stays complete.
    await w.complete(); await w.stopApps(); await w.do('drop-login', { release: '1.5' }); const before = await w.facts(); eq([before.shut, before.backfill], [['1.5'], 'complete']);
    await busy('1.5.1', '1.5'); eq(await w.facts(), before); await w.logins('1.5'); await w.exit(0, '1.5.1'); f = await w.facts(); eq([f.shut, f.backfill, f.rights], [[], 'open', ['1.5', '1.6']]);
  },
  'E3 a new tenant whose list names a second release already: the first run gives rights to its own login only': async (w) => {
    await w.empty('1.5', '1.6'); await w.exit(0, '1.5.1'); eq((await w.facts()).rights, ['1.5']); eq(await w.do('holds', { release: '1.6' }), []);
  },
  'E3 E4 a tenant on a withdrawn release: to its previous, then to the release after; the rows it wrote are read': async (w) => {
    await w.fresh(); const { '1.7.1': r2 } = await w.upTo('1.6.1', '1.7.1'); await r2.ok({ op: 'put', id: 1, label: 'by 1.7', number: 11 });
    const r1 = await w.go('1.6.2'); eq(await r1.ok({ op: 'rows' }), { 1: R('by 1.7', 11) }); await r1.ok({ op: 'put', id: 2, label: 'by 1.6', number: 12 });
    const next = await w.go('1.8.7'); eq(await next.ok({ op: 'rows' }), { 1: R('by 1.7', 11), 2: R('by 1.6', 12) });
    eq((await w.facts()).pair, ['1.8', '1.6']); error(await r2.send({ op: 'put', id: 1, label: 'LATE', number: 1 }));
  },
  'E3 a wrong migration: exit 10, the release before keeps working, and after a repair the next run completes': async (w) => {
    await w.fresh(); const { '1.7.1': r2 } = await w.upTo('1.6.1', '1.7.1'); await r2.ok({ op: 'put', id: 1, label: 'a', number: 1 }); await r2.ok({ op: 'put', id: 2, label: 'b', number: 2 }); await w.logins('1.8');
    await w.do('number', { id: 2, number: 1 }); const r = await w.exit(10, '1.8.1'); w.note(r.out.split('\n').at(-1).slice(0, 200)); const f = await w.facts(); eq([f.last, f.pair, f.rights, f.list.includes('relax')], ['1.7', ['1.8', '1.7'], ['1.7'], false]);
    await r2.ok({ op: 'put', id: 1, label: 'still served', number: 3 }); await w.exit(0, '1.8.1');
  },
  'E4 the neighbours: forward, write, back, write, forward, with a deletion; every value is read by both': async (w) => {
    await w.fresh(); let older = w.apps[0]; await older.ok({ op: 'put', id: 1, label: 'by 1.5', number: 1 }); let seen;
    const both = async (a, b) => { const x = await a.ok({ op: 'rows' }); eq(await b.ok({ op: 'rows' }), x); return x; };
    // R0 and R1: here the way back opens the backfill again.
    let newer = await w.go('1.6.1'); await both(older, newer); await w.complete();
    await newer.ok({ op: 'put', id: 61, label: 'new', number: 61 }); await newer.ok({ op: 'put', id: 62, label: 'to delete', number: 62 });
    older = await w.go('1.5.1'); await older.ok({ op: 'del', id: 62 }); await older.ok({ op: 'put', id: 61, label: 'changed by R0', number: 65 }); await both(older, newer);
    await w.exit(0, '1.6.1'); await w.exit(0, '1.6.2'); await w.complete(); older = newer;
    for (const [build, back] of [['1.7.1', '1.6.2'], ['1.8.1', '1.7.1'], ['1.9.1', null]]) {
      const n = Number(build[2]) * 10; newer = await w.go(build);
      await older.ok({ op: 'put', id: n, label: `old beside ${build}`, number: n });
      await newer.ok({ op: 'put', id: n + 1, label: `new ${build}`, number: n + 1 }); await newer.ok({ op: 'put', id: n + 2, label: 'to delete', number: n + 2 });
      await both(older, newer);
      if (back) { await w.exit(0, back); await older.ok({ op: 'put', id: n + 1, label: 'after the way back', number: n + 5 }); }
      await older.ok({ op: 'del', id: n + 2 }); await w.exit(0, build);
      seen = await both(older, newer); assert.ok(!(n + 2 in seen)); older = newer;
    }
    eq(Object.values(seen).map((r) => r.number).sort((a, b) => a - b), [1, 65, 70, 75, 80, 85, 90, 91]);
  },
  'E4 a new value of a status is read one release before it is written (flag on and off)': async (w) => {
    await w.fresh(); const { '1.7.1': r2, '1.8.1': r3 } = await w.upTo('1.6.1', '1.7.1', '1.8.1');
    await r3.ok({ op: 'put', id: 1, label: 'flag off', number: 1 }); await r3.ok({ op: 'put', id: 2, label: 'flag on', number: 2, status: 'paused' });
    eq(await r2.ok({ op: 'rows' }), { 1: R('flag off', 1), 2: R('flag on', 2, 'paused') }); error(await r2.send({ op: 'put', id: 3, label: 'x', number: 3, status: 'paused' }), /does not write/);
  },
  'E4 an old column that was unique: a rule that only ignores empty values refuses a write of R2; without the rule it is stored': async (w) => {
    await w.fresh(); const { '1.7.1': r2, '1.8.1': r3 } = await w.upTo('1.6.1', '1.7.1', '1.8.1');
    await r2.ok({ op: 'put', id: 1, label: 'a', number: 42 }); await w.do('keep-unique-code');
    // R3 does not know the old column: 0042 stays in item 1, and 42 is free again for item 2.
    await r3.ok({ op: 'put', id: 1, label: 'a', number: 50 }); await r3.ok({ op: 'put', id: 2, label: 'b', number: 42 }); await w.exit(0, '1.7.1');
    error(await r2.send({ op: 'put', id: 2, label: 'b again', number: 42 }), w.s.duplicate);
    await w.do('drop-unique-code'); await r2.ok({ op: 'put', id: 2, label: 'b again', number: 42 });
    eq(await r2.ok({ op: 'rows' }), { 1: R('a', 50), 2: R('b again', 42) }); error(await r2.send({ op: 'put', id: 3, label: 'c', number: 50 }), w.s.duplicate);
  },
  'E4 broken: reading and writing moved in one release, a new value written too early, a whole record replaced': async (w) => {
    await w.fresh(); const r0 = w.apps[0]; await w.upTo('1.6.1'); const bad = await w.app('1.6.1', { DR_BREAK: 'move-both' });
    await r0.ok({ op: 'put', id: 1, label: 'by R0', number: 7 }); assert.ok((await bad.ok({ op: 'rows' }))[1].number == null, 'R1 that reads the new column misses the value of R0');
    await w.fresh(); const { '1.6.1': r1 } = await w.upTo('1.6.1', '1.7.1'); const early = await w.app('1.7.1', { DR_BREAK: 'new-value-early' });
    await early.ok({ op: 'put', id: 1, label: 'x', number: 1, status: 'paused' }); error(await r1.send({ op: 'rows' }), /cannot read status/);
    await w.fresh(); const old = w.apps[0]; const { '1.6.1': one } = await w.upTo('1.6.1'); await one.ok({ op: 'put', id: 1, label: 'x', number: 9 });
    await old.ok({ op: 'put', id: 1, label: 'field by field', number: 9 }); assert.equal(Number((await w.rows())[1].number), 9);
    const replacing = await w.app('1.5.1', { DR_BREAK: 'replace-record' }); await replacing.ok({ op: 'put', id: 1, label: 'whole', number: 9 }); assert.ok((await w.rows())[1].number == null, 'the new value was erased');
  },
  'E5 backfill complete, R1\'s migrator runs again: R0 stays out; R2 is refused until complete': async (w) => {
    await w.fresh(); const r0 = w.apps[0]; await r0.ok({ op: 'put', id: 1, label: 'a', number: 5 }); await w.upTo('1.6.1'); await w.logins('1.7');
    await w.unchanged('1.7.1', /backfill number is open/);
    await r0.ok({ op: 'put', id: 1, label: 'a', number: 6 }); await w.complete(); assert.equal(Number((await w.rows())[1].number), 6);
    await w.exit(0, '1.6.1', { DR_ATTEMPT: '2' }); eq((await w.facts()).rights, ['1.6']);
    error(await r0.send({ op: 'put', id: 1, label: 'LATE', number: 9 })); error(await r0.send({ op: 'put', id: 1, label: 'LATE', number: 9 }), w.s.denied);
  },
  'E5 a value that one shape cannot hold is refused by R1, R2 and R3, and accepted by R4': async (w) => {
    await w.fresh(); const only = /only values that both shapes hold/; const { '1.6.1': r1 } = await w.upTo('1.6.1');
    error(await r1.send({ op: 'put', id: 1, code: '42' }), only); error(await r1.send({ op: 'put', id: 1, number: 123456789 }), only); await r1.ok({ op: 'put', id: 1, code: '0042' });
    for (const b of ['1.7.1', '1.8.1']) { const a = (await w.upTo(b))[b]; error(await a.send({ op: 'put', id: 1, number: 123456789 }), only); await a.ok({ op: 'put', id: 1, number: 12345678 }); }
    await (await w.go('1.9.1')).ok({ op: 'put', id: 1, number: 123456789 });
  },
  'E5 a backfill that is killed goes on; R0 writes behind it; no value is missed': async (w) => {
    await w.fresh(); const r0 = w.apps[0]; await w.admin.ok(seed(50)); await w.upTo('1.6.1');
    await w.killed(await w.paused('backfill', '1.6.1', 'after-batch', { DR_BATCH: '10' }));
    const f = await w.facts(); eq([f.backfill, Number(f.position)], ['open', 10]);
    await r0.ok({ op: 'put', id: 3, label: 'behind', number: 903 }); await w.fill({ DR_BATCH: '10' }); await w.complete();
    const rows = await w.rows(); assert.ok(Object.values(rows).every((r) => Number(r.code) === Number(r.number))); assert.equal(Number(rows[3].number), 903);
  },
  'E5 broken: a backfill that only fills gaps leaves the older value': async (w) => {
    await w.fresh(); const r0 = w.apps[0]; const { '1.6.1': r1 } = await w.upTo('1.6.1'); await r1.ok({ op: 'put', id: 1, label: 'a', number: 1 }); await r0.ok({ op: 'put', id: 1, label: 'a', number: 2 });
    await w.fill({ DR_BREAK: 'fill-gaps' }); const r = (await w.rows())[1]; assert.equal((await w.facts()).backfill, 'complete'); eq([r.code, Number(r.number)], ['0002', 1], 'the control has to see the wrong value');
  },
  'E5 a return to R0 that meets the beginning of the final pass waits; then R0 works and the backfill starts again': async (w) => {
    await w.fresh(); await w.apps[0].ok({ op: 'put', id: 1, label: 'a', number: 1 }); await w.upTo('1.6.1');
    const run = await w.paused('backfill', '1.6.1', 'before-final');
    assert.match((await w.exit(12, '1.5.1', { DR_LOCK_WAIT: '1' })).out, /busy/); await w.killed(run);
    await w.exit(0, '1.5.1'); const f = await w.facts(); eq([f.backfill, Number(f.position), f.shut, f.rights], ['open', 0, [], ['1.5', '1.6']]);
    await (await w.app('1.5.1')).ok({ op: 'put', id: 1, label: 'by R0', number: 2 });
    assert.match((await w.fill()).out, /nothing to do/, 'a slice of a release that is not the last in the log does nothing');
    await w.exit(0, '1.6.1', { DR_ATTEMPT: '2' }); await w.complete(); assert.equal(Number((await w.rows())[1].number), 2);
  },
  'E5 a frozen R0 at the final pass stores nothing': async (w) => {
    await w.fresh(); const r0 = w.apps[0]; await r0.ok({ op: 'put', id: 1, label: 'a', number: 1 }); await w.upTo('1.6.1');
    const late = r0.send({ op: 'freeze-put', id: 1, label: 'LATE', number: 9 }); await sleep(300); await w.complete(); r0.wake(); error(await late); assert.equal(Number((await w.rows())[1].number), 1);
  },
  'E5 an inexact value is kept aside; the backfill is complete only when a person has settled it': async (w) => {
    await w.fresh(); await w.do('seed', { rows: [[1, '42'], [2, '0002']] }); await w.upTo('1.6.1'); await w.fill(); await w.logins('1.7');
    const f = await w.facts(); eq([f.backfill, f.kept.map((k) => [Number(k[0]), k[1], Boolean(k[2])]), f.shut], ['open', [[1, '42', false]], ['1.5']]); await w.unchanged('1.7.1', /not complete/);
    await w.do('settle', { id: 1, code: '42' }); await w.fill(); assert.equal((await w.facts()).backfill, 'open', 'settled with a value that is still inexact');
    await w.do('settle', { id: 1, code: '0042' }); await w.complete(); assert.equal(Number((await w.rows())[1].number), 42);
  },
  'E5 a restore to the middle of a backfill: the migrator gives the rights again, and no value is missed': async (w) => {
    await w.fresh(); await w.admin.ok(seed(20)); await w.upTo('1.6.1');
    await w.killed(await w.paused('backfill', '1.6.1', 'after-batch', { DR_BATCH: '10' })); await w.stopApps();
    await w.do('snapshot'); await w.upTo('1.7.1'); await w.stopApps(); await w.do('restore');
    const f = await w.facts(); eq([f.pair, f.backfill, f.rights], [['1.6', '1.5'], 'open', []]); await w.logins('1.5', '1.6', '1.7');
    await w.exit(0, '1.6.1', { DR_ATTEMPT: '2' }); eq((await w.facts()).rights, ['1.5', '1.6']); await w.app('1.6.1'); await w.complete(); await w.go('1.7.1');
    assert.ok(Object.values(await w.rows()).every((r) => Number(r.code) === Number(r.number)));
  },
  'E6 R4 as one Job: shut out, copy, compare, remove; the values are read from the copy': async (w) => {
    await w.fresh(); const { '1.7.1': r2 } = await w.upTo('1.6.1', '1.7.1'); await r2.ok({ op: 'put', id: 1, label: 'a', number: 1 }); await r2.ok({ op: 'put', id: 2, label: 'b', number: 2 }); await w.upTo('1.8.1'); await w.logins('1.9');
    assert.match((await w.exit(11, '1.9.1')).out, /no compared copy/);
    const lacks = await w.gate('2', { DR_BREAK_COPY: '1' }); assert.equal(lacks.code, 11, lacks.out); assert.match(lacks.out, /not in the copy/); assert.equal(Number((await w.facts()).copies), 0); await w.exit(11, '1.9.1', { DR_ATTEMPT: '2' });
    const good = await w.gate('3'); assert.equal(good.code, 0, good.out); await w.s.loseCopies(w.store()); assert.match((await w.exit(11, '1.9.1', { DR_ATTEMPT: '3' })).out, /gone/);
    assert.equal((await w.rows())[1].code, '0001', 'a refusal removes nothing'); error(await r2.send({ op: 'rows' }));
    const again = await w.gate('4'); assert.equal(again.code, 0, again.out); w.note(again.out.split('\n').at(-1)); await w.exit(0, '1.9.1', { DR_ATTEMPT: '4' });
    assert.ok(!('code' in (await w.rows())[1])); eq((await w.s.readCopy(w.store())).map(([i, v]) => [Number(i), v]), [[1, '0001'], [2, '0002']]);
  },
  'E7 killed between taking the rights and ending the sessions, with an open transaction: a second run completes': async (w) => {
    await w.fresh(); const { '1.6.1': r1 } = await w.upTo('1.6.1', '1.7.1'); await r1.ok({ op: 'put', id: 1, label: 'before', number: 1 }); await r1.ok({ op: 'begin' }); await r1.ok({ op: 'put', id: 1, label: 'LATE', number: 1 }); await w.logins('1.8');
    await w.killed(await w.paused('migrate', '1.8.1', 'after-rights'));
    const f = await w.facts(); eq([f.pair, f.last], [['1.8', '1.7'], '1.7']); await w.exit(0, '1.8.1');
    error(await r1.send({ op: 'commit' })); assert.equal((await w.rows())[1].label, 'before');
  },
  'E7 killed inside a migration, and between two steps: a second run completes': async (w) => {
    await w.fresh(); await w.apps[0].ok({ op: 'put', id: 1, label: 'a', number: 1 }); await w.logins('1.6');
    for (const [build, id, more = {}] of w.s.kills) {
      const held = !more.DR_PAUSE; if (held) await w.do('hold', { id: 1 });
      const run = held ? w.s.start('migrate', { DR_BUILD: build, DR_USER: w.s.owner() }) : await w.paused('migrate', build, more.DR_PAUSE);
      if (held) await sleep(w.s.killAfter ?? 2500);
      await w.killed(run); await sleep(2500); if (held) await w.do('unhold'); // the server notices the lost client first
      const f = await w.facts(); w.note(`${build} killed ${held ? 'while it waited' : `at ${more.DR_PAUSE}`}: list [${f.list}], indexes [${f.indexes}]`); assert.ok(!f.list.includes(id), 'it was killed too late');
      if (w.s.invalidIndex && build === '1.6.2') assert.ok(f.indexes.includes('ix_item_label INVALID'), 'the killed build of the index has to leave it invalid');
      await w.exit(0, build); const g = await w.facts(); assert.ok(g.list.includes(id)); assert.ok(!g.indexes.some((i) => /INVALID/.test(i)));
    }
    assert.ok((await w.facts()).indexes.includes('ix_item_label'));
  },
  'E7 a first run that is killed: the next one goes on from its list, as a new tenant': async (w) => {
    await w.empty('1.7'); await w.killed(await w.paused('migrate', '1.7.1', 'before-rights'));
    const f = await w.facts(); eq([f.isNew, f.rights], [true, []]); await w.exit(0, '1.7.1'); const g = await w.facts();
    eq([g.isNew, g.pair, g.rights, g.backfill], [false, ['1.7', null], ['1.7'], 'complete']);
  },
  'E7 two migrators at once: one works, the other exits 12': async (w) => {
    await w.fresh(); await w.logins('1.6'); const first = await w.paused('migrate', '1.6.1', 'before-tool');
    assert.match((await w.exit(12, '1.6.1', { DR_LOCK_WAIT: '2' })).out, /busy/); await w.killed(first); await w.exit(0, '1.6.1');
  },
  'E7 a long transaction: the lock limit holds, the release before keeps working, and the next run completes': async (w) => {
    await w.fresh(); const r0 = w.apps[0]; await r0.ok({ op: 'put', id: 1, label: 'a', number: 1 }); await r0.ok({ op: 'put', id: 2, label: 'b', number: 2 }); await w.logins('1.6');
    const build = w.s.blocked ?? '1.6.1'; if (build !== '1.6.1') await w.exit(0, '1.6.1');
    await w.do('hold', { id: 1 }); const t = Date.now(); const r = await w.exit(12, build, { DR_LOCK_SECONDS: '1', DR_LOCK_TRIES: '2', DR_LOCK_PAUSE: '1' });
    w.note(`gave up after ${((Date.now() - t) / 1000).toFixed(1)} s: ${r.out.split('\n').at(-1)}`); assert.ok(Date.now() - t < 15000);
    await r0.ok({ op: 'put', id: 2, label: 'still served', number: 2 }); await w.do('unhold'); await w.exit(0, build);
  },
  'E7 the native tool alone, going back': async (w) => {
    await w.fresh(); await w.upTo('1.6.1', '1.7.1'); await w.stopApps(); const before = await w.facts(); const r = await w.s.run('tool-alone', { DR_BUILD: '1.7.0', DR_USER: w.s.owner() }); w.note(`exit ${r.code}: ${r.out.split('\n').at(-1).slice(0, 160)}`);
    assert.equal(r.code === 0, w.s.toolBackIsQuiet, r.out); eq((await w.facts()).columns, before.columns); await w.exit(0, '1.7.0');
  },
};
// Only the stacks with an image for the cluster have the command `serve`.
cases[Object.keys(cases).find((n) => n.includes('as a Pod runs it'))].needs = 'serves';
