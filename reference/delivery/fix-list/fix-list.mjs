#!/usr/bin/env node
// Prints the raw list of production fixes that a person checks and signs when a release is cut.
// It reports facts from Git. It never says whether a release holds a fix, and nothing may read its
// exit code as a verdict: an error only means that no list was printed.
import { spawnSync } from 'node:child_process';
import { parseArgs } from 'node:util';

const USAGE = `usage: fix-list.mjs --cut <commit> [--main <ref>]        the list of a release
       fix-list.mjs --cut <commit> --patch-of <M.N>      the short list of a patch build
       fix-list.mjs --slot <vM.N.0> [--main <ref>]       the slot list of a prepared release
--main is the ref that holds the merged records (default: main)`;
const BY_HAND = 'TO BE FILLED BY HAND';
const COLUMNS = ['Part', 'Commit', 'Title', 'Shipped in', 'Names', 'Looked at', 'Outcome'];

class NoList extends Error {}

function git(...args) {
  const p = spawnSync('git', args, { encoding: 'utf8', maxBuffer: 2 ** 30 });
  if (p.error) throw new NoList(`git ${args[0]}: ${p.error.message}`);
  if (p.status !== 0) throw new NoList(`git ${args[0]}: ${p.stderr.trim()}`);
  return p.stdout;
}
const lines = (text) => text.split('\n').filter(Boolean);

function commitOf(ref) {
  try {
    return git('rev-parse', '--verify', '--end-of-options', `${ref}^{commit}`).trim();
  } catch (e) {
    throw new NoList(`"${ref}" is not a commit of this clone (${e.message})`);
  }
}

// --- versions ---------------------------------------------------------------------------------

const VERSION = /^v(\d+)\.(\d+)\.(\d+)$/;
const numbers = (tag) => VERSION.exec(tag).slice(1).map(Number);
const byVersion = (a, b) => {
  const [x, y] = [numbers(a), numbers(b)];
  return x[0] - y[0] || x[1] - y[1] || x[2] - y[2];
};
const isPatch = (tag) => numbers(tag)[2] > 0;
const releaseOf = (tag) => numbers(tag).slice(0, 2).join('.');
const versionTags = (...filter) =>
  lines(git('tag', '--list', ...filter)).filter((t) => VERSION.test(t)).sort(byVersion);

// --- facts from the history -------------------------------------------------------------------

function commits(from, to) {
  const range = from ? `${from}..${to}` : to;
  const out = git(
    'log', '--reverse', '--no-color', '--no-show-signature', '--encoding=UTF-8',
    '--format=%H%x00%P%x00%s%x00%B%x00', '--end-of-options', range, '--',
  );
  const fields = out.split('\0'); // four per commit; a commit message cannot hold a NUL
  return Array.from({ length: Math.floor(fields.length / 4) }, (_, i) => {
    const [id, parents, title, message] = fields.slice(4 * i, 4 * i + 4);
    return { id: id.trim(), title, message, isMerge: parents.includes(' ') };
  });
}
const tagRef = (tag) => `refs/tags/${tag}`;
const isRevert = (c) => /^revert/i.test(c.title) || /This reverts commit/i.test(c.message);

// The release records merged into `main`: patch tag -> the record that names it. Records of patch
// builds and of slots do not count, so a build stays on the list until a release list names it.
function namedByRecords(main) {
  const named = new Map();
  const files = lines(git('ls-tree', '--full-tree', '--name-only', main, 'release-records/'));
  for (const file of files.filter((f) => /\/\d+\.\d+\.0\.md$/.test(f))) {
    const covers = /^Covers:(.*)$/m.exec(git('cat-file', 'blob', `${main}:${file}`))?.[1] ?? '';
    for (const tag of covers.split(',')) named.set(tag.trim(), file);
  }
  return named;
}

// --- the table --------------------------------------------------------------------------------

const cell = (text) => text.replace(/[\\|]/g, '\\$&');
const code = (text) => `\`${text}\``;
const shortId = (id) => code(id.slice(0, 10));

function names(c) { // as written in the message; whether the text is right is for the person
  const found = [...c.message.matchAll(/^[ \t]*Same-fix-as:[ \t]*(.*?)[ \t]*$/gim)].map((m) =>
    /^[0-9a-f]+$/i.test(m[1]) ? `Same-fix-as ${shortId(m[1])}` : `Same-fix-as ${m[1]}`);
  const undone = [...c.message.matchAll(/This reverts commit ([0-9a-f]+)/gi)].map((m) => `reverts ${shortId(m[1])}`);
  return [...found, ...undone].join(', ');
}

class List {
  ranges = [];
  rows = [];

  add(part, what, where, found) {
    this.ranges.push(`- ${part}. ${what}: ${found.length ? 'rows below' : 'none'}`);
    for (const c of found) this.rows.push([part, shortId(c.id), cell(c.title), where, cell(names(c)), '', '']);
  }

  // A patch build against the one before it: what it adds, and what it leaves behind.
  addBuild(previous, ref, label) {
    const added = commits(tagRef(previous), ref);
    const name = label === 'this build' ? label : code(label);
    this.add('A', `commits of ${name} after ${code(previous)}`, label, added);
    this.add('A', `in ${code(previous)} and not in ${name}`, `${previous}, not in ${label}`, commits(ref, tagRef(previous)));
    return () => this.add('C', `merge commits of ${name} after ${code(previous)}`, label, added.filter((c) => c.isMerge));
  }

  toString() {
    const line = (cells) => `| ${cells.join(' | ')} |`;
    return [
      '## Ranges read', '', ...this.ranges, '',
      '## Rows from Git (parts A, B, C)', '',
      line(COLUMNS), line(COLUMNS.map(() => '---')), ...this.rows.map(line), '',
      `## D. Rows still open: ${BY_HAND}`, '', 'From the last records.', '',
      `## E. Production incidents: ${BY_HAND}`, '', 'From the ticket system, with the releases that have the bug.', '',
    ].join('\n');
  }
}

function previousBuild(tag, tags) {
  const previous = tags.filter((t) => releaseOf(t) === releaseOf(tag) && byVersion(t, tag) < 0).at(-1);
  if (!previous) throw new NoList(`no tag of release ${releaseOf(tag)} before ${tag} in this clone; fetch the tags`);
  return previous;
}

const heading = (title, commit) => [
  `# ${title}`, '',
  'Raw list printed from Git: facts for the person who checks and signs, not a verdict.', '',
  `- Commit: ${code(commit)}`,
];

// The list of a release (`last` given) or of a slot: every patch build that no release record names.
function longList(head, mainRef, addMain) {
  const main = commitOf(mainRef);
  const named = namedByRecords(main);
  const tags = versionTags();
  const patches = tags.filter(isPatch);
  const open = patches.filter((t) => !named.has(t));
  const unread = lines(git('tag', '--list', 'v*')).filter((t) => !VERSION.test(t));

  const list = new List();
  const merges = open.map((t) => list.addBuild(previousBuild(t, tags), tagRef(t), t));
  addMain(list);
  for (const addMerges of merges) addMerges();
  return [
    ...head,
    `- Records read from: ${code(mainRef)} at ${code(main)}`, '',
    `Covers: ${open.join(', ') || 'none'}`, '',
    '## Patch tags', '',
    ...(patches.length
      ? ['| Tag | Where |', '| --- | --- |', ...patches.map((t) => `| ${code(t)} | ${named.has(t) ? `named by ${code(named.get(t))}` : 'on this list'} |`)]
      : ['Patch tags in this clone: none']),
    '',
    'Only the tags of this clone are read: fetch them first, and compare them with the forge.',
    ...(unread.length ? [`Tags that start with v and are not read as builds: ${unread.map(code).join(', ')}`] : []),
    '', String(list),
  ].join('\n');
}

function releaseList(cut, mainRef) {
  const commit = commitOf(cut);
  const here = versionTags('--points-at', commit);
  const last = versionTags('--merged', commit).filter((t) => !isPatch(t) && !here.includes(t)).at(-1);
  const head = [
    ...heading('Fix list of a release', commit),
    last
      ? `- Last release before it: ${code(last)}`
      : '- No release tag was found before this commit: first release, or tags not fetched. Its whole history is read.',
  ];
  return longList(head, mainRef, (list) => {
    const range = commits(last && tagRef(last), commit);
    const since = last ? ` since ${code(last)}` : '';
    list.add('B', `reverts on main${since}`, 'main', range.filter(isRevert));
    list.add('C', `merge commits on main${since}`, 'main', range.filter((c) => c.isMerge));
  });
}

function slotList(tag, mainRef) {
  const commit = commitOf(tagRef(tag));
  return longList(heading(`Slot list of ${tag}`, commit), mainRef, (list) => {
    list.ranges.push('- B. does not apply: the commit of the release has not changed since its cut');
  });
}

function shortList(cut, release) {
  const commit = commitOf(cut);
  const tags = versionTags().filter((t) => releaseOf(t) === release);
  const own = versionTags('--points-at', commit).filter((t) => isPatch(t) && releaseOf(t) === release).at(-1);
  if (!tags.length) throw new NoList(`no tag of release ${release} in this clone`);
  const previous = own ? previousBuild(own, tags) : tags.at(-1);
  const list = new List();
  list.addBuild(previous, commit, 'this build')();
  list.ranges.push('- B. does not apply: a revert in this build is a row of part A');
  return [
    ...heading(`Short list of a patch build of ${release}`, commit),
    `- Build before it: ${code(previous)}`, '',
    `## Questions for the signer: ${BY_HAND}`, '',
    `1. Does it still hold everything ${previous} held? Each row "not in this build" needs a reason.`,
    '2. For each fix in it: has every newer release under patch that has the bug already a build with the fix?',
    '3. For each revert in it: has every newer release under patch that holds the same fix already a build without it?',
    '', String(list),
  ].join('\n');
}

function main(argv) {
  let options;
  try {
    const string = { type: 'string' };
    options = parseArgs({ args: argv, options: { cut: string, 'patch-of': string, slot: string, main: string } }).values;
  } catch (e) {
    throw new NoList(`${e.message}\n${USAGE}`);
  }
  const { cut, slot, 'patch-of': patchOf, main: mainRef = 'main' } = options;
  const usable =
    (cut === undefined) !== (slot === undefined) &&
    (patchOf === undefined || (cut !== undefined && /^\d+\.\d+$/.test(patchOf))) &&
    (slot === undefined || (VERSION.test(slot) && !isPatch(slot)));
  if (!usable) throw new NoList(`these options do not go together\n${USAGE}`);
  if (git('rev-parse', '--is-shallow-repository').trim() === 'true') {
    throw new NoList('this is a shallow clone, so the history cannot be read; fetch it all (git fetch --unshallow --tags)');
  }
  if (slot !== undefined) return slotList(slot, mainRef);
  return patchOf === undefined ? releaseList(cut, mainRef) : shortList(cut, patchOf);
}

try {
  process.stdout.write(main(process.argv.slice(2)));
} catch (e) {
  if (!(e instanceof NoList)) throw e;
  process.stderr.write(`fix-list: no list printed: ${e.message}\n`);
  process.exitCode = 1;
}
