// The proofs that share the bootstrap's Argo CD open the fence for their own Applications and close it again, also
// when they stop halfway. A false kubectl holds the ConfigMap; no cluster. Part of `task release-files:check`.
import { after, test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = fileURLToPath(new URL('../../..', import.meta.url));
const dir = mkdtempSync(join(tmpdir(), 'proofs-')); const bin = join(dir, 'bin'); mkdirSync(bin);
after(() => rmSync(dir, { recursive: true, force: true }));
const tool = (name, body) => { writeFileSync(join(bin, name), `#!/bin/bash\n${body}\n`); chmodSync(join(bin, name), 0o755); };
const STATE = join(dir, 'fence.json');
tool('podman', 'case "$*" in "machine list"*) echo "cad true" ;; "machine inspect"*) echo true ;; *) exit 1 ;; esac');
tool('minikube', 'exit 1'); tool('helm', 'exit 1');
// STOP: the first word after which every kubectl fails, as when somebody ends the script or the cluster is ill.
tool('kubectl', `[ "$1 $2" = "--context cad" ] || { [ "$1" = config ] && exit 1; exit 98; }; shift 2
case "$*" in
  "get nodes"*) [ -e "${dir}/off" ] && exit 1; exit 0 ;;
  *"get configmap tenant-fence"*) [ -e "${dir}/ill" ] && exit 1; [ -s "${STATE}" ] || { case "$*" in *ignore-not-found*) exit 0 ;; esac; exit 1; }; cat "${STATE}" ;;
  *"patch configmap tenant-fence"*) printf '%s' "\${@: -1}" > "${STATE}" ;;
  *"get application"*json*) echo '{"items":[{"metadata":{"labels":{"tenant.cad/id":"rec-acme"}}}]}' ;;
  *) echo "$*" >> "${dir}/called"; jq -r .data.proofs "${STATE}" >> "${dir}/during"; exit 1 ;;
esac`);
const fence = (proofs) => { if (proofs === null) rmSync(STATE, { force: true }); else writeFileSync(STATE, JSON.stringify({ data: { proofs } })); };
const now = () => (existsSync(STATE) ? JSON.parse(readFileSync(STATE, 'utf8')).data.proofs : null);
function run(script, args = []) {
  for (const f of ['called', 'during']) rmSync(join(dir, f), { force: true });
  const { CAD_PROFILE, ...env } = process.env;
  const r = spawnSync('bash', [...(script.endsWith('.sh') ? [join(ROOT, script)] : ['-c', script]), ...args], { cwd: ROOT, encoding: 'utf8', env: { ...env, PATH: `${bin}:${env.PATH}`, TMPDIR: dir } });
  return { ...r, said: r.stdout + r.stderr, during: existsSync(join(dir, 'during')) ? [...new Set(readFileSync(join(dir, 'during'), 'utf8').trim().split('\n'))] : [] };
}
const LIB = 'set -euo pipefail; . reference/gitops/bootstrap/lib.sh; trap cleanup EXIT;';

test('a proof opens the fence for its own beginning only, and not over another proof', () => {
  for (const was of ['', 'tenant-gp-']) { fence(was); const r = run(`${LIB} fence_open tenant-gp-`); assert.equal(r.status, 0, r.said); assert.equal(now(), 'tenant-gp-'); }
  fence('tenant-rec-'); let r = run(`${LIB} fence_open tenant-gp-`); assert.notEqual(r.status, 0); assert.match(r.said, /another proof runs/); assert.equal(now(), 'tenant-rec-');
  fence(null); r = run(`${LIB} fence_open tenant-gp-`); assert.notEqual(r.status, 0); assert.match(r.said, /not on this cluster/);
});
test('a proof closes what it opened, and no other one', () => {
  for (const [was, then] of [['tenant-gp-', ''], ['', ''], ['tenant-rec-', 'tenant-rec-'], [null, null]]) { fence(was); assert.equal(run(`${LIB} fence_close tenant-gp-`).status, 0); assert.equal(now(), then); }
  fence('tenant-gp-'); writeFileSync(join(dir, 'ill'), ''); const r = run(`${LIB} fence_close tenant-gp-`); rmSync(join(dir, 'ill'));
  assert.notEqual(r.status, 0); assert.match(r.said, /NOT CLOSED/);
});
for (const [piece, mine] of [['gitops-promotion', 'tenant-gp-'], ['tenant-recovery', 'tenant-rec-']]) {
  test(`${piece}: down.sh closes the fence although it stops halfway`, () => {
    fence(mine); const r = run(`reference/${piece}/down.sh`);
    assert.notEqual(r.status, 0); assert.deepEqual(r.during, [mine], 'open until the end, because the purge is a sync'); assert.equal(now(), '');
    writeFileSync(join(dir, 'off'), ''); const off = run(`reference/${piece}/down.sh`); rmSync(join(dir, 'off'));
    assert.equal(off.status, 0, off.said); assert.match(off.said, /not running/);
  });
  test(`${piece}: up.sh opens it before its first Application, for every name that it makes`, () => {
    const text = readFileSync(join(ROOT, `reference/${piece}/up.sh`), 'utf8');
    const first = piece === 'tenant-recovery' ? 'manifests/argocd.yaml' : 'appset.sh';
    assert.ok(text.indexOf('fence_open "$FENCE"') > 0 && text.indexOf('fence_open "$FENCE"') < text.indexOf(first));
    assert.match(readFileSync(join(ROOT, `reference/${piece}/lib.sh`), 'utf8'), new RegExp(`^FENCE=${mine} `, 'm'));
  });
}
test('tenant-recovery: after a down.sh that stopped halfway, the next one opens the fence again for its purge', () => {
  fence(''); assert.deepEqual(run('reference/tenant-recovery/down.sh').during.slice(-1), ['tenant-rec-']); assert.equal(now(), '');
});
test('every ApplicationSet of the pieces is of the fence, of a proof that opens it, or makes no Application tenant-*', () => {
  const files = execFileSync('git', ['grep', '-l', '-E', '^kind: ApplicationSet', '--', 'reference'], { cwd: ROOT, encoding: 'utf8' }).trim().split('\n').sort();
  const names = Object.fromEntries(files.map((f) => [f, execFileSync('yq', ['-r', 'select(.kind == "ApplicationSet") | .spec.template.metadata.name', join(ROOT, f)], { encoding: 'utf8' }).trim()]));
  assert.deepEqual(names, {
    'reference/gitops-promotion/manifests/applicationset.yaml': 'tenant-{{ .id }}', 'reference/gitops/applicationset.yaml': 'tenant-{{ .id }}', 'reference/gitops/products-applicationset.yaml': 'tenant-{{ .id }}--product', 'reference/gitops/rehearsals.yaml': 'tenant-{{ .id }}--rehearsal',
    'reference/tenant-recovery/manifests/argocd.yaml': 'tenant-{{ .id }}', 'reference/tenant-releases/manifests/applicationset.yaml': names['reference/tenant-releases/manifests/applicationset.yaml'],
  });
  assert.doesNotMatch(names['reference/tenant-releases/manifests/applicationset.yaml'], /^tenant-/);
});
