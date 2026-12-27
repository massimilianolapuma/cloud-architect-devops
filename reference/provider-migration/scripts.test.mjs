// fit.sh, down.sh and the lock of the machine, with a stand-in for podman, and the helpers of one-hub.sh, with one for kubectl:
// nothing reaches a machine or a cluster.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { delimiter, dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { Hub, Refused, Usage, buildOf, withValue } from './hub.mjs';
import { Side } from './jobs/side.mjs';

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

// one-hub/lib.sh on a stand-in for kubectl: the tenants repository is a Git repository here, Argo CD is files.
const HUB = `set -euo pipefail
PM="$1"; ID=mv-acme; WORK="$FAKE/work"; mkdir -p "$WORK"
finish() { :; }; pf_start() { PF_PORT=1; }; bao_forward() { BAO=https://bao; }; setup_fail() { echo "SETUP: $*"; exit 1; }
kc() {
  case "$*" in
    "-n argocd get applicationsets"*) [ ! -e "$FAKE/no-answer" ] && cat "$FAKE/sets" ;;
    "-n argocd get application "*) cat "$FAKE/$5.json" 2>/dev/null ;;
    "-n provisioning get job move-mv-acme--out-7 "*) cat "$FAKE/job.json" ;;
    *) echo "unexpected: $*" >&2; exit 99 ;;
  esac
}
g() { git -c user.name=check -c user.email=check@example.invalid -c commit.gpgsign=false "$@"; }
head_sha() { git ls-remote "$GIT_URL" refs/heads/main | cut -f1; }
fresh_clone() { rm -rf "$WORK/tenants"; g clone --quiet "$GIT_URL" "$WORK/tenants"; }
GIT_URL="$FAKE/git/tenants.git"
. "$PM/one-hub/lib.sh"
trap - EXIT
eval "$2"
`;
const PRODUCT = 'tenant-mv-acme--product';

function hub(t) {
  const dir = mkdtempSync(join(tmpdir(), 'cad-pm-hub-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const git = (...args) => { const r = spawnSync('git', ['-c', 'user.name=x', '-c', 'user.email=x@example.invalid', '-c', 'commit.gpgsign=false', '-c', 'init.defaultBranch=main', ...args], { encoding: 'utf8' }); assert.equal(r.status, 0, r.stderr); return r.stdout.trim(); };
  const repository = (name, files) => {
    const work = join(dir, 'src', name); git('init', '--quiet', work);
    for (const [path, text] of Object.entries(files)) { mkdirSync(dirname(join(work, path)), { recursive: true }); writeFileSync(join(work, path), text); }
    git('-C', work, 'add', '.'); git('-C', work, 'commit', '--quiet', '-m', 'x'); git('clone', '--quiet', '--bare', work, join(dir, 'git', `${name}.git`));
    return git('-C', work, 'rev-parse', 'HEAD');
  };
  const head = repository('tenants', { 'tenants/mv-acme.yaml': 'id: "mv-acme"\nmove: "departed"\n' });
  const good = () => ({ metadata: {}, status: { sync: { status: 'Synced', revisions: ['a'.repeat(40), head] }, health: { status: 'Healthy' }, operationState: { phase: 'Succeeded', message: 'successfully synced' } } });
  const app = (name, o) => writeFileSync(join(dir, `${name}.json`), JSON.stringify(o));
  const layout = (...sets) => writeFileSync(join(dir, 'sets'), sets.map((s) => `applicationset.argoproj.io/${s}\n`).join(''));
  const run = (command) => { const r = spawnSync('bash', ['-c', HUB, 'bash', fileURLToPath(new URL('.', import.meta.url)).replace(/\/$/, ''), command], { encoding: 'utf8', env: { ...process.env, FAKE: dir } }); return { code: r.status, out: r.stdout.trim(), err: r.stderr.trim() }; };
  const applied = (args = 'departed') => { const r = run(`if applied ${args}; then echo yes; else echo no; fi`); assert.equal(r.code, 0, r.err); return r.out; };
  layout('tenants-nonprod', 'tenants-prod', 'rehearsals');
  return { dir, good, app, run, applied, two: () => layout('products-nonprod', 'products-prod', 'tenants-nonprod', 'tenants-prod', 'rehearsals') };
}
const changed = (o, change) => { change(o); return o; };
const PENDING = {
  'an older revision': (o) => { o.status.sync.revisions = ['b'.repeat(40)]; },
  OutOfSync: (o) => { o.status.sync.status = 'OutOfSync'; },
  'not healthy': (o) => { o.status.health.status = 'Progressing'; },
  'a sync that runs': (o) => { o.status.operationState.phase = 'Running'; },
  'a sync that failed': (o) => { o.status.operationState.phase = 'Failed'; },
  'a sync that is asked for': (o) => { o.operation = { sync: {} }; },
  'being deleted': (o) => { o.metadata.deletionTimestamp = '2026-12-26T10:00:00Z'; },
  'Synced beside an error of the comparison': (o) => { o.status.conditions = [{ type: 'ComparisonError', message: 'x' }]; },
  'Synced beside an error of the spec': (o) => { o.status.conditions = [{ type: 'InvalidSpecError', message: 'x' }]; },
  'no status yet': (o) => { delete o.status; },
};

test('one hub, one Application: `applied` asks for the one, and for the word and the line in the file', (t) => {
  const h = hub(t);
  assert.equal(h.applied(), 'no'); // no Application
  h.app('tenant-mv-acme', h.good());
  assert.equal(h.applied(), 'yes');
  assert.equal(h.applied('departing'), 'no');
  assert.equal(h.applied(`departed 'oldCopy: true'`), 'no');
  for (const [what, change] of Object.entries(PENDING)) { h.app('tenant-mv-acme', changed(h.good(), change)); assert.equal(h.applied(), 'no', what); }
});

test('one hub, two Applications: `applied` is false while one of the two is pending or not there', (t) => {
  const h = hub(t); h.two();
  h.app('tenant-mv-acme', h.good());
  assert.equal(h.applied(), 'no', 'the second is not there');
  h.app(PRODUCT, h.good());
  assert.equal(h.applied(), 'yes');
  // At the placeholder there is nothing to sync, so there never was an operation.
  h.app(PRODUCT, changed(h.good(), (o) => { delete o.status.operationState; }));
  assert.equal(h.applied(), 'yes');
  for (const [what, change] of Object.entries(PENDING)) {
    h.app(PRODUCT, changed(h.good(), change)); assert.equal(h.applied(), 'no', `the product's: ${what}`);
    h.app(PRODUCT, h.good()); h.app('tenant-mv-acme', changed(h.good(), change)); assert.equal(h.applied(), 'no', `the platform's: ${what}`);
    h.app('tenant-mv-acme', h.good());
  }
  writeFileSync(join(h.dir, 'no-answer'), '');
  assert.equal(h.applied(), 'no', 'nobody knows how many there are');
});

test('one hub: `why_not` names each Application of the tenant, also the one that is not there', (t) => {
  const h = hub(t);
  h.app('tenant-mv-acme', h.good()); h.app('tenant-mv-acme--rehearsal', h.good());
  assert.match(h.run('why_not tenant-mv-acme').out, /^tenant-mv-acme: \["Synced","Healthy","Succeeded","successfully synced",\[\]\]$/);
  h.two();
  assert.match(h.run('why_not tenant-mv-acme').out, /^tenant-mv-acme: .*\ntenant-mv-acme--product: not there$/);
  h.app(PRODUCT, changed(h.good(), PENDING['Synced beside an error of the comparison']));
  assert.match(h.run('why_not tenant-mv-acme').out, /\ntenant-mv-acme--product: .*ComparisonError: x/);
  assert.doesNotMatch(h.run('why_not tenant-mv-acme--rehearsal').out, /--product/); // a rehearsal has no product
});

test('one hub: the wait for the Pods is read from the Job, and is 0 for a chart that gives none', (t) => {
  const h = hub(t);
  const job = (...args) => writeFileSync(join(h.dir, 'job.json'), JSON.stringify({ spec: { template: { spec: { containers: [{ args }] } } } }));
  job('--mode', 'out', '--pods-wait-seconds', '2700', '--stop', '7');
  assert.equal(h.run('OUT=move-mv-acme--out-7; pods_wait').out, '2700');
  job('--mode', 'out', '--stop', '7');
  assert.equal(h.run('OUT=move-mv-acme--out-7; pods_wait').out, '0');
});

test('one hub: the acceptance is watched: no product beside account, Job or carry, and the folder stays until the tenant is ready', (t) => {
  const h = hub(t);
  const ALL = 'serviceaccount/tenant-mv-acme job.batch/move-mv-acme--in-2-0 pod/carry-mv-acme--in-7'; const PVC = 'persistentvolumeclaim/move-mv-acme--in-7';
  /** Each look: Pods of the product, what is left of the runs, state. The next look begins when the state was read. */
  const watch = (...looks) => {
    writeFileSync(join(h.dir, 'looks'), looks.map((l) => `${l.join('|')}\n`).join('')); writeFileSync(join(h.dir, 'n'), '1');
    const r = h.run(`look() { head -n "$(cat "$FAKE/n")" "$FAKE/looks" | tail -n 1 | cut -d'|' -f"$1"; }
      guard() { :; }; sleep() { :; }; fail() { echo "FAIL: $*"; exit 1; }; expect_eq() { [ "$1" = "$2" ] || fail "$3: '$1'"; }
      app_pods() { look 1; }; left_of_runs() { look 2 | tr ' ' '\\n'; }
      field() { look 3; echo $(($(cat "$FAKE/n") + 1)) > "$FAKE/n"; }
      kc() { look 2 | tr ' ' '\\n' | grep '^persistent' || true; }
      watch_acceptance; echo fine`);
    return r.out || r.err;
  };
  assert.equal(watch([0, `${ALL} ${PVC}`, 'arriving'], [0, PVC, 'arriving'], [1, PVC, 'arriving'], [1, PVC, 'ready']), 'fine');
  assert.equal(watch([0, `pod/move-mv-acme--in-2-0-x ${PVC}`, 'ready']), 'fine'); // the Pod of a Job that is gone
  assert.equal(watch([0, `${ALL} ${PVC}`, 'arriving'], [0, '', 'ready']), 'fine'); // it went between two looks
  assert.match(watch([1, `serviceaccount/tenant-mv-acme ${PVC}`, 'arriving']), /^FAIL: the product runs beside serviceaccount/);
  assert.match(watch([0, 'serviceaccount/tenant-mv-acme', 'arriving']), /^FAIL: the folder of the move went before/);
  assert.match(watch([0, `pod/carry-mv-acme--in-7 ${PVC}`, 'ready']), /^FAIL: account, Jobs and the Pod carry .*carry/);
});

test('K2 to K4: only the run `out` is told how long it may wait for the Pods', () => {
  const side = new Side('a', '/none');
  for (const mode of ['out', 'rehearsal', 'in', 'pair', 'erasures']) assert.equal(side.args(mode, { more: {} }).includes('--pods-wait-seconds'), mode === 'out', mode);
});
