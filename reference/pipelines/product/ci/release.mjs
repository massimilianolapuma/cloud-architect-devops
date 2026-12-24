// The release workflow (ADR 0010, ADR 0013): five commands, started by hand by a release approver.
// It computes, shows and does the Git work. It never judges the fix list: it does not open it, and does
// not stop for it.
import { readFileSync } from 'node:fs';
import { parseArgs } from 'node:util';
import { env, git, lines, main, refuse, run, yaml } from './lib.mjs';

const USAGE = `usage:
  release.mjs cut --release      --commit <c> --checks <file> [--fix-list <path>] [--confirm <M.N.0>]
  release.mjs cut --patch-of M.N --commit <c> --checks <file> [--fix-list <path>] [--confirm <M.N.P>]
  release.mjs open <M.N>
  release.mjs copy <commit> --to <M.N> --name <name>
  release.mjs close <M.N>
Without --confirm, cut shows the number and writes nothing. --checks and --today only with FORGE=none:
on a forge the results of the checks are asked of it.`;

// --- versions and history ----------------------------------------------------------------------
const numbers = (tag) => /^v(\d+)\.(\d+)\.(\d+)$/.exec(tag)?.slice(1).map(Number);
const compare = (a, b) => a[0] - b[0] || a[1] - b[1] || a[2] - b[2];
const tags = (...filter) => lines(git('tag', '--list', ...filter)).filter(numbers).sort((a, b) => compare(numbers(a), numbers(b)));
const lastOf = (release) => tags().filter((t) => t.startsWith(`v${release}.`)).at(-1) ?? refuse(`no tag of release ${release}`);
const isRelease = (t) => numbers(t)[2] === 0;

const commits = (range) => git('log', '--reverse', '--format=%H%x00%s%x00%B%x01', range).split('\x01').map((c) => c.trim()).filter(Boolean)
  .map((c) => c.split('\0')).map(([id, title, body]) => ({ id, title, breaking: /^\w+(\([^)]*\))?!:/.test(title) || /^BREAKING[ -]CHANGE:/m.test(body), feat: /^feat[(!:]/.test(title) }));
const show = (cs) => cs.map((c) => `  ${c.id.slice(0, 10)} ${c.title}`).join('\n');

const branch = (name) => `refs/remotes/origin/${name}`;
const exists = (ref) => run('git', ['rev-parse', '--verify', '--quiet', ref], { okCodes: [0, 1] }).rc === 0;
const isOn = (commit, name) => exists(branch(name)) && run('git', ['merge-base', '--is-ancestor', commit, branch(name)], { okCodes: [0, 1] }).rc === 0;
const releaseBranches = () => lines(git('for-each-ref', '--format=%(refname:lstrip=3)', branch('release/')));
const commitId = (c) => (/^[0-9a-f]{40}$/.test(c ?? '') && exists(`${c}^{commit}`) ? c : refuse(`"${c}" is not the full id of a commit of this repository`));
const releaseId = (r) => (/^\d+\.\d+$/.test(r ?? '') ? r : refuse(`"${r}" is not a release, M.N`));

// --- what a cut asks ---------------------------------------------------------------------------
function checksAreGreen(file, commit) {
  if (!file && process.env.FORGE === 'github') {
    const results = lines(run('gh', ['api', '--paginate', `repos/{owner}/{repo}/commits/${commit}/check-runs`, '--jq', '.check_runs[].conclusion | tostring']).out);
    if (!results.length) refuse('the commit has no checks');
    const bad = results.filter((c) => !['success', 'neutral', 'skipped'].includes(c));
    if (bad.length) refuse(`the checks are not green: ${bad.join(', ')}`);
    return;
  }
  if (!file) refuse('--checks is missing: the result of the checks, as the forge gives it');
  const c = JSON.parse(readFileSync(file, 'utf8'));
  if (c.commit !== commit) refuse('the checks are of another commit');
  if (c.conclusion !== 'success') refuse(`the checks are not green: ${c.conclusion}`);
}

// Release flags whose code should be gone, and the files of this commit that still read them.
function lateFlags(commit, now) {
  const late = [];
  for (const file of lines(git('ls-tree', '-r', '--name-only', commit, 'flags/')).filter((f) => f.endsWith('.yaml'))) {
    const flag = yaml(git('show', `${commit}:${file}`));
    if (flag.kind !== 'release' || now <= flag.remove_code_by) continue;
    const p = run('git', ['grep', '-lF', '-e', flag.key, commit, '--', '.', ':!flags/'], { okCodes: [0, 1] });
    if (p.rc === 0) late.push(`${flag.key} was due on ${flag.remove_code_by} and is read in ${lines(p.out).map((l) => l.split(':')[1]).join(', ')}`);
  }
  return late;
}

function release(commit, late) {
  if (!isOn(commit, 'main')) refuse(`${commit} is not on main`);
  if (late.length) refuse(`release flags past their date: ${late.join('; ')}`);
  const newest = tags().filter(isRelease).at(-1);
  if (!newest) return { least: [1, 0, 0] };
  const before = tags('--merged', commit).filter(isRelease).at(-1);
  const [major, minor] = numbers(newest);
  return { least: commits(before ? `${before}..${commit}` : commit).some((c) => c.breaking) ? [major + 1, 0, 0] : [major, minor + 1, 0] };
}

function patch(of, commit, late) {
  const last = lastOf(of);
  const own = `release/${of}`;
  if (exists(branch(own))) {
    if (!isOn(commit, own)) refuse(`${own} exists, so a patch of ${of} is cut from it`);
  } else {
    if (!isOn(commit, 'main')) refuse(`${commit} is not on main, and ${own} does not exist`);
    if (!last.startsWith(`${tags().filter(isRelease).at(-1).slice(0, -1)}`)) refuse(`${of} is not the newest release: open ${own}`);
  }
  const added = commits(`${last}..${commit}`);
  if (!added.length) refuse(`nothing after ${last}`);
  const wrong = added.filter((c) => c.feat || c.breaking);
  if (wrong.length) refuse(`a patch may not hold a feat or a breaking change:\n${show(wrong)}`);
  for (const l of late) console.log(`warning: release flag ${l}`);
  console.log(`after ${last}:\n${show(added)}`);
  // Printed, not judged: it is the first question of the signed short list.
  const lost = commits(`${commit}..${last}`);
  if (lost.length) console.log(`in ${last} and not in this build:\n${show(lost)}`);
  const [major, minor, n] = numbers(last);
  return { least: [major, minor, n + 1], only: true };
}

function cut(o) {
  if (Boolean(o.release) === Boolean(o['patch-of'])) refuse(USAGE);
  // On a forge both come from the forge and from the clock. Given by hand they are for a repository without one.
  if (process.env.FORGE !== 'none' && (o.checks !== undefined || o.today !== undefined)) refuse('--checks and --today are for a repository that is not on a forge');
  const today = o.today ?? new Date().toISOString().slice(0, 10);
  if (new Date(`${today}T00:00:00Z`).toJSON()?.slice(0, 10) !== today) refuse(`"${today}" is not a date`);
  const commit = commitId(o.commit);
  checksAreGreen(o.checks, commit);
  const late = lateFlags(commit, today);
  const { least, only } = o.release ? release(commit, late) : patch(releaseId(o['patch-of']), commit, late);
  console.log(`proposed: v${least.join('.')} on ${commit}`);
  console.log(`Has the fix list for this commit been signed? This workflow does not look: ${o['fix-list'] ?? 'no path was given'}`);
  if (!o.confirm) { console.log('nothing was written: run it again with --confirm <number>'); return; }

  const number = numbers(`v${o.confirm}`) ?? refuse(`${o.confirm} is not a number M.N.P`);
  if (compare(number, least) < 0) refuse(`${o.confirm} is lower than ${least.join('.')}`);
  if (only && compare(number, least) > 0) refuse(`the next patch is ${least.join('.')}`);
  if (!only && number[2] !== 0) refuse(`a release is M.N.0, not ${o.confirm}`);
  const tag = `v${o.confirm}`;
  const message = `${tag}\n\nFix-list: ${o['fix-list'] ?? 'none given'}\nStarted-by: ${env('STARTED_BY')}\n`;
  git('-c', 'gpg.format=openpgp', '-c', `user.signingkey=${env('CUT_KEY_ID')}`, 'tag', '--sign', '--message', message, tag, commit);
  try { git('push', '--quiet', 'origin', `refs/tags/${tag}`); } catch (e) { git('tag', '--delete', tag); throw e; }
  console.log(`${tag} is on ${commit}`);
}

// --- release branches --------------------------------------------------------------------------
function open(of) {
  const name = `release/${of}`;
  if (exists(branch(name))) refuse(`${name} exists`);
  if (releaseBranches().length >= 3) refuse(`three release branches are open: ${releaseBranches().join(', ')}`);
  const last = lastOf(of);
  git('push', '--quiet', 'origin', `${git('rev-parse', `${last}^{commit}`)}:refs/heads/${name}`);
  console.log(`${name} starts at ${last}`);
}

function copy(commit, { to, name }) {
  const base = `release/${releaseId(to)}`;
  if (!/^[a-z0-9][a-z0-9-]*$/.test(name ?? '')) refuse('--name: small letters, digits and hyphens');
  if (!exists(branch(base))) refuse(`${base} does not exist: open it first`);
  if (!['main', ...releaseBranches()].some((b) => isOn(commit, b))) refuse(`${commit} is not on main or a release branch`);
  const title = git('log', '-1', '--format=%s', commit);
  if (!/^(fix|revert)[(!:]/.test(title)) refuse(`a release branch takes only a fix or a revert, not "${title}"`);
  const head = `copy/${to}/${name}`;
  if (exists(branch(head))) refuse(`${head} exists`);
  git('checkout', '--quiet', '--detach', branch(base));
  if (run('git', ['-c', 'commit.gpgsign=false', 'cherry-pick', commit], { okCodes: [0, 1] }).rc !== 0) {
    const files = lines(git('diff', '--name-only', '--diff-filter=U'));
    git('cherry-pick', '--abort');
    refuse(files.length ? `conflict in ${files.join(', ')}: ${git('log', '-1', '--format=%an', commit)}, the author of the fix, or whoever is on duty resolves it by hand` : `${commit} changes nothing on ${base}`);
  }
  git('-c', 'commit.gpgsign=false', 'commit', '--quiet', '--amend', '--message', `${git('log', '-1', '--format=%B', commit)}\n\nSame-fix-as: ${commit}`);
  git('push', '--quiet', 'origin', `HEAD:refs/heads/${head}`);
  console.log(`${head} holds the copy; pull request to ${base}`);
  if (env('FORGE') === 'github') run('gh', ['pr', 'create', '--base', base, '--head', head, '--title', title, '--body', `Same-fix-as: ${commit}\n\nStarted by ${env('STARTED_BY')}. The two reviewers compare it with the original.`]);
}

function close(of) {
  const name = `release/${of}`;
  if (!exists(branch(name))) refuse(`${name} does not exist`);
  const tip = git('rev-parse', branch(name));
  if (!tags('--points-at', tip).length) refuse(`the tip of ${name} has no tag`);
  // The lease: a commit that arrived in the meantime is not deleted.
  git('push', '--quiet', `--force-with-lease=refs/heads/${name}:${tip}`, 'origin', `:refs/heads/${name}`);
  console.log(`${name} is deleted; its tip is ${tags('--points-at', tip).at(-1)}`);
}

await main(import.meta.url, (argv) => {
  const text = { type: 'string' };
  let parsed;
  try {
    parsed = parseArgs({ args: argv, allowPositionals: true, options: { release: { type: 'boolean' }, 'patch-of': text, commit: text, checks: text, 'fix-list': text, confirm: text, today: text, to: text, name: text } });
  } catch (e) { refuse(`${e.message}\n${USAGE}`); }
  const { values, positionals: [command, what] } = parsed;
  git('fetch', '--quiet', '--prune', '--tags', 'origin', '+refs/heads/*:refs/remotes/origin/*');
  if (command === 'cut') cut(values);
  else if (command === 'open') open(releaseId(what));
  else if (command === 'copy') copy(commitId(what), values);
  else if (command === 'close') close(releaseId(what));
  else refuse(USAGE);
});
