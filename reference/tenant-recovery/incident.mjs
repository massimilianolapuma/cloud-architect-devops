// The rules of an incident file and of the lists that a restore applies. Nothing here talks to a cluster.
//   node incident.mjs <function> < JSON arguments (an array)      prints the result, JSON or text
// A refusal prints `REFUSED: why` on standard error and ends with 3.
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';

export const LAST = 14;
export const WINDOW_DAYS = 30;
const DAY = 86_400_000;

class Refused extends Error { refused = true; }
const refuse = (why) => { throw new Refused(why); };

// `$` without the flag m is the end of the text in JavaScript, so a line feed at the end does not pass.
const ID = /^(?!.*--)[a-z][a-z0-9-]{1,28}[a-z0-9]$/;
const INCIDENT = /^inc[0-9]{1,6}$/;
const PERSON = /^[a-z][a-z0-9.-]{0,40}$/;
const COLUMN = /^[a-z_][a-z0-9_]{0,62}$/;
const tenantId = (id) => (ID.test(id ?? '') ? id : refuse(`not a tenant id: ${JSON.stringify(id)}`));
const incidentId = (id) => (INCIDENT.test(id ?? '') ? id : refuse(`not an incident id (inc and up to six digits): ${JSON.stringify(id)}`));
const person = (p) => (PERSON.test(p ?? '') ? p : refuse(`not a person's name (small letters, digits, dot, hyphen): ${JSON.stringify(p)}`));
const iso = (d) => new Date(d).toISOString();
const instant = (t) => (Number.isNaN(Date.parse(t)) ? refuse(`not a date in the list: ${JSON.stringify(t)}`) : Date.parse(t));

// ---- names. After a tenant's id come two hyphens or two underscores, which no id can hold. ----
export function names(incident, tenant) {
  incidentId(incident);
  const db = `tenant_${tenantId(tenant).replaceAll('-', '_')}`;
  return { db, restored: `${db}__restored_${incident}`, damaged: `${db}__damaged_${incident}`, copy: `copy-${incident}`, server: `tenant-${tenant}--${incident}` };
}

// ---- the moment ----
export function parseMoment(text, now) {
  const m = /^(\d{4})-(\d\d)-(\d\d)T(\d\d):(\d\d):(\d\d)(\.\d{1,3})?(Z|[+-]\d\d:\d\d)$/.exec(text ?? '');
  if (!m) refuse('write the moment as 2026-12-24T14:30:00+01:00: without its offset it would be read as UTC');
  const wall = Date.UTC(+m[1], m[2] - 1, +m[3], +m[4], +m[5], +m[6]);
  if (iso(wall).slice(0, 19) !== text.slice(0, 19) || Number.isNaN(Date.parse(text))) refuse(`${text} does not exist`);
  const at = Date.parse(text);
  const age = new Date(now) - at;
  if (age <= 0) refuse(`${text} is not over yet`);
  if (age > WINDOW_DAYS * DAY) refuse(`${text} is more than ${WINDOW_DAYS} days ago`);
  const minutes = Math.floor(age / 60_000), hours = Math.floor(minutes / 60);
  const ago = hours >= 48 ? `${Math.floor(hours / 24)} days and ${hours % 24} hours ago` : `${hours} hours and ${minutes % 60} minutes ago`;
  return { utc: iso(at), given: text, ago };
}

const serverOf = (f) => (f.tier === 'premium' ? f.databaseServer || `tenant-${f.id}` : null);
// `then` and `now` are the tenant file at the moment and today.
export function decideAct(then, now) {
  if (!then) refuse('the tenant did not exist at that moment');
  if (!now) refuse('the tenant has no file today: a purged tenant is not restored by this runbook');
  if (then.generation !== now.generation) refuse(`the moment is in generation ${then.generation}, the tenant is in generation ${now.generation}`);
  return serverOf(then) && serverOf(then) === serverOf(now) ? 'switch' : 'copy';
}

// ---- the incident file ----
const clone = (f) => structuredClone(f);
const last = (f) => Math.max(0, ...Object.keys(f.steps).map(Number));

export function open({ incident, tenant, by, question, now, earlier }) {
  return { incident: incidentId(incident), tenant: tenantId(tenant), opened: iso(now), openedBy: person(by), question: checkQuestion(question),
    earlier: earlier.map(incidentId), names: names(incident, tenant), approvals: [], steps: {}, running: null, closed: null, log: [`${iso(now)} ${by}: opened`] };
}

export function start(file, { step, by, now }) {
  const f = clone(file), l = last(f);
  person(by);
  if (!Number.isInteger(step) || step < 1 || step > LAST) refuse(`there is no step ${step}`);
  if (f.closed) refuse(`${f.incident} is closed`);
  // Before the signatures another moment can be chosen, also while a later step has failed: a question that is
  // false on the copy says that the moment was wrong.
  const chooseAgain = step === 2 && l >= 2;
  if (f.running && f.running.step !== step && !(chooseAgain && l < 6)) refuse(`step ${f.running.step} was started by ${f.running.by} and is not done: run it again`);
  if (chooseAgain && l >= 6) refuse('the moment is signed: it cannot change any more');
  if (f.refusedBy && l >= 6 && step !== LAST) refuse(`${f.refusedBy} refused the restore: go to step ${LAST}`);
  if (!chooseAgain && step < l) refuse(`step ${l} is done: step ${step} cannot run any more`);
  if (step > l + 1 && !(f.refusedBy && l === 6 && step === LAST)) refuse(`step ${l + 1} is not done yet`);
  f.log.push(`${iso(now)} ${by}: step ${step} started${f.running ? `, ${f.running.step === step ? 'taken over from' : `in place of step ${f.running.step} of`} ${f.running.by}` : f.steps[step] ? ' again' : ''}`);
  f.running = { step, by, since: iso(now) };
  return f;
}

export function done(file, { step, now, result, set }) {
  const f = clone(file);
  if (f.running?.step !== step) refuse(`step ${step} is not running`);
  if (step === 6 && !f.refusedBy && f.approvals.length !== 2) refuse('step 6 ends with two signatures or a refusal');
  for (const s of Object.keys(f.steps)) if (Number(s) > step) delete f.steps[s];
  Object.assign(f, set);
  f.steps[step] = { by: f.running.by, from: f.running.since, to: iso(now), seconds: Math.round((new Date(now) - new Date(f.running.since)) / 1000), result };
  f.running = null;
  f.log.push(`${iso(now)} step ${step} done: ${result}`);
  if (step === LAST) f.closed = iso(now);
  return f;
}

// Writes down who signed. It does not know that they did: ADR 0014 asks for a system that does.
export function sign(file, { signatures, refusedBy }) {
  const f = clone(file);
  delete f.refusedBy;
  f.approvals = [];
  if (refusedBy) return Object.assign(f, { refusedBy: person(refusedBy) });
  const s = (signatures ?? []).map((x) => { const [role, ...by] = String(x).split(':'); return { role, by: person(by.join(':')) }; });
  if (s.length !== 2 || s.map((x) => x.role).sort().join() !== 'release,tenant') refuse('two signatures are needed: tenant:<name> and release:<name>');
  if (s[0].by === s[1].by) refuse('two people have to sign');
  f.approvals = s;
  return f;
}

export function checkQuestion(q) {
  if (!q?.trim() || /;|--|\/\*|\\/.test(q)) refuse('the question is one SQL expression that is true or false, without `;`, comments or backslashes');
  return q.trim();
}

// ---- what a restore must not bring back ----
const literal = (v) => `'${String(v).replaceAll("'", "''")}'`;
const covers = (list, moment) => { if (!(instant(list.since) <= instant(moment))) refuse(`the moment is older than the erasure list, which begins on ${list.since}`); };

// `tables`: those of the recovered database, if the caller knows them.
export function eraseSql(list, moment, tables = null) {
  covers(list, moment);
  const lines = list.lines.filter((l) => instant(l.at) >= instant(moment) && (tables?.includes(l.table) ?? true));
  for (const l of lines) for (const k of ['table', 'column']) if (!COLUMN.test(l[k])) refuse(`not a ${k}: ${JSON.stringify(l[k])}`);
  const erase = lines.map((_, i) => `(SELECT count(*) FROM e${i})`).join(' + ') || '0';
  const ctes = lines.map((l, i) => `e${i} AS (DELETE FROM public."${l.table}" WHERE "${l.column}"::text = ${literal(l.value)} RETURNING 1)`);
  // Asked after the DELETE: a trigger or a rule of the tenant can keep a row while the DELETE says that all is well.
  const left = lines.map((l) => `(SELECT count(*) FROM public."${l.table}" WHERE "${l.column}"::text = ${literal(l.value)})`).join(' + ') || '0';
  return { tables: [...new Set(lines.map((l) => l.table))],
    check: `SET search_path = pg_catalog;\nSET standard_conforming_strings = on;\nSELECT ${left};\n`,
    sql: `SET standard_conforming_strings = on;\n${ctes.length ? `WITH ${ctes.join(',\n')}\n` : ''}SELECT ${erase};\n` };
}

export function purgedSince(list, moment) {
  covers(list, moment);
  return list.lines.filter((l) => instant(l.at) >= instant(moment)).map((l) => tenantId(l.id));
}

// ---- the tenant file (reference/gitops/tenants/README.md): flat, one field a line ----
export function tenantFile(text) {
  return Object.fromEntries(text.split('\n').filter(Boolean).map((l) => {
    const m = /^([a-zA-Z]+): (?:"([^"\\]*)"|(\d+))$/.exec(l);
    return m ? [m[1], m[3] === undefined ? m[2] : Number(m[3])] : refuse(`not a line of a tenant file: ${JSON.stringify(l)}`);
  }));
}
export function setField(text, field, value) {
  if (!['lifecycle', 'databaseServer'].includes(field)) refuse(`a restore does not change the field ${field}`);
  if (!/^[a-z0-9-]*$/.test(value)) refuse(`not a value: ${JSON.stringify(value)}`);
  const rest = text.split('\n').filter((l) => l && !(field === 'databaseServer' && l.startsWith('databaseServer:')));
  const lines = field === 'databaseServer' ? [...rest, ...(value ? [`databaseServer: "${value}"`] : [])] : rest.map((l) => (l.startsWith(`${field}:`) ? `${field}: "${value}"` : l));
  return `${lines.join('\n')}\n`;
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) {
  const fns = { names, parseMoment, decideAct, open, start, done, sign, eraseSql, purgedSince, tenantFile, setField };
  try {
    const fn = fns[process.argv[2]] ?? refuse(`no function ${process.argv[2]}`);
    const out = fn(...JSON.parse(readFileSync(0, 'utf8')));
    process.stdout.write(typeof out === 'string' ? out : `${JSON.stringify(out)}\n`);
  } catch (e) {
    if (!e.refused) throw e;
    process.stderr.write(`REFUSED: ${e.message}\n`);
    process.exit(3);
  }
}
