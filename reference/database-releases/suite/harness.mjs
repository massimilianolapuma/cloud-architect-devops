// Runs the three programs as processes of this machine against an engine in a container of machine cad.
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { createInterface } from 'node:readline';

export const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const live = new Set();
export const stopAll = () => { for (const p of live) try { p.kill('SIGKILL'); } catch { /* gone */ } };

export class Stack {
  constructor(name, argv, env, extra = {}) { Object.assign(this, { name, argv, env, ...extra }); }
  start(verb, more = {}, args = []) {
    const [cmd, ...rest] = this.argv;
    const p = spawn(cmd, [...rest, verb, ...args], { env: { ...process.env, ...this.env, ...more }, stdio: ['pipe', 'pipe', 'pipe'] });
    live.add(p); const r = { p, out: '' };
    for (const s of [p.stdout, p.stderr]) s.on('data', (d) => { r.out += d; });
    r.done = once(p, 'close').then(([code, signal]) => { live.delete(p); return { code: code ?? signal, out: r.out.trim() }; });
    r.until = async (re, ms = 60000) => { const end = Date.now() + ms; while (!re.test(r.out)) { if (Date.now() > end || p.exitCode !== null) throw new Error(`${verb}: ${re} did not come: ${r.out}`); await sleep(20); } };
    r.kill = async () => { p.kill('SIGKILL'); return r.done; };
    return r;
  }
  run(verb, more, args) { return this.start(verb, more, args).done; }
  owner() { return this.env.DR_DB; }
  login(release) { return `${this.owner()}__r_${release.replace('.', '_')}`; }
  migrate(build, more = {}, args = []) { return this.run('migrate', { DR_BUILD: build, DR_USER: this.owner(), ...more }, args); }
  backfill(more = {}) { return this.run('backfill', { DR_BUILD: '1.6.1', DR_USER: this.owner(), ...more }); }
  app(build, more = {}) { return new Lines(this.start('app', { DR_BUILD: build, DR_USER: this.login(build.split('.').slice(0, 2).join('.')), ...more })); }
}

// A process that answers one line of JSON for each line it gets.
export class Lines {
  constructor(run) {
    this.run = run; this.waiting = []; this.p = run.p; run.p.stdin.on('error', () => {});
    createInterface({ input: run.p.stdout }).on('line', (l) => { if (l.startsWith('{')) this.waiting.shift()?.(JSON.parse(l)); });
    run.done.then(({ out }) => { this.over = out; while (this.waiting.length) this.waiting.shift()({ error: `ended: ${out}` }); });
  }
  send(q) { if (this.over !== undefined) return Promise.resolve({ error: `ended: ${this.over}` }); return new Promise((r) => { this.waiting.push(r); this.p.stdin.write(`${JSON.stringify(q)}\n`); }); }
  async ok(q) { const a = await this.send(q); if ('error' in a) throw new Error(`${JSON.stringify(q)}: ${a.error}`); return a.ok; }
  async start() { await this.ok({ op: 'start' }); return this; }
  wake() { this.p.kill('SIGCONT'); }
  end() { this.p.kill('SIGCONT'); return this.run.kill(); }
}
