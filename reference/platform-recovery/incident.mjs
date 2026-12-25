#!/usr/bin/env node
// The incident file in the store. Several people write it, some while a step runs, so no write may undo another one.
// Each change is a new object, incidents/<incident>/<number>.json, written only if nobody has taken the number
// (If-None-Match, which this store keeps). Whoever comes second reads again and applies the rule to what is there now.
//   incident.mjs <incident> read
//   incident.mjs <incident> <rule>      a rule of rebuild.mjs; its arguments after the file, as a JSON array, on
//                                       standard input. Prints the new file. 3: refused, and nothing was written.
//                                       5: the store did not answer, so nobody knows
//   incident.mjs <incident> still       a JSON array with the id of a try: 0 if it is the one that runs, 3 if not
import { readFileSync } from 'node:fs';
import * as rules from './rebuild.mjs';
import { incidents } from './s3.mjs';

const folder = (incident) => `incidents/${incident}/`;
const NONE = (incident) => `there is no incident ${incident}: open it with step 1`;
const key = (incident, n) => `${folder(incident)}${String(n).padStart(6, '0')}.json`;
async function latest(store, incident) {
  const n = Math.max(0, ...(await store.list(folder(incident))).map((k) => Number(k.slice(folder(incident).length).match(/^(\d{6})\.json$/)?.[1] ?? 0)));
  if (!n) return { n, file: null };
  const file = JSON.parse(await store.get(key(incident, n)));
  if (file.incident !== incident) rules.refuse(`the file of ${incident} in the store is the one of ${file.incident}`);
  return { n, file };
}
export const read = async (store, incident) => (await latest(store, incident)).file;
export async function create(store, file) {
  if (!(await store.put(key(file.incident, 1), JSON.stringify(file)))) rules.refuse(`the incident ${file.incident} is open already`);
  return file;
}
export async function change(store, incident, rule) {
  for (let i = 0; i < 50; i++) {
    const { n, file } = await latest(store, incident);
    if (!file) rules.refuse(NONE(incident));
    const next = rule(file);
    if (await store.put(key(incident, n + 1), JSON.stringify(next))) return next;
  }
  throw new Error('the incident file changes all the time: nothing was written');
}
const CHANGES = ['begin', 'finish', 'closing', 'failed', 'dead', 'chooseLeftover', 'setMoment', 'acceptGap', 'chooseData', 'chooseArchive', 'chooseExtra', 'order'];
if (process.argv[1]?.endsWith('/incident.mjs')) {
  const [incident, what] = process.argv.slice(2), args = () => JSON.parse(readFileSync(0, 'utf8'));
  const run = async () => {
    if (what === 'read') return (await read(incidents, incident)) ?? rules.refuse(NONE(incident));
    if (what === 'still') { const [id] = args(); return rules.still((await read(incidents, incident)) ?? rules.refuse(NONE(incident)), id); }
    if (what === 'open') return create(incidents, rules.open(...args()));
    if (!CHANGES.includes(what)) throw new Error(`no such change: ${what}`);
    const given = args();
    return change(incidents, incident, (file) => rules[what](file, ...given));
  };
  run().then((f) => console.log(JSON.stringify(f)), (e) => { console.error(e.refused ? `REFUSED: ${e.message}` : `the incident file cannot be read or written: ${e.message}`); process.exit(e.refused ? 3 : 5); });
}
