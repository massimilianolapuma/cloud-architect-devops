// Which cluster the scripts reach: cad, or cad-b for the proof of the provider migration, and no other one ever.
// Part of `task infra:check`. False tools come first on the PATH and write down how they were called.
import { after, test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = fileURLToPath(new URL('../..', import.meta.url));
const tmp = mkdtempSync(join(tmpdir(), 'which-'));
after(() => rmSync(tmp, { recursive: true, force: true }));
const bin = join(tmp, 'bin'); mkdirSync(bin);
const CALLED = join(tmp, 'called');
const tool = (name, body = 'exit 0') => { writeFileSync(join(bin, name), `#!/bin/sh\necho "${name} $*" >> "${CALLED}"\n${body}\n`); chmodSync(join(bin, name), 0o755); };
const FLAGS = '{"spec":{"containers":[{"command":["--audit-policy-file=/etc/ssl/certs/cad-audit-policy.yaml","--audit-log-path=-"]}]}}';
tool('kubectl', `case "$*" in *current-context*) echo dol-lab-aks ;; *kube-apiserver*) echo '${FLAGS}' ;; esac`);
tool('helm'); tool('minikube', 'case "$*" in *status*) echo Nonexistent ;; esac');
tool('podman', 'case "$*" in "machine list"*) echo "cad true" ;; "machine inspect"*) echo true ;; *"container exists"*) exit 1 ;; esac');
function run(script, vars = {}) {
  rmSync(CALLED, { force: true });
  const { CAD_PROFILE, CAD_MIGRATION_PROOF, ...env } = process.env;
  const r = spawnSync('bash', ['-c', script], { cwd: ROOT, encoding: 'utf8', env: { ...env, PATH: `${bin}:${env.PATH}`, ...vars } });
  return { ...r, calls: existsSync(CALLED) ? readFileSync(CALLED, 'utf8').trim().split('\n') : [] };
}
const PROOF = { CAD_PROFILE: 'cad-b', CAD_MIGRATION_PROOF: 'yes' };
const SOURCED = '. reference/gitops/bootstrap/lib.sh';

test('every other profile, and cad-b without the word of the proof, is refused before the first command', () => {
  const scripts = ['reference/testbed/profile.sh', 'reference/testbed/down.sh', 'reference/gitops/bootstrap/up.sh', 'reference/gitops/bootstrap/check.sh', 'reference/platform-recovery/up.sh', 'reference/platform-recovery/rebuild.sh x 2',
    'reference/tenant-recovery/up.sh', 'reference/gitops-promotion/down.sh', 'reference/control-plane/check.sh', 'reference/control-plane/provisioning/test-cluster.sh'].map((s) => `bash ${s}`);
  for (const script of [SOURCED, ...scripts]) for (const vars of [{ CAD_PROFILE: 'cad-b' }, { CAD_PROFILE: 'cad-b', CAD_MIGRATION_PROOF: 'true' },
    ...['minikube', 'dol-lab-aks', 'cad ', 'CAD', 'cad-b cad', '--context=cad'].map((p) => ({ CAD_PROFILE: p, CAD_MIGRATION_PROOF: 'yes' }))]) {
    const r = run(script, vars);
    assert.equal(r.status, 2, `${script} ${JSON.stringify(vars)}: ${r.stderr}`);
    assert.match(r.stderr, /^refused: .*Nothing was started/m); assert.deepEqual(r.calls, []);
  }
  for (const c of ['dol-lab-aks', 'minikube']) { const r = run(`bash reference/platform-recovery/read-cluster.sh ${c}`); assert.equal(r.status, 2); assert.deepEqual(r.calls, []); }
});
test('the helpers name the profile: cad when nothing is said, cad-b for the proof', () => {
  for (const [vars, name] of [[{}, 'cad'], [{ CAD_PROFILE: '' }, 'cad'], [{ CAD_PROFILE: 'cad' }, 'cad'], [PROOF, 'cad-b']]) {
    const r = run(`${SOURCED}; kc get x; hc list; mk status; echo "$MACHINE"`, vars);
    assert.deepEqual(r.calls, ['kubectl config current-context', `kubectl --context ${name} get x`, `helm --kube-context ${name} list`, `minikube -p ${name} status`]);
    assert.match(r.stdout, /^cad$/m);
  }
});
test('profile.sh makes the profile that was asked for; the arguments for cad are those of before', () => {
  const starts = (vars) => { const r = run('bash reference/testbed/profile.sh', vars); assert.equal(r.status, 0, r.stderr); return r.calls.filter((c) => c.includes(' start ')); };
  const AUDIT = ' --extra-config=apiserver.audit-policy-file=/etc/ssl/certs/cad-audit-policy.yaml --extra-config=apiserver.audit-log-path=-';
  const start = (name) => `minikube -p ${name} start --driver=podman --container-runtime=containerd --cni=calico --memory=6g --cpus=4 --wait=all --wait-timeout=10m`;
  const same = { CAD_NODE_MEMORY: '6g', CAD_NODE_CPUS: '4', CAD_POD_CIDR: '10.244.0.0/16', CAD_SERVICE_CIDR: '10.96.0.0/12', CAD_STORAGE_ADDON: 'storage-provisioner' };
  for (const vars of [{}, same]) assert.deepEqual(starts(vars), [start('cad'), start('cad') + AUDIT]);
  // Both starts carry them: a second start with --extra-config may replace what the first one was given.
  const more = ' --extra-config=kubeadm.pod-network-cidr=10.245.0.0/16 --service-cluster-ip-range=10.112.0.0/12 --addons=storage-provisioner-rancher';
  assert.deepEqual(starts({ ...PROOF, CAD_POD_CIDR: '10.245.0.0/16', CAD_SERVICE_CIDR: '10.112.0.0/12', CAD_STORAGE_ADDON: 'storage-provisioner-rancher' }), [start('cad-b') + more, start('cad-b') + more + AUDIT]);
});
test('testbed:down deletes one profile, and the containers of the smoke test only with cad', () => {
  const deleted = (vars) => { const r = run('bash reference/testbed/down.sh', vars); assert.equal(r.status, 0, r.stderr); return r.calls.filter((c) => /delete|cad-smoke/.test(c)); };
  assert.deepEqual(deleted({}), ['podman --connection cad ps -aq --filter name=^cad-smoke-', 'minikube -p cad delete']);
  assert.deepEqual(deleted(PROOF), ['minikube -p cad-b delete']);
});

// --- every script ------------------------------------------------------------------------------------------------
const files = execFileSync('git', ['ls-files', '--cached', '--others', '--exclude-standard', 'reference', 'tools', 'Taskfile.yml'], { cwd: ROOT, encoding: 'utf8' }).split('\n').filter((f) => /\.sh$|^Taskfile\.yml$/.test(f) && existsSync(join(ROOT, f)));
// One command per entry: comments out, continued lines joined.
const lines = (f) => readFileSync(join(ROOT, f), 'utf8').replace(/^\s*(#|desc:|echo "the profile cad-b is still).*$/gm, '').replace(/\\\n\s*/g, ' ').split('\n');
const NAMED = String.raw`"?\$\{?(?:CTX|PROFILE)\}?"?`;
const OK = {
  kubectl: new RegExp(String.raw`^kubectl (--context ${NAMED} |config (current-context|view --context ${NAMED} |use-context "\$(ORIG_CTX|orig)"))`),
  helm: new RegExp(String.raw`^helm ((template|lint|package|pull|registry) |.*--kube-context ${NAMED}( |$))`),
  minikube: new RegExp(String.raw`^minikube -p ${NAMED} `),
};
const bad = (line) => [...line.matchAll(/(?<=(?:^|[;|&({!`]|\$\(|\b(?:then|do|else|exec|if|until|while)|\b[A-Z_]+=\S*)\s*)(kubectl|helm|minikube) .*/g)].filter(([c, t]) => !OK[t].test(c.split(/[|;)]/)[0].trimEnd() + ' ')).map(([c]) => c);
test('every kubectl, helm and minikube of every script names its cluster', () => {
  assert.ok(files.length > 60, `${files.length} files`);
  assert.deepEqual(files.flatMap((f) => lines(f).flatMap(bad).map((c) => `${f}: ${c}`)), []);
  for (const wrong of ['kubectl get pods', 'x="$(kubectl -n a get pods)"', 'kubectl --context dol-lab-aks get x', 'helm upgrade x', 'minikube delete', 'A=b minikube delete -p cad', 'kubectl config use-context minikube', '  if kubectl get x; then'])
    assert.equal(bad(wrong).length, 1, wrong);
});
test('the name comes from which-profile.sh, or is cad', () => {
  const set = files.flatMap((f) => lines(f).flatMap((l) => [...l.matchAll(/(?:^|[;\s])(?:export )?(CTX|PROFILE|MACHINE|CAD_PROFILE)=(\S*)/g)].map(([, k, v]) => `${k}=${v}`)));
  assert.deepEqual([...new Set(set)].sort(), ['CAD_PROFILE="$CLUSTER_NAME"', 'CAD_PROFILE="$PROFILE"', 'CAD_PROFILE="${1:?usage:', 'CTX="$PROFILE"', 'CTX="cad"', 'MACHINE="cad"', 'PROFILE="${CAD_PROFILE:-cad}"', 'PROFILE="cad"'].sort());
});
// Without CONTAINER_CONNECTION minikube asks the default machine, and a living profile reads as one that is not running.
// A file is read as it runs: each file that it sources stands in its place, found by the comment for shellcheck above it.
const asRun = (f, seen = []) => seen.includes(f) ? [] : readFileSync(join(ROOT, f), 'utf8').replace(/# shellcheck (?:source-path=SCRIPTDIR )?source=(\S+)\n\s*\. .*/g, '@source $1')
  .split('\n').filter((l) => !/^\s*#/.test(l)).flatMap((l) => { const m = l.match(/^\s*@source (\S+)/); return m ? asRun([join(f, '..', m[1]), m[1]].find((x) => existsSync(join(ROOT, x))), [...seen, f]) : [l]; });
// What stands in a function runs only when it is called: one of a single line is passed over, one of several until its "}".
const outside = (ls) => { let inside = false; return ls.filter((l) => { if (inside) { inside = l !== '}'; return false; } const f = /^[\w-]+\(\) *[{(]/.test(l); inside = f && !/[})]\s*(?:#.*)?$/.test(l); return !f; }); };
const names = (l) => /(?:^|[\s;(])(?:require_machine(?:\s|$)|(?:export )?CONTAINER_CONNECTION=)/.test(l);
const asks = (l) => /(?:^|[\s;|&({!`])(?:mk|minikube) \S/.test(l) && !/^\s*echo /.test(l);
const early = (all) => { const ls = outside(all); const at = ls.findIndex(asks); return at >= 0 && !ls.slice(0, at + 1).some(names); };
test('a script names the machine before it asks minikube anything', () => {
  const run = files.filter((f) => f.endsWith('.sh'));
  assert.ok(run.filter((f) => outside(asRun(f)).some(asks)).length > 10);
  assert.deepEqual(run.filter((f) => early(asRun(f))), []);
  assert.ok(early(['if ! mk status; then exit 0; fi', 'require_machine x']));
  assert.ok(early(['f() {', '  require_machine x', '}', 'mk status']));
  assert.ok(!early(['require_machine x', 'mk status']));
});
