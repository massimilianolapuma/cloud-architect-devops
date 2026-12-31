// Turns CustomResourceDefinitions into the JSON schemas kubeconform looks up with
//   -schema-location '<dir>/{{.Group}}/{{.ResourceKind}}_{{.ResourceAPIVersion}}.json'
// Objects with properties refuse unknown fields (as kubeconform's own strict schemas do),
// unless the CRD preserves unknown fields there.
//   node tools/crd-schemas.mjs <outDir> <crd.yaml>...
import { mkdir, readFile, writeFile } from 'node:fs/promises';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { splitDocs } from './chart-memory.mjs';

// Walks the schema by keyword, so that a field named like a keyword ("properties",
// "format", ...) is never mistaken for one.
export function strict(schema) {
  if (!schema || typeof schema !== 'object' || Array.isArray(schema)) return schema;
  const out = { ...schema };
  if (out.properties) {
    out.properties = Object.fromEntries(Object.entries(out.properties).map(([k, v]) => [k, strict(v)]));
    if (out.additionalProperties === undefined && !out['x-kubernetes-preserve-unknown-fields']) {
      out.additionalProperties = false;
    }
  }
  if (out.additionalProperties && typeof out.additionalProperties === 'object') {
    out.additionalProperties = strict(out.additionalProperties);
  }
  if (out.items) out.items = Array.isArray(out.items) ? out.items.map(strict) : strict(out.items);
  for (const k of ['allOf', 'anyOf', 'oneOf']) if (Array.isArray(out[k])) out[k] = out[k].map(strict);
  if (out.not) out.not = strict(out.not);
  return out;
}

export function schemasOf(doc) {
  if (doc?.kind !== 'CustomResourceDefinition') return [];
  const group = doc.spec.group;
  const kind = doc.spec.names.kind.toLowerCase();
  return (doc.spec.versions ?? [])
    .filter((v) => v.served !== false && v.schema?.openAPIV3Schema)
    .map((v) => ({ path: `${group}/${kind}_${v.name}.json`, schema: strict(v.schema.openAPIV3Schema) }));
}

async function main() {
  const [outDir, ...files] = process.argv.slice(2);
  if (!outDir || files.length === 0) {
    console.error('usage: crd-schemas.mjs <outDir> <crd.yaml>...');
    process.exit(2);
  }
  let n = 0;
  for (const f of files) {
    for (const doc of splitDocs(await readFile(f, 'utf8'))) {
      for (const s of schemasOf(doc)) {
        const target = join(outDir, s.path);
        await mkdir(dirname(target), { recursive: true });
        await writeFile(target, JSON.stringify(s.schema));
        n += 1;
      }
    }
  }
  console.log(`${n} schema(s) written to ${outDir}`);
}

if (process.argv[1] === fileURLToPath(import.meta.url)) await main();
