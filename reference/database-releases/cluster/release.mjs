// Writes the next release file of one tenant into the clone of the release repository, as ../writer decides.
//   node release.mjs <state.json> <clone> <digests> advance <target> [withdrawn] | back <build> | put-back | clean-up
//   node release.mjs <state.json> result <exit code> <healthy>
// The state file stands for what the real writer knows: its own files and how the run of each ended.
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { advance, cleanUp, parseFile, putBack, renderFile, wayBack } from '../writer/writer.mjs';

const id = process.env.DR_ID ?? 'gp-dr'; const [state, ...rest] = process.argv.slice(2); const builds = JSON.parse(readFileSync(new URL('../builds.json', import.meta.url)));
const t = existsSync(state) ? JSON.parse(readFileSync(state)) : { id, lifecycle: 'active', moving: false, runs: [] };
const save = () => writeFileSync(state, JSON.stringify(t, null, 1));
if (rest[0] === 'result') { Object.assign(t.runs.at(-1), { result: Number(rest[1]), healthy: rest[2] === 'true' }); save(); } else if (rest[0] === 'lifecycle') { t.lifecycle = rest[1]; save(); } else {
  const [clone, digests, what, arg, withdrawn = ''] = rest; const ctx = { builds, withdrawn: withdrawn.split(',').filter(Boolean) };
  const d = what === 'advance' ? advance(t, arg, ctx) : what === 'back' ? wayBack(t, arg, ctx) : what === 'put-back' ? putBack(t) : cleanUp(t);
  if (!d?.file) { console.error(`nothing to commit: ${d?.skip ?? d?.wait ?? 'no refusal'}`); process.exit(1); }
  const { build, attempt, previous, logins } = d.file; const commit = '5'.repeat(40); const path = `prod/releases/local/${id}.yaml`;
  const text = renderFile({ env: 'prod', id, generation: 1, release: { number: builds[build].release, build, commit, chart: readFileSync(join(digests, build), 'utf8').trim(), attempt, previous, logins, config: { commit, values: {} } } });
  parseFile(path, text); mkdirSync(dirname(join(clone, path)), { recursive: true }); writeFileSync(join(clone, path), text);
  if (what === 'clean-up') t.runs.at(-1).file = d.file; else t.runs.push({ file: d.file, result: null, healthy: false, ...(d.back ? { back: true } : {}) });
  save(); console.log(`release(${id}): ${build} attempt ${attempt}, logins ${logins.join(' ')} (${what})`);
}
