// Shared by the tasks of the pipeline. Node and the tools of the tools image only, no packages.
import { spawnSync } from 'node:child_process';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

export class Refused extends Error {}
export const refuse = (why) => { throw new Refused(why); };

// Runs a program without a shell. `quiet` keeps its messages for the error only.
export function run(cmd, args, { input, env, quiet = true, okCodes = [0] } = {}) {
  const p = spawnSync(cmd, args, { encoding: 'utf8', input, env: { ...process.env, ...env }, maxBuffer: 2 ** 29, stdio: ['pipe', 'pipe', quiet ? 'pipe' : 'inherit'] });
  if (p.error) refuse(`${cmd}: ${p.error.message}`);
  if (!okCodes.includes(p.status)) refuse(`${cmd} ${args.slice(0, 2).join(' ')} ended with ${p.status}: ${(p.stderr ?? '').trim().split('\n').slice(-6).join('\n')}`);
  return { out: p.stdout.trim(), err: (p.stderr ?? '').trim(), rc: p.status };
}
export const git = (...args) => run('git', args).out;
export const lines = (text) => text.split('\n').filter(Boolean);
export const env = (name) => process.env[name] || refuse(`${name} is not set`);

export const OUT = process.env.OUT || 'out';
export const readJson = (file) => JSON.parse(readFileSync(file, 'utf8'));
export function writeJson(file, value) {
  mkdirSync(dirname(file), { recursive: true });
  writeFileSync(file, `${JSON.stringify(value, null, 2)}\n`);
}
export const yaml = (text) => JSON.parse(run('yq', ['-o=json', '-p=yaml', '.'], { input: text || 'null' }).out || 'null');

export const DIGEST = /^sha256:[0-9a-f]{64}$/;
export const imageRef = (service, digest) => `${env('REGISTRY')}/${env('PROJECT')}/${service}${digest ? `@${digest}` : ''}`;
export const chartRef = (digest) => `${env('REGISTRY')}/${env('PROJECT')}/charts/product${digest ? `@${digest}` : ''}`;
export const services = () => env('SERVICES').split(/\s+/);

// The body of a command: a refusal is one line and exit code 1, any other error keeps its trace.
export async function main(url, body) {
  if (process.argv[1] !== fileURLToPath(url)) return;
  try { await body(process.argv.slice(2)); } catch (e) {
    if (!(e instanceof Refused)) throw e;
    console.error(`refused: ${e.message}`);
    process.exitCode = 1;
  }
}
