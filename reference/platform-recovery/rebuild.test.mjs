// The rules of the rebuild, without a cluster.
import test from 'node:test';
import assert from 'node:assert/strict';
import { open, begin, finish, failed, dead, still, chooseLeftover, chooseExtra, extras, moment, setMoment, acceptGap, reached, dataMoment, chooseData, order, archive, chooseArchive, moveRecords, judge, times, STEPS } from './rebuild.mjs';
const inc = () => open({ incident: 'INC-1', lostAt: '2026-12-24T10:00:00Z', accepted: 15, by: 'Ada', at: '2026-12-24T10:20:00Z' });
const t0 = '2026-12-24T11:00:00Z';
let tries = 0;
/** A step begun by somebody, and how it went on: ended, failed, or still running. */
const run = (f, step, by, on = t0) => begin(f, step, by, on, `try-${++tries}`);
const last = (f) => f.steps.at(-1);
const ended = (f, step, by = 'Ada', on = t0, to = '2026-12-24T11:01:00Z') => { const g = run(f, step, by, on); return finish(g, last(g).id, to, 'OK'); };
const broken = (f, step, by = 'Ada') => { const g = run(f, step, by); return failed(g, last(g).id, t0); };
const until = (n) => STEPS.slice(1, STEPS.indexOf(n)).reduce((f, s) => ended(f, s), inc());

test('a loss needs a time with its offset, a gap and a name', () => {
  assert.throws(() => open({ incident: 'INC-1', lostAt: '2026-12-24T10:00:00', accepted: 15, by: 'Ada', at: '2026-12-24T10:20:00Z' }), /offset/);
  assert.throws(() => open({ incident: 'INC-1', lostAt: '2026-12-24T10:30:00Z', accepted: 15, by: 'Ada', at: '2026-12-24T10:20:00Z' }), /later than now/);
  assert.throws(() => open({ incident: 'x/../y', lostAt: '2026-12-24T10:00:00Z', accepted: 15, by: 'Ada', at: '2026-12-24T10:20:00Z' }), /incident/);
  assert.throws(() => open({ incident: 'INC-1', lostAt: '2026-12-24T10:00:00Z', accepted: 15, by: '', at: '2026-12-24T10:20:00Z' }), /name/);
});
test('a step waits for the one before it, and can be run again by somebody else', () => {
  assert.throws(() => run(inc(), 4, 'Ada'), /step 2 has not ended/);
  const f = broken(until(4), 4);
  assert.throws(() => run(f, 6, 'Ada'), /step 4 has not ended/);
  assert.equal(last(run(f, 4, 'Bea')).by, 'Bea');
});
test('while a step runs nobody begins one, until a person says that it is dead', () => {
  const f = run(until(8), 8, 'Bea');
  for (const [step, by] of [[8, 'Cleo'], [8, 'Bea'], [7, 'Cleo'], [2, 'Cleo']]) assert.throws(() => run(f, step, by), /Bea began step 8 .* has not ended.*dead 8 <reason>/s);
  assert.throws(() => dead(f, 8, ' ', 'Cleo', t0), /reason/); assert.throws(() => dead(f, 8, 'x', '', t0), /name/); assert.throws(() => dead(f, 7, 'x', 'Cleo', t0), /step 7 does not run/);
  const g = dead(f, 8, 'her computer is off', 'Cleo', t0);
  assert.equal(last(run(g, 8, 'Cleo')).by, 'Cleo'); assert.throws(() => finish(g, last(f).id, t0, 'OK'), /was called dead/);
  assert.throws(() => dead(ended(until(8), 8), 8, 'x', 'Cleo', t0), /does not run/);
});
test('a step ends only on what it began with', () => {
  const cases = { orders: (f) => order(f, 'acme', 1, 'suspend', 'Cleo', t0), moment: (f) => setMoment(f, '2026-12-24T09:50:00Z', 'Cleo'), data: (f) => chooseData(f, 'latest', 'x', 'Cleo', t0), chosen: (f) => chooseArchive(f, A.name, 'x', 'Cleo', t0),
    gapAccepted: (f) => acceptGap(f, 30, 'Cleo'), archive: (f) => ({ ...f, archive: { name: 'other' } }), extras: (f) => chooseExtra(f, 'tenant_x', 'stay', 'x', 'Cleo', t0), leftovers: (f) => chooseLeftover(f, 'acme', 1, 'x', 'Cleo', t0) };
  for (const [what, change] of Object.entries(cases)) {
    const f = run(until(10), 10, 'Ada'), id = last(f).id;
    assert.throws(() => finish(change(f), id, t0, 'OK'), new RegExp(`${what}.* changed while step 10 ran`), what); assert.equal(last(finish(f, id, t0, 'OK')).said, 'OK');
  }
});
test('the end writes what the step made: the clusters of the comparison, the archive that was opened', () => {
  const f = run(until(11), 11, 'Ada'); assert.deepEqual(finish(f, last(f).id, t0, 'OK', { clusters: ['a=lost'], moves: 'none:Ada' }).clusters, ['a=lost']);
  assert.equal(finish(f, last(f).id, t0, 'OK', { clusters: ['a=lost'], moves: 'store' }).moves, 'store'); assert.throws(() => finish(f, last(f).id, t0, 'OK', { clusters: ['a=lost'] }), /--move-records/);
  const g = run(inc(), 2, 'Ada'), h = finish(g, last(g).id, '2026-12-24T10:30:00Z', 'OK', { opened: A });
  assert.equal(h.archive.sha256, A.sha256); assert.ok(last(h).ended);
  assert.throws(() => finish(g, last(g).id, '2026-12-24T10:30:00Z', 'OK', { opened: older }), /accepted 15/);
});
test('steps that this place cannot run are refused by name, not passed over in silence', () => {
  for (const n of [3, 5, 13]) assert.throws(() => run(until(4), n, 'Ada'), /cannot be run here/);
});
test('after two failures the second name goes on', () => {
  const f = broken(broken(until(8), 8), 8);
  assert.throws(() => run(f, 8, 'Ada'), /somebody else/); assert.equal(last(run(f, 8, 'Bea')).by, 'Bea');
  const g = dead(run(broken(until(8), 8), 8, 'Ada'), 8, 'killed', 'Cleo', t0); assert.throws(() => run(g, 8, 'Ada'), /somebody else/);
});
test('going back to the comparison takes the steps after it back', () => {
  assert.throws(() => run(broken(until(14), 11), 14, 'Ada'), /step 11 has not ended/);
});
test('the archive may be opened again, on another computer, at any time', () => {
  assert.equal(last(run(ended(until(9), 2, 'Bea'), 9, 'Ada')).step, 9);
});
const logs = { registry: '2026-12-24T09:58:00Z', 'openbao-db': '2026-12-24T09:55:00Z' };
test('one moment for both servers, not later than either log', () => {
  assert.throws(() => moment(inc(), logs), /name the moment.*registry.*09:58.*openbao-db.*09:55/s);
  assert.throws(() => moment(setMoment(inc(), '2026-12-24T09:57:00Z', 'Ada'), logs), /openbao-db.*09:55/);
  assert.deepEqual(moment(setMoment(inc(), '2026-12-24T09:50:00Z', 'Ada'), logs), { moment: '2026-12-24T09:50:00.000Z', gap: 10 });
});
test('a larger gap than accepted is refused without a name', () => {
  const f = setMoment(inc(), '2026-12-24T09:30:00Z', 'Ada');
  assert.throws(() => moment(f, logs), /30 minutes.*accepted 15/);
  assert.throws(() => setMoment(inc(), '2026-12-24T10:01:00Z', 'Ada'), /after the loss/);
  assert.deepEqual(moment(acceptGap(f, '30', 'Cleo'), logs), { moment: '2026-12-24T09:30:00.000Z', gap: 30 });
  assert.throws(() => moment({ ...setMoment(inc(), '2026-12-24T09:00:00Z', 'Ada'), gapAcceptedBy: 'Cleo', gapAccepted: 30 }, logs), /60 minutes/);
});
test('a copy of OpenBao passes only when it was read, whole, and nothing is wrong', () => {
  const good = { listed: 4, read: 4, tokens: 2, tokensBroken: 0, tenants: 1, living: 1, tenantsWrong: [], versionsNamed: 5, versionsStored: 5, transit: [], transitCompared: 2, purgedSince: 0, otherGeneration: 0, leftovers: [] };
  assert.deepEqual(judge(good), []);
  assert.match(judge({ ...good, listed: 0, read: 0 })[0], /nothing was listed/);
  assert.match(judge({ ...good, read: 3 })[0], /1 of 4 keys/);
  assert.match(judge({ ...good, tokensBroken: 1 })[0], /1 of 2 tokens/);
  assert.match(judge({ ...good, tenantsWrong: ['acme: no policy'] })[0], /acme: no policy/);
  assert.match(judge({ ...good, versionsStored: 6 })[0], /6 versions are stored, 5 are named/);
  for (const k of Object.keys(good)) assert.notDeepEqual(judge({ ...good, [k]: undefined }), [], `a report without ${k}`);
  assert.match(judge({ ...good, transit: ['signer: version 2 is missing'] })[0], /signer/);
});
test('the times per step', () => assert.deepEqual(times(until(6)).map((t) => [t.step, t.seconds]), [[2, 60], [4, 60]]));

const A = { name: 'platform-20261224T095000Z.tar.gpg', inner: 'platform-20261224T095000Z.tar.gpg', madeAt: '2026-12-24T09:50:00Z', sha256: 'a'.repeat(64) };
const now = '2026-12-24T10:30:00Z';
const older = { name: 'platform-20261223T030000Z.tar.gpg', inner: 'platform-20261223T030000Z.tar.gpg', madeAt: '2026-12-23T03:00:00Z', sha256: 'b'.repeat(64) };
test('an archive is recorded with its name, its hash and its age', () => {
  const f = archive(inc(), A, 'Ada', now);
  assert.deepEqual([f.archive.name, f.archive.sha256, f.archive.minutes, f.archive.by], [A.name, A.sha256, 10, 'Ada']);
});
test('the name inside the signature is the name of the object, and says the hour that the content says', () => {
  assert.throws(() => archive(inc(), { ...older, name: A.name }, 'Ada', now), /is signed as platform-20261223T030000Z/);
  assert.throws(() => archive(inc(), { ...A, madeAt: '2026-12-24T09:49:59Z' }, 'Ada', now), /says that it was made at/);
  for (const bad of ['', '../x', 'platform-20261224T095000Z.tar.gpg\nx', 'platform-2026.tar.gpg']) assert.throws(() => archive(inc(), { ...A, name: bad, inner: bad }, 'Ada', now), /not the name of an archive/);
  assert.throws(() => archive(inc(), { ...A, madeAt: 'yesterday' }, 'Ada', now), /offset/);
});
test('an archive from the future, from after the loss or from after the intrusion is refused, also when a person names it', () => {
  const at = (stamp, iso) => ({ name: `platform-${stamp}.tar.gpg`, inner: `platform-${stamp}.tar.gpg`, madeAt: iso, sha256: 'c'.repeat(64) });
  const named = (f, a) => chooseArchive(f, a.name, 'the only one', 'Cleo', now);
  const future = at('20261225T000000Z', '2026-12-25T00:00:00Z'), late = at('20261224T100001Z', '2026-12-24T10:00:01Z');
  assert.throws(() => archive(named(inc(), future), future, 'Ada', now), /later than now/); assert.throws(() => archive(named(inc(), late), late, 'Ada', now), /after the loss/);
  const attacked = open({ incident: 'INC-1', lostAt: '2026-12-24T10:00:00Z', accepted: 15, by: 'Ada', at: '2026-12-24T10:20:00Z', intrusionAt: '2026-12-24T09:00:00Z' });
  assert.throws(() => archive(named(attacked, A), A, 'Ada', now), /after the intrusion began/);
  assert.throws(() => open({ incident: 'INC-1', lostAt: '2026-12-24T10:00:00Z', accepted: 15, by: 'Ada', at: '2026-12-24T10:20:00Z', intrusionAt: '2026-12-24T10:10:00Z' }), /intrusion.*after the loss/);
});
test('an old archive: refused above the accepted gap, until a person names it with a reason', () => {
  assert.throws(() => archive(inc(), older, 'Ada', now), /1860 minutes before the loss, accepted 15.*rebuild\.sh INC-1 archive platform-20261223T030000Z/s);
  assert.throws(() => chooseArchive(inc(), older.name, ' ', 'Cleo', now), /reason/); assert.throws(() => chooseArchive(inc(), older.name, 'x', '', now), /name/);
  assert.equal(archive(chooseArchive(inc(), older.name, 'the newer ones are false', 'Cleo', now), older, 'Ada', now).archive.minutes, 1860);
});
test('another archive than the recorded one needs a person and a reason, and takes the later steps back', () => {
  const f = { ...until(7), ...{ archive: archive(inc(), A, 'Ada', now).archive } };
  assert.equal(archive(f, A, 'Bea', now).steps.length, f.steps.length); // the same again, on another computer
  const other = { ...A, name: 'platform-20261224T095500Z.tar.gpg', inner: 'platform-20261224T095500Z.tar.gpg', madeAt: '2026-12-24T09:55:00Z', sha256: 'd'.repeat(64) };
  assert.throws(() => archive(f, other, 'Bea', now), /was opened with platform-20261224T095000Z/); assert.throws(() => archive(f, { ...A, sha256: 'e'.repeat(64) }, 'Bea', now), /was opened with/);
  assert.deepEqual(archive(chooseArchive(f, other.name, 'read by two', 'Cleo', now), other, 'Bea', now).steps.map((s) => s.step), [1, 2]);
});
test('a choice from before the recorded archive does not allow a third one', () => {
  const f = archive(chooseArchive(inc(), older.name, 'x', 'Cleo', now), older, 'Ada', now);
  assert.throws(() => archive({ ...f, chosen: undefined }, A, 'Ada', now), /was opened with/);
});

const began = '2026-12-24T09:00:00Z', at = '2026-12-24T10:20:00Z';
const attacked = (more) => open({ incident: 'INC-1', lostAt: '2026-12-24T10:00:00Z', accepted: 60, by: 'Ada', at, intrusionAt: began, ...more });
test('the numbers of step 1 and of a larger gap are whole minutes, from 0 to 30 days', () => {
  const o = (accepted) => open({ incident: 'INC-1', lostAt: '2026-12-24T10:00:00Z', accepted, by: 'Ada', at });
  for (const n of [0, '0', '15', 43200]) { assert.equal(o(n).accepted, Number(n)); assert.equal(acceptGap(inc(), n, 'Cleo').gapAccepted, Number(n)); }
  for (const n of [Infinity, 'Infinity', NaN, -1, '-1', 1.5, '1e3', '', ' ', null, undefined, 43201, [15], '0x10']) {
    assert.throws(() => o(n), /whole minutes/, `${n}`); assert.throws(() => acceptGap(inc(), n, 'Cleo'), /whole minutes/, `${n}`);
  }
});
test('a limit that the file does not hold any more is not a limit of any size', () => {
  const f = setMoment(inc(), '2026-12-24T09:50:00Z', 'Ada'), rows = { registry: '2026-12-24T09:49:30Z', 'openbao-db': '2026-12-24T09:49:00Z' };
  assert.equal(moment(f, logs).gap, 10);
  for (const broken of [{ accepted: null }, { gapAcceptedBy: 'Cleo', gapAccepted: null }]) { assert.throws(() => moment({ ...f, ...broken }, logs), /whole minutes/); assert.throws(() => reached({ ...f, ...broken }, 'platform', rows), /whole minutes/); }
  for (const lostAt of [undefined, null, 'x']) { assert.throws(() => moment({ ...f, lostAt }, logs), /the loss/); assert.throws(() => reached({ ...f, lostAt }, 'platform', rows), /the loss/); assert.throws(() => archive({ ...inc(), lostAt }, A, 'Ada', now), /the loss/); }
});
test('a date that cannot be read is refused wherever it decides', () => {
  const f = setMoment(inc(), '2026-12-24T09:50:00Z', 'Ada');
  for (const bad of ['yesterday', '', null, undefined, '2026-12-24', '2026-13-24T09:58:00Z', '2026-02-30T09:58:00Z', '2026-12-24T99:58:00Z', 1700000000, ['2026-12-24T09:58:00Z']]) {
    assert.throws(() => moment(f, { ...logs, registry: bad }), /registry/, `${bad}`);
    assert.throws(() => reached(f, 'platform', { registry: bad, 'openbao-db': '2026-12-24T09:49:00Z' }), /registry/, `${bad}`);
    assert.throws(() => setMoment(inc(), bad, 'Ada'), /the moment/); assert.throws(() => archive(inc(), { ...A, madeAt: bad }, 'Ada', now), /the archive/); assert.throws(() => archive(inc(), A, 'Ada', bad), /now/);
    assert.throws(() => open({ incident: 'INC-1', lostAt: bad, accepted: 1, by: 'Ada', at }), /the loss/);
    if (bad !== undefined) assert.throws(() => attacked({ intrusionAt: bad }), /the intrusion/);
  }
  assert.equal(setMoment(inc(), '2028-02-29T09:58:00Z'.replace('2028-02-29', '2026-12-24'), 'Ada').moment, '2026-12-24T09:58:00.000Z');
});
test('a server that is not named is not a server that is right', () => {
  const f = setMoment(inc(), '2026-12-24T09:50:00Z', 'Ada');
  assert.throws(() => moment(f, {}), /registry/); assert.throws(() => moment(f, { registry: logs.registry }), /openbao-db/);
  assert.throws(() => reached(f, 'platform', {}), /registry/); assert.throws(() => reached(f, 'platform', { registry: '2026-12-24T09:49:00Z' }), /openbao-db/); assert.throws(() => reached(f, 'data', {}), /shared/);
  assert.throws(() => reached(f, 'other', {}), /other/);
});
const both = (t) => ({ registry: t, 'openbao-db': t });
test('what came back says how old it is: the last row of a server, not the name or the hour of its file', () => {
  const f = setMoment(inc(), '2026-12-24T09:50:00Z', 'Ada');
  assert.deepEqual(reached(f, 'platform', both('2026-12-24T09:49:30Z')), { registry: 11, 'openbao-db': 11 });
  assert.throws(() => reached(f, 'platform', both('2026-12-24T09:30:00Z')), /registry.*30 minutes before the loss, accepted 15/);
  assert.throws(() => reached(f, 'platform', both('2026-12-24T09:50:01Z')), /after the moment/);
  assert.throws(() => reached(inc(), 'platform', both('2026-12-24T09:49:30Z')), /the moment/);
});
test('a row later than the loss: the row is false, or the hour of the loss is', () => {
  const f = inc();
  assert.deepEqual(reached(f, 'data', { shared: '2026-12-24T10:00:00Z' }), { shared: 0 });
  assert.throws(() => reached(f, 'data', { shared: '2026-12-24T10:00:01Z' }), /later than the loss.*row is false.*step 1/);
  assert.throws(() => reached(f, 'data', { shared: '2099-01-01T00:00:00Z' }), /later than the loss/);
});
test('after an intrusion the registry and OpenBao come from before it', () => {
  const before = '2026-12-24T08:59:00Z';
  for (const late of [began, '2026-12-24T09:30:00Z']) {
    assert.throws(() => setMoment(attacked(), late, 'Ada'), /intrusion/);
    assert.throws(() => moment({ ...attacked(), moment: late }, logs), /intrusion/);
    assert.throws(() => reached({ ...attacked(), moment: '2026-12-24T09:40:00Z' }, 'platform', both(late)), /intrusion/);
    assert.equal(setMoment(inc(), late, 'Ada').moment, new Date(late).toISOString()); // no intrusion: a moment like any other
  }
  const f = setMoment(attacked(), before, 'Ada');
  assert.throws(() => moment(setMoment(attacked({ accepted: 15 }), before, 'Ada'), logs), /61 minutes would be lost, accepted 15/);
  assert.throws(() => moment(f, logs), /61 minutes/); assert.equal(moment(acceptGap(f, 61, 'Cleo'), logs).gap, 61);
  assert.deepEqual(reached(acceptGap(f, 61, 'Cleo'), 'platform', both(before)), { registry: 61, 'openbao-db': 61 });
  assert.throws(() => moment({ ...f, intrusionAt: null }, logs), /the intrusion/); // written, and lost
});
test("tenants' data: the newest without an intrusion; after one, what a person says, and why", () => {
  assert.deepEqual(dataMoment(inc(), { shared: logs.registry }), { target: 'latest', said: 'the newest' });
  assert.throws(() => dataMoment(attacked(), { shared: logs.registry }), /intrusion.*rebuild\.sh INC-1 data latest\|<time> <reason>/s);
  for (const [t, reason, by] of [['latest', ' ', 'Cleo'], ['latest', undefined, 'Cleo'], ['latest', 'x', ''], ['newest', 'x', 'Cleo'], ['', 'x', 'Cleo']]) assert.throws(() => chooseData(attacked(), t, reason, by, at));
  const latest = chooseData(attacked(), 'latest', 'the tenants worked on, their data was read', 'Cleo', at);
  assert.deepEqual(latest.data, { moment: 'latest', reason: 'the tenants worked on, their data was read', by: 'Cleo', at });
  assert.deepEqual(dataMoment(latest, { shared: logs.registry }), { target: 'latest', said: 'the newest, by Cleo: the tenants worked on, their data was read' });
  assert.deepEqual(reached(latest, 'data', { shared: '2026-12-24T09:58:00Z' }), { shared: 2 }); // a person took that
  assert.throws(() => reached(attacked(), 'data', { shared: '2026-12-24T08:58:00Z' }), /nobody has said/);
});
test("tenants' data at a moment: before the intrusion, before the end of the log, within the gap", () => {
  const f = chooseData(attacked(), '2026-12-24T08:59:00Z', 'the intruder wrote to it', 'Cleo', at), wide = acceptGap(f, 62, 'Cleo');
  assert.throws(() => chooseData(attacked(), began, 'x', 'Cleo', at), /intrusion/); assert.throws(() => chooseData(inc(), '2026-12-24T10:00:01Z', 'x', 'Cleo', at), /after the loss/);
  assert.throws(() => dataMoment(f, { shared: logs.registry }), /61 minutes would be lost, accepted 60/);
  assert.equal(dataMoment(wide, { shared: logs.registry }).target, '2026-12-24T08:59:00.000Z');
  assert.throws(() => dataMoment(wide, { shared: '2026-12-24T08:59:00Z' }), /not before the end of the log of shared/); assert.throws(() => dataMoment(wide, {}), /shared/);
  assert.deepEqual(reached(wide, 'data', { shared: '2026-12-24T08:58:30Z' }), { shared: 62 });
  assert.throws(() => reached(wide, 'data', { shared: '2026-12-24T08:59:01Z' }), /after the moment/); assert.throws(() => reached(f, 'data', { shared: '2026-12-24T08:58:30Z' }), /accepted 60/);
});
test('after an intrusion OpenBao is not opened here: a new and empty one is not built', () => {
  const steps = until(14).steps;
  assert.throws(() => run({ ...attacked(), steps }, 9, 'Ada'), /new, empty OpenBao.*not built/); assert.throws(() => run(attacked(), 9, 'Ada'), /not built/);
  assert.equal(run({ ...attacked(), steps }, 8, 'Ada').steps.at(-1).step, 8); assert.equal(run(until(9), 9, 'Ada').steps.at(-1).step, 9);
});
test('another moment takes back what was done with the old one; the same moment does not', () => {
  const f = { ...until(12), moment: '2026-12-24T09:50:00.000Z' };
  assert.equal(setMoment(f, '2026-12-24T09:50:00Z', 'Bea').steps.length, f.steps.length);
  assert.equal(setMoment(f, '2026-12-24T09:51:00Z', 'Bea').steps.at(-1).step, 7);
});
test('a failed try is not forgotten because a moment, the data, an order or an archive was named after it', () => {
  const named = [
    [8, (f) => setMoment(f, '2026-12-24T09:50:00Z', 'Ada')], [14, (f) => chooseData(f, 'latest', 'x', 'Ada', at)], [11, (f) => order(f, 'acme', 1, 'purge', 'Ada', at)], [14, (f) => chooseExtra(f, 'tenant_x', 'stay', 'x', 'Ada', at)],
    [8, (f) => archive(chooseArchive({ ...f, archive: { name: older.name, sha256: older.sha256 } }, A.name, 'x', 'Ada', now), A, 'Ada', now)]];
  for (const [n, name] of named) assert.equal(name(broken(until(n), n)).steps.filter((s) => s.step === n && s.failed).length, 1, `step ${n}`);
  const twice = broken(setMoment(broken(until(8), 8), '2026-12-24T09:50:00Z', 'Ada'), 8);
  assert.throws(() => run(twice, 8, 'Ada'), /somebody else/); assert.equal(last(run(twice, 8, 'Bea')).by, 'Bea');
});
test('an order goes into the next list: it takes the comparison back, and comes too late once the tenants are connected', () => {
  const f = order(until(14), 'acme', '1', 'purge', 'Cleo', at);
  assert.deepEqual(f.orders, [{ tenant: 'acme', generation: 1, order: 'purge', by: 'Cleo', at }]); assert.equal(f.steps.at(-1).step, 10);
  for (const [t, g, o, by] of [['Acme!', 1, 'purge', 'C'], ['acme', 0, 'purge', 'C'], ['acme', 'x', 'purge', 'C'], ['acme', 1, 'delete', 'C'], ['acme', 1, 'purge', ' ']]) assert.throws(() => order(until(14), t, g, o, by, at));
  assert.equal(order(until(11), 'acme', 1, 'settings', 'Cleo', at, 'file').orders[0].from, 'file');
  assert.throws(() => order(until(11), 'acme', 1, 'settings', 'Cleo', at), /from where/); assert.throws(() => order(until(11), 'acme', 1, 'open', 'Cleo', at, 'file'), /from where/);
  assert.throws(() => order(run(until(14), 14, 'Ada'), 'acme', 1, 'purge', 'Cleo', at), /step 14 has begun/);
});
test('an archive without its hash is not recorded', () => { for (const sha256 of [undefined, '', 'abc']) assert.throws(() => archive(inc(), { ...A, sha256 }, 'Ada', now), /SHA-256/); });
const R = (id, state, tier = 'standard', movePhase = null) => ({ id, state, tier, movePhase }), rows = [R('acme', 'ready'), R('big-co', 'suspended'), R('gone', 'deleted')];
const db = (...names) => names.flatMap((name) => [{ kind: 'database', name }, { kind: 'role', name }]);
test('a database that no living tenant of the registry has: refused by name, until a person says what becomes of it', () => {
  assert.deepEqual(extras(inc(), db('tenant_acme', 'tenant_big_co'), rows), { remove: [], stay: [], missing: [] });
  assert.deepEqual(extras(inc(), db('tenant_acme'), rows).missing, ['tenant_big_co']);
  for (const x of ['tenant_gone', 'tenant_stray']) assert.throws(() => extras(inc(), db('tenant_acme', x), rows), new RegExp(`${x}.*database, role.*extra <name> remove\\|stay <reason>`, 's'));
  assert.throws(() => extras(inc(), [{ kind: 'role', name: 'tenant_stray' }], rows), /tenant_stray \(role\)/);
  const f = chooseExtra(chooseExtra(inc(), 'tenant_gone', 'remove', 'purged in October', 'Cleo', at), 'tenant_stray', 'stay', 'asked legal', 'Cleo', at);
  assert.deepEqual(extras(f, db('tenant_acme', 'tenant_gone', 'tenant_stray'), rows), { remove: ['tenant_gone'], stay: ['tenant_stray'], missing: ['tenant_big_co'] });
  assert.deepEqual(extras(chooseExtra(f, 'tenant_acme', 'remove', 'by mistake', 'Cleo', at), db('tenant_acme'), rows).remove, []); // a living tenant is not an extra
  for (const [name, say, why, by] of [['postgres', 'remove', 'x', 'C'], ['tenant_x"; DROP', 'remove', 'x', 'C'], ['tenant_x', 'drop', 'x', 'C'], ['tenant_x', 'stay', ' ', 'C'], ['tenant_x', 'stay', 'x', '']]) assert.throws(() => chooseExtra(inc(), name, say, why, by, at));
  for (const bad of [null, {}, undefined]) { assert.throws(() => extras(inc(), bad, rows), /not a list/); assert.throws(() => extras(inc(), db('tenant_acme'), bad), /not a list/); }
});
test('the copy that a departed tenant left, and the database of one that moves, are no strangers on the shared server', () => {
  for (const state of ['departing', 'departed', 'arriving', 'refused']) assert.deepEqual(extras(inc(), db('tenant_acme', 'tenant_big_co', 'tenant_mv'), [...rows, R('mv', state)]), { remove: [], stay: [], missing: [] }, state);
});
test('a premium tenant has its data elsewhere: a copy of it on the shared server is an extra, but not while it moves', () => {
  const premium = (...x) => [...rows, R('gold', ...x)];
  assert.throws(() => extras(inc(), db('tenant_acme', 'tenant_gold'), premium('ready', 'premium')), /tenant_gold \(database, role\)/);
  assert.deepEqual(extras(inc(), db('tenant_acme', 'tenant_big_co'), premium('ready', 'premium')).missing, []);
  for (const x of [['migrating', 'premium'], ['migrating', 'standard'], ['suspended', 'premium', 'retire'], ['ready', 'standard']]) assert.deepEqual(extras(inc(), db('tenant_acme', 'tenant_gold'), premium(...x)).remove, [], x.join());
  assert.throws(() => extras(inc(), db('tenant_acme'), premium('ready', undefined, null).map(({ tier, ...r }) => r)), /does not say the tier of acme/);
});
test('a try knows whether it is still the one that runs', () => {
  const f = run(until(9), 9, 'Bea'), id = last(f).id, g = dead(f, 9, 'no answer', 'Cleo', t0), h = run(g, 9, 'Cleo');
  assert.equal(still(f, id), f);
  for (const x of [g, h]) for (const rule of [still, failed]) assert.throws(() => rule(x, id, t0), /was called dead by Cleo/);
  assert.throws(() => still(until(9), id), /not in the incident file any more/); assert.equal(still(h, last(h).id), h);
});
test('a leftover is named with its tenant, its generation and a reason, and takes step 9 back', () => {
  const f = chooseLeftover(until(11), 'acme', '2', 'the recovery of March left them', 'Cleo', t0);
  assert.deepEqual(f.leftovers, [{ tenant: 'acme', generation: 2, reason: 'the recovery of March left them', by: 'Cleo', at: t0 }]); assert.equal(last(f).step, 8);
  for (const [t, g, why, by] of [['A!', 1, 'x', 'C'], ['acme', 0, 'x', 'C'], ['acme', 1, ' ', 'C'], ['acme', 1, 'x', '']]) assert.throws(() => chooseLeftover(until(11), t, g, why, by, t0));
});
test('who knows of the moves between hubs is said, in one of three forms', () => {
  for (const good of ['store', 'store:Anna and Bert', 'none:Anna Maria', "none:Niccolò D'Este"]) assert.equal(moveRecords(good), good);
  for (const bad of ['', undefined, 'none', 'none:', 'none: x', 'store:', 'store:Anna', 'store:Anna and Anna', 'store:Anna and ', 'store:a and b and c', 'all', 'none:x\ny', 'none:--out', 'store;x', 'in-cluster=lost']) assert.throws(() => moveRecords(bad), /--move-records/, String(bad));
  for (const o of ['no-move', 'never-here']) assert.equal(order(until(11), 'acme', 2, o, 'Cleo', at).orders[0].order, o);
  assert.throws(() => order(until(11), 'acme', 2, 'no-move', 'Cleo', at, 'file'), /from where/);
});

test('the logins of a living tenant\'s releases are no strangers, and one that its row does not name is', () => {
  const role = (...names) => names.map((name) => ({ kind: 'role', name })), found = (...names) => [{ kind: 'database', name: 'tenant_acme' }, ...role('tenant_acme', ...names)];
  const row = (more = {}) => [{ id: 'acme', state: 'suspended', tier: 'standard', movePhase: null, logins: ['1.8', 'owner'], loginsLeave: ['1.7'], ...more }], file = { incident: 'INC-1' };
  assert.deepEqual(extras(file, found('tenant_acme__r_1_8', 'tenant_acme__r_1_7'), row()), { remove: [], stay: [], missing: [] });
  // Nobody would manage it: it has the password and the rights of before the loss.
  for (const [name, more] of [['tenant_acme__r_1_6', {}], ['tenant_acme__r_1_8', { logins: null, loginsLeave: null }], ['tenant_acme__r_1_8', { state: 'deleted' }], ['tenant_acme__r_1_8_x', {}], ['tenant_acme_x__r_1_8', {}]])
    assert.throws(() => extras(file, found(name).slice(more.state === 'deleted' ? 2 : 0), row(more)), new RegExp(`${name} \\(role\\)`), name);
  assert.deepEqual(extras({ ...file, extras: [{ name: 'tenant_acme__r_1_6', say: 'stay' }] }, found('tenant_acme__r_1_6'), row()).stay, ['tenant_acme__r_1_6']);
  // The copy of an earlier life goes with its own logins, which the row names elsewhere.
  assert.deepEqual(extras(file, found('tenant_acme__r_1_4'), row({ state: 'arriving', oldCopy: true })).remove, []);
  // Asked for and not made yet, or lost: the operator makes it. It is not said to be missing.
  assert.deepEqual(extras(file, found(), row()).missing, []);
});
