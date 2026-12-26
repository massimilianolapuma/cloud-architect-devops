// A clone of a repository whose `main` must be signed: reading, the chain of trust, one signed commit.
import { execFileSync } from 'node:child_process';
import { mkdirSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';

const HEAD = 'refs/remotes/origin/main';

export class Repo {
  constructor(dir) { this.dir = dir; }

  // The caller's Git configuration is not read: only what is set here, and GIT_CONFIG_COUNT (credentials).
  git(...args) {
    return execFileSync('git', ['-c', 'gpg.format=openpgp', '-c', 'commit.gpgsign=false', '-c', 'core.hooksPath=/dev/null', '-c', 'user.name=release-writer', '-c', 'user.email=release-writer@example.invalid', ...args], {
      cwd: this.dir, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'], maxBuffer: 1 << 28,
      env: { ...process.env, GIT_CONFIG_GLOBAL: '/dev/null', GIT_CONFIG_NOSYSTEM: '1', GIT_TERMINAL_PROMPT: '0' },
    });
  }
  fetch() {
    this.git('fetch', '--quiet', '--prune', '--no-tags', 'origin', '+refs/heads/main:refs/remotes/origin/main');
    this.git('checkout', '--quiet', '--force', '--detach', HEAD);
    this.git('clean', '-qfdx');
    this.head = this.git('rev-parse', 'HEAD').trim();
    return this;
  }
  read(path, at = 'HEAD') {
    try { return this.git('show', `${at}:${path}`); } catch { return null; }
  }
  list(prefix, at = 'HEAD') {
    return this.git('ls-tree', '-r', '--name-only', at, '--', prefix).split('\n').filter(Boolean);
  }
  // Newest first: { sha, signer, seal, merge, subject }. The writer never merges.
  // Anybody who can push writes messages: records end with NUL, which a message cannot hold, trailers
  // are unfolded, and the free text comes last. A line made to look like a trusted commit stays text.
  log(...args) {
    return this.git('log', '-z', '--first-parent', '--format=%H%x09%G?%x09%GP%x09%P%x09%(trailers:key=Argocd-gpg-seal,valueonly,unfold,separator=%x20)%x09%s', ...args)
      .split('\0').filter(Boolean).map((record) => {
        const [sha, state, fpr, parents, seal, ...subject] = record.split('\t');
        if (!/^[0-9a-f]{40}$/.test(sha) || !/^[0-9a-f ]*$/.test(parents ?? '-')) throw new Error('git log: a record that cannot be read');
        return { sha, signer: state === 'G' || state === 'U' ? fpr : null, seal: seal.trim() !== '', merge: parents.includes(' '), subject: subject.join('\t') };
      });
  }
  // The commits from HEAD down that a reader in mode strict accepts with these keys, oldest first;
  // `last` is the newest commit whose whole history, back to the first commit or a seal, is trusted.
  trust(...keys) {
    const log = this.log().reverse();
    let ok = true; let last = null;
    for (const c of log) {
      const signed = keys.includes(c.signer) && !c.merge;
      if (signed && c.seal) ok = true;
      if (!signed) ok = false;
      if (ok) last = c;
    }
    return { head: log.at(-1), last, trusted: ok };
  }
  // Writes `changes` ({path: text or null}), signs with `key`, pushes. False if somebody else pushed first.
  commit(changes, message, key, beforePush) {
    for (const [path, text] of Object.entries(changes)) {
      if (text === null) { rmSync(join(this.dir, path)); continue; }
      mkdirSync(dirname(join(this.dir, path)), { recursive: true });
      writeFileSync(join(this.dir, path), text);
    }
    if (Object.keys(changes).length) this.git('add', '-A', '--', ...Object.keys(changes));
    return this.signAndPush(message, key, beforePush);
  }
  signAndPush(message, key, beforePush) {
    this.git('commit', '--quiet', '--allow-empty', `--gpg-sign=${key}`, '-m', message);
    beforePush?.();
    try {
      this.git('push', '--quiet', 'origin', 'HEAD:refs/heads/main');
    } catch (e) {
      if (/\[rejected\]|fetch first|non-fast-forward|cannot lock ref/.test(e.stderr ?? '')) return false;
      throw new Error(`push refused: ${(e.stderr || e.message).trim()}`);
    }
    return true;
  }
}
