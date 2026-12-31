// A clone of a repository whose `main` must be signed: reading, the chain of trust, one signed commit.
import { execFileSync } from 'node:child_process';
import { mkdirSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';

const HEAD = 'refs/remotes/origin/main';

// Who signed a commit, by keyring and commit: the id names the content, so the answer stays for the whole run. GnuPG is
// started once for each commit, and a history is asked for several times for each tenant. Only an answer that cannot
// change is kept: a good signature, or none. A key that is not known yet may be known later.
const signers = new Map();

const stop = (message) => { throw new Error(message); };

export class Repo {
  // `seen`: what this clone was asked since its last fetch or commit.
  constructor(dir) { this.dir = dir; this.seen = new Map(); }
  once(key, ask) { if (!this.seen.has(key)) this.seen.set(key, ask()); return this.seen.get(key); }

  // The caller's Git configuration is not read: only what is set here, and GIT_CONFIG_COUNT (credentials).
  git(...args) { return this.gitWithin(undefined, ...args); }
  gitWithin(ms, ...args) {
    try { return this.run(ms, args); } catch (e) {
      if (e.code !== 'ETIMEDOUT') throw e;
      throw Object.assign(new Error(`git ${args[0]} did not end in time: the writer gives up`), { late: true });
    }
  }
  // No upkeep of the clone beside the run: `fetch` would start it each time.
  run(ms, args, input) {
    return execFileSync('git', ['-c', 'maintenance.auto=false', '-c', 'gc.auto=0', '-c', 'gpg.format=openpgp', '-c', 'commit.gpgsign=false', '-c', 'core.hooksPath=/dev/null', '-c', 'user.name=release-writer', '-c', 'user.email=release-writer@example.invalid', ...args], {
      cwd: this.dir, ...(input === undefined ? { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] } : { input, stdio: ['pipe', 'pipe', 'pipe'] }), maxBuffer: 1 << 28, timeout: ms,
      env: { ...process.env, GIT_CONFIG_GLOBAL: '/dev/null', GIT_CONFIG_NOSYSTEM: '1', GIT_TERMINAL_PROMPT: '0' },
    });
  }
  fetch(ms) {
    this.gitWithin(ms, 'fetch', '--quiet', '--prune', '--no-tags', 'origin', '+refs/heads/main:refs/remotes/origin/main');
    const [head, shallow] = this.git('rev-parse', HEAD, '--is-shallow-repository').trim().split('\n');
    Object.assign(this, { head, whole: shallow === 'false', settled: false }); this.seen.clear();
    return this;
  }
  // Everything is asked of the commit that was fetched, never of what the clone has checked out: 'HEAD' means that one.
  id(at) { return at !== 'HEAD' ? at : this.head ?? stop(`${this.dir} was not fetched`); }
  // The files of the clone and its index, as that commit has them. Only who writes needs them.
  settle() {
    if (this.settled) return;
    this.git('checkout', '--quiet', '--force', '--detach', this.id('HEAD')); this.git('clean', '-qfdx'); this.settled = true;
  }
  // Where `main` is at the remote now. The clone is not touched.
  remoteHead(ms) {
    return this.gitWithin(ms, 'ls-remote', 'origin', 'refs/heads/main').split('\t')[0];
  }
  read(path, at = 'HEAD') { const id = this.id(at); return this.once(`read ${id}:${path}`, () => this.readNow(path, id)); }
  // Many at once: one process instead of one for each. What is not simply there is asked for alone, which tells why.
  readAll(list) {
    const ask = list.map(({ path, at = 'HEAD' }) => `${this.id(at)}:${path}`).filter((k) => !this.seen.has(`read ${k}`) && !/[\n"]/.test(k));
    if (ask.length < 2) return this;
    const out = this.run(undefined, ['cat-file', '--batch'], `${ask.join('\n')}\n`); let from = 0;
    for (const k of ask) {
      const end = out.indexOf(10, from); const found = /^[0-9a-f]{40} blob (\d+)$/.exec(out.toString('utf8', from, end)); from = end + 1;
      // Not in the listing of that commit either: it is not there. In it and not readable: read() says so.
      if (!found) { if (/ missing$/.test(out.toString('utf8', 0, end))) continue; break; }
      this.seen.set(`read ${k}`, out.toString('utf8', from, from + Number(found[1]))); from += Number(found[1]) + 1;
    }
    return this;
  }
  readNow(path, at) {
    // Not there, or there and not readable (a damaged or a partial clone): the first is an answer, the second is none.
    if (!this.once(`names ${at}`, () => new Set(this.git('ls-tree', '-r', '-z', '--name-only', at).split('\0'))).has(path)) return null;
    try { return this.git('show', `${at}:${path}`); } catch (e) { throw new Error(`${path} is in ${at} and cannot be read: ${(e.stderr || e.message).trim()}`); }
  }
  list(prefix, at = 'HEAD') {
    return this.git('ls-tree', '-r', '--name-only', this.id(at), '--', prefix).split('\n').filter(Boolean);
  }
  // Newest first: { sha, signer, seal, merge, subject }. The writer never merges.
  // Anybody who can push writes messages: records end with NUL, which a message cannot hold, trailers
  // are unfolded, and the free text comes last. A line made to look like a trusted commit stays text.
  // A clone that is cut short has no history to ask: what is not in it would count as what never happened.
  log(...args) {
    const ask = (args.length ? args : ['HEAD']).map((a) => (a === 'HEAD' ? this.id(a) : a));
    if (!this.whole) throw new Error(`${this.dir} is a shallow clone: the whole history is needed`);
    return this.once(`log ${ask.join('\0')}`, () => {
      const all = this.git('log', '-z', '--first-parent', '--format=%H%x09%P%x09%(trailers:key=Argocd-gpg-seal,valueonly,unfold,separator=%x20)%x09%s', ...ask)
        .split('\0').filter(Boolean).map((record) => {
          const [sha, parents, seal, ...subject] = record.split('\t');
          if (!/^[0-9a-f]{40}$/.test(sha) || !/^[0-9a-f ]*$/.test(parents ?? '-')) throw new Error('git log: a record that cannot be read');
          return { sha, seal: seal.trim() !== '', merge: parents.includes(' '), subject: subject.join('\t') };
        });
      const by = this.signersOf(all.map((c) => c.sha));
      return all.map((c) => ({ ...c, signer: by(c.sha) }));
    });
  }
  // The fingerprint that signed each commit, or null.
  signersOf(shas) {
    const ring = process.env.GNUPGHOME ?? ''; const now = new Map(); const ask = shas.filter((sha) => !signers.has(`${ring} ${sha}`));
    for (let i = 0; i < ask.length; i += 500) {
      for (const record of this.git('log', '-z', '--no-walk=unsorted', '--format=%H%x09%G?%x09%GP', ...ask.slice(i, i + 500)).split('\0').filter(Boolean)) {
        const [sha, state, fpr] = record.trim().split('\t'); const signer = state === 'G' || state === 'U' ? fpr : null;
        now.set(sha, signer); if (signer || state === 'N') signers.set(`${ring} ${sha}`, signer);
      }
    }
    return (sha) => { const k = `${ring} ${sha}`; if (signers.has(k)) return signers.get(k); if (now.has(sha)) return now.get(sha); throw new Error(`git log: no answer about ${sha}`); };
  }
  // The commits from HEAD down that a reader in mode strict accepts with these keys, oldest first;
  // `last` is the newest commit whose whole history, back to the first commit or a seal, is trusted.
  trust(...keys) {
    const log = [...this.log()].reverse();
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
    this.settle();
    for (const [path, text] of Object.entries(changes)) {
      if (text === null) { rmSync(join(this.dir, path)); continue; }
      mkdirSync(dirname(join(this.dir, path)), { recursive: true });
      writeFileSync(join(this.dir, path), text);
    }
    if (Object.keys(changes).length) this.git('add', '-A', '--', ...Object.keys(changes));
    return this.signAndPush(message, key, beforePush);
  }
  signAndPush(message, key, beforePush) {
    this.settle();
    this.git('commit', '--quiet', '--allow-empty', `--gpg-sign=${key}`, '-m', message); this.head = this.git('rev-parse', 'HEAD').trim(); this.seen.clear();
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
