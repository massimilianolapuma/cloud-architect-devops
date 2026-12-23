// Tests of fix-list.mjs on real Git histories, built in throwaway repositories under the system's
// temporary directory. The ids in the test names (L1, X2a, GT3, ...) are the histories of the
// design trials of 02-delivery/branching.
//
// Every test asserts the exact rows that are printed. Every print also goes through
// assertNoVerdict: the script reports facts, a person decides.
import { after, test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const SCRIPT = fileURLToPath(new URL('./fix-list.mjs', import.meta.url));
const TEMPLATE = readFileSync(new URL('./record-template.md', import.meta.url), 'utf8');
const root = mkdtempSync(join(tmpdir(), 'fix-list-'));
after(() => rmSync(root, { recursive: true, force: true }));

const HEADER = '| Part | Commit | Title | Shipped in | Names | Looked at | Outcome |';
const VERDICT =
  /\b(present|missing|not needed|withdrawn|absence|accepted|refused|rejected|pass(ed)?|fail(ed)?|ok|safe|complete|contained|total)\b|[✓✔✗✘✅❌]|\x1b\[/i;

// --- throwaway repositories -------------------------------------------------------------------

let repos = 0;

// A repository with releases 1.3, 1.4 and 1.5 on main; app.txt has 30 lines, one per change.
function product() {
  const dir = join(root, `r${(repos += 1)}`);
  mkdirSync(dir);
  let clock = 1766400000; // fixed dates: the commit ids are the same at every run
  const env = () => ({
    ...process.env,
    GIT_CONFIG_GLOBAL: '/dev/null',
    GIT_CONFIG_NOSYSTEM: '1',
    GIT_EDITOR: 'true',
    GIT_AUTHOR_NAME: 't',
    GIT_AUTHOR_EMAIL: 't@example.invalid',
    GIT_COMMITTER_NAME: 't',
    GIT_COMMITTER_EMAIL: 't@example.invalid',
    GIT_AUTHOR_DATE: `${clock} +0000`,
    GIT_COMMITTER_DATE: `${clock} +0000`,
  });
  const git = (...args) =>
    execFileSync('git', args, { cwd: dir, env: env(), encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim();
  const tryGit = (...args) => spawnSync('git', args, { cwd: dir, env: env(), encoding: 'utf8' });
  const r = {
    dir,
    git,
    tryGit,
    head: () => git('rev-parse', 'HEAD'),
    on: (...branch) => git('checkout', '-q', ...branch),
    tag: (name) => git('tag', name),
    write: (file, text) => writeFileSync(join(dir, file), text),
    setLine(n, text) {
      const lines = readFileSync(join(dir, 'app.txt'), 'utf8').split('\n');
      lines[n - 1] = text;
      r.write('app.txt', lines.join('\n'));
    },
    commit(...message) {
      clock += 60;
      git('add', '-A');
      git('commit', '-q', ...message.flatMap((m) => ['-m', m]));
      return r.head();
    },
    change(n, title, ...body) {
      r.setLine(n, title);
      return r.commit(title, ...body);
    },
    revert(commit) {
      clock += 60;
      git('revert', '--no-edit', commit);
      return r.head();
    },
    pick(...args) {
      clock += 60;
      return tryGit('cherry-pick', ...args);
    },
    merge(branch, title, edit = () => {}) {
      git('merge', '-q', '--no-ff', '--no-commit', branch);
      edit();
      return r.commit(title);
    },
    // `covers` as the script prints it: each tag with the commit it is on; text with an @ is kept
    covering: (covers) =>
      covers.split(', ').map((t) => (/@/.test(t) ? t : `${t}@${git('rev-parse', `refs/tags/${t}^{commit}`)}`)).join(', '),
    record(file, covers) {
      mkdirSync(join(dir, 'release-records'), { recursive: true });
      r.write(join('release-records', file), `# Record\n\nCovers: ${r.covering(covers)}\n`);
      return r.commit(`chore: record ${file}`);
    },
  };
  git('init', '-q', '-b', 'main');
  r.write('app.txt', `${Array.from({ length: 30 }, (_, i) => `line ${i + 1}`).join('\n')}\n`);
  r.commit('chore: base');
  for (const [i, release] of ['1.3', '1.4', '1.5'].entries()) {
    r.change(1 + 2 * i, `feat: for ${release}`);
    r.tag(`v${release}.0`);
  }
  return r;
}

// --- reading a print --------------------------------------------------------------------------

const run = (cwd, ...args) => spawnSync(process.execPath, [SCRIPT, ...args], { cwd, encoding: 'utf8' });

function parse(out) {
  const cells = (line) => line.split(/(?<!\\)\|/).slice(1, -1).map((c) => c.trim());
  const lines = out.split('\n');
  const start = lines.indexOf(HEADER);
  const rows = [];
  for (let i = start + 2; start >= 0 && lines[i]?.startsWith('|'); i += 1) rows.push(cells(lines[i]));
  const covers = out.match(/^Covers: (.*)$/m)?.[1];
  const tags = lines.filter((l) => l.startsWith('| `v')).map(cells);
  return {
    out,
    raw: rows,
    // the four facts of a row, without the commit id
    rows: rows.map(([part, , title, shipped, names]) => [part, title, shipped, names]),
    ids: rows.map((r) => r[1].replaceAll('`', '')),
    tags: Object.fromEntries(tags.map(([tag, , where]) => [tag.replaceAll('`', ''), where])),
    // the tags alone; `signed` has the commits too
    covers: covers?.replace(/@[0-9a-f]{40}\b/g, ''),
    signed: covers,
  };
}

function assertNoVerdict(list) {
  assert.doesNotMatch(list.out, VERDICT);
  for (const row of list.raw) {
    assert.equal(row.length, 7, `seven cells: ${row}`);
    assert.deepEqual(row.slice(5), ['', ''], 'the person fills "Looked at" and "Outcome"');
  }
}

function print(r, ...args) {
  const p = run(r.dir, ...args);
  assert.equal(p.status, 0, p.stderr);
  assert.equal(p.stderr, '');
  const list = parse(p.stdout);
  assertNoVerdict(list);
  assert.match(list.out, /^## D\. .*TO BE FILLED BY HAND/m);
  assert.match(list.out, /^## E\. .*TO BE FILLED BY HAND/m);
  return list;
}

function noList(cwd, args, reason) {
  const p = run(cwd, ...args);
  assert.notEqual(p.status, 0);
  assert.equal(p.stdout, '');
  assert.match(p.stderr, /no list printed/);
  assert.match(p.stderr, reason);
}

const same = (commit) => `Same-fix-as: ${commit}`;
const short = (commit) => `\`${commit.slice(0, 10)}\``;
const sameCell = (...commits) => commits.map((c) => `Same-fix-as ${short(c)}`).join(', ');
const revertsCell = (commit) => `reverts ${short(commit)}`;

// --- the list of a release --------------------------------------------------------------------

// The history of X2a and X2b: a fix is reverted on main and that revert is copied to release/1.5.
function copiedRevert() {
  const r = product();
  const fix = r.change(20, 'fix: twenty');
  r.on('-b', 'release/1.5', 'v1.5.0');
  const copy = r.change(20, 'fix: twenty', same(fix));
  r.tag('v1.5.1');
  r.on('main');
  const revert = r.revert(fix);
  r.on('release/1.5');
  assert.equal(r.pick(revert).status, 0);
  return { r, fix, copy, revert };
}

test('L1, X2b: a fix, its copied revert and the revert on main are all rows', () => {
  const { r, fix, revert } = copiedRevert();
  r.tag('v1.5.2');
  const list = print(r, '--cut', 'main');
  assert.deepEqual(list.rows, [
    ['A', 'fix: twenty', 'v1.5.1', sameCell(fix)],
    // the copied revert names the commit of main, not the copy it undoes: printed as written
    ['A', 'Revert "fix: twenty"', 'v1.5.2', revertsCell(fix)],
    ['B', 'Revert "fix: twenty"', 'main', revertsCell(fix)],
  ]);
  assert.equal(list.ids[2], revert.slice(0, 10));
  assert.equal(list.covers, 'v1.5.1, v1.5.2');
});

test('X2a: the short list of the build that drops a fix shows the revert', () => {
  const { r, fix } = copiedRevert();
  const list = print(r, '--cut', 'release/1.5', '--patch-of', '1.5');
  assert.deepEqual(list.rows, [['A', 'Revert "fix: twenty"', 'this build', revertsCell(fix)]]);
});

test('L2: a build whose branch was deleted is still a row', () => {
  const r = product();
  r.change(7, 'feat: for 1.6');
  r.tag('v1.6.0');
  const fix = r.change(20, 'fix: twenty');
  r.on('-b', 'release/1.3', 'v1.3.0');
  r.change(20, 'fix: twenty', same(fix));
  r.tag('v1.3.1');
  r.on('main');
  r.git('branch', '-q', '-D', 'release/1.3');
  const list = print(r, '--cut', 'main');
  assert.deepEqual(list.rows, [['A', 'fix: twenty', 'v1.3.1', sameCell(fix)]]);
  assert.match(list.out, /Last release before it: `v1\.6\.0`/);
});

for (const mode of ['squash', 'merge']) {
  test(`L3, X3: pull requests merged with ${mode}`, () => {
    const r = product();
    for (const [i, title] of ['feat: seven', 'fix: twenty'].entries()) {
      r.on('-b', `pr${i}`, 'main');
      r.change(10 + 3 * i, `wip ${i}a`);
      r.change(20 + 3 * i, `wip ${i}b`);
      r.on('main');
      if (mode === 'squash') {
        r.git('merge', '-q', '--squash', `pr${i}`);
        r.commit(title);
      } else r.merge(`pr${i}`, title);
    }
    const list = print(r, '--cut', 'main');
    assert.deepEqual(
      list.rows,
      mode === 'squash' ? [] : [['C', 'feat: seven', 'main', ''], ['C', 'fix: twenty', 'main', '']],
    );
  });
}

test('L4: a merge commit on main that drops a fix is a row', () => {
  const r = product();
  r.on('-b', 'pr', 'main');
  r.change(9, 'feat: nine');
  r.on('main');
  r.change(20, 'fix: twenty');
  const merge = r.merge('pr', 'feat: nine (merge)', () => r.setLine(20, 'line 20'));
  const list = print(r, '--cut', 'main');
  assert.deepEqual(list.rows, [['C', 'feat: nine (merge)', 'main', '']]);
  assert.deepEqual(list.ids, [merge.slice(0, 10)]);
});

test('L6: only the builds that a release record names are left out, and the print says so', () => {
  const r = product();
  r.change(7, 'feat: for 1.6');
  r.on('-b', 'release/1.5', 'v1.5.0');
  r.change(20, 'fix: twenty');
  r.tag('v1.5.1');
  r.on('main');
  r.tag('v1.6.0');
  r.record('1.6.0.md', 'v1.5.1');
  r.on('release/1.5');
  r.change(22, 'fix: twenty-two');
  r.tag('v1.5.2');
  r.on('-b', 'release/1.3', 'v1.3.0');
  r.change(24, 'chore: a repair with another title');
  r.tag('v1.3.1');
  const list = print(r, '--cut', 'main');
  assert.deepEqual(list.tags, {
    'v1.3.1': 'on this list',
    'v1.5.1': 'named by `release-records/1.6.0.md`',
    'v1.5.2': 'on this list',
  });
  assert.deepEqual(list.rows, [
    ['A', 'chore: a repair with another title', 'v1.3.1', ''],
    ['A', 'fix: twenty-two', 'v1.5.2', ''],
  ]);
  assert.equal(list.covers, 'v1.3.1, v1.5.2');
});

test('the record of a patch build or of a slot does not take a build off the list', () => {
  const r = product();
  r.on('-b', 'release/1.5', 'v1.5.0');
  r.change(20, 'fix: twenty');
  r.tag('v1.5.1');
  r.on('main');
  r.record('1.5.1.md', 'v1.5.1');
  r.record('1.5.0-slot-2026-12-28.md', 'v1.5.1');
  assert.deepEqual(print(r, '--cut', 'main').tags, { 'v1.5.1': 'on this list' });
});

test('a record that is not on main yet does not take a build off the list', () => {
  const r = product();
  r.on('-b', 'release/1.5', 'v1.5.0');
  r.change(20, 'fix: twenty');
  r.tag('v1.5.1');
  r.on('-b', 'record', 'main');
  r.record('1.6.0.md', 'v1.5.1');
  assert.deepEqual(print(r, '--cut', 'record').tags, { 'v1.5.1': 'on this list' });
  assert.deepEqual(print(r, '--cut', 'record', '--main', 'record').tags, {
    'v1.5.1': 'named by `release-records/1.6.0.md`',
  });
});

test('a patch build tagged on main (H1) is a row', () => {
  const r = product();
  r.change(20, 'fix: twenty');
  r.tag('v1.5.1');
  r.change(7, 'feat: for 1.6');
  assert.deepEqual(print(r, '--cut', 'main').rows, [['A', 'fix: twenty', 'v1.5.1', '']]);
});

test('patch 10 comes after patch 9, not after patch 1', () => {
  const r = product();
  r.on('-b', 'release/1.5', 'v1.5.0');
  for (let i = 1; i <= 10; i += 1) {
    r.change(10 + i, `fix: number ${i}`);
    r.tag(`v1.5.${i}`);
  }
  const list = print(r, '--cut', 'main');
  assert.deepEqual(list.rows, Array.from({ length: 10 }, (_, i) => ['A', `fix: number ${i + 1}`, `v1.5.${i + 1}`, '']));
});

test('reverts on main: by title without a commit, and a revert of a revert', () => {
  const r = product();
  const fix = r.change(20, 'fix: twenty');
  const revert = r.revert(fix);
  const again = r.revert(revert);
  r.change(20, 'revert: twenty, by hand');
  const list = print(r, '--cut', 'main');
  assert.deepEqual(list.rows, [
    ['B', 'Revert "fix: twenty"', 'main', revertsCell(fix)],
    ['B', r.git('log', '-1', '--format=%s', again), 'main', revertsCell(revert)],
    ['B', 'revert: twenty, by hand', 'main', ''],
  ]);
});

test('a revert of a revert on a release branch: each build shows its own step', () => {
  const r = product();
  r.on('-b', 'release/1.5', 'v1.5.0');
  const fix = r.change(20, 'fix: twenty');
  r.tag('v1.5.1');
  const revert = r.revert(fix);
  r.tag('v1.5.2');
  r.revert(revert);
  r.tag('v1.5.3');
  const rows = print(r, '--cut', 'main').rows;
  assert.deepEqual(rows.map(([part, , shipped, names]) => [part, shipped, names]), [
    ['A', 'v1.5.1', ''],
    ['A', 'v1.5.2', revertsCell(fix)],
    ['A', 'v1.5.3', revertsCell(revert)],
  ]);
});

// --- histories that `git cherry` misreads: the row is there whatever the text of the change ----

test('GT2: the fix was reverted on main after it was copied', () => {
  const r = product();
  const fix = r.change(10, 'fix: ten');
  r.revert(fix);
  r.on('-b', 'release/1.5', 'v1.5.0');
  r.change(10, 'fix: ten', same(fix));
  r.tag('v1.5.1');
  assert.deepEqual(print(r, '--cut', 'main').rows, [
    ['A', 'fix: ten', 'v1.5.1', sameCell(fix)],
    ['B', 'Revert "fix: ten"', 'main', revertsCell(fix)],
  ]);
});

test('GT3: a copy with a conflict', () => {
  const r = product();
  r.change(10, 'feat: ten');
  const fix = r.change(10, 'fix: ten');
  r.on('-b', 'release/1.5', 'v1.5.0');
  assert.notEqual(r.pick(fix).status, 0, 'the history needs a conflict');
  r.git('checkout', '--ours', 'app.txt');
  r.change(10, 'line 10 fixed', same(fix));
  r.tag('v1.5.1');
  assert.deepEqual(print(r, '--cut', 'main').rows, [['A', 'line 10 fixed', 'v1.5.1', sameCell(fix)]]);
});

test('GT4: a copy whose surrounding lines differ', () => {
  const r = product();
  r.change(8, 'feat: eight');
  const fix = r.change(10, 'fix: ten');
  r.on('-b', 'release/1.5', 'v1.5.0');
  assert.equal(r.pick(fix).status, 0);
  r.git('commit', '-q', '--amend', '-m', 'fix: ten', '-m', same(fix));
  r.tag('v1.5.1');
  assert.deepEqual(print(r, '--cut', 'main').rows, [['A', 'fix: ten', 'v1.5.1', sameCell(fix)]]);
});

test('GT5: two fixes in one copy', () => {
  const r = product();
  const ten = r.change(10, 'fix: ten');
  const twenty = r.change(20, 'fix: twenty');
  r.on('-b', 'release/1.5', 'v1.5.0');
  assert.equal(r.pick('-n', ten, twenty).status, 0);
  r.commit('fix: ten and twenty', `${same(ten)}\n${same(twenty)}`);
  r.tag('v1.5.1');
  assert.deepEqual(print(r, '--cut', 'main').rows, [
    ['A', 'fix: ten and twenty', 'v1.5.1', sameCell(ten, twenty)],
  ]);
});

test('GT6: a merge commit on the release branch with a change of its own', () => {
  const r = product();
  r.on('-b', 'release/1.5', 'v1.5.0');
  r.on('-b', 'side');
  r.change(20, 'fix: twenty');
  r.on('release/1.5');
  r.change(10, 'fix: ten');
  r.merge('side', 'fix: merge side', () => r.setLine(28, 'only in the merge'));
  r.tag('v1.5.1');
  const list = print(r, '--cut', 'main');
  assert.deepEqual(list.rows.toSorted(), [
    ['A', 'fix: merge side', 'v1.5.1', ''],
    ['A', 'fix: ten', 'v1.5.1', ''],
    ['A', 'fix: twenty', 'v1.5.1', ''],
    ['C', 'fix: merge side', 'v1.5.1', ''],
  ]);
});

test('GT7: two fixes that differ only in indentation', () => {
  const r = product();
  const fix = r.change(10, '    x = x + 1');
  r.on('-b', 'release/1.5', 'v1.5.0');
  r.setLine(10, '        x = x + 1');
  r.commit('fix: increment when set', same(fix));
  r.tag('v1.5.1');
  assert.deepEqual(print(r, '--cut', 'main').rows, [['A', 'fix: increment when set', 'v1.5.1', sameCell(fix)]]);
});

// --- the short list of a patch build ----------------------------------------------------------

test('L5, B7: a patch build that does not start from the one before it shows what it lost', () => {
  const r = product();
  const fix = r.change(20, 'fix: twenty');
  r.on('-b', 'release/1.4', 'v1.4.0');
  r.change(20, 'fix: twenty', same(fix));
  r.tag('v1.4.1');
  r.on('-b', 'wrong', 'v1.4.0');
  r.change(24, 'fix: twenty-four');
  r.on('-b', 'right', 'v1.4.1');
  r.change(24, 'fix: twenty-four');

  const wrong = print(r, '--cut', 'wrong', '--patch-of', '1.4');
  assert.deepEqual(wrong.rows, [
    ['A', 'fix: twenty-four', 'this build', ''],
    ['A', 'fix: twenty', 'v1.4.1, not in this build', sameCell(fix)],
  ]);
  const right = print(r, '--cut', 'right', '--patch-of', '1.4');
  assert.deepEqual(right.rows, [['A', 'fix: twenty-four', 'this build', '']]);
  assert.match(right.out, /in `v1\.4\.1` and not in this build: none/);

  // once tagged, the full list shows the same loss, and the short list can be printed again
  r.git('tag', 'v1.4.2', 'wrong');
  assert.deepEqual(print(r, '--cut', 'v1.4.2', '--patch-of', '1.4').rows, wrong.rows);
  assert.deepEqual(print(r, '--cut', 'main').rows, [
    ['A', 'fix: twenty', 'v1.4.1', sameCell(fix)],
    ['A', 'fix: twenty-four', 'v1.4.2', ''],
    ['A', 'fix: twenty', 'v1.4.1, not in v1.4.2', sameCell(fix)],
  ]);
});

test('a fix taken out of 1.5 and still active in 1.6: the rows, and the question only a person answers', () => {
  const r = product();
  const fix = r.change(20, 'fix: twenty');
  r.tag('v1.6.0');
  r.on('-b', 'release/1.5', 'v1.5.0');
  const copy = r.change(20, 'fix: twenty', same(fix));
  r.tag('v1.5.1');
  r.revert(copy);
  const list = print(r, '--cut', 'release/1.5', '--patch-of', '1.5');
  assert.deepEqual(list.rows, [['A', 'Revert "fix: twenty"', 'this build', revertsCell(copy)]]);
  assert.match(list.out, /^3\. For each revert in it: .*every newer release under patch/m);
  r.tag('v1.5.2');
  // main holds no revert, so part B is empty: the print does not say that 1.6 still has the fix
  assert.deepEqual(print(r, '--cut', 'main').rows.map((row) => row[0]), ['A', 'A']);
});

// A release record in the history, for a build that is then changed under the same tag.
function signedBuild() {
  const r = product();
  r.on('-b', 'release/1.5', 'v1.5.0');
  const signed = r.change(20, 'fix: twenty');
  r.tag('v1.5.1');
  r.on('main');
  return { r, signed };
}

test('the Covers line and the table of tags give the full commit of each build', () => {
  const { r, signed } = signedBuild();
  const list = print(r, '--cut', 'main');
  assert.equal(list.signed, `v1.5.1@${signed}`);
  assert.ok(list.out.includes(`| \`v1.5.1\` | \`${signed}\` | on this list |`));
});

test('a tag moved after the signature puts its build back on the list', () => {
  const { r } = signedBuild();
  r.record('1.6.0.md', 'v1.5.1');
  assert.deepEqual(print(r, '--cut', 'main').rows, []);
  r.on('release/1.5');
  r.change(22, 'fix: never signed');
  r.git('tag', '-f', 'v1.5.1');
  const list = print(r, '--cut', 'main');
  assert.deepEqual(list.tags, {
    'v1.5.1': 'on this list: `release-records/1.6.0.md` names it at another commit, so the tag was moved or the record is wrong',
  });
  assert.deepEqual(list.rows.map((row) => row[1]), ['fix: twenty', 'fix: never signed']);
});

test('a record that names a build without its commit does not take it off the list', () => {
  const { r, signed } = signedBuild();
  mkdirSync(join(r.dir, 'release-records'));
  for (const text of ['v1.5.1', 'v1.5.1@', `v1.5.1@${signed.slice(0, 10)}`]) {
    r.write('release-records/1.6.0.md', `Covers: ${text}\n`);
    r.commit(`chore: record ${text}`);
    assert.deepEqual(print(r, '--cut', 'main').tags, {
      'v1.5.1': 'on this list: `release-records/1.6.0.md` names it without its full commit',
    });
  }
});

test('a build that a record names and that has no tag here is reported', () => {
  const { r, signed } = signedBuild();
  r.record('1.6.0.md', `v1.5.1, v1.5.9@${signed}`);
  assert.match(print(r, '--cut', 'main').out, /named by a record and without a tag in this clone: `v1\.5\.9` \(`release-records\/1\.6\.0\.md`\)/);
});

test('a short list has no Covers line, because only the record of a release counts', () => {
  const r = product();
  r.change(20, 'fix: twenty');
  assert.equal(print(r, '--cut', 'main', '--patch-of', '1.5').covers, undefined);
});

// --- the slot list ----------------------------------------------------------------------------

test('L7: the slot list shows the build cut after the list of the release was drawn up', () => {
  const r = product();
  r.on('-b', 'release/1.5', 'v1.5.0');
  r.change(20, 'fix: twenty');
  r.tag('v1.5.1');
  r.on('main');
  r.tag('v1.6.0');
  r.record('1.6.0.md', 'v1.5.1');
  const quiet = print(r, '--slot', 'v1.6.0');
  assert.deepEqual(quiet.rows, []);
  assert.equal(quiet.covers, 'none');
  r.on('release/1.5');
  r.change(26, 'fix: twenty-six');
  r.tag('v1.5.2');
  const list = print(r, '--slot', 'v1.6.0');
  assert.deepEqual(list.rows, [['A', 'fix: twenty-six', 'v1.5.2', '']]);
  assert.equal(list.covers, 'v1.5.2');
});

// --- what the print cannot show, and when there is none ----------------------------------------

test('L8: a clone without tags prints no patch tag, and says that no release tag was found', () => {
  const r = product();
  r.change(20, 'fix: twenty');
  r.tag('v1.5.1');
  const dir = join(root, 'no-tags');
  r.git('clone', '-q', '--no-tags', `file://${r.dir}`, dir);
  const list = print({ dir }, '--cut', 'main');
  assert.deepEqual(list.tags, {});
  assert.match(list.out, /Patch tags in this clone: none/);
  assert.match(list.out, /No release tag was found before this commit/);
});

test('tags that start with v and are not a version are named, not skipped in silence', () => {
  const r = product();
  r.tag('v1.5.1-hotfix');
  assert.match(print(r, '--cut', 'main').out, /not read as builds: `v1\.5\.1-hotfix`/);
});

test('the records are read from a branch, never from a tag with its name', () => {
  const { r } = signedBuild();
  r.on('-b', 'forged');
  r.record('1.6.0.md', 'v1.5.1');
  r.on('main');
  r.git('tag', 'main', 'forged');
  noList(r.dir, ['--cut', 'v1.5.0'], /ambiguous/);
  r.on('forged');
  r.git('branch', '-q', '-D', 'main');
  noList(r.dir, ['--cut', 'v1.5.0'], /"main" is not a branch/);
});

test('an ambiguous name to cut gives no list, also when git is told not to warn', () => {
  const { r } = signedBuild();
  r.git('config', 'core.warnAmbiguousRefs', 'false');
  r.git('tag', 'release/1.5', 'v1.4.0');
  noList(r.dir, ['--cut', 'release/1.5'], /ambiguous/);
});

test('a remote branch can hold the records', () => {
  const { r } = signedBuild();
  r.record('1.6.0.md', 'v1.5.1');
  const dir = join(root, 'clone');
  r.git('clone', '-q', `file://${r.dir}`, dir);
  assert.match(print({ dir }, '--cut', 'main', '--main', 'origin/main').tags['v1.5.1'], /^named by/);
});

test('a shallow clone gives no list', () => {
  const r = product();
  const dir = join(root, 'shallow');
  r.git('clone', '-q', '--depth', '1', `file://${r.dir}`, dir);
  noList(dir, ['--cut', 'main'], /shallow/);
});

test('an unknown commit, tag, release or main branch gives no list', () => {
  const r = product();
  noList(r.dir, ['--cut', 'nowhere'], /nowhere/);
  noList(r.dir, ['--slot', 'v9.9.0'], /v9\.9\.0/);
  noList(r.dir, ['--cut', 'main', '--patch-of', '9.9'], /9\.9/);
  noList(r.dir, ['--cut', 'main', '--main', 'trunk'], /trunk/);
  noList(root, ['--cut', 'main'], /not a git repository/i);
});

test('a patch build whose earlier tags are not in the clone gives no list', () => {
  const r = product();
  r.change(20, 'fix: twenty');
  r.tag('v1.5.1');
  r.git('tag', '-d', 'v1.5.0');
  noList(r.dir, ['--cut', 'main'], /v1\.5\.1/);
});

test('there is no option that judges, and no range to type', () => {
  const r = product();
  for (const args of [
    [],
    ['--cut', 'main', '--strict'],
    ['--cut', 'main', '--since', 'v1.4.0'],
    ['--cut', 'main', '--slot', 'v1.5.0'],
    ['--slot', 'v1.5.0', '--patch-of', '1.5'],
    ['--slot', 'v1.5.1'],
    ['--cut', 'main', '--patch-of', 'v1.5.0'],
  ]) {
    noList(r.dir, args, /usage: /);
  }
});

test('a title cannot add a cell to the table', () => {
  const r = product();
  r.change(20, 'fix: a | b \\| c');
  r.tag('v1.5.1');
  const { raw } = parse(run(r.dir, '--cut', 'main').stdout.replaceAll('\\\\', ''));
  assert.equal(raw.length, 1);
  assert.equal(raw[0].length, 7);
  assert.equal(raw[0][2], 'fix: a \\| b \\| c');
});

test('an indented Same-fix-as line and one that names no commit are printed as written', () => {
  const r = product();
  const fix = r.change(20, 'fix: twenty', ` ${same('v1.4.0')}`);
  r.change(22, 'fix: twenty-two', `  ${same(fix)}`);
  r.tag('v1.5.1');
  assert.deepEqual(print(r, '--cut', 'main').rows, [
    ['A', 'fix: twenty', 'v1.5.1', 'Same-fix-as v1.4.0'],
    ['A', 'fix: twenty-two', 'v1.5.1', sameCell(fix)],
  ]);
});

test('a message cannot hide text from the reader or change the page', () => {
  const r = product();
  r.change(20, 'fix: a\x1b[2K\rb <!-- c & `d` [e](f) \u202eg\u200b', 'Same-fix-as: \x1b[8mx<!--');
  r.change(22, 'fix: after');
  r.tag('v1.5.1');
  const p = run(r.dir, '--cut', 'main');
  assert.doesNotMatch(p.stdout, /[^\P{C}\n]|[\u2028\u2029]/u);
  assert.doesNotMatch(p.stdout, /(?<!\\)</);
  const { rows } = parse(p.stdout);
  assert.deepEqual(rows, [
    ['A', 'fix: a\\\\u{1b}\\[2K\\\\u{d}b \\<!-- c \\& \\`d\\` \\[e\\](f) \\\\u{202e}g\\\\u{200b}', 'v1.5.1', 'Same-fix-as \\\\u{1b}\\[8mx\\<!--'],
    ['A', 'fix: after', 'v1.5.1', ''],
  ]);
});

test('control characters in a commit message do not hide a row', () => {
  const r = product();
  r.change(20, 'fix: twenty', 'pasted \x1e and \x1f here');
  r.change(22, 'fix: twenty-two', 'pasted \x1e');
  r.tag('v1.5.1');
  assert.deepEqual(print(r, '--cut', 'main').rows, [
    ['A', 'fix: twenty', 'v1.5.1', ''],
    ['A', 'fix: twenty-two', 'v1.5.1', ''],
  ]);
});

test('the print does not depend on the folder or on the git configuration of the reader', () => {
  const r = product();
  const key = join(root, 'signing-key'); // a throwaway key: git log shows signatures only on signed commits
  execFileSync('ssh-keygen', ['-q', '-t', 'ed25519', '-N', '', '-f', key]);
  r.git('config', 'gpg.format', 'ssh');
  r.git('config', 'user.signingkey', key);
  r.git('config', 'commit.gpgsign', 'true');
  r.on('-b', 'release/1.5', 'v1.5.0');
  r.change(20, 'fix: twenty');
  r.tag('v1.5.1');
  r.change(22, 'fix: twenty-two');
  r.tag('v1.5.2');
  r.on('main');
  r.record('1.6.0.md', 'v1.5.1');
  const expected = print(r, '--cut', 'main').out;
  assert.match(expected, /named by/);
  r.git('config', 'log.showSignature', 'true');
  r.git('config', 'color.ui', 'always');
  mkdirSync(join(r.dir, 'sub'));
  assert.equal(run(join(r.dir, 'sub'), '--cut', 'main').stdout, expected);
});

// --- the template of the record ---------------------------------------------------------------

test('the record template has the columns of the print and a Covers line the script reads', () => {
  assert.ok(TEMPLATE.split('\n').includes(HEADER));
  const r = product();
  r.change(20, 'fix: twenty');
  r.tag('v1.5.1');
  mkdirSync(join(r.dir, 'release-records'));
  r.write('release-records/1.6.0.md', TEMPLATE);
  r.commit('chore: record not filled in');
  assert.deepEqual(print(r, '--cut', 'main').tags, { 'v1.5.1': 'on this list' });
  assert.match(TEMPLATE, /^Covers: .*$/m);
  r.write('release-records/1.6.0.md', TEMPLATE.replace(/^Covers: .*$/m, `Covers: ${r.covering('v1.5.1')}`));
  r.commit('chore: record filled in');
  assert.deepEqual(print(r, '--cut', 'main').tags, { 'v1.5.1': 'named by `release-records/1.6.0.md`' });
});
