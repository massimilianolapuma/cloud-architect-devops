// Checks I1 to I5 of `task infra:check`: the interface of the infrastructure, without a cluster. OpenTofu runs
// for real on a copy of this folder; a script stands in for the cluster. No provider is downloaded.
import { after, test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { chmodSync, cpSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseTarget } from './target.mjs';

const root = mkdtempSync(join(tmpdir(), 'infra-'));
after(() => rmSync(root, { recursive: true, force: true }));
const HERE = fileURLToPath(new URL('.', import.meta.url));
const infra = join(root, 'reference/infra');
cpSync(HERE, infra, { recursive: true, filter: (p) => !/\.terraform|\.tfstate|target\.json|facts\.json/.test(p) });

// No test may reach a real cluster: false tools come first on the PATH, and leave a mark when they are called.
const bin = join(root, 'bin');
mkdirSync(bin);
const tool = (name, body) => { writeFileSync(join(bin, name), `#!/bin/sh\n${body}\n`); chmodSync(join(bin, name), 0o755); };
for (const t of ['minikube', 'podman', 'kubectl']) tool(t, `echo "${t} $*" >> "${root}/called"; exit 97`);
const env = { ...process.env, PATH: `${bin}:${process.env.PATH}`, TF_IN_AUTOMATION: '1', TF_CLI_ARGS: '' };
const run = (cmd, args, more = {}) => spawnSync(cmd, args, { encoding: 'utf8', cwd: infra, env: { ...env, ...more } });
const good = (r) => { assert.equal(r.status, 0, r.stdout + r.stderr); return r.stdout; };
const TARGETS = readdirSync(join(infra, 'targets'));
const standIn = `-var=cluster_script=${join(infra, 'testdata/stand-in.sh')}`;
const apply = (t, more) => run('bash', ['apply.sh', t, '-auto-approve', standIn], more);
const file = (t, name) => join(infra, 'targets', t, name);

test('I1 every folder is formatted and valid, and asks for no provider', () => {
  good(run('tofu', ['fmt', '-check', '-recursive', '.']));
  for (const dir of ['modules/local', ...TARGETS.map((t) => `targets/${t}`)]) {
    good(run('tofu', [`-chdir=${dir}`, 'init', '-backend=false', '-input=false']));
    good(run('tofu', [`-chdir=${dir}`, 'validate']));
    assert.equal(existsSync(join(infra, dir, '.terraform/providers')), false, dir);
  }
});
test('I2 the module, with a mock: tofu test', () => {
  assert.match(good(run('tofu', ['-chdir=modules/local', 'test'])), /0 failed/);
});
test('I3 both targets give the same fields and other values, and a second apply changes nothing', () => {
  const [a, b] = ['site-a', 'site-b'].map((t) => { good(apply(t)); return parseTarget(readFileSync(file(t, 'target.json'), 'utf8'), t); });
  const shape = (o) => Object.entries(o).map(([k, v]) => (typeof v === 'object' ? [k, shape(v)] : k));
  assert.deepEqual(shape(a), shape(b));
  for (const k of ['provider', 'kube_context', 'storage_provisioner']) assert.notEqual(a[k], b[k], k);
  assert.notEqual(a.api_server.address, b.api_server.address);
  assert.deepEqual([a.kube_context, b.kube_context], ['cad', 'cad-b']);
  assert.match(good(apply('site-a')), /No changes/);
  assert.equal(readFileSync(file('site-a', 'facts.json.calls'), 'utf8'), 'cad 4 6g 10.244.0.0/16 10.96.0.0/12 storage-provisioner\n');
  // The two folders differ in the values of the module only.
  assert.equal(readFileSync(file('site-a', 'interface.tf'), 'utf8'), readFileSync(file('site-b', 'interface.tf'), 'utf8'));
});
test('I3 facts of another cluster stop the apply, and no target.json is left', () => {
  rmSync(file('site-b', 'terraform.tfstate'), { force: true });
  const r = apply('site-b', { STAND_IN_CONTEXT: 'cad' });
  assert.notEqual(r.status, 0);
  assert.match(r.stdout + r.stderr, /facts are of the cluster cad/);
  assert.equal(existsSync(file('site-b', 'target.json')), false);
});
test('I4 target.json: the four fields, and not the file of another target', () => {
  const t = { provider: 'site-a', kube_context: 'cad', api_server: { address: '192.0.2.3', port: 8443 }, storage_provisioner: 'x/y' };
  const parse = (over, provider) => () => parseTarget(JSON.stringify({ ...t, ...over }), provider);
  assert.deepEqual(parse({}, 'site-a')(), t); // control
  assert.throws(parse({}, 'site-b'), /of site-a, not of site-b/);
  for (const [over, why] of [[{ provider: undefined }, /provider/], [{ provider: '../x' }, /provider/], [{ kube_context: '' }, /kube_context/], [{ api_server: { address: 'x' } }, /api_server/], [{ api_server: { address: 'x', port: 'y' } }, /api_server/], [{ storage_provisioner: null }, /storage/], [{ cloud: 'z' }, /unknown field cloud/]]) assert.throws(parse(over), why);
});

// The real cluster.sh and which-profile.sh, with a false profile.sh that writes down what it was handed.
const testbed = join(root, 'reference/testbed');
mkdirSync(testbed, { recursive: true });
cpSync(fileURLToPath(new URL('../testbed/which-profile.sh', import.meta.url)), join(testbed, 'which-profile.sh'));
writeFileSync(join(testbed, 'profile.sh'), `echo "$CAD_PROFILE $CAD_NODE_CPUS $CAD_NODE_MEMORY $CAD_POD_CIDR $CAD_SERVICE_CIDR $CAD_STORAGE_ADDON" > "${root}/started"\n`);
const facts = join(root, 'facts.json');
const A = { CLUSTER_NAME: 'cad', CLUSTER_CPUS: '4', CLUSTER_MEMORY: '6g', CLUSTER_POD_CIDR: '10.244.0.0/16', CLUSTER_SERVICE_CIDR: '10.96.0.0/12', CLUSTER_STORAGE_ADDON: 'storage-provisioner', FACTS_FILE: facts, CAD_MIGRATION_PROOF: '' };
const B = { ...A, CLUSTER_NAME: 'cad-b', CLUSTER_POD_CIDR: '10.245.0.0/16', CLUSTER_SERVICE_CIDR: '10.112.0.0/12', CLUSTER_STORAGE_ADDON: 'storage-provisioner-rancher', CAD_MIGRATION_PROOF: 'yes' };
const cluster = (vars) => { rmSync(join(root, 'started'), { force: true }); rmSync(facts, { force: true }); return run('bash', ['modules/local/cluster.sh'], vars); };
const cls = (provisioner, main) => ({ provisioner, metadata: { annotations: { 'storageclass.kubernetes.io/is-default-class': String(main) } } });
// A cluster that answers for the context <name>, and for no other.
const answers = (name, { slices = { items: [{ endpoints: [{ addresses: ['192.0.2.9'] }], ports: [{ port: 8443 }] }] }, classes = [cls('other', false), cls('k8s.io/minikube-hostpath', true)], services, pods }) => tool('kubectl', `[ "$1 $2" = "--context ${name}" ] || exit 98
case "$*" in
  *endpointslices*) echo '${JSON.stringify(slices)}' ;; *storageclass*) echo '${JSON.stringify({ items: classes })}' ;;
  *kube-apiserver-${name}*) echo '${JSON.stringify({ spec: { containers: [{ command: ['kube-apiserver', `--service-cluster-ip-range=${services}`] }] } })}' ;;
  *ippools*) echo '${JSON.stringify({ items: [{ spec: { cidr: pods } }] })}' ;; *) exit 98 ;;
esac`);
const IN_A = { services: '10.96.0.0/12', pods: '10.244.0.0/16' };

test('I5 every name but cad, and cad-b without the word of the proof, is refused before anything starts', () => {
  for (const vars of [{ ...B, CAD_MIGRATION_PROOF: '' }, { ...B, CAD_MIGRATION_PROOF: 'no' }, ...['minikube', 'dol-lab-aks', 'cad-c', 'cad cad-b'].map((n) => ({ ...B, CLUSTER_NAME: n }))]) {
    const r = cluster(vars);
    assert.notEqual(r.status, 0, JSON.stringify(vars));
    assert.match(r.stderr, /refused: .* Nothing was started/);
    assert.equal(existsSync(join(root, 'started')), false);
  }
});
test('I5 each target reaches profile.sh with its values, and the facts are read with the context named', () => {
  answers('cad', IN_A); good(cluster(A));
  assert.equal(readFileSync(join(root, 'started'), 'utf8'), 'cad 4 6g 10.244.0.0/16 10.96.0.0/12 storage-provisioner\n');
  assert.deepEqual(JSON.parse(readFileSync(facts, 'utf8')), { kube_context: 'cad', api_server: { address: '192.0.2.9', port: 8443 }, storage_provisioner: 'k8s.io/minikube-hostpath' });
  answers('cad-b', { services: '10.112.0.0/12', pods: '10.245.0.0/16', classes: [cls('rancher.io/local-path', true)] }); good(cluster(B));
  assert.equal(readFileSync(join(root, 'started'), 'utf8'), 'cad-b 4 6g 10.245.0.0/16 10.112.0.0/12 storage-provisioner-rancher\n');
  assert.equal(JSON.parse(readFileSync(facts, 'utf8')).storage_provisioner, 'rancher.io/local-path');
});
test('I5 a cluster with other ranges, without an API server, or without one default storage class gives no facts', () => {
  for (const over of [{ services: '10.112.0.0/12' }, { pods: '10.245.0.0/16' }, { slices: { items: [] } }, { classes: [cls('x', false)] }, { classes: [cls('x', true), cls('y', true)] }]) {
    answers('cad', { ...IN_A, ...over });
    assert.notEqual(cluster(A).status, 0, JSON.stringify(over));
    assert.equal(existsSync(facts), false);
  }
});
test('no test called minikube, podman or kubectl', () => assert.equal(existsSync(join(root, 'called')), false));
