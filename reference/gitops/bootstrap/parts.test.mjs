// What the parts of the bootstrap send, without a cluster: `kc` and `bao_root` write their input to files. Part of
// `task release-files:check`.
import { after, test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const here = import.meta.dirname;
const tmp = mkdtempSync(join(tmpdir(), 'parts-'));
after(() => rmSync(tmp, { recursive: true, force: true }));
const yaml = (text) => execFileSync('yq', ['-p=yaml', '-o=json', '-I=0', '.'], { input: text, encoding: 'utf8' }).split('\n').filter(Boolean).map((l) => JSON.parse(l)).filter((o) => o?.kind);
let n = 0;
/** Runs bash after lib.sh and parts.sh. kubectl does nothing; the script replaces what the part asks the cluster. */
function bash(script) {
  const dir = join(tmp, String(n++)); mkdirSync(dir);
  const { CAD_PROFILE, ...env } = process.env;
  const r = spawnSync('bash', ['-c', `set -euo pipefail\nkubectl() { return 1; }\n. "${here}/versions.sh"; . "${here}/lib.sh"; . "${here}/parts.sh"\ntrap 'rc=$?; rm -rf "$WORK"; exit $rc' EXIT\n${script}`], { encoding: 'utf8', env: { ...env, OUT: dir, CAD_KEYS_DIR: dir } });
  return { ...r, dir, read: (f) => readFileSync(join(dir, f), 'utf8') };
}
const APPLY = `kc() { case "$*" in "apply -f -") cat >> "$OUT/applied"; echo '---' >> "$OUT/applied" ;; "apply -f "*) cat "\${@: -1}" >> "$OUT/applied"; echo '---' >> "$OUT/applied" ;;`;

// --- OpenBao: what a policy lets through -------------------------------------------------------------------------
const bao = bash(`bao_root() { mkdir -p "$OUT/bao"; { [ "$1" = GET ] || cat; } > "$OUT/bao/$(tr / + <<<"$2")"; case "$2" in sys/auth) echo '{"data":{"kubernetes/":{"accessor":"acc-1"}}}' ;; esac; }
gpg_key() { echo '{}'; }; curl() { echo '{"data":{"oa-userpass/":{"accessor":"acc-2"},"id":"e"}}'; }; BAO=x BAO_ROOT_TOKEN=y
bao_configure`);
assert.equal(bao.status, 0, bao.stderr);
const sent = (path) => JSON.parse(bao.read(`bao/${path.replaceAll('/', '+')}`));
const policy = (name) => sent(`sys/policies/acl/${name}`).policy;
/** The rules for who signed in: path, capabilities, allowed parameters. */
const rules = (name, { sa, ns } = {}) => {
  const list = (t) => JSON.parse(`[${t}]`);
  const text = policy(name).replace(/^\s*#.*$/gm, '').replaceAll('{{identity.entity.aliases.acc-1.metadata.service_account_name}}', sa).replaceAll('{{identity.entity.aliases.acc-1.metadata.service_account_namespace}}', ns);
  return [...text.matchAll(/path "([^"]+)"\s*\{([^{}]*(?:\{[^{}]*\}[^{}]*)?)\}/g)].map(([, path, body]) => {
    const parameters = /allowed_parameters\s*=\s*\{([^}]*)\}/.exec(body);
    return { path, capabilities: list(/capabilities\s*=\s*\[([^\]]*)\]/.exec(body)[1]).sort(),
      parameters: parameters && Object.fromEntries([...parameters[1].matchAll(/"(\w+)"\s*=\s*\[([^\]]*)\]/g)].map(([, k, v]) => [k, list(v)])) };
  });
};
/** As OpenBao does: `+` is one part of a path, a star at the end is any rest; here at most one rule may fit. */
function may(set, path) {
  const fits = set.filter((r) => new RegExp(`^${r.path.replace(/[.*+?^${}()|[\]\\]/g, '\\$&').replaceAll('\\+', '[^/]+').replace(/\\\*$/, '.*')}$`).test(path));
  assert.ok(fits.length < 2, path); return fits[0]?.capabilities.join(',') ?? 'deny';
}
test('OpenBao: the runs of a move get the table of the design (X1), each tenant its own', () => {
  assert.doesNotMatch(policy('tenant-move'), /__|null/);
  for (const [id, other] of [['acme', 'acme-move'], ['acme-move', 'acme'], ['acme', 'acm'], ['acme', 'acme-2']]) {
    const set = rules('tenant-move', { sa: `tenant-${id}` });
    assert.equal(set.length, 5);
    const table = (t) => ({ [`transit/decrypt/tenant-${t}`]: 'update', [`transit/encrypt/tenant-${t}`]: 'update', [`transit/keys/tenant-${t}--move-7`]: 'create,read,update', [`transit/decrypt/tenant-${t}--move-7`]: 'update', [`secret/data/moves/tenant-${t}`]: 'read,update' });
    for (const [path, capabilities] of Object.entries(table(id))) assert.equal(may(set, path), capabilities, path);
    for (const path of Object.keys(table(other))) assert.equal(may(set, path), 'deny', `${id}: ${path}`);
    for (const path of [`transit/keys/tenant-${id}`, `transit/export/encryption-key/tenant-${id}--move-7`, `transit/encrypt/tenant-${id}--move-7`, `transit/backup/tenant-${id}`, `secret/metadata/moves/tenant-${id}`, `secret/delete/moves/tenant-${id}`, `secret/data/moves/tenant-${id}/x`,
      `secret/data/tenants/tenant-${id}/db`, 'secret/data/platform/tenant-manager-gpg', 'sys/policies/acl/tenant-move', 'auth/kubernetes/role/tenant-move', 'sys/mounts/transit']) assert.equal(may(set, path), 'deny', path);
    assert.deepEqual(set.filter((r) => r.parameters).map((r) => [r.path, r.parameters]), [[`transit/keys/tenant-${id}--move-*`, { type: ['rsa-4096'] }]]);
  }
});
test('OpenBao: who may sign in for a move, and for how long', () => {
  assert.deepEqual(sent('auth/kubernetes/role/tenant-move'), { bound_service_account_names: ['tenant-*'], bound_service_account_namespaces: ['provisioning'], token_policies: ['tenant-move'], token_ttl: 120, token_max_ttl: 120 });
  // Nothing of the bootstrap in that namespace may have such a name, or it would be a tenant's.
  const accounts = readdirSync(join(here, 'manifests')).flatMap((f) => yaml(readFileSync(join(here, 'manifests', f), 'utf8'))).filter((o) => o.kind === 'ServiceAccount' && o.metadata.namespace === 'provisioning').map((o) => o.metadata.name).sort();
  assert.deepEqual(accounts, ['provisioner', 'shared-ca-reader']);
});
test('OpenBao: the provisioner makes and deletes the entry of a stop, and changes none', () => {
  const set = rules('provisioner');
  for (const [path, capabilities] of [['secret/data/moves/tenant-acme', 'create,read'], ['secret/metadata/moves/tenant-acme', 'delete,read'], ['secret/data/moves/tenant-acme/x', 'deny'], ['secret/data/tenants/tenant-acme/db', 'create,read,update'], ['secret/metadata/tenants/tenant-acme/db', 'delete,read'],
    ['transit/keys/tenant-acme', 'create,delete,read,update'], ['transit/keys/tenant-acme--move-7', 'create,delete,read,update'], ['transit/decrypt/tenant-acme', 'deny'], ['transit/encrypt/tenant-acme', 'deny'], ['sys/policies/acl/tenant-move', 'deny'], ['auth/kubernetes/role/tenant-move', 'deny'], ['secret/data/platform/x', 'deny']]) assert.equal(may(set, path), capabilities, path);
  // So the pair of a move, which is of another type, it can delete and not make.
  assert.deepEqual(set.filter((r) => r.parameters).map((r) => r.parameters), [{ type: ['aes256-gcm96'], deletion_allowed: [true] }]);
});
test('OpenBao: who asks for the names of the keys gets names, and nothing of a key', () => {
  const set = rules('platform-key-names');
  assert.deepEqual(set, [{ path: 'transit/keys', capabilities: ['list'], parameters: null }]);
  for (const path of ['transit/keys/tenant-acme', 'transit/export/encryption-key/tenant-acme', 'transit/decrypt/tenant-acme', 'transit/encrypt/tenant-acme', 'transit/backup/tenant-acme', 'transit/keys/tenant-acme/config', 'secret/data/tenants/tenant-acme/db', 'sys/mounts', 'sys/policies/acl/platform-key-names']) assert.equal(may(set, path), 'deny', path);
  assert.deepEqual(sent('auth/kubernetes/role/platform-key-names'), { bound_service_account_names: ['platform-key-names'], bound_service_account_namespaces: ['control-plane'], token_policies: ['platform-key-names'], token_ttl: 120, token_max_ttl: 120 });
  assert.equal(yaml(readFileSync(join(here, 'manifests/service-key.yaml'), 'utf8')).filter((o) => o.kind === 'ServiceAccount' && o.metadata.name === 'platform-key-names' && o.metadata.namespace === 'control-plane' && o.automountServiceAccountToken === false).length, 1);
});
test('OpenBao: every policy is its own file, and without an accessor nothing goes on', () => {
  for (const p of ['oa-admin', 'oa-req-oa-a', 'oa-req-oa-b', 'oa-approver', 'platform-key-names']) assert.equal(policy(p), readFileSync(join(here, `openbao/${p}.hcl`), 'utf8'));
  const r = bash(`bao_root() { [ "$1" = GET ] || cat > /dev/null; case "$2" in sys/policies/acl/tenant-move) touch "$OUT/written" ;; sys/auth) echo '{}' ;; esac; }\nwait_for() { :; }\nbao_configure`);
  assert.notEqual(r.status, 0); assert.match(r.stderr, /no accessor/); assert.equal(existsSync(join(r.dir, 'written')), false);
});

// --- the cluster -------------------------------------------------------------------------------------------------
test('the volumes take provisioner and binding from the default class; the files of a move go with their claim', () => {
  for (const [provisioner, mode] of [['k8s.io/minikube-hostpath', 'Immediate'], ['rancher.io/local-path', 'WaitForFirstConsumer']]) {
    const classes = { items: [{ provisioner: 'x', volumeBindingMode: 'Immediate', metadata: {} }, { provisioner, volumeBindingMode: mode, metadata: { annotations: { 'storageclass.kubernetes.io/is-default-class': 'true' } } }] };
    const r = bash(`${APPLY} *storageclass*) echo '${JSON.stringify(classes)}' ;; esac; }\npart_platform`);
    assert.equal(r.status, 0, r.stderr);
    assert.deepEqual(yaml(r.read('applied')).filter((o) => o.kind === 'StorageClass').map((o) => [o.metadata.name, o.provisioner, o.volumeBindingMode, o.reclaimPolicy]), [['tenant-data-retain', provisioner, mode, 'Retain'], ['move-files', provisioner, mode, 'Delete']]);
  }
  const none = bash(`${APPLY} *storageclass*) echo '{"items":[]}' ;; esac; }\npart_platform`); assert.notEqual(none.status, 0); assert.match(none.stderr, /no default StorageClass/);
});
test('the fence and the tenant chart get the same API server and the same CAs', () => {
  const r = bash(`${APPLY} esac; }\npart_fence 192.0.2.77 6443 Q0E/b+Y=; cluster_values 192.0.2.77 6443 Q0E/b+Y= > "$OUT/values"`);
  assert.equal(r.status, 0, r.stderr);
  for (const f of ['part_fence', 'cluster_values']) assert.notEqual(bash(`${APPLY} esac; }\n${f} 192.0.2.77 6443`).status, 0, `${f} without the CA of OpenBao`);
  const objects = yaml(r.read('applied')), source = ['tenant', 'product'].flatMap((f) => yaml(readFileSync(join(here, `../fence/${f}-fence.yaml`), 'utf8')));
  const [params] = objects; assert.equal(params.kind, 'ConfigMap');
  const values = JSON.parse(execFileSync('yq', ['-o=json', '.', join(r.dir, 'values')], { encoding: 'utf8' })).platform;
  assert.deepEqual(values, { apiServer: { cidr: params.data.apiServerCidr, port: Number(params.data.apiServerPort) }, sharedDatabase: { caSecret: params.data.sharedCaSecret }, openbao: { caSecret: params.data.openbaoCaSecret, caBundle: params.data.openbaoCaBundle } });
  assert.equal(params.data.apiServerCidr, '192.0.2.77/32'); assert.equal(params.data.proofs, '');
  // Nothing else has changed.
  Object.assign(source[0].data, { apiServerCidr: '192.0.2.77/32', apiServerPort: '6443', openbaoCaBundle: 'Q0E/b+Y=' }); assert.deepEqual(objects, source);
});
test('the fence is in force before the platform repository is written, and an unknown API server stops both', () => {
  const r = bash(`pf_start() { echo git >> "$OUT/order"; exit 0; }\npart_fence() { echo "fence $*" >> "$OUT/order"; }\nsecret_field() { echo platform:x; }\nbao_ca_bundle() { echo Q0E=; }\nkc() { echo '{"items":[{"endpoints":[{"addresses":["192.0.2.7"]}],"ports":[{"port":8443}]}]}'; }\npart_platform_repository`);
  assert.equal(r.read('order'), 'fence 192.0.2.7 8443 Q0E=\ngit\n');
  const none = bash(`pf_start() { touch "$OUT/order"; }\npart_fence() { touch "$OUT/order"; }\nsecret_field() { echo platform:x; }\nkc() { echo '{"items":[]}'; }\npart_platform_repository`);
  assert.notEqual(none.status, 0); assert.equal(existsSync(join(none.dir, 'order')), false);
});
test('the projects: the rights of the tenants\' namespaces first, then both projects with the keys of this cluster', () => {
  const r = bash(`${APPLY} esac; }\nKEY_ID=K1 WRITER_KEY_ID=K2 WRITER_PROD_KEY_ID=K3 EMERGENCY_KEY_ID=K4\npart_project`); assert.equal(r.status, 0, r.stderr);
  assert.doesNotMatch(r.read('applied').replace(/^\s*#.*$/gm, ''), /__/);
  const objects = yaml(r.read('applied'));
  assert.deepEqual(objects.map((o) => `${o.kind}/${o.metadata.name}`), ['ClusterRole/tenant-product-deployer', 'ClusterRole/tenant-pods-reader', 'AppProject/tenants', 'AppProject/products']);
  assert.deepEqual(objects.slice(2).map((p) => p.spec.sourceIntegrity.git.policies.map((x) => x.gpg.keys)), [[['K1']], [['K1'], ['K2', 'K4'], ['K3', 'K4']]]);
  // Without them nobody goes on: a project without its rights would hold every purge.
  const none = bash(`kc() { case "$*" in *tenant-access*) return 1 ;; *) touch "$OUT/project" ;; esac; }\nKEY_ID=1 WRITER_KEY_ID=2 WRITER_PROD_KEY_ID=3 EMERGENCY_KEY_ID=4\npart_project`);
  assert.notEqual(none.status, 0); assert.equal(existsSync(join(none.dir, 'project')), false);
});
// A living hub holds the placeholder of an earlier version, which renders nothing in every case. It is not taken.
test('the placeholder is the one of this version: kept if the registry has it, published if it has only an older one', () => {
  const chart = join(here, '../../gitops-promotion/charts/placeholder/Chart.yaml');
  const version = execFileSync('yq', ['-r', '.version', chart], { encoding: 'utf8' }).trim();
  const registry = (has) => `pf_start() { PF_PORT=1; }\nwait_for() { :; }\ncurl() { echo "\${@: -1}" >> "$OUT/asked"; case "\${@: -1}" in */manifests/${has}) printf 'docker-content-digest: sha256:there\\r\\n' ;; esac; }\nnode() { echo "\${@: -1}" > "$OUT/pushed"; [ -s "\${@: -1}" ] || return 1; printf 'sha256:new'; }\npart_placeholder; echo "$PLACEHOLDER" > "$OUT/digest"`;
  const there = bash(registry(version)); assert.equal(there.status, 0, there.stderr); assert.equal(there.read('digest'), 'sha256:there\n'); assert.equal(existsSync(join(there.dir, 'pushed')), false);
  const older = bash(registry('0.0.0-older')); assert.equal(older.status, 0, older.stderr);
  assert.equal(older.read('digest'), 'sha256:new\n'); assert.match(older.read('asked'), new RegExp(`/v2/charts/product/manifests/${version.replaceAll('.', '\\.')}\n`)); assert.ok(older.read('pushed').endsWith(`/product-${version}.tgz\n`));
  // No number of its own in the script: it follows the chart.
  assert.doesNotMatch(readFileSync(join(here, 'parts.sh'), 'utf8'), /manifests\/0\.0\.|product-0\.0\./);
});
test('the ApplicationSet of the rehearsals comes with the other four', () => {
  const r = bash(`${APPLY} esac; }\nPLACEHOLDER=sha256:0\npart_applicationsets`); assert.equal(r.status, 0, r.stderr);
  assert.deepEqual(yaml(r.read('applied')).map((o) => o.metadata.name).sort(), ['products-nonprod', 'products-prod', 'rehearsals', 'tenants-nonprod', 'tenants-prod']);
});
test('tenant-manager knows the project of the products, the placeholder, and how late a comparison has to be', () => {
  const r = bash(`hc() { printf '%s\\n' "$@" > "$OUT/helm"; }\nkc() { :; }\nPLACEHOLDER=sha256:7\npart_tenant_manager --set recovery.enabled=true`); assert.equal(r.status, 0, r.stderr);
  const args = r.read('helm').split('\n');
  for (const set of ['observer.placeholderChart=sha256:7', 'argocd.productsProject=products', 'observer.closeSettleSeconds=60', 'recovery.enabled=true']) assert.equal(args[args.indexOf(set) - 1], '--set', set);
  // More than what Argo CD may keep, and the 20 s of a release writer that has looked.
  const cm = JSON.parse(execFileSync('yq', ['-o=json', '.configs.cm', join(here, 'values/argocd.yaml')], { encoding: 'utf8' }));
  assert.ok(60 > parseInt(cm['timeout.reconciliation'], 10) + parseInt(cm['timeout.reconciliation.jitter'], 10) + 20);
  // The project and the ApplicationSets have to be there before the service that looks for them.
  for (const f of ['up.sh']) { const text = readFileSync(join(here, f), 'utf8'); const at = (w) => text.search(new RegExp(`^ *${w}$`, 'm')); assert.ok(at('part_project') > 0 && at('part_project') < at('part_applicationsets') && at('part_applicationsets') < at('part_tenant_manager')); }
});
test('a hub whose tenants still have one Application each is not switched by the bootstrap: their products would be made anew', () => {
  const hub = (sets, apps, fails = '') => bash(`kc() { case "$*" in ${fails} *applicationsets*) echo '${JSON.stringify({ items: sets.map((project) => ({ spec: { template: { spec: { project } } } })) })}' ;; *"get applications"*) echo '${JSON.stringify({ items: apps.map((project) => ({ spec: { project } })) })}' ;; *crd*) echo crd ;; esac; }\npart_layout`);
  const r = hub(['tenants', 'tenants', 'tenants'], ['tenants']); assert.notEqual(r.status, 0); assert.match(r.stderr, /reference\/gitops\/split\/README\.md/);
  for (const [sets, apps] of [[[], []], [['tenants', 'tenants', 'products', 'products'], ['tenants', 'products']], [['tenants'], []], [['gitops-promotion'], ['gitops-promotion']]]) { const ok = hub(sets, apps); assert.equal(ok.status, 0, ok.stderr); }
  assert.notEqual(hub([], [], '*applications.*|*"get applications"*) return 1 ;;').status, 0, 'a cluster that does not answer');
  assert.equal(bash('kc() { case "$*" in *crd*) ;; *) return 1 ;; esac; }\npart_layout').status, 0, 'a new cluster has no Argo CD yet');
  const up = readFileSync(join(here, 'up.sh'), 'utf8'); assert.ok(up.indexOf('\npart_layout\n') > 0 && up.indexOf('\npart_layout\n') < up.indexOf('\npart_images\n'));
});
test('how long a stop waits for the last Pod: the chart says it, or this cluster by CAD_PODS_WAIT_SECONDS', () => {
  const values = (set) => bash(`${set}\ncluster_values 192.0.2.77 6443 Q0E= > "$OUT/values"`);
  const read = (r) => JSON.parse(execFileSync('yq', ['-o=json', '.platform', join(r.dir, 'values')], { encoding: 'utf8' }));
  assert.equal(read(values('unset CAD_PODS_WAIT_SECONDS')).provisioning, undefined);
  for (const n of ['0', '120', '2700']) assert.deepEqual(read(values(`export CAD_PODS_WAIT_SECONDS=${n}`)).provisioning, { podsWaitSeconds: Number(n) });
  for (const bad of ['2701', '-1', 'two', '1e3', '"1 2"', '00120']) { const r = values(`export CAD_PODS_WAIT_SECONDS=${bad}`); assert.notEqual(r.status, 0, bad); assert.match(r.stderr, /CAD_PODS_WAIT_SECONDS/); }
});

// --- the CA of the shared server -----------------------------------------------------------------------------------
const CA = yaml(readFileSync(join(here, 'manifests/shared-ca.yaml'), 'utf8'));
test('what works in provisioning can read the copy of the certificate, and not the Secret with the key', () => {
  const rights = (ns, name) => CA.filter((o) => o.kind === 'RoleBinding' && o.subjects.some((s) => s.name === name && s.namespace === ns)).flatMap((b) => CA.find((o) => o.kind === 'Role' && o.metadata.name === b.roleRef.name && o.metadata.namespace === b.metadata.namespace).rules.flatMap((r) => [b.metadata.namespace, r.resources, r.resourceNames, r.verbs].join(' ')));
  assert.deepEqual(rights('provisioning', 'shared-ca-reader'), ['data secrets shared-ca-public get']); assert.deepEqual(rights('data', 'shared-ca-copier'), ['data secrets shared-ca get']);
  assert.deepEqual(CA.filter((o) => o.kind === 'ExternalSecret').map((o) => [o.metadata.namespace, o.spec.target.name, o.spec.data, o.spec.dataFrom]), [['data', 'shared-ca-public', [{ secretKey: 'ca.crt', remoteRef: { key: 'shared-ca', property: 'ca.crt' } }], undefined],
    ['provisioning', 'shared-ca-cert', [{ secretKey: 'ca.crt', remoteRef: { key: 'shared-ca-public', property: 'ca.crt' } }], undefined]]);
  // reference/database-releases/cluster makes and deletes objects in `data` too.
  const theirs = yaml(readFileSync(join(here, '../../database-releases/cluster/ca.yaml'), 'utf8')).map((o) => `${o.kind} ${o.metadata.namespace}/${o.metadata.name}`);
  assert.deepEqual(CA.map((o) => `${o.kind} ${o.metadata.namespace}/${o.metadata.name}`).filter((k) => theirs.includes(k)), []);
});
test('the certificate is copied in `data` first, and the part ends only when both copies are the server\'s', () => {
  const cluster = (stale) => `wait_for() { shift 2; "$@"; }\nsecret_exists() { :; }\n${APPLY} *annotate*) ;; *) echo '{}' ;; esac; }\nsecret_field() { case "$1/$2" in data/shared-ca) echo NEW ;; ${stale}) echo OLD ;; *) echo NEW ;; esac; }\npart_shared_ca`;
  const r = bash(cluster('none')); assert.equal(r.status, 0, r.stderr); assert.deepEqual(yaml(r.read('applied')), CA);
  for (const stale of ['data/shared-ca-public', 'provisioning/shared-ca-cert']) { const old = bash(cluster(stale)); assert.notEqual(old.status, 0, stale); assert.match(old.stderr, new RegExp(`does not bring ${stale}`)); }
});
test('up.sh and the rebuild bring the certificate before the first sync', () => {
  for (const f of ['up.sh', '../../platform-recovery/rebuild.sh']) { const text = readFileSync(join(here, f), 'utf8'); const at = (w) => text.search(new RegExp(`^ *${w}$`, 'm')); assert.ok(at('part_shared_ca') > 0 && at('part_shared_ca') < at('part_platform_repository'), f); }
});
