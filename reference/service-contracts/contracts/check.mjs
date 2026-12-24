#!/usr/bin/env node
// The check of the pull request: the contract files of the working tree against the release tags of the repository.
//   node check.mjs --repo <folder> --manifest <file> --build <M.N.P> [--without-calls]
// Exit 0: nothing found. 1: refused, a missing tag and a missing oasdiff included. 2: wrong use.
import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync, readdirSync } from 'node:fs';
import { join, relative } from 'node:path';
import { parseArgs } from 'node:util';
import { check, neighbours, parse } from './checker.mjs';
import { breaking, oasdiff } from './calls.mjs';

const usage = (m) => { console.error(m); process.exit(2); };
let o; try { o = parseArgs({ options: { repo: { type: 'string' }, manifest: { type: 'string' }, build: { type: 'string' }, 'without-calls': { type: 'boolean' } } }).values; } catch (e) { usage(e.message); }
if (!o.repo || !o.manifest || !/^\d{1,5}\.\d{1,5}\.\d{1,5}$/.test(o.build ?? '')) usage('usage: check.mjs --repo <folder> --manifest <file> --build <M.N.P> [--without-calls]');
const git = (...a) => execFileSync('git', ['-C', o.repo, ...a], { encoding: 'utf8', maxBuffer: 1 << 28, stdio: ['ignore', 'pipe', 'pipe'] });
const refuse = (list) => { for (const f of list) console.log(`REFUSED ${f}`); console.log(`${list.length} finding(s) for ${o.build}`); process.exit(1); };

function tagged(build) {
  const tag = `refs/tags/v${build}`;
  try { git('rev-parse', '--verify', '--quiet', `${tag}^{commit}`); } catch { refuse([`the tag v${build} is missing: its messages cannot be compared (fetch the tags)`]); }
  const paths = git('ls-tree', '-r', '-z', '--name-only', tag, '--', 'components').split('\0').filter((p) => /^components\/[^/]*\/contract\//.test(p));
  if (paths.some((p) => p.includes('\n'))) refuse([`v${build}: a path with a line feed`]);
  // One call for all files: "<object> blob <size>", a line feed, the content, a line feed.
  const out = paths.length ? execFileSync('git', ['-C', o.repo, 'cat-file', '--batch'], { input: paths.map((p) => `${tag}:${p}\n`).join(''), maxBuffer: 1 << 28 }) : Buffer.alloc(0);
  const files = new Map(); let i = 0;
  for (const p of paths) { const end = out.indexOf(10, i); const size = Number(/ blob (\d+)$/.exec(out.toString('utf8', i, end))[1]); files.set(p, out.toString('utf8', end + 1, end + 1 + size)); i = end + size + 2; }
  return { build, tree: files };
}
const root = join(o.repo, 'components');
const entries = existsSync(root) ? readdirSync(root, { recursive: true, withFileTypes: true }) : []; const files = entries.filter((e) => e.isFile()).map((e) => join(e.parentPath, e.name));
// Its content is not what the release tag will hold, so it is not followed. Elsewhere in a component a link is no business of ours.
const links = entries.filter((e) => e.isSymbolicLink()).map((e) => relative(o.repo, join(e.parentPath, e.name)).split('\\').join('/')).filter((p) => /^components\/[^/]*(\/contract(\/|$)|$)/.test(p));
if (links.length) refuse(links.map((p) => `${JSON.stringify(p)}: a symbolic link, which is not read`));
const here = new Map(files.map((f) => [relative(o.repo, f).split('\\').join('/'), f]).filter(([p]) => /^components\/[^/]*\/contract\//.test(p)).map(([p, f]) => [p, readFileSync(f, 'utf8')]));
if (!here.size) refuse(['no contract file under components/*/contract/']);
let near; try { near = neighbours(JSON.parse(readFileSync(o.manifest, 'utf8')), o.build); } catch (e) { refuse([e.message]); }
const trees = new Map([...new Set([...near.previous, ...near.sent])].map((b) => [b, tagged(b)])); const pick = (l) => l.map((b) => trees.get(b));
const found = check({ current: { build: o.build, tree: here }, previous: pick(near.previous), sent: pick(near.sent) });

const calls = !o['without-calls'];
if (!calls) console.log('oasdiff: NOT CHECKED (--without-calls): changes of the OpenAPI files were not compared'); else if (!oasdiff()) found.push('oasdiff not found: the OpenAPI files were not compared');
// oasdiff follows references, so it gets nothing of a build that was refused: `check` has read this one and the tags.
if (found.length) refuse(found);
if (calls) {
  const mine = parse(here).services;
  for (const { build, tree } of pick(near.previous)) for (const [name, was] of parse(tree).services) if (was.apiText) {
    const now = mine.get(name)?.apiText; if (now === undefined) found.push(`${name}: openapi.yaml of ${build} is gone`); else for (const b of breaking(was.apiText, now)) found.push(`${name}, calls, since ${build}: ${b}`);
  }
}
if (found.length) refuse(found);
console.log(`${o.build}: compared with ${near.previous.join(', ') || 'no release before'} and with the messages of ${near.sent.join(', ') || 'nobody'}: nothing found`);
