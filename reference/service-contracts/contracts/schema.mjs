// The small part of JSON Schema that the contracts may use: type, properties, required, enum, items.
// Another keyword is refused, because this file could not compare it.
const NOTES = new Set(['$schema', '$id', 'title', 'description', 'x-feeds']); // say something, check nothing
const CHECKS = new Set(['type', 'properties', 'required', 'enum', 'items']);
const TYPES = new Set(['object', 'array', 'string', 'integer', 'number', 'boolean', 'null']);
const isObject = (x) => x !== null && typeof x === 'object' && !Array.isArray(x);
const own = (o, k) => (o && Object.hasOwn(o, k) ? o[k] : undefined);
const types = (s) => [s.type].flat();
const same = (a, b) => JSON.stringify(a) === JSON.stringify(b);

/** What stops this file from being compared at all. */
export function problems(s, at = 'data') {
  if (!isObject(s)) return [`${at}: not a schema`];
  const out = [];
  for (const [k, v] of Object.entries(s)) {
    if (k === 'additionalProperties') { if (v !== true) out.push(`${at}: additionalProperties must not close the schema: a reader accepts fields that it does not know`); }
    else if (!NOTES.has(k) && !CHECKS.has(k)) out.push(`${at}: unknown keyword "${k}"`);
  }
  if (s.type === undefined || !types(s).length || !types(s).every((t) => TYPES.has(t))) out.push(`${at}: needs a type that is one of ${[...TYPES].join(', ')}`);
  if (s.enum !== undefined && (!Array.isArray(s.enum) || !s.enum.length)) out.push(`${at}: enum must be a list of values`);
  if (s.properties !== undefined && !isObject(s.properties)) return [...out, `${at}: properties must be an object`];
  if (s.required !== undefined && !Array.isArray(s.required)) return [...out, `${at}: required must be a list`];
  for (const r of s.required ?? []) if (!own(s.properties, r)) out.push(`${at}.${r}: required, but not described in properties`);
  for (const [k, v] of Object.entries(s.properties ?? {})) out.push(...problems(v, `${at}.${k}`));
  if (s.items !== undefined) out.push(...problems(s.items, `${at}[]`));
  return out;
}

/** Why a value that fits `sent` may not fit `read`. Empty: the reader can read everything the sender may send. */
export function unreadable(sent, read, at = 'data') {
  const fits = (t) => types(read).includes(t) || (t === 'integer' && types(read).includes('number'));
  const bad = types(sent).filter((t) => !fits(t));
  if (bad.length) return [`${at}: sent as ${bad.join(', ')}, read as ${types(read).join(', ')}`];
  const out = [];
  if (read.enum) {
    if (!sent.enum) out.push(`${at}: sent with any value, read with ${read.enum.join(', ')} only`);
    else for (const v of sent.enum) if (!read.enum.some((r) => same(r, v))) out.push(`${at}: the value ${v} is sent and not read`);
  }
  for (const r of read.required ?? []) if (!(sent.required ?? []).includes(r)) out.push(`${at}.${r}: required by the reader, not always sent`);
  for (const [k, v] of Object.entries(read.properties ?? {})) { const s = own(sent.properties, k); if (s) out.push(...unreadable(s, v, `${at}.${k}`)); }
  if (read.items) { if (sent.items) out.push(...unreadable(sent.items, read.items, `${at}[]`)); else if (types(sent).includes('array')) out.push(`${at}[]: read with a shape, sent without one`); }
  return out;
}

/** What may not change inside one major version, whoever reads it. A new optional field and a new value are not here. */
export function breaking(before, now, at = 'data') {
  const out = [];
  if (!same(types(before).toSorted(), types(now).toSorted())) return [`${at}: type changed from ${types(before)} to ${types(now)}`];
  if (before.enum && now.enum) for (const v of before.enum) if (!now.enum.some((n) => same(n, v))) out.push(`${at}: the value ${v} was removed`);
  if (!before.enum !== !now.enum) out.push(`${at}: the list of values was added or removed`);
  const [was, is] = [before.required ?? [], now.required ?? []];
  for (const [k, v] of Object.entries(before.properties ?? {})) {
    const n = own(now.properties, k);
    if (!n) { out.push(`${at}.${k}: removed`); continue; }
    out.push(...breaking(v, n, `${at}.${k}`));
    if (was.includes(k) && !is.includes(k)) out.push(`${at}.${k}: no longer required`);
  }
  for (const k of is) if (!was.includes(k)) out.push(`${at}.${k}: new required`);
  if (before.items && now.items) out.push(...breaking(before.items, now.items, `${at}[]`));
  if (!before.items !== !now.items) out.push(`${at}[]: the shape of the items was added or removed`);
  return out;
}

const typeOf = (v) => (v === null ? 'null' : Array.isArray(v) ? 'array' : Number.isInteger(v) ? 'integer' : typeof v);
/** Why a value does not fit. `strict` also refuses a field that the schema does not describe: for a sender's own tests. */
export function validate(s, v, { strict = false } = {}, at = 'data') {
  const t = typeOf(v);
  if (!types(s).includes(t) && !(t === 'integer' && types(s).includes('number'))) return [`${at}: is ${t}, not ${types(s).join(', ')}`];
  const out = [];
  if (s.enum && !s.enum.some((e) => same(e, v))) out.push(`${at}: a value that is not known`); // the value itself never goes into a log
  if (t === 'object') {
    for (const r of s.required ?? []) if (!Object.hasOwn(v, r)) out.push(`${at}.${r}: missing`);
    for (const k of Object.keys(v)) { const p = own(s.properties, k); if (p) out.push(...validate(p, v[k], { strict }, `${at}.${k}`)); else if (strict) out.push(`${at}.${k}: not in the contract`); }
  }
  if (t === 'array' && s.items) v.forEach((x, i) => out.push(...validate(s.items, x, { strict }, `${at}[${i}]`)));
  return out;
}
