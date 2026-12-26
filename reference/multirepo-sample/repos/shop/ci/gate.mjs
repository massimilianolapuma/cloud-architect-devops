#!/usr/bin/env node
// The one required check: always started, with no path filter.
//   node ci/gate.mjs <file with one changed path per line> -- <command> [arguments]
// Runs the command in the folder of every affected component.
// Exit 0: all passed, or nothing to run. Exit 1: a job failed. Exit 2: the detection failed.
import { spawnSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { affected } from './affected.mjs';

const root = fileURLToPath(new URL('..', import.meta.url));
const [list, separator, command, ...args] = process.argv.slice(2);

let components;
try {
  if (separator !== '--' || !command) throw new Error('usage: gate.mjs <changed files> -- <command> [arguments]');
  components = affected(root, readFileSync(list, 'utf8').split('\n').filter(Boolean));
} catch (e) {
  console.error(`gate: the detection failed: ${e.message}`);
  process.exit(2);
}

console.log(`gate: affected components: ${components.map((c) => c.name).join(', ') || 'none'}`);
for (const c of components) {
  const p = spawnSync(command, args, { cwd: resolve(root, c.path), stdio: 'inherit' });
  if (p.status === 0) continue;
  console.error(`gate: ${c.name} failed${p.error ? `: the job cannot start: ${p.error.message}` : ''}`);
  process.exitCode = 1;
}
