// target.json: the four fields that everything after the infrastructure reads, whatever the provider is.
//   node target.mjs <file> [<provider>]   checks it, also that it is of that provider, and prints it
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const text = (v) => typeof v === 'string' && v !== '';
const FIELDS = {
  provider: (v) => text(v) && /^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$/.test(v),
  kube_context: text,
  api_server: (v) => v !== null && typeof v === 'object' && Object.keys(v).sort().join() === 'address,port' && text(v.address) && Number.isInteger(v.port) && v.port > 0 && v.port < 65536,
  storage_provisioner: text,
};

export function parseTarget(json, provider) {
  const t = JSON.parse(json);
  if (t === null || typeof t !== 'object' || Array.isArray(t)) throw new Error('target.json: a map is expected');
  for (const [k, ok] of Object.entries(FIELDS)) if (!ok(t[k])) throw new Error(`target.json: ${k} is missing or not valid: ${JSON.stringify(t[k])}`);
  for (const k of Object.keys(t)) if (!Object.hasOwn(FIELDS, k)) throw new Error(`target.json: unknown field ${k}`);
  if (provider !== undefined && t.provider !== provider) throw new Error(`target.json is of ${t.provider}, not of ${provider}`);
  return t;
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  try {
    console.log(JSON.stringify(parseTarget(readFileSync(process.argv[2], 'utf8'), process.argv[3])));
  } catch (e) {
    console.error(`refused: ${e.message}`);
    process.exit(1);
  }
}
