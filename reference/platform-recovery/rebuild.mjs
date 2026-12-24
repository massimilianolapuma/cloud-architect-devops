#!/usr/bin/env node
// The rules of rebuild.sh, without a cluster: the incident file, the order of the steps, the moment, and what a
// copy of OpenBao has to show. Called as `rebuild.mjs <function>` with a JSON array of arguments on standard input.
import { readFileSync } from 'node:fs';

/** The steps of the runbook that this place can run. */
export const STEPS = [1, 2, 4, 6, 7, 8, 9, 10, 11, 12, 14, 15];
const ELSEWHERE = { 3: 'the old hub went with its profile', 5: 'there is no cloud identity', 13: 'there is no Keycloak' };
const refuse = (why) => { throw new Error(why); };
const time = (text, what) => {
  if (!/^\d{4}-\d\d-\d\dT\d\d:\d\d(:\d\d(\.\d+)?)?(Z|[+-]\d\d:\d\d)$/.test(text ?? '')) refuse(`${what} needs a date, a time and its offset, for example 2026-12-24T10:00:00Z`);
  return new Date(text);
};
const name = (by) => (by?.trim() ? by.trim() : refuse('say the name of who acts'));

export function open({ incident, lostAt, accepted, by, at }) {
  if (!/^[A-Za-z0-9][A-Za-z0-9-]{1,40}$/.test(incident ?? '')) refuse('the incident is a short name of letters, digits and hyphens');
  if (!(Number(accepted) >= 0) || accepted === '') refuse('say how many minutes of data may be lost at most');
  if (time(lostAt, 'the loss') > time(at, 'now')) refuse('the loss is later than now');
  return { incident, lostAt: time(lostAt).toISOString(), accepted: Number(accepted), orders: [], steps: [{ step: 1, by: name(by), at, ended: at, said: 'opened' }] };
}
/** A step begins: only after the one before it has ended. An earlier one begun again takes the later ones back,
 *  except step 2, which changes nothing: it opens the archive on the computer of who goes on. */
export function begin(file, step, by, at) {
  if (ELSEWHERE[step]) refuse(`step ${step} cannot be run here: ${ELSEWHERE[step]}. In an installation it comes before the next one`);
  const i = STEPS.indexOf(step);
  if (i < 1) refuse(`there is no step ${step} to run`);
  const steps = file.steps.filter((s) => s.step <= step || step === 2);
  for (const before of STEPS.slice(0, i)) if (!steps.some((s) => s.step === before && s.ended)) refuse(`step ${before} has not ended: run it first`);
  const failed = steps.filter((s) => s.step === step && !s.ended).slice(-2);
  if (failed.length === 2 && failed.every((s) => s.by === name(by))) refuse(`${name(by)} has begun step ${step} twice without its end: somebody else goes on`);
  return { ...file, steps: [...steps.filter((s) => s.step !== step || !s.ended), { step, by: name(by), at }] };
}
export function end(file, step, at, said) {
  const steps = file.steps.map((s) => ({ ...s })), s = steps.filter((x) => x.step === step).at(-1);
  if (!s) refuse(`step ${step} has not begun`);
  Object.assign(s, { ended: at, said });
  return { ...file, steps };
}
export function setMoment(file, at, by) {
  if (time(at, 'the moment') > new Date(file.lostAt)) refuse('the moment is after the loss');
  return { ...file, moment: time(at).toISOString(), momentBy: name(by) };
}
export const acceptGap = (file, minutes, by) => ({ ...file, gapAccepted: Number(minutes) || refuse('how many minutes?'), gapAcceptedBy: name(by) });
/** The one moment of the registry and OpenBao, against the newest log of each and the gap that somebody accepts. */
export function moment(file, logs) {
  const reach = Object.entries(logs).map(([s, at]) => `${s} reaches ${at ?? 'nothing'}`).join(', ');
  if (!file.moment) refuse(`name the moment to come back to, before the end of both logs: ${reach}`);
  const at = new Date(file.moment);
  for (const [server, log] of Object.entries(logs)) if (!log || at >= new Date(log)) refuse(`${file.moment} is not before the end of the log of ${server}: ${reach}`);
  const gap = Math.ceil((new Date(file.lostAt) - at) / 60e3), may = Math.max(file.accepted, file.gapAcceptedBy ? file.gapAccepted : 0);
  if (gap > may) refuse(`${gap} minutes would be lost, accepted ${may}: a person accepts that by name, or names a later moment`);
  return { moment: file.moment, gap };
}
/** What is wrong with a copy of OpenBao, from the report of openbao-copy.mjs. That it opened says nothing. */
export function judge(r) {
  const wrong = [];
  if (!r.listed || !r.tokens) wrong.push('nothing was listed: the checks saw no keys or no tokens');
  if (r.read !== r.listed) wrong.push(`${r.listed - r.read} of ${r.listed} keys that are listed cannot be read`);
  if (r.tokensBroken) wrong.push(`${r.tokensBroken} of ${r.tokens} tokens have an accessor and nothing behind it`);
  if (r.tenantsWrong.length) wrong.push(`tenants with a part missing: ${r.tenantsWrong.join('; ')}`);
  if (r.versionsStored !== r.versionsNamed) wrong.push(`${r.versionsStored} versions are stored, ${r.versionsNamed} are named by their metadata`);
  if (r.transit.length) wrong.push(`Transit keys: ${r.transit.join('; ')}`);
  return wrong;
}
export const times = (file) => file.steps.filter((s) => s.step > 1 && s.ended).map((s) => ({ step: s.step, by: s.by, seconds: Math.round((new Date(s.ended) - new Date(s.at)) / 1000), said: s.said }));

if (process.argv[1]?.endsWith('/rebuild.mjs')) {
  try {
    const f = { open, begin, end, moment, setMoment, acceptGap, judge, times }[process.argv[2]] ?? refuse('no such rule');
    console.log(JSON.stringify(f(...JSON.parse(readFileSync(0, 'utf8')))));
  } catch (e) { console.error(`REFUSED: ${e.message}`); process.exit(3); }
}
