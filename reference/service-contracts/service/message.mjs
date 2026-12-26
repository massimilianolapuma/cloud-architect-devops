// The envelope: CloudEvents 1.0 as JSON, with our two attributes, tenantid and entityversion.
import { parse } from '../contracts/checker.mjs';
import { tree } from '../contracts/releases.mjs';
import { source, SERVICES, tenant } from './names.mjs';

const TYPE = /^([a-z][a-z0-9-]{0,39})\.[a-z][a-z0-9-]{0,39}\.v[1-9][0-9]{0,2}$/;
const UUID = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/;
const isObject = (x) => x !== null && typeof x === 'object' && !Array.isArray(x);

/** `data` is an object, or its JSON text as the outbox holds it: the relay never opens it. */
export function envelope({ id, service, type, subject, version, tenant: t, data, time = new Date() }) {
  const [, name, major] = type.split('.');
  const head = JSON.stringify({ specversion: '1.0', id, source: source(service), type, subject, time: time.toISOString(), datacontenttype: 'application/json',
    dataschema: `https://contracts.example.com/shop/${service}/${name}.${major}.json`, tenantid: tenant(t), entityversion: String(version) });
  return `${head.slice(0, -1)},"data":${typeof data === 'string' ? data : JSON.stringify(data)}}`;
}

/** Reads an envelope or throws. The reason never quotes the message. */
export function open(text) {
  const m = JSON.parse(text); const need = (ok, what) => { if (!ok) throw new Error(`not an envelope: ${what}`); };
  need(isObject(m), 'no object'); need(m.specversion === '1.0', 'specversion'); need(typeof m.id === 'string' && UUID.test(m.id), 'id');
  const from = typeof m.type === 'string' && TYPE.exec(m.type); need(from, 'type');
  need(SERVICES.includes(from[1]) && m.source === source(from[1]), 'source'); need(typeof m.subject === 'string' && m.subject.length <= 200, 'subject');
  try { tenant(m.tenantid); } catch { need(false, 'tenantid'); }
  need(typeof m.entityversion === 'string' && /^\d{1,18}$/.test(m.entityversion), 'entityversion'); need(isObject(m.data), 'data');
  return { id: m.id, source: m.source, from: from[1], type: m.type, subject: m.subject, tenant: m.tenantid, version: BigInt(m.entityversion), data: m.data };
}

/** Sends a stored message on: from the text that was received, so a field that this service does not know stays. */
export function passOn(text, changes) {
  if (!changes) return text;
  const m = JSON.parse(text); return JSON.stringify({ ...m, data: { ...m.data, ...changes } });
}

/** The contracts of one build: what is sent, by type; per service what it accepts and ignores. */
export function contractOf(build) {
  const { services, bad } = parse(tree(build)); if (bad.length) throw new Error(bad.join('\n'));
  const per = (k) => new Map([...services].map(([n, s]) => [n, s[k]]));
  return { sends: new Map([...services.values()].flatMap((s) => [...s.sends])), accepts: per('accepts'), ignores: per('ignores') };
}
