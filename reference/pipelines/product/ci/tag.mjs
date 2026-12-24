// First step of Build and of Sign: the tag is signed by the cut key, names itself, is what is checked
// out, and sits on main or release/*.
import { mkdtempSync, rmSync } from 'node:fs';
import { env, git, lines, main, refuse, run } from './lib.mjs';

export function verifyTag(tag) {
  if (!/^v\d+\.\d+\.\d+$/.test(tag)) refuse(`${tag} is not a version tag`);
  const ref = `refs/tags/${tag}`;
  if (git('cat-file', '-t', ref) !== 'tag') refuse(`${tag} is not a signed tag: it points straight to a commit`);
  // Without this a signed tag could be put under a higher number.
  const name = /^tag (.*)$/m.exec(git('cat-file', 'tag', ref))[1];
  if (name !== tag) refuse(`the tag ${tag} names itself ${name}`);

  // A keyring with the cut key and nothing else. A short path: gpg-agent's socket has to fit in it.
  const home = mkdtempSync('/tmp/cut-');
  try {
    const gpg = (...a) => run('gpg', ['--homedir', home, '--batch', '--quiet', ...a]);
    gpg('--import', env('CUT_KEY_FILE'));
    const known = lines(gpg('--with-colons', '--list-keys').out).filter((l) => l.startsWith('fpr:')).map((l) => l.split(':')[9]);
    const p = run('git', ['-c', 'gpg.format=openpgp', '-c', 'gpg.program=gpg', 'verify-tag', '--raw', ref], { env: { GNUPGHOME: home }, okCodes: [0, 1, 128] });
    const signer = /^\[GNUPG:\] VALIDSIG ([0-9A-F]{40})/m.exec(p.err)?.[1];
    if (p.rc !== 0 || !known.includes(signer)) refuse(`${tag} is not signed by the cut key`);
  } finally {
    run('gpgconf', ['--homedir', home, '--kill', 'all'], { okCodes: [0, 1, 2] });
    rmSync(home, { recursive: true, force: true });
  }

  const commit = git('rev-parse', '--verify', `${ref}^{commit}`);
  if (git('rev-parse', 'HEAD') !== commit) refuse(`${tag} is not the commit that is checked out`);
  const on = lines(git('for-each-ref', '--contains', commit, '--format=%(refname)', 'refs/remotes/origin/main', 'refs/remotes/origin/release/'));
  if (!on.length) refuse(`the commit of ${tag} is not on main or release/*`);
  return { tag, commit };
}

await main(import.meta.url, () => {
  const { tag, commit } = verifyTag(env('TAG'));
  console.log(`${tag}: signed by the cut key, commit ${commit}`);
});
