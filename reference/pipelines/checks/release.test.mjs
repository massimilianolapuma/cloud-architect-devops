// C7 of `task pipelines:check`: the release workflow and the check of the tag, on throwaway repositories
// with real Git and GnuPG. Every refusal has a control that passes.
import { after, test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { chmodSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { PRODUCT, cleanup, git, gitEnv, key, repo, root } from './testkit.mjs';

after(cleanup);
const cut = key('cut');
const stranger = key('stranger');

const node = (r, script, args, env = {}) => {
  const p = spawnSync('node', [join(PRODUCT, 'ci', script), ...args], { cwd: r.dir, encoding: 'utf8', env: { ...gitEnv, CUT_KEY_ID: cut.id, STARTED_BY: 'rita', FORGE: 'none', ...env } });
  return { rc: p.status, out: p.stdout + p.stderr };
};
const release = (r, ...args) => node(r, 'release.mjs', args);
const ok = (p, why = /./) => { assert.equal(p.rc, 0, p.out); assert.match(p.out, why); return p.out; };
// A refusal leaves the remote as it was.
const refuses = (r, args, why) => {
  const before = r.remoteRefs();
  const p = release(r, ...args);
  assert.equal(p.rc, 1, p.out); assert.match(p.out, why);
  assert.equal(r.remoteRefs(), before);
};
const green = (r, commit, conclusion = 'success') => {
  const f = join(root, `checks-${commit}-${conclusion}.json`);
  writeFileSync(f, JSON.stringify({ commit, conclusion }));
  return ['--checks', f];
};
const at = (r, c, ...more) => ['--commit', c, ...green(r, c), ...more];

// v1.6.0 on main, then a fix.
function started() {
  const r = repo();
  r.v160 = r.commit('feat: first', { 'a.txt': 'one\ntwo\nthree\n' });
  r.push('main'); r.tag('v1.6.0', r.v160, cut);
  r.fix = r.commit('fix: second line', { 'a.txt': 'one\nTWO\nthree\n' });
  r.push('main');
  return r;
}

// --- a release ---------------------------------------------------------------------------------
test('C7 a release: without --confirm it shows the number and writes nothing; with it, a signed tag on that commit', () => {
  const r = started();
  const before = r.remoteRefs();
  ok(release(r, 'cut', '--release', ...at(r, r.fix)), /v1\.7\.0[\s\S]*nothing was written/);
  assert.equal(r.remoteRefs(), before);
  ok(release(r, 'cut', '--release', ...at(r, r.fix), '--confirm', '1.7.0'), /v1\.7\.0/);
  assert.equal(git(r.remote, 'rev-parse', 'v1.7.0^{commit}'), r.fix);
  assert.equal(git(r.remote, 'cat-file', '-t', 'v1.7.0'), 'tag');
});
test('C7 on GitHub the results of the checks come from the forge and the date from the clock: neither can be given', () => {
  const r = started();
  const bin = join(root, 'bin-green'); mkdirSync(bin, { recursive: true });
  writeFileSync(join(bin, 'gh'), '#!/bin/sh\necho success\n'); chmodSync(join(bin, 'gh'), 0o755);
  const onGitHub = (...args) => node(r, 'release.mjs', ['cut', '--release', '--commit', r.fix, ...args], { FORGE: 'github', PATH: `${bin}:${process.env.PATH}` });
  ok(onGitHub(), /v1\.7\.0/);
  for (const more of [green(r, r.fix), ['--today', '2020-01-01'], ['--today='], ['--checks=']]) { const p = onGitHub(...more); assert.equal(p.rc, 1, p.out); assert.match(p.out, /not on a forge/); }
});
test('C7 a date that is given has to be a date', () => {
  const r = started();
  for (const day of ['', 'x', '2027-3-1', '2027-02-30']) refuses(r, ['cut', '--release', ...at(r, r.fix), `--today=${day}`], /not a date/);
});
test('C7 a breaking change raises the first number; a person may raise it, never lower it', () => {
  const r = started();
  const c = r.commit('feat(api)!: new addresses'); r.push('main');
  refuses(r, ['cut', '--release', ...at(r, c), '--confirm', '1.7.0'], /lower than 2\.0\.0/);
  refuses(r, ['cut', '--release', ...at(r, c), '--confirm', '2.1.1'], /M\.N\.0/);
  ok(release(r, 'cut', '--release', ...at(r, c), '--confirm', '3.0.0'), /v3\.0\.0/);
});
test('C7 a release is refused off main, with checks that are not green or of another commit, and for a number in use', () => {
  const r = started();
  r.git('checkout', '-q', '-b', 'feat/x'); const off = r.commit('feat: x'); r.push('feat/x');
  refuses(r, ['cut', '--release', ...at(r, off), '--confirm', '1.7.0'], /not on main/);
  refuses(r, ['cut', '--release', '--commit', r.fix, ...green(r, r.fix, 'failure'), '--confirm', '1.7.0'], /green/);
  refuses(r, ['cut', '--release', '--commit', r.fix, ...green(r, r.v160), '--confirm', '1.7.0'], /another commit/);
  refuses(r, ['cut', '--release', '--commit', r.fix, '--confirm', '1.7.0'], /--checks/);
  refuses(r, ['cut', '--release', ...at(r, r.fix), '--confirm', '1.6.0'], /lower/);
});
test('C7 a release flag past its date stops a release only while the code reads it, and never a patch', () => {
  const r = started();
  const flag = { 'flags/invoice.yaml': 'key: invoice-export-v2\nkind: release\nowner: team-billing\nremove_code_by: 2027-03-12\n' };
  const c = r.commit('fix: behind a flag', { ...flag, 'src/a.mjs': "flag('invoice-export-v2')\n" }); r.push('main');
  ok(release(r, 'cut', '--release', ...at(r, c), '--today', '2027-03-12'), /v1\.7\.0/);
  refuses(r, ['cut', '--release', ...at(r, c), '--today', '2027-03-13', '--confirm', '1.7.0'], /invoice-export-v2.*src\/a\.mjs/);
  ok(release(r, 'cut', '--patch-of', '1.6', ...at(r, c), '--today', '2027-03-13'), /v1\.6\.1[\s\S]*warning.*invoice-export-v2|warning.*invoice-export-v2[\s\S]*v1\.6\.1/);
  const gone = r.commit('fix: remove the code', { 'src/a.mjs': '\n' }); r.push('main');
  ok(release(r, 'cut', '--release', ...at(r, gone), '--today', '2027-03-13'), /v1\.7\.0/);
});
test('C7 an unsigned fix list, a missing one or none stops nothing: the path goes into the tag, unread', () => {
  const r = started();
  const out = ok(release(r, 'cut', '--release', ...at(r, r.fix), '--fix-list', 'release-records/1.7.0.md', '--confirm', '1.7.0'), /has the fix list for this commit been signed\?/i);
  assert.doesNotMatch(out, /refus|not found|unsigned/i);
  assert.match(git(r.remote, 'tag', '-l', '--format=%(contents)', 'v1.7.0'), /Fix-list: release-records\/1\.7\.0\.md[\s\S]*Started-by: rita/);
  const s = started();
  ok(release(s, 'cut', '--release', ...at(s, s.fix), '--confirm', '1.7.0'));
  assert.match(git(s.remote, 'tag', '-l', '--format=%(contents)', 'v1.7.0'), /Fix-list: none given/);
});

// --- a patch -----------------------------------------------------------------------------------
test('C7 a patch from main (H1); a feat or a breaking change in its range refuses it', () => {
  const r = started();
  ok(release(r, 'cut', '--patch-of', '1.6', ...at(r, r.fix), '--confirm', '1.6.1'), /v1\.6\.1/);
  assert.equal(git(r.remote, 'rev-parse', 'v1.6.1^{commit}'), r.fix);
  const feat = r.commit('feat: new'); r.push('main');
  refuses(r, ['cut', '--patch-of', '1.6', ...at(r, feat), '--confirm', '1.6.2'], /feat/);
  const s = started();
  const breaking = s.commit('fix: other', { 'b.txt': 'b' }, 'BREAKING CHANGE: the field is gone'); s.push('main');
  refuses(s, ['cut', '--patch-of', '1.6', ...at(s, breaking), '--confirm', '1.6.1'], /breaking/);
});
test('C7 a patch of an older release cannot come from main', () => {
  const r = started();
  ok(release(r, 'cut', '--release', ...at(r, r.fix), '--confirm', '1.7.0'));
  const c = r.commit('fix: more', { 'b.txt': 'b' }); r.push('main');
  refuses(r, ['cut', '--patch-of', '1.6', ...at(r, c), '--confirm', '1.6.1'], /release\/1\.6/);
  ok(release(r, 'cut', '--patch-of', '1.7', ...at(r, c)), /v1\.7\.1/);
});

// --- branch, copy, close -----------------------------------------------------------------------
test('C7 open, copy, patch from the branch (H2), close', () => {
  const r = started();
  ok(release(r, 'open', '1.6'), /release\/1\.6/);
  assert.equal(git(r.remote, 'rev-parse', 'release/1.6'), r.v160);
  refuses(r, ['open', '1.6'], /exists/);
  ok(release(r, 'copy', r.fix, '--to', '1.6', '--name', 'second-line'), /copy\/1\.6\/second-line/);
  const copied = git(r.remote, 'log', '-1', '--format=%B', 'copy/1.6/second-line');
  assert.match(copied, new RegExp(`^fix: second line[\\s\\S]*Same-fix-as: ${r.fix}`));
  assert.equal(git(r.remote, 'rev-parse', 'release/1.6'), r.v160, 'the release branch moves by pull request only');
  git(r.remote, 'update-ref', 'refs/heads/release/1.6', 'copy/1.6/second-line'); // the merge of that pull request
  refuses(r, ['close', '1.6'], /no tag/);
  const tip = git(r.remote, 'rev-parse', 'release/1.6');
  refuses(r, ['cut', '--patch-of', '1.6', ...at(r, r.fix), '--confirm', '1.6.1'], /release\/1\.6/);
  ok(release(r, 'cut', '--patch-of', '1.6', ...at(r, tip), '--confirm', '1.6.1'), /v1\.6\.1/);
  ok(release(r, 'close', '1.6'));
  assert.doesNotMatch(r.remoteRefs(), /release\/1\.6/);
});
test('C7 a fix dropped from the last build is printed, not judged', () => {
  const r = started();
  ok(release(r, 'open', '1.6'));
  r.git('fetch', '-q'); r.git('checkout', '-q', '-b', 'side', r.v160);
  const lost = r.commit('fix: urgent', { 'c.txt': 'c' }); r.push('side:release/1.6'); r.tag('v1.6.1', lost, cut);
  r.git('reset', '-q', '--hard', r.v160); const other = r.commit('fix: other', { 'd.txt': 'd' }); r.push('-f', 'side:release/1.6');
  ok(release(r, 'cut', '--patch-of', '1.6', ...at(r, other), '--confirm', '1.6.2'), /in v1\.6\.1 and not in this build[\s\S]*fix: urgent/);
});
test('C7 a conflict stops the copy and names who resolves it; nothing is pushed', () => {
  const r = started();
  const c = r.commit('fix: again', { 'a.txt': 'one\nTWO, again\nthree\n' }); r.push('main');
  ok(release(r, 'open', '1.6'));
  refuses(r, ['copy', c, '--to', '1.6', '--name', 'again'], /conflict[\s\S]*a\.txt[\s\S]*ada/);
  assert.equal(r.git('status', '--porcelain'), '', 'the clone is clean again');
});
test('C7 a copy takes only a fix or a revert from main or a release branch', () => {
  const r = started();
  const feat = r.commit('feat: new', { 'n.txt': 'n' }); r.push('main');
  ok(release(r, 'open', '1.6'));
  refuses(r, ['copy', feat, '--to', '1.6', '--name', 'n'], /fix.*revert/);
  r.git('checkout', '-q', '-b', 'feat/y'); const off = r.commit('fix: not merged', { 'y.txt': 'y' });
  refuses(r, ['copy', off, '--to', '1.6', '--name', 'y'], /main or a release branch/);
  refuses(r, ['copy', r.fix, '--to', '1.6', '--name', '../main'], /name/);
});
test('C7 no fourth release branch', () => {
  const r = started();
  for (const v of ['v1.3.0', 'v1.4.0', 'v1.5.0']) r.tag(v, r.v160, cut);
  for (const v of ['1.3', '1.4', '1.5']) ok(release(r, 'open', v));
  refuses(r, ['open', '1.6'], /three/);
});
test('C7 on GitHub the copy opens a pull request with the workflow\'s own tool', () => {
  const r = started();
  ok(release(r, 'open', '1.6'));
  const bin = join(root, 'bin'); mkdirSync(bin, { recursive: true });
  writeFileSync(join(bin, 'gh'), `#!/bin/sh\nprintf '%s\\n' "$@" > '${root}/gh.txt'\n`); chmodSync(join(bin, 'gh'), 0o755);
  ok(node(r, 'release.mjs', ['copy', r.fix, '--to', '1.6', '--name', 's'], { FORGE: 'github', PATH: `${bin}:${process.env.PATH}` }));
  assert.deepEqual(readFileSync(join(root, 'gh.txt'), 'utf8').split('\n').slice(0, 8), ['pr', 'create', '--base', 'release/1.6', '--head', 'copy/1.6/s', '--title', 'fix: second line']);
});

test('C7 on GitHub the result of the checks is asked of the forge: one red, or none at all, refuses the cut', () => {
  const r = started();
  const bin = join(root, 'bin2'); mkdirSync(bin, { recursive: true });
  const cutWith = (answer) => {
    writeFileSync(join(bin, 'gh'), `#!/bin/sh\ncase "$*" in *commits/${r.fix}/check-runs*) printf '${answer}' ;; *) exit 9 ;; esac\n`); chmodSync(join(bin, 'gh'), 0o755);
    return node(r, 'release.mjs', ['cut', '--release', '--commit', r.fix], { FORGE: 'github', PATH: `${bin}:${process.env.PATH}` });
  };
  ok(cutWith('success\\nskipped\\n'), /v1\.7\.0/);
  for (const [answer, why] of [['success\\nfailure\\n', /failure/], ['success\\nnull\\n', /null/], ['', /no checks/]]) { const p = cutWith(answer); assert.equal(p.rc, 1, p.out); assert.match(p.out, why); }
});

// --- the check of the tag, first step of Build and of Sign --------------------------------------
const verify = (r, tag, k = cut) => { r.git('fetch', '-q', '--tags', '--force'); r.git('checkout', '-q', tag); return node(r, 'tag.mjs', ['verify'], { TAG: tag, CUT_KEY_FILE: k.file }); };
const stops = (p, why) => { assert.equal(p.rc, 1, p.out); assert.match(p.out, why); };
test('C7 the build accepts a tag of the cut key on main and on release/*', () => {
  const r = started();
  ok(verify(r, 'v1.6.0'), /v1\.6\.0/);
  r.git('checkout', '-q', '-b', 'b', r.v160); const c = r.commit('fix: b', { 'b.txt': 'b' }); r.push('b:release/1.6'); r.tag('v1.6.1', c, cut);
  ok(verify(r, 'v1.6.1'));
});
test('C7 a tag signed by another key, unsigned, lightweight, or off main and release/* stops the build', () => {
  const r = started();
  r.tag('v1.6.1', r.fix, stranger); stops(verify(r, 'v1.6.1'), /cut key/);
  r.git('tag', '-a', '-m', 'x', 'v1.6.2', r.fix); stops(verify(r, 'v1.6.2'), /cut key/);
  r.git('tag', 'v1.6.3', r.fix); stops(verify(r, 'v1.6.3'), /not a signed tag/);
  r.git('checkout', '-q', '-b', 'feat/z'); const c = r.commit('fix: z', { 'z.txt': 'z' }); r.push('feat/z'); r.tag('v1.6.4', c, cut);
  stops(verify(r, 'v1.6.4'), /not on main or release/);
});
test('C7 a signed tag put under another name, or a checkout of another commit, stops the build', () => {
  const r = started();
  r.git('update-ref', 'refs/tags/v1.6.9', r.git('rev-parse', 'v1.6.0')); stops(verify(r, 'v1.6.9'), /names itself v1\.6\.0/);
  verify(r, 'v1.6.0'); r.git('checkout', '-q', 'main');
  stops(node(r, 'tag.mjs', ['verify'], { TAG: 'v1.6.0', CUT_KEY_FILE: cut.file }), /checked out/);
});
