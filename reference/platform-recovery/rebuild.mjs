#!/usr/bin/env node
// The rules of rebuild.sh, without a cluster: the incident file, the order of the steps, the moment, and what a
// copy of OpenBao has to show. Called as `rebuild.mjs <function>` with a JSON array of arguments on standard input.
import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';

/** The steps of the runbook that this place can run. */
export const STEPS = [1, 2, 4, 6, 7, 8, 9, 10, 11, 12, 14, 15];
const ELSEWHERE = { 3: 'the old hub went with its profile', 5: 'there is no cloud identity', 13: 'there is no Keycloak' };
/** A decision, and not a fault: whoever asked gets a no. */
export const refuse = (why) => { throw Object.assign(new Error(why), { refused: true }); };
// A comparison with a date or a number that cannot be read is false, whichever way it is written, and lets pass
// what it should stop. So nothing here compares a value that `time` or `count` has not read.
/** The one reader of dates, also of those in the incident file. */
const time = (text, what) => {
  const m = typeof text === 'string' && text.match(/^(\d{4})-(\d\d)-(\d\d)T\d\d:\d\d(:\d\d(\.\d+)?)?(Z|[+-]\d\d:\d\d)$/), at = new Date(m ? text : NaN);
  if (!m || Number.isNaN(at.getTime()) || new Date(Date.UTC(m[1], m[2] - 1, m[3])).getUTCDate() !== Number(m[3])) refuse(`${what}: '${text}' is not a date with a time and its offset, for example 2026-12-24T10:00:00Z`);
  return at;
};
const MOST = 30 * 24 * 60;
/** The one reader of minutes: an Infinity becomes null in the file, and null is below nothing. */
const count = (n, what) => {
  if (!['string', 'number'].includes(typeof n) || !/^\d{1,6}$/.test(String(n)) || Number(n) > MOST) refuse(`${what}: say whole minutes, from 0 to ${MOST} (30 days), not '${n}'`);
  return Number(n);
};
const lost = (file) => time(file.lostAt, 'the loss');
const minutes = (file, at) => Math.ceil((lost(file) - at) / 60e3);
/** The limit of step 1, or the larger one that a person accepted. It holds for everything that comes back. */
const may = (file) => Math.max(count(file.accepted, 'the accepted gap'), 'gapAcceptedBy' in file ? count(file.gapAccepted, 'the larger gap') : 0);
/** Is this from the time of the intruder? False only where step 1 named no intrusion. */
const tainted = (file, at) => 'intrusionAt' in file && at >= time(file.intrusionAt, 'the intrusion');
const who = (by) => (by?.trim() ? by.trim() : refuse('say the name of who acts'));

export function open({ incident, lostAt, accepted, by, at, intrusionAt }) {
  if (!/^[A-Za-z0-9][A-Za-z0-9-]{1,40}$/.test(incident ?? '')) refuse('the incident is a short name of letters, digits and hyphens');
  const most = count(accepted, 'the data that may be lost at most'), end = time(lostAt, 'the loss');
  if (end > time(at, 'now')) refuse('the loss is later than now');
  const began = intrusionAt === undefined ? null : time(intrusionAt, 'the intrusion');
  if (began > end) refuse('the intrusion began after the loss?');
  return { incident, lostAt: end.toISOString(), ...(began ? { intrusionAt: began.toISOString() } : {}), accepted: most, orders: [], steps: [{ step: 1, by: who(by), at, ended: at, said: 'opened' }] };
}
/** From a step on nothing counts as ended any more. Who began and did not end is still known. */
const takeBack = (file, from) => file.steps.filter((s) => s.step < from || !s.ended);
/** What a step reads from this file. If one of them changes while it runs, its result is of the old one. */
const INPUTS = ['lostAt', 'intrusionAt', 'accepted', 'gapAccepted', 'gapAcceptedBy', 'moment', 'data', 'chosen', 'archive', 'orders', 'extras', 'leftovers'];
const seen = (file) => Object.fromEntries(INPUTS.map((k) => [k, createHash('sha256').update(JSON.stringify(file[k]) ?? '').digest('hex').slice(0, 16)]));
const running = (file) => file.steps.find((s) => !s.ended && !s.failed);
const change = (file, id, more) => ({ ...file, steps: file.steps.map((s) => (s.id === id ? { ...s, ...more } : s)) });
/** A step begins: only after the one before it has ended, and while no other one runs. An earlier one begun again
 *  takes the later ones back, except step 2, which changes nothing: it opens the archive on the computer of who goes on. */
export function begin(file, step, by, at, id) {
  if (ELSEWHERE[step]) refuse(`step ${step} cannot be run here: ${ELSEWHERE[step]}. In an installation it comes before the next one`);
  if (step === 9 && 'intrusionAt' in file) refuse('step 9 cannot be run here after an intrusion: it opens the old OpenBao, whose secrets the intruder may know. A new, empty OpenBao with every secret replaced (PR-D8) is not built');
  const i = STEPS.indexOf(step), other = running(file);
  if (i < 1) refuse(`there is no step ${step} to run`);
  if (!id) refuse('a try needs an id');
  if (other) refuse(`${other.by} began step ${other.step} at ${other.at} and it has not ended: ask whether it still runs. If it is dead: rebuild.sh ${file.incident} dead ${other.step} <reason>`);
  const steps = file.steps.filter((s) => s.step <= step || step === 2);
  for (const before of STEPS.slice(0, i)) if (!steps.some((s) => s.step === before && s.ended)) refuse(`step ${before} has not ended: run it first`);
  const failures = steps.filter((s) => s.step === step && s.failed).slice(-2);
  if (failures.length === 2 && failures.every((s) => s.by === who(by))) refuse(`${who(by)} has begun step ${step} twice without its end: somebody else goes on`);
  return { ...file, steps: [...steps.filter((s) => s.step !== step || !s.ended), { step, by: who(by), at, id, saw: seen(file) }] };
}
/** The try that runs under this id. Somebody may have called it dead meanwhile, and gone on. */
const mine = (file, id) => {
  const s = file.steps.find((x) => x.id && x.id === id) ?? refuse('this try is not in the incident file any more: somebody went back');
  return s.failed ? refuse(`this try of step ${s.step} was called dead by ${s.dead?.by ?? s.by}: nothing of it counts`) : s;
};
/** It ends, on the file as it is NOW: what others wrote meanwhile stays, and if it changes what the step read, the
 *  step has to run again. `opened` is the archive of step 2, `clusters` and
 *  `moves`, who knows of the moves between hubs, are those of step 11. */
export function finish(file, id, at, said, { opened, clusters, moves } = {}) {
  const s = mine(file, id), is = seen(file), other = INPUTS.filter((k) => s.saw?.[k] !== is[k]);
  if (other.length) refuse(`${other.join(', ')} changed while step ${s.step} ran: it has to run again`);
  let f = opened ? archive(file, opened, s.by, at) : file;
  if (clusters) f = { ...f, clusters, moves: moveRecords(moves) };
  return change(f, id, { ended: at, said });
}
export const failed = (file, id, at) => (mine(file, id), change(file, id, { failed: at }));
/** Reads only: is this try still the one that runs? */
export const still = (file, id) => (mine(file, id), file);
/** A person says that a try is dead: killed, or its computer is gone. Only then somebody else begins. */
export function dead(file, step, reason, by, at) {
  const s = running(file);
  if (s?.step !== Number(step)) refuse(`step ${step} does not run`);
  if (!reason?.trim()) refuse('say the reason: how do you know that it is dead?');
  return change(file, s.id, { failed: at, dead: { by: who(by), reason: reason.trim() } });
}
const TENANT = /^[a-z][a-z0-9-]{0,62}$/, GENERATION = /^[1-9]\d{0,8}$/;
const SERVERS = { platform: ['registry', 'openbao-db'], data: ['shared'] };
const servers = (what) => SERVERS[what] ?? refuse(`no servers are known as '${what}'`);
/** A moment to come back to: not after the loss, and not from the time of an intruder. */
function comeBack(file, at) {
  const t = time(at, 'the moment');
  if (t > lost(file)) refuse('the moment is after the loss');
  if (tainted(file, t)) refuse(`${at} is not before the intrusion, which began at ${file.intrusionAt}: name an earlier moment`);
  return t;
}
/** Another moment than the one that step 8 used takes step 8 and all after it back. */
export function setMoment(file, at, by) {
  const to = comeBack(file, at).toISOString();
  return { ...file, moment: to, momentBy: who(by), steps: file.moment === to ? file.steps : takeBack(file, 8) };
}
export const acceptGap = (file, n, by) => ({ ...file, gapAccepted: count(n, 'the larger gap'), gapAcceptedBy: who(by) });
/** A moment against the end of the log of each server, and against the gap that somebody accepts. */
function within(file, at, names, logs) {
  const t = comeBack(file, at);
  for (const s of names) if (t >= time(logs[s], `the end of the log of ${s}`)) refuse(`${at} is not before the end of the log of ${s}, ${logs[s]}`);
  const gap = minutes(file, t);
  if (gap > may(file)) refuse(`${gap} minutes would be lost, accepted ${may(file)}: a person accepts that by name, or names a later moment`);
  return gap;
}
/** The one moment of the registry and OpenBao, against the newest log of each. */
export function moment(file, logs) {
  const names = servers('platform');
  if (!file.moment) refuse(`name the moment to come back to, before the end of both logs: ${names.map((s) => `${s} reaches ${logs[s] ?? 'nothing'}`).join(', ')}`);
  return { moment: file.moment, gap: within(file, file.moment, names, logs) };
}
/** After an intrusion neither choice is safe for the tenants' data: the newest may hold what the intruder wrote,
 *  an earlier one loses what the tenants did since. So a person says which, and why. */
export function chooseData(file, at, reason, by, on) {
  if (!reason?.trim()) refuse("say the reason for this moment of the tenants' data");
  return { ...file, data: { moment: at === 'latest' ? at : comeBack(file, at).toISOString(), reason: reason.trim(), by: who(by), at: on }, steps: takeBack(file, 14) };
}
const dataChoice = (file) => {
  if (!file.data && 'intrusionAt' in file) refuse(`nobody has said which moment the tenants' data comes back to. An intrusion began at ${file.intrusionAt}: the newest may hold what the intruder wrote, an earlier moment loses the tenants' work since. rebuild.sh ${file.incident} data latest|<time> <reason>`);
  return file.data ?? { moment: 'latest' };
};
/** What step 14 recovers the shared server to. */
export function dataMoment(file, logs) {
  const d = dataChoice(file), names = servers('data'), why = d.by ? `, by ${d.by}: ${d.reason}` : '';
  if (d.moment === 'latest') return { target: 'latest', said: `the newest${why}` };
  const gap = within(file, d.moment, names, logs);
  return { target: d.moment, said: `${d.moment}, ${gap} minutes before the loss${why}` };
}
/** What came back, by the last row that each server holds: the hour of a file in the store is whoever's wrote it.
 *  `what` is platform or data; every server of it has to be there. */
export function reached(file, what, rows) {
  const to = what === 'data' ? dataChoice(file).moment : file.moment;
  return Object.fromEntries(servers(what).map((server) => {
    const row = rows[server], at = time(row, `the last row of ${server}`);
    if (at > lost(file)) refuse(`${server} came back with a row of ${row}, later than the loss at ${file.lostAt}: either the row is false, or the hour of the loss in step 1 is`);
    if (to !== 'latest') {
      if (at > time(to, 'the moment')) refuse(`${server} came back with a row of ${row}, after the moment ${to}`);
      if (tainted(file, at)) refuse(`${server} came back with a row of ${row}, not before the intrusion, which began at ${file.intrusionAt}`);
    }
    const gap = minutes(file, at);
    if (gap > may(file)) refuse(`${server} came back with nothing newer than ${row}, ${gap} minutes before the loss, accepted ${may(file)}: is this its newest backup? A person accepts that by name`);
    return [server, gap];
  }));
}
/** A database or role on the shared server that no living tenant of the registry should have there. A person orders its end, or says why it stays. */
export function chooseExtra(file, name, say, reason, by, at) {
  if (!/^tenant_[a-z0-9_]{1,59}$/.test(name ?? '')) refuse(`'${name}' is not the name of a tenant's database`);
  if (!['remove', 'stay'].includes(say)) refuse(`remove or stay, not '${say}'`);
  if (!reason?.trim()) refuse('say the reason');
  return { ...file, extras: [...(file.extras ?? []).filter((e) => e.name !== name), { name, say, reason: reason.trim(), by: who(by), at }], steps: takeBack(file, 14) };
}
/** The role of a release (ADR 0014) belongs to its tenant if the row names that release, staying or leaving. While the copy of an earlier life is removed its own go with it. */
const isListed = (name, r) => { const [, a, b] = /__r_(\d+)_(\d+)$/.exec(name) ?? []; return a !== undefined && name === `tenant_${r.id.replaceAll('-', '_')}__r_${a}_${b}` && (r.oldCopy === true || [...(r.logins ?? []), ...(r.loginsLeave ?? [])].includes(`${a}.${b}`)); };
/** `found` are the databases and roles tenant_* of the shared server, `rows` those of the registry. */
export function extras(file, found, rows) {
  for (const [what, list] of Object.entries({ 'the databases': found, 'the registry': rows })) if (!Array.isArray(list)) refuse(`${what}: not a list, so nothing was compared`);
  for (const r of rows) if (!['standard', 'premium'].includes(r.tier)) refuse(`the registry does not say the tier of ${r.id}`);
  // A premium tenant has a server of its own. Only while it moves its data is on the shared one too.
  const there = rows.filter((r) => r.state !== 'deleted' && (r.tier === 'standard' || r.state === 'migrating' || r.movePhase)), wanted = there.map((r) => `tenant_${r.id.replaceAll('-', '_')}`);
  const names = [...new Set(found.map((f) => f.name))], said = (n) => (file.extras ?? []).find((e) => e.name === n)?.say;
  const extra = names.filter((n) => !wanted.includes(n) && !there.some((r) => isListed(n, r))).sort(), open = extra.filter((n) => !said(n));
  if (open.length) refuse(`no living tenant of the registry has ${open.map((n) => `${n} (${found.filter((f) => f.name === n).map((f) => f.kind).sort().join(', ')})`).join('; ')}. A person looks at each and says: rebuild.sh ${file.incident} extra <name> remove|stay <reason>`);
  return { remove: extra.filter((n) => said(n) === 'remove'), stay: extra.filter((n) => said(n) === 'stay'), missing: wanted.filter((n) => !names.includes(n)).sort() };
}
/** Which witness of the moves between hubs the comparison reads. Never guessed: an empty registry cannot know that a tenant has left. */
export function moveRecords(said) {
  const name = (n) => /^\p{L}[\p{L}\p{N} .'-]{0,60}$/u.test(n), [, how, who] = /^(store|none):(.*)$/u.exec(said ?? '') ?? [], two = (who ?? '').split(' and ');
  if (said === 'store' || (how === 'none' && name(who))) return said;
  // That a store which came back older has everything again is said by two people.
  if (how === 'store' && two.length === 2 && two.every(name) && two[0].trim().toLowerCase() !== two[1].trim().toLowerCase()) return said;
  return refuse(`--move-records is '${said ?? ''}', not store, 'store:<name> and <name>' or none:<name>: is there a hub to which a tenant moved, or from which one came?`);
}
/** What a person said of a tenant since the moment. It is in the next list, so the comparison is made again. */
export function order(file, tenant, generation, said, by, at, from = '') {
  if (!TENANT.test(tenant ?? '')) refuse(`'${tenant}' is not the name of a tenant`);
  if (!GENERATION.test(String(generation))) refuse(`'${generation}' is not a generation`);
  if (!['suspend', 'purge', 'open', 'settings', 'data-there', 'no-move', 'never-here'].includes(said)) refuse(`'${said}' is not an order: suspend, purge, open, settings, data-there, no-move or never-here`);
  if (said === 'settings' ? !['registry', 'file', 'list', 'cluster'].includes(from) : from !== '') refuse('settings, and only settings, says from where: registry, file, list or cluster');
  if (file.steps.some((s) => s.step >= 14)) refuse('step 14 has begun, the list is closed: give the order to the service');
  return { ...file, orders: [...file.orders, { tenant, generation: Number(generation), order: said, by: who(by), at, ...(from ? { from } : {}) }], steps: takeBack(file, 11) };
}
const NAME = /^platform-(\d{4})(\d\d)(\d\d)T(\d\d)(\d\d)(\d\d)Z\.tar\.gpg$/;
const how = (file, name = '<name>') => `To take one by its name: rebuild.sh ${file.incident} archive ${name} <reason>, then step 2 again`;
/** A person names the archive to open, and why. That does not make a false one true, nor one from after the loss. */
export function chooseArchive(file, name, reason, by, at) {
  if (!NAME.test(name ?? '') || name.includes('\n')) refuse(`'${name}' is not the name of an archive`);
  if (!reason?.trim()) refuse('say the reason for taking this archive');
  return { ...file, chosen: { name, reason: reason.trim(), by: who(by), at } };
}
/** The archive that was opened, after its signature was checked: `inner` and `madeAt` come from inside it. */
export function archive(file, { name, inner, madeAt, sha256 }, by, now) {
  for (const n of [name, inner]) if (!NAME.test(n ?? '') || n.includes('\n')) refuse(`'${n}' is not the name of an archive`);
  if (inner !== name) refuse(`${name} is signed as ${inner}: an older archive under a newer name. ${how(file)}`);
  const at = time(madeAt, 'the archive'), [, ...p] = name.match(NAME), said = `${p[0]}-${p[1]}-${p[2]}T${p[3]}:${p[4]}:${p[5]}Z`;
  if (at.getTime() !== time(said, 'the name').getTime()) refuse(`${name} says that it was made at ${madeAt}. ${how(file)}`);
  if (!/^[0-9a-f]{64}$/.test(sha256 ?? '')) refuse(`${name} came without its SHA-256`);
  if (at > time(now, 'now')) refuse(`${name} is dated later than now. ${how(file)}`);
  if (at > lost(file)) refuse(`${name} was made after the loss. ${how(file)}`);
  if (tainted(file, at)) refuse(`${name} was made after the intrusion began, at ${file.intrusionAt}. ${how(file)}`);
  const named = file.chosen?.name === name, old = minutes(file, at), before = file.archive;
  if (before && (before.name !== name || before.sha256 !== sha256) && !(named && before.name !== name)) refuse(`${file.incident} was opened with ${before.name}, SHA-256 ${before.sha256.slice(0, 12)}, and this is ${name}, ${sha256.slice(0, 12)}. ${how(file, name)}`);
  if (old > may(file) && !named) refuse(`${name} was made ${old} minutes before the loss, accepted ${may(file)}: are newer ones hidden in the store? ${how(file, name)}`);
  const same = before?.name === name && before?.sha256 === sha256;
  return { ...file, archive: { name, sha256, madeAt, minutes: old, by: who(by), ...(named ? { reason: file.chosen.reason, chosenBy: file.chosen.by } : {}) }, steps: before && !same ? takeBack(file, 3) : file.steps };
}
/** Keys that a recovery before this one left in OpenBao: it writes a tenant as deleted whose purge the backup did
 *  not know, and they stay until a person deletes them by name. The one honest leftover, so a person names it. */
export function chooseLeftover(file, tenant, generation, reason, by, at) {
  if (!TENANT.test(tenant ?? '')) refuse(`'${tenant}' is not the name of a tenant`);
  if (!GENERATION.test(String(generation))) refuse(`'${generation}' is not a generation`);
  if (!reason?.trim()) refuse('say the reason: which recovery left them?');
  return { ...file, leftovers: [...(file.leftovers ?? []).filter((l) => l.tenant !== tenant), { tenant, generation: Number(generation), reason: reason.trim(), by: who(by), at }], steps: takeBack(file, 9) };
}
/** What is wrong with a copy of OpenBao, from the report of openbao-copy.mjs. That it opened says nothing. */
export function judge(r, file = {}) {
  const wrong = [];
  for (const k of ['listed', 'read', 'tokens', 'tokensBroken', 'tenants', 'living', 'versionsNamed', 'versionsStored', 'transitCompared', 'purgedSince', 'otherGeneration']) if (!Number.isInteger(r[k])) wrong.push(`the report does not say ${k}`);
  for (const k of ['tenantsWrong', 'transit', 'leftovers']) if (!Array.isArray(r[k])) wrong.push(`the report does not say ${k}`);
  if (wrong.length) return wrong;
  if (!r.listed || !r.tokens || !r.versionsNamed) wrong.push('nothing was listed: the checks saw no keys, no versions or no tokens');
  if (r.read !== r.listed) wrong.push(`${r.listed - r.read} of ${r.listed} keys that are listed cannot be read`);
  if (r.tokensBroken) wrong.push(`${r.tokensBroken} of ${r.tokens} tokens have an accessor and nothing behind it`);
  if (r.tenantsWrong.length) wrong.push(`tenants with a part missing: ${r.tenantsWrong.join('; ')}`);
  if (r.versionsStored !== r.versionsNamed) wrong.push(`${r.versionsStored} versions are stored, ${r.versionsNamed} are named by their metadata`);
  for (const l of r.leftovers) if (!(file.leftovers ?? []).some((x) => x.tenant === l.tenant && x.generation === l.generation)) {
    wrong.push(`${l.tenant}: deleted in the registry, and its ${l.parts.join(' and ')} ${l.parts.length > 1 ? 'are' : 'is'} still in OpenBao. A purge empties OpenBao first, so this copy is older than the registry; or a recovery before this one left them, which a person can say: rebuild.sh ${file.incident ?? '<incident>'} leftover ${l.tenant} ${l.generation} <reason>`);
  }
  if (r.transit.length) wrong.push(`Transit keys: ${r.transit.join('; ')}`);
  return wrong;
}
export const times = (file) => file.steps.filter((s) => s.step > 1 && s.ended).map((s) => ({ step: s.step, by: s.by, seconds: Math.round((new Date(s.ended) - new Date(s.at)) / 1000), said: s.said }));

/** Rules that only read. Those that change the incident file go through incident.mjs. */
if (process.argv[1]?.endsWith('/rebuild.mjs')) {
  try {
    const f = { moment, reached, dataMoment, archive, moveRecords, extras, judge, times }[process.argv[2]] ?? refuse('no such rule');
    console.log(JSON.stringify(f(...JSON.parse(readFileSync(0, 'utf8')))));
  } catch (e) { console.error(`REFUSED: ${e.message}`); process.exit(3); }
}
