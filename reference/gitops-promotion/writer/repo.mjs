// A clone of a repository whose `main` must be signed: reading, the chain of trust, one signed commit.
import { execFileSync } from 'node:child_process';
import { mkdirSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';

const HEAD = 'refs/remotes/origin/main';

export class Repo {
  constructor(dir) { this.dir = dir; }

  // The caller's Git configuration is not read: only what is set here, and GIT_CONFIG_COUNT (credentials).
  git(...args) { return this.gitWithin(undefined, ...args); }
  gitWithin(ms, ...args) {
    try { return this.run(ms, args); } catch (e) {
      if (e.code !== 'ETIMEDOUT') throw e;
      throw Object.assign(new Error(`git ${args[0]} did not end in time: the writer gives up`), { late: true });
    }
  }
  run(ms, args) {
    return execFileSync('git', ['-c', 'gpg.format=openpgp', '-c', 'commit.gpgsign=false', '-c', 'core.hooksPath=/dev/null', '-c', 'user.name=release-writer', '-c', 'user.email=release-writer@example.invalid', ...args], {
      cwd: this.dir, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'], maxBuffer: 1 << 28, timeout: ms,
      env: { ...process.env, GIT_CONFIG_GLOBAL: '/dev/null', GIT_CONFIG_NOSYSTEM: '1', GIT_TERMINAL_PROMPT: '0' },
    });
  }
  fetch(ms) {
    this.gitWithin(ms, 'fetch', '--quiet', '--prune', '--no-tags', 'origin', '+refs/heads/main:refs/remotes/origin/main');
    this.git('checkout', '--quiet', '--force', '--detach', HEAD);
    this.git('clean', '-qfdx');
    this.head = this.git('rev-parse', 'HEAD').trim();
    return this;
  }
  // Where `main` is at the remote now. The clone is not touched.
  remoteHead(ms) {
    return this.gitWithin(ms, 'ls-remote', 'origin', 'refs/heads/main').split('\t')[0];
  }
  read(path, at = 'HEAD') {
    try { return this.git('show', `${at}:${path}`); } catch (e) {
      // Not there, or there and not readable (a damaged or a partial clone): the first is an answer, the second is none.
      if (this.git('ls-tree', '--name-only', at, '--', path).trim()) throw new Error(`${path} is in ${at} and cannot be read: ${(e.stderr || e.message).trim()}`);
      return null;
    }
  }
  list(prefix, at = 'HEAD') {
    return this.git('ls-tree', '-r', '--name-only', at, '--', prefix).split('\n').filter(Boolean);
  }
  // Newest first: { sha, signer, seal, merge, subject }. The writer never merges.
  // Anybody who can push writes messages: records end with NUL, which a message cannot hold, trailers
  // are unfolded, and the free text comes last. A line made to look like a trusted commit stays text.
  // A clone that is cut short has no history to ask: what is not in it would count as what never happened.
  log(...args) {
    this.whole ??= this.git('rev-parse', '--is-shallow-repository').trim() === 'false';
    if (!this.whole) throw new Error(`${this.dir} is a shallow clone: the whole history is needed`);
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
  // `beforePush` runs last: false is a reason to start again, and { until } the moment (ms) after which nothing may
  // be published any more. A push that is cut off may still arrive: the server can have it all already.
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
    const go = beforePush?.();
    if (go === false) return false;
    const left = go?.until === undefined ? undefined : Math.floor(go.until - Date.now());
    if (left <= 0) throw new Error('no time left to publish: the writer gives up');
    try {
      this.gitWithin(left, 'push', '--quiet', 'origin', 'HEAD:refs/heads/main');
    } catch (e) {
      if (e.late) throw new Error(`${e.message}. The commit may still arrive: the next run starts from what is there`);
      if (/\[rejected\]|fetch first|non-fast-forward|cannot lock ref/.test(e.stderr ?? '')) return false;
      throw new Error(`push refused: ${(e.stderr || e.message).trim()}`);
    }
    return true;
  }
}
