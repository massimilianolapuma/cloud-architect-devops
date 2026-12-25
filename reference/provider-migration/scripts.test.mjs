// fit.sh, down.sh and the lock of the machine, with a stand-in for podman: nothing reaches a machine.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { delimiter, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { Hub, Refused, Usage, buildOf, withValue } from './hub.mjs';

const PODMAN = `#!/bin/bash
echo "$*" >> "$FAKE/calls"
[ "$1 $2" = "--connection cad" ] && shift 2
case "$*" in
  "machine list"*) echo "$MACHINE_LINE" ;;
  "machine inspect"*) echo true ;;
  "machine ssh cad df"*) echo " $FREE" ;;
  "machine ssh cad awk"*) echo "$MEMORY" ;;
  "exec cad du"*) echo "4101	/var" ;;
  "ps -a --filter label=cad.piece=provider-migration"*) [ -e "$FAKE/c" ] || printf 'cad-pm-a-db\\nsomebody-else\\n' ;;
  "secret ls"*) [ -e "$FAKE/s" ] || echo cad-pm-a-pg ;;
  "images --filter label=cad.piece=provider-migration"*) printf 'localhost/cad-pm/record-store:proof 11aa\\n<none>:<none> 22bb\\nlocalhost/other:1 33cc\\n' ;;
  "rm -f -v cad-pm-a-db") touch "$FAKE/c" ;;
  "secret rm cad-pm-a-pg") touch "$FAKE/s" ;;
esac
`;

function run(t, script, args = [], { free = 9860, memory = 12000, machine = 'cad true', lock } = {}) {
  const dir = mkdtempSync(join(tmpdir(), 'cad-pm-scripts-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  writeFileSync(join(dir, 'podman'), PODMAN, { mode: 0o755 });
  const file = join(dir, 'cad.lock');
  if (lock) writeFileSync(file, lock);
  const r = spawnSync('bash', [fileURLToPath(new URL(script, import.meta.url)), ...args], { encoding: 'utf8', env: { ...process.env, PATH: `${dir}${delimiter}${process.env.PATH}`, FAKE: dir, CAD_LOCK: file, FREE: String(free), MEMORY: String(memory), MACHINE_LINE: machine } });
  const calls = existsSync(join(dir, 'calls')) ? readFileSync(join(dir, 'calls'), 'utf8').split('\n').filter(Boolean) : [];
  return { code: r.status, last: `${r.stdout}${r.stderr}`.trim().split('\n').at(-1), calls, lock: existsSync(file) ? readFileSync(file, 'utf8') : null };
}

test('a build goes into the arguments of a program only as a digest, and a value is never expanded', async () => {
  const good = `sha256:${'a'.repeat(64)}`;
  const hub = new Hub('site-b', { api: 'http://unused', kubectl: ['false'], exec: 'nobody', erasures: { get: ['false'], put: ['false'] }, images: { get: ['test', '{build}', '=', good], from: 'x' }, evidence: { get: ['false'], from: 'x' } });
  assert.equal(await hub.hasImages(good), true);
  for (const bad of [undefined, null, '', 'sha256:', `${good}a`, `${good}\n`, `x${good}`, good.toUpperCase(), '--help', '$&', ['a'], {}]) {
    assert.throws(() => buildOf(bad), Refused);
    await assert.rejects(hub.hasImages(bad), Refused); await assert.rejects(hub.evidenceOf(bad), Refused);
  }
  assert.deepEqual(withValue(['a{id}b{id}', '{build}'], 'id', "$&$`$'$$"), ["a$&$`$'$$b$&$`$'$$", '{build}']);
  await assert.rejects(hub.erasuresOf('../x'), Usage); await assert.rejects(hub.writeErasures('$&', {}), Usage);
});

test('fit.sh: 1.25 x V + R + 2048, V measured in the node, and nothing is changed', (t) => {
  const yes = run(t, 'fit.sh', [], { free: 7197 }); // 5127 + 22 + 2048
  assert.deepEqual([yes.code, yes.last, yes.lock], [0, 'OK a second hub fits: 0 MiB of disk beyond what is needed', null]);
  const no = run(t, 'fit.sh', [], { free: 7196 });
  assert.equal(no.code, 3); assert.match(no.last, /^REFUSED: 1 MiB of disk are missing/);
  assert.match(run(t, 'fit.sh', [], { memory: 6000 }).last, /^REFUSED: 6000 MiB of memory/);
  assert.equal(run(t, 'fit.sh', ['--volume', 'x']).code, 2);
  assert.deepEqual(no.calls.filter((c) => / (rm|rmi|prune|stop|kill|create|run) /.test(c)), []);
});

test('the lock of somebody else, or another machine: refused before anything is asked, and the lock stays', (t) => {
  for (const script of ['fit.sh', 'down.sh', 'records.sh', 'jobs.sh']) {
    const taken = run(t, script, [], { lock: 'recovery run' });
    assert.deepEqual([taken.code, taken.last, taken.calls, taken.lock], [3, 'REFUSED: the machine is in use: recovery run', [], 'recovery run'], script);
    const other = run(t, script, [], { machine: 'podman-machine-default true' });
    assert.deepEqual([other.code, other.lock, other.calls.some((c) => c.startsWith('--connection'))], [3, null, false], script);
  }
});

test('a proof that is refused for room, or for what an earlier run left, removes nothing', (t) => {
  for (const script of ['records.sh', 'jobs.sh']) {
    for (const free of [2500, 9860]) {
      const r = run(t, script, [], { free });
      assert.deepEqual([r.code, r.lock, r.calls.filter((c) => / (rm|run|build|create) /.test(c))], [3, null, []], `${script} ${free}`);
    }
  }
});

test('down.sh removes what has the label and our name, by name', (t) => {
  const r = run(t, 'down.sh');
  assert.deepEqual(r.calls.filter((c) => / (rm|rmi|prune) /.test(c)), ['--connection cad rm -f -v cad-pm-a-db', '--connection cad secret rm cad-pm-a-pg']);
  assert.deepEqual([r.code, r.lock], [0, null]);
  assert.deepEqual(run(t, 'down.sh', ['--images']).calls.filter((c) => / rmi /.test(c)), ['--connection cad rmi localhost/cad-pm/record-store:proof', '--connection cad rmi 22bb']);
});
