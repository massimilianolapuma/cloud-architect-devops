// Stage A of ADR 0018: two real tenant-manager with real signatures and two record stores, over HTTP. No cluster.
//   node stage-a/records.mjs               here: registry in memory, stores in folders. A check of these cases, no proof
//   node stage-a/records.mjs <places.json> the proof: PostgreSQL and Git server of each hub, as records.sh started them
//   ... --only P6,K                        some of the groups
// Nobody needs the script of the move: each request goes straight to an API. Beside each refusal the right one passes,
// so these are not services that refuse everything.
import { existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { main } from '../move.mjs';
import { Jobs } from './jobs.mjs';
import { BUILD, COLUMNS, ContainerStore, HERE, HubProcess, World, sh, sleep } from './world.mjs';

const args = process.argv.slice(2);
const only = args.includes('--only') ? args[args.indexOf('--only') + 1].split(',') : null;
const placesFile = args[0] && !args[0].startsWith('--') ? args[0] : null;
let w; let a; let b;
let passed = 0; const failed = [];
class Wrong extends Error {}
const is = (seen, want, what) => { if (JSON.stringify(seen) !== JSON.stringify(want)) throw new Wrong(`${what}: ${JSON.stringify(seen)}, not ${JSON.stringify(want)}`); };
const ok = async (call, what) => { const r = await call; if (r.status !== 202 && r.status !== 200) throw new Wrong(`${what}: ${r.status} ${r.detail || r.text.slice(0, 200)}`); return r; };
/** Refused with 409, for the reason that is meant, and nothing at that hub has changed. */
async function no(hub, id, call, why, what = why, status = 409) {
  const before = [JSON.stringify(await hub.row(id)), hub.store.names().length];
  const r = await call();
  if (r.status !== status || !r.detail.includes(why)) throw new Wrong(`${what}: ${r.status} ${r.detail}, expected ${status} "${why}"`);
  is([JSON.stringify(await hub.row(id)), hub.store.names().length], before, `${what}: row and store after a refusal`);
  return r.detail;
}
async function test(name, body) {
  if (only && !only.includes(name.split(' ')[0])) return;
  const began = Date.now();
  try { await body(); passed += 1; console.log(`PASS ${name} (${((Date.now() - began) / 1000).toFixed(1)} s)`); } catch (e) {
    failed.push(name); console.log(`FAIL ${name}: ${e instanceof Wrong ? e.message : e.stack}`);
    await Promise.all([a, b].map(async (h) => { ['hold', 'hold-after', 'refuse'].forEach((f) => h.store.clear(f)); h.cluster.down = false; h.say(); if (h.child.exitCode !== null || h.child.signalCode !== null) await h.start(); }));
  }
}

// ---- the steps of a move, as requests

const plan = async (from, id, more) => ({ from: from.name, sourceGeneration: (await from.ask('GET', `/tenants/${id}/move/highest-generation`, null, 'reader')).json.highestGeneration, build: BUILD, displayName: `Test ${id}`, env: 'prod', tier: 'standard', class: 'customer', ring: 'standard', encryptedColumns: COLUMNS, ...more });
async function carry(from, to, id, g, name) { await ok(to.receive(await from.record(id, g, name)), `${name} from ${from.name} to ${to.name}`); }
async function prepare(from, to, id, more) {
  const g = (await ok(to.post(id, 'arrival', await plan(from, id, more)), 'arrival')).json.generation;
  to.madePair(id, g);
  await ok(to.post(id, 'arrival/record'), 'arrival/record');
  await carry(to, from, id, g, 'arrival');
  return g;
}
const begin = async (at, id, g, what = 'stop') => (await ok(at.post(id, what, { generation: g, encryptedColumns: COLUMNS }), what)).json.move[what];
async function stopAndCopy(from, to, id, g, data = 'data', loads = {}) {
  const { generation } = await from.row(id);
  const stop = await begin(from, id, g);
  from.ranOut(id, generation, stop, data);
  await ok(from.post(id, 'copied', { to: to.name, generation: g, stop }), 'copied');
  await carry(from, to, id, g, `copied-${stop}`);
  if (loads) to.loaded(id, g, stop, HubProcess.line(id, generation, stop, data), { data, ...loads });
  return { stop, line: HubProcess.line(id, generation, stop, data) };
}
async function depart(from, to, id, g) { await ok(from.post(id, 'departure', { to: to.name, generation: g }), 'departure'); await carry(from, to, id, g, 'departure'); }
const accept = (at, id) => at.post(id, 'acceptance');
async function upToAcceptance(id, from = a, to = b, data = 'data') {
  if (!(await from.row(id))) await from.onboard(id);
  const g = await prepare(from, to, id);
  const { stop, line } = await stopAndCopy(from, to, id, g, data);
  await depart(from, to, id, g);
  return { g, stop, line };
}
async function finish(from, to, id, g) {
  await ok(accept(to, id), 'acceptance');
  await carry(to, from, id, g, 'taken');
  await to.becomes(id, 'ready');
  is([(await from.row(id)).state, (await to.row(id)).state], ['departed', 'ready'], 'where the tenant is');
}
async function refuseAndReturn(from, to, id, g) {
  to.copyIsGone(id, g);
  await ok(to.post(id, 'refusal'), 'refusal');
  await carry(to, from, id, g, 'refused');
  await ok(from.post(id, 'return'), 'return');
  is((await from.row(id)).state, 'suspended', 'the tenant after the return');
}
async function resume(at, id) { await ok(at.ask('DELETE', `/tenants/${id}/suspension`), 'resume'); await at.becomes(id, 'ready'); }
/** The text of a record with one line changed, signed by whoever is named. */
const forged = (record, change, by) => w.keys.sign(change(record.slice(0, record.indexOf('-----BEGIN PGP SIGNATURE'))), by);
/** The text of a `refused` without a departure, in the form of the service: its first line is that of any record. */
const refusal = (record, { id, g, target = 'site-b', closed = 'no' }) =>
  `${record.split('\n')[0]}\nkind: refused\nsource: site-a\ntarget: ${target}\nenvironment: prod\ntenant: ${id}\ngeneration: ${g}\nclosed: ${closed}\ndeparture: none\n`;
const line = (name, value) => (t) => t.replace(new RegExp(`^${name}: .*$`, 'm'), `${name}: ${value}`);

/** A person who holds the store's credential puts a file into it, as the runbook of a lost target says. */
function putByHand(hub, name, file) {
  const dir = mkdtempSync(join(w.root, 'hand-'));
  const env = { ...(hub.store.handEnv ?? {}), GIT_CONFIG_GLOBAL: '/dev/null' };
  sh('git', ['clone', '--quiet', hub.store.handRemote ?? hub.store.remote, dir], { env });
  mkdirSync(dirname(join(dir, name)), { recursive: true });
  writeFileSync(join(dir, name), file);
  sh('git', ['-C', dir, 'add', '--', name], { env });
  sh('git', ['-C', dir, '-c', 'user.name=people', '-c', 'user.email=people@cad.local', 'commit', '--quiet', '-m', name], { env });
  const r = sh('git', ['-C', dir, 'push', '--quiet', 'origin', 'HEAD:refs/heads/main'], { env, quiet: true });
  rmSync(dir, { recursive: true, force: true });
  return r.status === 0;
}

/** Sends a request, waits until the store holds its write, and kills the service there with SIGKILL. Then it starts again. */
async function killAtTheStore(hub, when, call) {
  hub.store.clear('held'); hub.store.set(when);
  const asked = call().then(() => 'answered', () => 'cut off');
  for (let i = 0; !hub.store.has('held'); i++) { if (i > 200) throw new Wrong('the store never held a write'); await sleep(50); }
  await hub.kill();
  is(await asked, 'cut off', 'the caller of a killed service');
  hub.store.clear(when);
  for (let i = 0; hub.store.has('held') && i < 100; i++) await sleep(50);
  await hub.start();
}

// ---- the cases

async function cases() {
  await test('W a tenant goes, comes back, and goes again', async () => {
    const id = 'w-acme';
    const { g } = await upToAcceptance(id);
    is(g, 2, 'generation at the target');
    await no(b, id, () => b.receive(forged('kind', () => 'no record\n', 'site-a')), '', 'a file that is no record');
    await finish(a, b, id, g);
    await no(a, id, () => a.ask('DELETE', `/tenants/${id}/suspension`), 'only a refusal');
    // Back: the old copy at the first hub goes by the agreement of two people.
    const back = { from: 'site-b', sourceGeneration: 2 };
    await no(a, id, async () => a.post(id, 'arrival', await plan(b, id)), 'two different offboarders');
    await ok(a.post(id, 'arrival/agreement', back, 'offboarder', 'rita'), 'the first agrees');
    is((await a.post(id, 'arrival/agreement', back, 'offboarder', 'rita')).status, 403, 'the same person twice');
    await ok(a.post(id, 'arrival/agreement', back, 'offboarder', 'sara'), 'the second agrees');
    const g3 = (await ok(a.post(id, 'arrival', await plan(b, id)), 'arrival back')).json.generation;
    a.madePair(id, g3);
    await no(a, id, () => a.post(id, 'arrival/record'), 'gone', 'the old copy is still there');
    a.cluster.oldCopyIsGone.push(id); a.say();
    await ok(a.post(id, 'arrival/record'), 'arrival/record');
    await carry(a, b, id, g3, 'arrival');
    await stopAndCopy(b, a, id, g3);
    await depart(b, a, id, g3);
    await finish(b, a, id, g3);
    const of = (h) => h.store.names().filter((n) => n.startsWith(`${id}/`));
    is(of(a), of(b), 'both stores have the same records');
  });

  await test('T the twelve steps of move.sh, a rehearsal, a way back, and both lists of erasures', async () => {
    const id = 't-acme';
    await a.onboard(id);
    const dir = mkdtempSync(join(w.root, 'move-'));
    const file = (name, text) => { const f = join(dir, name); writeFileSync(f, text, { mode: 0o600 }); return f; };
    const erasure = (value) => ({ at: '2026-02-01T00:00:00Z', table: 'persons', column: 'id', value });
    const kube = join(dir, 'kube');
    const hubs = Object.fromEntries([a, b].map((h, i) => {
      const list = file(`${h.name}.erasures`, JSON.stringify({ since: `2026-0${i + 1}-01T00:00:00Z`, lines: i ? [erasure('of the target')] : [erasure('9001')] }));
      return [h.name, {
        api: h.url, exec: 'anna', impersonate: true, kubectl: [process.execPath, fileURLToPath(new URL('kubectl.mjs', import.meta.url)), '--context', h.name],
        tokens: { reader: file(`${h.name}.reader`, w.jwt('reader', 'anna')), operator: file(`${h.name}.operator`, w.jwt('operator', 'anna')), offboarder: ['rita', 'sara'].map((p) => file(`${h.name}.${p}`, w.jwt('offboarder', p))) },
        erasures: { get: ['cat', list], put: ['tee', list] },
      }];
    }));
    process.env.KUBE_ROOT = kube;
    const env = { MOVE_HUBS: file('hubs.json', JSON.stringify(hubs)), MOVE_DIR: join(dir, 'moves'), MOVE_WAIT: '20', MOVE_PAUSE: '0.1' };
    const said = [];
    const step = async (code, ...argv) => { const lines = []; const got = await main(['one', ...argv], { env, say: (l) => lines.push(l) }); said.push(...lines); if (got !== code) throw new Wrong(`step ${argv[0]} ended with ${got}, not ${code}: ${lines.at(-1)}`); return lines.at(-1); };
    const jobs = new Jobs(w, id, kube, {});
    try {
      await step(2, '2');
      const open = ['1', '--tenant', id, '--from', 'site-a', '--to', 'site-b', '--by', 'Anna', '--accepts', '30 minutes', '--columns', COLUMNS.join(','), '--looked', 'Leo', '--build', BUILD];
      await step(2, ...open, '--and', 'Anna');
      await step(0, ...open, '--and', 'Bert');
      await step(0, '2'); await step(0, '2'); // a step can be run again
      await step(0, '3');
      is((await a.row(id)).state, 'ready', 'the tenant after the rehearsal');
      await step(2, '5', '--unsent', '0', '--seen-by', 'Leo');
      await step(0, '4', '--approver', 'Tina', '--at', '2027-03-01T21:00:00+01:00');
      await step(2, '5', '--unsent', '3', '--seen-by', 'Leo');
      await step(0, '5', '--unsent', '0', '--seen-by', 'Leo'); await step(0, '5');
      await step(0, 'back', '--by', 'Anna'); // called off, and stopped again
      await a.becomes(id, 'ready');
      await sleep(1100);
      await step(0, '5', '--unsent', '0', '--seen-by', 'Leo');
      await step(0, '6'); await step(0, '7'); await step(0, '7');
      await step(2, '9');
      await step(0, '8', '--go', '--by', 'Anna');
      await step(0, '9');
      const ready = (async () => { while ((await b.row(id)).state !== 'provisioning') await sleep(50); await b.becomes(id, 'ready'); })();
      await step(0, '10'); await ready;
      await step(3, '11', '--url', `${b.url}/none`, '--changed-by', 'Zoe'); // it answers 401: no product is here to serve anybody
      await step(0, '12', '--tried-by', 'Tina');
      is([(await a.row(id)).state, (await b.row(id)).state], ['departed', 'ready'], 'where the tenant is');
      const [ours] = [JSON.parse(readFileSync(join(dir, 'site-b.erasures'), 'utf8'))];
      is([ours.lines.map((l) => l.value).sort(), ours.since], [['9001', 'of the target'], '2026-02-01T00:00:00Z'], 'the list of the target');
      const files = (d) => (existsSync(d) ? readdirSync(d, { recursive: true, withFileTypes: true }).filter((e) => e.isFile()).map((e) => join(e.parentPath, e.name)) : []);
      is(files(join(kube, 'site-a', 'rights')).concat(files(join(kube, 'site-b', 'rights'))), [], 'no right to `exec` is left');
      is(files(kube).filter((f) => /erasures/.test(f)), [], 'no list of erasures is left in a folder');
      const kept = files(env.MOVE_DIR);
      is(kept.filter((f) => !/\/(move\.json|[a-z0-9-]+\.record)$/.test(f)), [], 'nothing but the move file and the signed records is left here');
      is(kept.some((f) => readFileSync(f, 'utf8').includes('9001')) || said.some((l) => l.includes('9001')), false, 'no erased person in the move file or on the screen');
    } finally { await jobs.end(); delete process.env.KUBE_ROOT; }
  });

  await test('P6 the target takes only the right departure', async () => {
    const id = 'p6t-acme';
    await a.onboard(id); await a.onboard('p6t-globex');
    const g = await prepare(a, b, id);
    await stopAndCopy(a, b, id, g);
    await no(b, id, () => accept(b, id), 'no `departure`');
    await ok(a.post(id, 'departure', { to: 'site-b', generation: g }), 'departure');
    const right = await a.record(id, g, 'departure');
    const wrong = {
      'one character changed': right.replace('ring: standard', 'ring: standarc'),
      'the key of nobody': forged(right, (t) => t, 'stranger'),
      'the key of the target': forged(right, (t) => t, 'site-b'),
      'another tenant': forged(right, line('tenant', 'p6t-globex'), 'site-a'),
      'another hub': forged(right, line('target', 'site-c'), 'site-a'),
      'another source': forged(right, line('source', 'site-c'), 'site-a'),
      'another generation': forged(right, line('generation', g + 1), 'site-a'),
    };
    const before = JSON.stringify(await b.row(id));
    for (const [what, record] of Object.entries(wrong)) {
      const r = await b.receive(record);
      if (![409, 404].includes(r.status)) throw new Wrong(`${what}: ${r.status} ${r.detail}`);
      is(b.store.names().filter((n) => n.endsWith('/departure') && n.startsWith('p6t')), [], `${what}: the store`);
    }
    is(JSON.stringify(await b.row(id)), before, 'the row after all of them');
    for (const [what, change] of [['another build', line('build', `sha256:${'2'.repeat(64)}`)], ['other data', line('lists', `sha256:${'3'.repeat(64)}`)]]) {
      // The source's own key and the right move: only the comparison with what is here can find these. Another id each, because a store takes one record for a name.
      const other = `p6t-${what.replace(' ', '-')}`;
      await a.onboard(other);
      const g2 = await prepare(a, b, other);
      await stopAndCopy(a, b, other, g2);
      await ok(a.post(other, 'departure', { to: 'site-b', generation: g2 }), 'departure');
      await ok(b.receive(forged(await a.record(other, g2, 'departure'), change, 'site-a')), what);
      await no(b, other, () => accept(b, other), what === 'another build' ? 'build' : 'lists', what);
    }
    await carry(a, b, id, g, 'departure');
    await finish(a, b, id, g);
  });

  await test('P6 the target accepts only what its two Jobs say', async () => {
    for (const [name, loads, why] of [['field', { open: false }, 'every encrypted field'], ['data', { data: 'other' }, 'not those of the departure'], ['erasures', { erasures: false }, 'erasures'], ['nojob', null, 'no Job']]) {
      const id = `p6j-${name}`;
      await a.onboard(id);
      const g = await prepare(a, b, id);
      const { stop, line: made } = await stopAndCopy(a, b, id, g, 'data', null);
      if (loads) b.loaded(id, g, stop, made, loads);
      await depart(a, b, id, g);
      await no(b, id, () => accept(b, id), why, name);
      b.forget(id); b.loaded(id, g, stop, made);
      await finish(a, b, id, g);
    }
  });

  await test('P6 the source signs only what is closed, in this stop', async () => {
    const id = 'p6s-acme';
    await a.onboard(id);
    await no(a, id, () => a.post(id, 'stop', { generation: 2, encryptedColumns: COLUMNS }), 'no `arrival`');
    const g = await prepare(a, b, id);
    const copied = (n) => a.post(id, 'copied', { to: 'site-b', generation: g, ...n });
    const rehearsal = await begin(a, id, g, 'rehearsal');
    a.rehearsed(id, 1, rehearsal);
    await ok(copied({ rehearsal }), 'copied of a rehearsal');
    is((await a.row(id)).state, 'ready', 'the tenant during a rehearsal');
    const stop = await begin(a, id, g);
    await no(a, id, () => copied({ stop }), 'no Job of mode `out`', 'only the lists of a rehearsal');
    a.job(id, 1, 'out', stop, { refused: 'tenant p6s-acme still has 1 Pod(s)' }, false);
    await no(a, id, () => copied({ stop }), 'no Job of mode `out`', 'a Pod is left');
    is((await a.ask('GET', `/tenants/${id}/move/jobs`, null, 'reader')).json.at(-1).refused, 'tenant p6s-acme still has 1 Pod(s)', 'the reason is shown');
    a.ranOut(id, 1, stop);
    await ok(a.ask('DELETE', `/tenants/${id}/move/stop`), 'call off');
    await a.becomes(id, 'ready');
    await sleep(1100); // the number of a stop comes from the clock, in seconds
    const second = await begin(a, id, g);
    await no(a, id, () => copied({ stop: second }), 'no Job of mode `out`', 'the lists of the stop before');
    a.ranOut(id, 1, second);
    await no(a, id, () => a.post(id, 'departure', { to: 'site-b', generation: g }), 'no `copied`');
    await ok(copied({ stop: second }), 'copied');
    await no(a, id, () => a.post(id, 'departure', { to: 'site-b', generation: g + 1 }), 'no `arrival`', 'a generation without an arrival');
    await ok(a.ask('DELETE', `/tenants/${id}`, null, 'offboarder', 'rita'), 'an offboarding is asked for');
    await no(a, id, () => a.post(id, 'departure', { to: 'site-b', generation: g }), 'asked to offboard');
    await ok(a.ask('DELETE', `/tenants/${id}/offboarding`, null, 'offboarder', 'sara'), 'withdrawn');
    await ok(a.post(id, 'departure', { to: 'site-b', generation: g }), 'the right departure');
    is((await a.row(id)).state, 'departed', 'the tenant');
  });

  await test('P8 a suspended tenant arrives suspended; one that is offboarded does not depart', async () => {
    const id = 'p8-initech';
    await a.onboard(id);
    await ok(a.ask('POST', `/tenants/${id}/suspension`), 'suspend');
    const { g } = await upToAcceptance(id);
    await ok(accept(b, id), 'acceptance');
    is((await b.row(id)).state, 'suspended', 'at the target');
    const other = 'p8-gone';
    await a.onboard(other);
    const g2 = await prepare(a, b, other);
    await stopAndCopy(a, b, other, g2);
    await ok(a.ask('DELETE', `/tenants/${other}`, null, 'offboarder', 'rita'), 'offboarding');
    await ok(a.ask('POST', `/tenants/${other}/offboarding/approval`, {}, 'offboarder', 'sara'), 'approval');
    await no(a, other, () => a.post(other, 'departure', { to: 'site-b', generation: g2 }), 'not from suspended', 'a tenant that is being offboarded');
    is(g > 1, true, 'generation');
  });

  await test('P7 called back after the departure, with an order given at the target; then it moves for good', async () => {
    const id = 'p7-umbrella';
    await a.onboard(id);
    const g = await prepare(a, b, id);
    await stopAndCopy(a, b, id, g);
    await ok(b.ask('POST', `/tenants/${id}/suspension`), 'a suspension at the target while arriving');
    await depart(a, b, id, g);
    const old = await a.record(id, g, 'departure');
    await no(a, id, () => a.post(id, 'return'), 'no `refused`');
    const still = await b.post(id, 'refusal');
    is([still.status, still.detail.includes('not gone')], [409, true], 'the copy is still there');
    is(b.store.names().includes(`${id}/${g}/refused`), false, 'no refusal before the copy is gone');
    for (const [what, more, by] of [['of another hub', { target: 'site-c' }, 'site-b'], ['signed by the source', {}, 'site-a'], ['of another generation', { g: g + 1 }, 'site-b']]) {
      const r = await a.receive(w.keys.sign(refusal(old, { id, g, ...more }), by));
      is(r.status, 409, `a \`refused\` ${what}: ${r.detail}`);
    }
    is((await a.row(id)).state, 'departed', 'the source after them');
    await refuseAndReturn(a, b, id, g);
    is((await a.row(id)).move?.closed, 'suspended', 'the order came back');
    await resume(a, id);
    is((await b.receive(old)).status, 409, 'the old departure again');
    const g2 = await prepare(a, b, id);
    is((await b.receive(old)).status, 409, 'the old departure, for the new arrival');
    await stopAndCopy(a, b, id, g2, 'newer');
    await depart(a, b, id, g2);
    await finish(a, b, id, g2);
  });

  await test('K a service killed at each write to its store goes on with the same call', async () => {
    for (const when of ['hold', 'hold-after']) {
      const there = when === 'hold-after';
      const id = `k-${there ? 'after' : 'before'}`;
      await a.onboard(id);
      const killed = async (hub, name, call) => {
        await killAtTheStore(hub, when, call);
        is(hub.store.names().includes(name), there, `${name} in the store of ${hub.name} after the kill`);
      };
      const g = (await ok(b.post(id, 'arrival', await plan(a, id)), 'arrival')).json.generation;
      b.madePair(id, g);
      await killed(b, `${id}/${g}/arrival`, () => b.post(id, 'arrival/record'));
      await ok(b.post(id, 'arrival/record'), 'arrival/record again');
      const arrival = await b.record(id, g, 'arrival');
      await killed(a, `${id}/${g}/arrival`, () => a.receive(arrival));
      await ok(a.receive(arrival), 'the arrival brought again');
      const stop = await begin(a, id, g);
      a.ranOut(id, 1, stop);
      const say = () => a.post(id, 'copied', { to: 'site-b', generation: g, stop });
      await killed(a, `${id}/${g}/copied-${stop}`, say);
      await ok(say(), 'copied again');
      await carry(a, b, id, g, `copied-${stop}`);
      b.loaded(id, g, stop, HubProcess.line(id, 1, stop, 'data'));
      const go = () => a.post(id, 'departure', { to: 'site-b', generation: g });
      await killed(a, `${id}/${g}/departure`, go);
      is((await a.row(id)).state, 'departed', 'the row has departed, and the tenant is closed');
      await ok(go(), 'departure again');
      await carry(a, b, id, g, 'departure');
      await killed(b, `${id}/${g}/taken`, () => accept(b, id));
      is((await b.row(id)).state, 'arriving', 'no product before the row knows that `taken` is stored');
      await ok(accept(b, id), 'acceptance again');
      const taken = await b.record(id, g, 'taken');
      await killed(a, `${id}/${g}/taken`, () => a.receive(taken));
      await ok(a.receive(taken), '`taken` brought again');
      is((await a.row(id)).move.taken, true, 'the source knows');
      // and a refusal
      const back = `${id}-back`;
      const move = await upToAcceptance(back);
      b.copyIsGone(back, move.g);
      await killed(b, `${back}/${move.g}/refused`, () => b.post(back, 'refusal'));
      await ok(b.post(back, 'refusal'), 'refusal again');
      await carry(b, a, back, move.g, 'refused');
      await ok(a.post(back, 'return'), 'return');
    }
  });

  await test('S a store that takes no write, or a cluster that cannot be read: nothing is decided', async () => {
    const id = 's-acme';
    const { g } = await upToAcceptance(id);
    b.store.set('refuse');
    is((await accept(b, id)).status, 503, 'the store takes no write');
    is((await b.row(id)).state, 'arriving', 'closed meanwhile');
    b.store.clear('refuse');
    b.cluster.down = true; b.say();
    await ok(accept(b, id), 'the row was accepted already: only the store was missing');
    b.cluster.down = false; b.say();
    const other = 's-globex';
    const move = await upToAcceptance(other);
    b.cluster.down = true; b.say();
    await no(b, other, () => accept(b, other), 'cluster', 'the cluster cannot be read', 503);
    b.cluster.down = false; b.say();
    await finish(a, b, other, move.g);
    is(g, 2, 'generation');
  });

  await test('L a target that is lost: refused by two people only without a `taken`', async () => {
    const id = 'l-acme';
    const { g } = await upToAcceptance(id);
    const departure = await a.record(id, g, 'departure');
    const people = 'shut-out-by: Rita\nshut-out-by-second: Sara\nshut-out-proof: credential of the store revoked, ticket 17\n';
    const emergency = (by, more = {}) => w.keys.sign(refusal(departure, { id, g, closed: 'suspended', ...more }) + people, by);
    is((await a.receive(emergency('site-b'))).status, 409, 'the key of the lost hub does not do');
    is((await a.receive(emergency('emergency', { g: g + 1 }))).status, 409, 'another generation');
    const paper = emergency('emergency');
    await b.kill();
    is(putByHand(b, `${id}/${g}/refused`, paper), true, 'the store of the lost hub takes it');
    await ok(a.receive(paper), 'the emergency refusal');
    await ok(a.post(id, 'return'), 'return');
    await resume(a, id);
    await b.start(); // connected again, with a row that says arriving
    is((await accept(b, id)).status, 409, 'the lost hub comes back');
    is((await b.row(id)).state, 'refused', 'its arrival has ended');
    is(b.store.names().includes(`${id}/${g}/taken`), false, 'and it has no `taken`');

    const other = 'l-globex';
    const move = await upToAcceptance(other);
    await ok(accept(b, other), 'acceptance');
    await b.kill();
    is(putByHand(b, `${other}/${move.g}/refused`, emergency('emergency', { id: other, g: move.g })), false, 'with a `taken` the store takes no refusal');
    is((await a.row(other)).state, 'departed', 'the source stays closed');
    await b.start();
    await carry(b, a, other, move.g, 'taken');
    is((await a.receive(emergency('emergency', { id: other, g: move.g }))).status, 409, 'nor does the source, once it has `taken`');
  });

  await test('R a registry put back to before the move: the records beat the row', async () => {
    const id = 'r-acme';
    await a.onboard(id);
    for (const h of [a, b]) { await h.kill(); h.registry.save('before'); await h.start(); }
    const { g } = await upToAcceptance(id);
    await finish(a, b, id, g);
    // The source alone.
    await a.kill(); a.registry.restore('before');
    await a.start({ Recovery__Enabled: 'true', Recovery__Contact: 'on-call' });
    is((await a.row(id)).state, 'ready', 'the row is older than the departure');
    is((await a.ask('POST', `/tenants/${id}/suspension`)).status, 503, 'the recovery mode takes no change');
    await a.restart(); // forgotten: the ordinary service on an old registry
    is((await a.post(id, 'stop', { generation: g, encryptedColumns: COLUMNS })).status, 409, 'it does not depart a second time');
    is((await a.post(id, 'rehearsal', { generation: g, encryptedColumns: COLUMNS })).status, 409, 'nor rehearse for that arrival');
    // Both.
    await b.kill(); b.registry.restore('before'); await b.start();
    is(await b.row(id), null, 'the target does not know the tenant');
    is((await b.ask('POST', '/tenants', { id, displayName: 'New', env: 'prod', tier: 'standard' })).status, 409, 'the id is not onboarded as new at the target');
    const again = await b.post(id, 'arrival', await plan(a, id));
    is([again.status, again.json?.generation], [202, g + 1], 'another arrival gets a number above every record');
    is((await b.receive(await a.record(id, g, 'departure'))).status === 409, true, 'the departure of the move that ended opens nothing');
  });

  await test('I after the list of ids only the target onboards, and no id of the list', async () => {
    const onboard = (h, id) => h.ask('POST', '/tenants', { id, displayName: 'New', env: 'prod', tier: 'standard' });
    await a.onboard('i-acme');
    is((await onboard(b, 'i-new')).status, 409, 'the target before the list');
    await ok(a.ask('POST', '/id-lists', { to: 'site-b' }), 'the list');
    is((await onboard(a, 'i-other')).status, 409, 'the source after its list');
    const list = (await a.ask('GET', '/id-lists/1', null, 'reader')).text;
    is((await b.ask('POST', '/id-lists/received', { record: list.replace('id: i-acme\n', '') })).status, 409, 'a list with an id taken out');
    await ok(b.ask('POST', '/id-lists/received', { record: list }), 'the list is brought');
    is((await onboard(b, 'i-acme')).status, 409, 'an id of the list');
    await b.onboard('i-new');
  });

  // Last: it closes every tenant of the source, because its cluster is declared lost.
  if (!places) { console.log('SKIPPED C the comparison after a registry was put back: it needs PostgreSQL'); return; }
  await test('C the comparison of ADR 0017 reads the records: what departed stays departed', async () => {
    const id = 'c-acme';
    await a.onboard(id);
    await a.kill(); a.registry.save('compare'); await a.start();
    const { g } = await upToAcceptance(id);
    await finish(a, b, id, g);
    await a.kill(); a.registry.restore('compare');
    const file = (name, text = '') => { const f = join(a.dir, name); if (text) writeFileSync(f, text, { mode: 0o600 }); return f; };
    const repo = file('tenants.git'); sh('git', ['init', '--quiet', '--bare', '--initial-branch=main', repo]);
    const recovery = {
      GitOps__Remote: repo, GitOps__WorkDir: file('tenants-clone'), GitOps__SigningKey: w.keys.of['site-a'], GitOps__GnupgHome: w.keys.home['site-a'],
      Recovery__Enabled: 'true', Recovery__Contact: 'on-call', Recovery__Signers__0__Name: 'Rita', Recovery__Signers__0__Fingerprint: w.keys.of.rita, Recovery__Signers__1__Name: 'Sara', Recovery__Signers__1__Fingerprint: w.keys.of.sara,
    };
    const list = file('list.txt');
    const sources = ['--incident-file', file('incident.json', '{"incident":"stage-a","orders":[]}'), '--known-list', 'none', '--cluster', 'pool-a=lost', '--registry-at', 'unknown', '--openbao-at', 'unknown', '--move-records', 'store', '--accept-empty-repository'];
    const command = (...more) => { const r = sh('dotnet', [join(HERE, 'Hub', 'bin', 'Debug', 'net11.0', 'Hub.dll'), 'recovery', ...more], { env: a.env(recovery), quiet: true }); if (r.status !== 0) throw new Wrong(`recovery ${more[0]}: ${r.stdout.trim().split('\n').slice(-3).join(' | ')} ${r.stderr.slice(0, 300)}`); return r.stdout; };
    command('compare', ...sources, '--out', list);
    is(/departed/.test(readFileSync(list, 'utf8').split('\n').find((l) => l.startsWith(`${id} `)) ?? ''), true, `the list says that ${id} has departed`);
    const signatures = ['rita', 'sara'].flatMap((who) => {
      const f = file(`${who}.asc`);
      sh('gpg', ['--homedir', w.keys.home[who], '--batch', '--yes', '--pinentry-mode', 'loopback', '--passphrase', '', '--armor', '--output', f, '--detach-sign', list]);
      return ['--signature', f];
    });
    command('apply', ...sources, '--list', list, ...signatures);
    await a.start();
    is((await a.row(id)).state, 'departed', 'the row after the comparison');
    is((await a.ask('DELETE', `/tenants/${id}/suspension`)).status, 409, 'nobody opens it by name');
  });
}

const places = placesFile ? JSON.parse(readFileSync(placesFile, 'utf8'), (k, v) => (k === 'store' ? new ContainerStore(v) : v)) : undefined;
if (places) {
  for (const p of Object.values(places)) {
    const { save, restore } = p.registry;
    Object.assign(p.registry, { save: (as) => sh(save[0], [...save.slice(1), as]), restore: (as) => sh(restore[0], [...restore.slice(1), as]) });
  }
}
try {
  w = await World.up({ places });
  ({ a, b } = w);
  await cases();
} finally { await w?.down(); }
console.log(`${passed} passed, ${failed.length} failed${failed.length ? `: ${failed.join('; ')}` : ''}`);
console.log(places ? 'Stage A does not show: charts, Argo CD, Jobs. Its cluster is a stand-in.'
  : 'NOT THE PROOF: the registry was in memory. This only checks that these cases can run.');
process.exitCode = failed.length || !passed ? 1 : 0;
