// The Jobs and Pods of two clusters, for move.sh in stage A: it looks at the tenant's rows, makes the folder of each run
// when the chart would, waits for the same files as the real Jobs, and says what they say. The contents are random
// bytes: that real files are made, opened and loaded is shown by K2 to K4.
import { createHash, randomBytes } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { sleep } from './world.mjs';

const sha = (data) => createHash('sha256').update(data).digest('hex');

export class Jobs {
  constructor(world, id, root, gone) {
    Object.assign(this, { world, id, root, gone, made: new Set(), running: true, held: false, refuses: false });
    this.loop = this.run();
  }

  folder(hub, claim) { return join(this.root, hub.name, 'pods', `carry-${this.id}--${claim}`); }

  async run() {
    while (this.running) {
      for (const hub of this.held ? [] : [this.world.a, this.world.b]) {
        const row = await hub.row(this.id).catch(() => null);
        if (row) await this.look(hub, row);
      }
      await sleep(100);
    }
  }

  once(name, ready, make) { if (!this.made.has(name) && ready()) { this.made.add(name); make(); } }

  async look(hub, row) {
    const { move, generation, state } = row;
    const put = (dir, name, data) => { writeFileSync(join(dir, `${name}.new`), data); renameSync(join(dir, `${name}.new`), join(dir, name)); };
    if (state === 'arriving' && !move.record) this.once(`pair ${generation}`, () => true, () => hub.madePair(this.id, generation));
    for (const [run, number, stop] of [['out', state === 'departing' && move.stop, true], ['rehearsal', state === 'ready' && move?.rehearsal, false]]) {
      if (!number) continue;
      const dir = this.folder(hub, `${run}-${number}`);
      mkdirSync(dir, { recursive: true });
      this.once(dir, () => existsSync(join(dir, 'erasures.json')), () => {
        const files = Object.fromEntries(['lists', 'sealed', 'dump'].map((n) => [n, randomBytes(n === 'dump' ? 300_000 : 2000)]));
        for (const [n, data] of Object.entries(files)) put(dir, n, data);
        const line = `move-result/1 purpose=${stop ? `stop:${number}` : 'rehearsal'} tenant=${this.id} generation=${generation} dump-sha256=${sha(files.dump)} erasures-sha256=${sha(readFileSync(join(dir, 'erasures.json')))} lists-sha256=${sha(files.lists)} sealed-sha256=${sha(files.sealed)}`;
        put(dir, 'result', line);
        this.gone.source = JSON.parse(readFileSync(join(dir, 'erasures.json'), 'utf8'));
        hub.job(this.id, generation, run, number, { line });
      });
    }
    if (state !== 'arriving') return;
    for (const [run, number, stop] of [['rehearsal-in', move.copiedRehearsal, false], ['in', move.copiedStop, true]]) {
      if (!number) continue;
      const dir = this.folder(hub, `${run}-${number}`);
      mkdirSync(dir, { recursive: true });
      const signed = /^result: sha256:([0-9a-f]{64})$/m.exec(await hub.record(this.id, generation, stop ? `copied-${number}` : `copied-rehearsal-${number}`) ?? '')?.[1];
      const file = join(dir, 'erasures-of-the-source.json');
      this.once(dir, () => existsSync(join(dir, 'result')), () => {
        const line = readFileSync(join(dir, 'result'), 'utf8');
        const wrong = this.refuses ? 'the lists are not equal' : sha(line) !== signed ? 'the source\'s result is not the signed one' : ['lists', 'sealed', 'dump'].find((n) => !line.includes(`${n}-sha256=${sha(readFileSync(join(dir, n)))}`));
        if (wrong) { hub.job(this.id, generation, 'in', number, { refused: wrong }, false); return; }
        if (stop) {
          this.put(hub, 'jobs.batch', { metadata: { name: `move-${this.id}--in-${number}`, namespace: 'provisioning', labels: { 'tenant.cad/id': this.id, 'tenant.cad/mode': 'in', 'tenant.cad/generation': String(generation), 'tenant.cad/stop': String(number) } }, status: { completionTime: new Date().toISOString() } });
          this.put(hub, 'databases.postgresql.cnpg.io', { metadata: { name: `tenant-${this.id}`, namespace: 'data' }, spec: { name: `tenant_${this.id.replaceAll('-', '_')}`, ensure: 'present', cluster: { name: 'shared' } } });
        }
        if (stop) put(dir, 'erasures-of-the-source.json', JSON.stringify({ result: signed, salt: randomBytes(32).toString('hex'), list: this.gone.source }));
        hub.job(this.id, generation, 'in', number, { source: `sha256:${signed}`, lists: `sha256:${/lists-sha256=(\w+)/.exec(line)[1]}`, fieldsOpen: true, ...(stop ? { erasures: `sha256:${sha(readFileSync(file))}` } : {}) });
      });
      if (stop) {
        const covered = () => { try { const ours = readFileSync(join(dir, 'erasures.json'), 'utf8'); return this.made.has(dir) && this.gone.source.lines.every((l) => ours.includes(JSON.stringify(l.value))); } catch { return false; } };
        this.once(`${dir} erasures`, covered, () => hub.job(this.id, generation, 'erasures', number, { source: `sha256:${signed}`, erasures: `sha256:${sha(readFileSync(file))}`, erasuresAdded: true }));
      }
    }
  }

  /** Objects of a cluster, for `kubectl get`: the same name in the same namespace is replaced. */
  put(hub, what, object) {
    const file = join(this.root, hub.name, 'objects.json');
    const all = existsSync(file) ? JSON.parse(readFileSync(file, 'utf8')) : {};
    const same = (o) => o.metadata.name === object.metadata.name && o.metadata.namespace === object.metadata.namespace;
    all[what] = [...(all[what] ?? []).filter((o) => !same(o)), object];
    writeFileSync(`${file}.new`, JSON.stringify(all)); renameSync(`${file}.new`, file);
  }

  async end() { this.running = false; await this.loop; rmSync(this.root, { recursive: true, force: true }); }
}
