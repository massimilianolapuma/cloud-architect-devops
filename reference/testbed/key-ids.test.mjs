// The id of a signing key is 16 random hexadecimal characters: about one in 1,800 has only digits (seen on 2026-12-31,
// in e2e). Without quotes YAML reads it as a number, and Argo CD refuses the AppProject. Part of `task infra:check`.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readdirSync, readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import matter from 'gray-matter';

const ROOT = fileURLToPath(new URL('..', import.meta.url));
const manifests = readdirSync(ROOT, { recursive: true })
  .filter((f) => /\.ya?ml$/.test(f) && !f.includes('node_modules'))
  .map((f) => [f, readFileSync(`${ROOT}/${f}`, 'utf8')])
  .filter(([, text]) => /^[^#\n]*\bkeys: *\[[^\]\n]*__[A-Z_]+__/m.test(text));

test('the manifests that name signing keys are found', () => assert.ok(manifests.length >= 4, `${manifests.length} found`));

for (const [file, text] of manifests) {
  for (const id of ['0017435890856602', '1234567890123456', '12345678901234E5']) {
    test(`${file}: the key id ${id} stays text`, () => {
      const lines = text.split('\n').filter((l) => /^[^#]*\bkeys: *\[/.test(l));
      for (const line of lines) {
        const list = line.slice(line.indexOf('[', line.indexOf('keys:')), line.indexOf(']') + 1).replace(/__[A-Z_]+__/g, id);
        for (const key of matter.engines.yaml.parse(`keys: ${list}`).keys) assert.equal(key, id, line.trim());
      }
    });
  }
}
