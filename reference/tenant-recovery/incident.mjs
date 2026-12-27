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
  const why = whyNotNow(now);
  if (why) refuse(why);
  if (['prepared', 'arriving', 'refused'].includes(then.move)) refuse(`at that moment the tenant had not arrived here yet (${then.move}): choose a later one, or restore at the hub that it came from`);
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

// ---- the tenant file (reference/gitops/tenants/README.md) ----
// One field a line: a text, a number, `true`, or as JSON on that line, in the one written form, a map of texts and numbers or a list of texts.
const written = (map) => `{${Object.entries(map).map(([k, v]) => `${JSON.stringify(k)}: ${JSON.stringify(v)}`).join(', ')}}`;
function valueOf(text) {
  if (/^("[^"\\]*"|0|[1-9][0-9]{0,14}|true)$/.test(text)) return JSON.parse(text);
  if (text.startsWith('[')) {
    let list; try { list = JSON.parse(text); } catch { return undefined; }
    return list.length && list.every((v) => typeof v === 'string' && !/["\\]/.test(v)) && `[${list.map((v) => JSON.stringify(v)).join(', ')}]` === text ? list : undefined;
  }
  if (!text.startsWith('{')) return undefined;
  let map; try { map = JSON.parse(text); } catch { return undefined; }
  const flat = Object.values(map).every((v) => (typeof v === 'string' ? !/["\\]/.test(v) : Number.isSafeInteger(v)));
  return flat && written(map) === text ? map : undefined; // the same text again: no field twice, no other spelling
}
export function tenantFile(text) {
  const file = new Map();
  for (const l of text.split('\n').filter(Boolean)) {
    const m = /^([a-zA-Z]+): (.*)$/.exec(l), value = m && valueOf(m[2]);
    if (!m || value === undefined || file.has(m[1])) refuse(`not a line of a tenant file: ${JSON.stringify(l)}`);
    file.set(m[1], value);
  }
  return Object.fromEntries(file);
}
// While data of the tenant are on their way, a restore would work on a copy that somebody else is reading, loading or
// removing, and its commits would go between those of the move.
export function whyNotNow(file) {
  if (['standard-to-premium', 'standard-to-premium-retire'].includes(file.move)) return `the tenant changes its tier (${file.move}): let that end first`;
  if (file.move === 'departed') return 'the tenant has departed to another hub: its data of today are there, and so is the restore';
  if (file.move) return `the tenant moves to another hub (${file.move}): the move ends first, or is called off`;
  if (file.accepting) return 'the acceptance of the tenant is not finished (accepting): its provisioning Job has to succeed first; a tenant accepted while closed needs its first resume';
  // Also the first phase of a tier change: only this field shows it in the file.
  if (file.productWaits) return 'the product of the tenant is not open yet (productWaits): the tenant is being opened, or begins to change its tier; let that end first';
  return null;
}
/**
 * Why the tip of the tenants repository is not what runs; null if it is. A tenant of tenant-manager has a second Application
 * for its product (ADR 0012, "The split"): suspended means both, and one that is not there yet is not applied. A tenant of this
 * piece has one, and so has one whose Application still renders the product itself.
 */
export function whyNotApplied(first, second, tip) {
  if (!first) return 'there is no Application of the tenant';
  const apart = first.spec.project === 'tenants' && !first.spec.sources.some((s) => s.helm?.releaseName === 'product');
  if (apart && !second) return `${first.metadata.name}--product is not there`;
  for (const { metadata: { name }, spec, status = {} } of apart ? [first, second] : [first]) {
    const { sync, health, operationState, conditions = [] } = status, error = conditions.find((c) => ['ComparisonError', 'InvalidSpecError'].includes(c.type));
    if (sync?.status !== 'Synced' || health?.status !== 'Healthy') return `${name} is ${sync?.status}/${health?.status}`;
    if (error) return `${name}: ${error.type}: ${error.message}`; // the status stays Synced beside it
    if (sync.revisions?.[spec.sources.findIndex((s) => s.ref === 'tenants')] !== tip) return `${name} is not at the tip of the tenants repository`;
    // The placeholder of a tenant without a release never has a sync; the tenant's own Application always had one.
    const phase = operationState?.phase ?? (name.endsWith('--product') ? 'Succeeded' : 'missing');
    if (phase !== 'Succeeded') return `${name}: its last sync is ${phase}`;
  }
  return null;
}
/** The file with one field changed, and every other byte as it was. */
export function setField(text, field, value) {
  if (!['lifecycle', 'databaseServer'].includes(field)) refuse(`a restore does not change the field ${field}`);
  if (!/^[a-z0-9-]*$/.test(value) || (field === 'lifecycle' && !value)) refuse(`not a value: ${JSON.stringify(value)}`);
  const file = tenantFile(text), why = whyNotNow(file), line = value && `${field}: "${value}"\n`;
  if (why) refuse(why);
  if (!text.endsWith('\n')) refuse('the tenant file does not end with a line feed');
  if (field in file) return text.replace(new RegExp(`^${field}: .*\\n`, 'm'), () => line);
  return field === 'databaseServer' ? text + line : refuse(`the tenant file has no ${field}`);
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) {
  const fns = { names, parseMoment, decideAct, open, start, done, sign, eraseSql, purgedSince, tenantFile, setField, whyNotNow, whyNotApplied };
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
