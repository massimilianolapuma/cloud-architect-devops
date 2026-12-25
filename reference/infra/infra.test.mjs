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

// The real script, with a false profile.sh whose fixed values are read from the real one.
const testbed = join(root, 'reference/testbed');
mkdirSync(testbed, { recursive: true });
const real = readFileSync(new URL('../testbed/profile.sh', import.meta.url), 'utf8');
writeFileSync(join(testbed, 'profile.sh'), `${real.split('\n').filter((l) => /^(PROFILE|NODE_MEMORY|NODE_CPUS)=/.test(l)).join('\n')}\necho started >> "${root}/started"\n`);
const facts = join(root, 'facts.json');
const CAD = { CLUSTER_NAME: 'cad', CLUSTER_CPUS: '4', CLUSTER_MEMORY: '6g', CLUSTER_POD_CIDR: '10.244.0.0/16', CLUSTER_SERVICE_CIDR: '10.96.0.0/12', CLUSTER_STORAGE_ADDON: 'storage-provisioner', FACTS_FILE: facts };
const cluster = (more) => { rmSync(join(root, 'started'), { force: true }); rmSync(facts, { force: true }); return run('bash', ['modules/local/cluster.sh'], { ...CAD, ...more }); };

test('I5 the script refuses what profile.sh cannot make, before anything starts', () => {
  for (const over of [{ CLUSTER_NAME: 'cad-b' }, { CLUSTER_NAME: 'minikube' }, { CLUSTER_MEMORY: '8g' }, { CLUSTER_CPUS: '2' }, { CLUSTER_POD_CIDR: '10.245.0.0/16' }, { CLUSTER_SERVICE_CIDR: '10.112.0.0/12' }, { CLUSTER_STORAGE_ADDON: 'storage-provisioner-rancher' }]) {
    const r = cluster(over);
    assert.notEqual(r.status, 0, JSON.stringify(over));
    assert.match(r.stderr, /refused: .* nothing was started/);
    assert.equal(existsSync(join(root, 'started')), false);
  }
});
test('I5 it starts the profile, and reads the API server and the default storage class with the context named', () => {
  const answer = (slices, classes) => tool('kubectl', `[ "$1 $2" = "--context cad" ] || exit 98\ncase "$*" in *endpointslices*) echo '${JSON.stringify(slices)}' ;; *storageclass*) echo '${JSON.stringify(classes)}' ;; esac`);
  const slices = { items: [{ endpoints: [{ addresses: ['192.0.2.9'] }], ports: [{ port: 8443 }] }] };
  const cls = (provisioner, main) => ({ provisioner, metadata: { annotations: { 'storageclass.kubernetes.io/is-default-class': String(main) } } });
  answer(slices, { items: [cls('other', false), cls('k8s.io/minikube-hostpath', true)] });
  good(cluster());
  assert.ok(existsSync(join(root, 'started')));
  assert.deepEqual(JSON.parse(readFileSync(facts, 'utf8')), { kube_context: 'cad', api_server: { address: '192.0.2.9', port: 8443 }, storage_provisioner: 'k8s.io/minikube-hostpath' });
  for (const [s, c] of [[{ items: [] }, { items: [cls('x', true)] }], [slices, { items: [cls('x', false)] }]]) {
    answer(s, c);
    assert.notEqual(cluster().status, 0);
    assert.equal(existsSync(facts), false);
  }
});
test('no test called minikube, podman or kubectl', () => assert.equal(existsSync(join(root, 'called')), false));
