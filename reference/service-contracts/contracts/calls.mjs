// The other half of E2: oasdiff compares the OpenAPI files. OASDIFF names the command, otherwise it comes from the PATH.
import { spawnSync } from 'node:child_process';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const command = () => process.env.OASDIFF || 'oasdiff';
export const oasdiff = () => { const r = spawnSync(command(), ['--version'], { encoding: 'utf8' }); return r.error || r.status !== 0 ? null : r.stdout.trim(); };

/** The breaking changes between two texts. WARN: at ERR oasdiff lets pass what it cannot confirm. */
export function breaking(before, now) {
  const dir = mkdtempSync(join(tmpdir(), 'cad-oasdiff-'));
  try {
    writeFileSync(join(dir, 'before.yaml'), before); writeFileSync(join(dir, 'now.yaml'), now);
    const r = spawnSync(command(), ['breaking', join(dir, 'before.yaml'), join(dir, 'now.yaml'), '--fail-on', 'WARN', '--format', 'singleline'], { encoding: 'utf8' });
    const out = `${r.stdout ?? ''}`.trim();
    if (r.error || ![0, 1].includes(r.status) || (r.status === 1 && !out)) throw new Error(`oasdiff did not run: ${r.error?.message ?? `exit ${r.status} ${r.stderr}`}`);
    return r.status === 0 ? [] : out.split('\n').filter(Boolean);
  } finally { rmSync(dir, { recursive: true, force: true }); }
}
