// The rules of the rebuild, without a cluster.
import test from 'node:test';
import assert from 'node:assert/strict';
import { open, begin, end, moment, setMoment, acceptGap, reached, dataMoment, chooseData, order, archive, chooseArchive, judge, times, STEPS } from './rebuild.mjs';
const inc = () => open({ incident: 'INC-1', lostAt: '2026-12-24T10:00:00Z', accepted: 15, by: 'Ada', at: '2026-12-24T10:20:00Z' });
const until = (n) => STEPS.slice(1, STEPS.indexOf(n)).reduce((f, s) => end(begin(f, s, 'Ada', '2026-12-24T11:00:00Z'), s, '2026-12-24T11:01:00Z', 'OK'), inc());

test('a loss needs a time with its offset, a gap and a name', () => {
  assert.throws(() => open({ incident: 'INC-1', lostAt: '2026-12-24T10:00:00', accepted: 15, by: 'Ada', at: '2026-12-24T10:20:00Z' }), /offset/);
  assert.throws(() => open({ incident: 'INC-1', lostAt: '2026-12-24T10:30:00Z', accepted: 15, by: 'Ada', at: '2026-12-24T10:20:00Z' }), /later than now/);
  assert.throws(() => open({ incident: 'x/../y', lostAt: '2026-12-24T10:00:00Z', accepted: 15, by: 'Ada', at: '2026-12-24T10:20:00Z' }), /incident/);
  assert.throws(() => open({ incident: 'INC-1', lostAt: '2026-12-24T10:00:00Z', accepted: 15, by: '', at: '2026-12-24T10:20:00Z' }), /name/);
});
test('a step waits for the one before it, and can be run again by somebody else', () => {
  assert.throws(() => begin(inc(), 4, 'Ada', '2026-12-24T11:00:00Z'), /step 2 has not ended/);
  const f = begin(until(4), 4, 'Ada', '2026-12-24T11:00:00Z');
  assert.throws(() => begin(f, 6, 'Ada', '2026-12-24T11:00:00Z'), /step 4 has not ended/);
  assert.equal(begin(f, 4, 'Bea', '2026-12-24T11:05:00Z').steps.at(-1).by, 'Bea');
});
test('steps that this place cannot run are refused by name, not passed over in silence', () => {
  for (const n of [3, 5, 13]) assert.throws(() => begin(until(4), n, 'Ada', '2026-12-24T11:00:00Z'), /cannot be run here/);
});
test('after two failures the second name goes on', () => {
  let f = until(8);
  f = begin(begin(f, 8, 'Ada', '2026-12-24T11:00:00Z'), 8, 'Ada', '2026-12-24T11:05:00Z');
  assert.throws(() => begin(f, 8, 'Ada', '2026-12-24T11:10:00Z'), /somebody else/);
  assert.equal(begin(f, 8, 'Bea', '2026-12-24T11:10:00Z').steps.at(-1).by, 'Bea');
});
test('going back to the comparison takes the steps after it back', () => {
  const f = begin(until(14), 11, 'Ada', '2026-12-24T12:00:00Z');
  assert.throws(() => begin(f, 14, 'Ada', '2026-12-24T12:00:00Z'), /step 11 has not ended/);
});
test('the archive may be opened again, on another computer, at any time', () => {
  const f = end(begin(until(9), 2, 'Bea', '2026-12-24T12:00:00Z'), 2, '2026-12-24T12:01:00Z', 'OK');
  assert.equal(begin(f, 9, 'Ada', '2026-12-24T12:02:00Z').steps.at(-1).step, 9);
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
  const good = { listed: 4, read: 4, tokens: 2, tokensBroken: 0, tenants: 1, tenantsWrong: [], versionsNamed: 5, versionsStored: 5, transit: [], transitCompared: 2 };
  assert.deepEqual(judge(good), []);
  assert.match(judge({ ...good, listed: 0, read: 0 })[0], /nothing was listed/);
  assert.match(judge({ ...good, read: 3 })[0], /1 of 4 keys/);
  assert.match(judge({ ...good, tokensBroken: 1 })[0], /1 of 2 tokens/);
  assert.match(judge({ ...good, tenantsWrong: ['acme: no policy'] })[0], /acme: no policy/);
  assert.match(judge({ ...good, versionsStored: 6 })[0], /6 versions are stored, 5 are named/);
  assert.match(judge({ ...good, transitCompared: 0 })[0], /no Transit key/);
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
  assert.throws(() => begin({ ...attacked(), steps }, 9, 'Ada', at), /new, empty OpenBao.*not built/); assert.throws(() => begin(attacked(), 9, 'Ada', at), /not built/);
  assert.equal(begin({ ...attacked(), steps }, 8, 'Ada', at).steps.at(-1).step, 8); assert.equal(begin(until(9), 9, 'Ada', at).steps.at(-1).step, 9);
});
test('another moment takes back what was done with the old one; the same moment does not', () => {
  const f = { ...until(12), moment: '2026-12-24T09:50:00.000Z' };
  assert.equal(setMoment(f, '2026-12-24T09:50:00Z', 'Bea').steps.length, f.steps.length);
  assert.equal(setMoment(f, '2026-12-24T09:51:00Z', 'Bea').steps.at(-1).step, 7);
});
test('a failed try is not forgotten because a moment, the data, an order or an archive was named after it', () => {
  const failed = (f, n) => begin(f, n, 'Ada', at), named = [
    [8, (f) => setMoment(f, '2026-12-24T09:50:00Z', 'Ada')], [14, (f) => chooseData(f, 'latest', 'x', 'Ada', at)], [11, (f) => order(f, 'acme', 1, 'purge', 'Ada', at)],
    [8, (f) => archive(chooseArchive({ ...f, archive: { name: older.name, sha256: older.sha256 } }, A.name, 'x', 'Ada', now), A, 'Ada', now)]];
  for (const [n, name] of named) assert.deepEqual(name(failed(until(n), n)).steps.filter((s) => s.step === n), [{ step: n, by: 'Ada', at }], `step ${n}`);
  const twice = failed(setMoment(failed(until(8), 8), '2026-12-24T09:50:00Z', 'Ada'), 8);
  assert.throws(() => begin(twice, 8, 'Ada', at), /somebody else/); assert.equal(begin(twice, 8, 'Bea', at).steps.at(-1).by, 'Bea');
});
test('an order goes into the next list: it takes the comparison back, and comes too late once the tenants are connected', () => {
  const f = order(until(14), 'acme', '1', 'purge', 'Cleo', at);
  assert.deepEqual(f.orders, [{ tenant: 'acme', generation: 1, order: 'purge', by: 'Cleo', at }]); assert.equal(f.steps.at(-1).step, 10);
  for (const [t, g, o, by] of [['Acme!', 1, 'purge', 'C'], ['acme', 0, 'purge', 'C'], ['acme', 'x', 'purge', 'C'], ['acme', 1, 'delete', 'C'], ['acme', 1, 'purge', ' ']]) assert.throws(() => order(until(14), t, g, o, by, at));
  assert.equal(order(until(11), 'acme', 1, 'settings', 'Cleo', at, 'file').orders[0].from, 'file');
  assert.throws(() => order(until(11), 'acme', 1, 'settings', 'Cleo', at), /from where/); assert.throws(() => order(until(11), 'acme', 1, 'open', 'Cleo', at, 'file'), /from where/);
  assert.throws(() => order(begin(until(14), 14, 'Ada', at), 'acme', 1, 'purge', 'Cleo', at), /step 14 has begun/);
});
test('an archive without its hash is not recorded', () => { for (const sha256 of [undefined, '', 'abc']) assert.throws(() => archive(inc(), { ...A, sha256 }, 'Ada', now), /SHA-256/); });
