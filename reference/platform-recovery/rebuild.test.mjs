// The rules of the rebuild, without a cluster.
import test from 'node:test';
import assert from 'node:assert/strict';
import { open, begin, end, moment, setMoment, reached, archive, chooseArchive, judge, times, STEPS } from './rebuild.mjs';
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
  assert.deepEqual(moment({ ...f, gapAcceptedBy: 'Cleo', gapAccepted: 30 }, logs), { moment: '2026-12-24T09:30:00.000Z', gap: 30 });
  assert.throws(() => moment({ ...setMoment(inc(), '2026-12-24T09:00:00Z', 'Ada'), gapAcceptedBy: 'Cleo', gapAccepted: 30 }, logs), /60 minutes/);
});
test('a copy of OpenBao passes only when it was read, whole, and nothing is wrong', () => {
  const good = { listed: 4, read: 4, tokens: 2, tokensBroken: 0, tenants: 1, tenantsWrong: [], versionsNamed: 5, versionsStored: 5, transit: [] };
  assert.deepEqual(judge(good), []);
  assert.match(judge({ ...good, listed: 0, read: 0 })[0], /nothing was listed/);
  assert.match(judge({ ...good, read: 3 })[0], /1 of 4 keys/);
  assert.match(judge({ ...good, tokensBroken: 1 })[0], /1 of 2 tokens/);
  assert.match(judge({ ...good, tenantsWrong: ['acme: no policy'] })[0], /acme: no policy/);
  assert.match(judge({ ...good, versionsStored: 6 })[0], /6 versions are stored, 5 are named/);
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
test('what came back says how old it is: the last row of a server, not the name or the hour of its file', () => {
  const f = setMoment(inc(), '2026-12-24T09:50:00Z', 'Ada');
  assert.deepEqual(reached(f, { registry: '2026-12-24T09:49:30Z' }), { registry: 11 });
  assert.throws(() => reached(f, { registry: '2026-12-24T09:30:00Z' }), /registry.*30 minutes before the loss, accepted 15/);
  assert.throws(() => reached(f, { registry: null }), /registry.*no row/); assert.throws(() => reached(f, { registry: '2026-12-24T09:50:01Z' }, true), /after the moment/);
});
