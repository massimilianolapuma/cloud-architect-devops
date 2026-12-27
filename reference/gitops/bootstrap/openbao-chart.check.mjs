// What the Helm chart of OpenBao renders with values/openbao.yaml. Part of `task charts:check`, which may download the chart.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const here = import.meta.dirname; const NAME = 'openbao.openbao.svc.cluster.local';
test('OpenBao listens with TLS only, takes a new certificate by itself, and its chart leaves no check out', () => {
  const chart = join(tmpdir(), `cad-openbao-chart-${/^OPENBAO_CHART_VERSION="(.*)"/m.exec(readFileSync(join(here, 'versions.sh'), 'utf8'))[1]}`);
  if (!existsSync(join(chart, 'openbao/Chart.yaml'))) { rmSync(chart, { recursive: true, force: true }); execFileSync('bash', ['-c', `. "${here}/versions.sh"; helm pull openbao --repo "$OPENBAO_CHART_REPO" --version "$OPENBAO_CHART_VERSION" --untar --untardir "${chart}"`]); }
  for (const [seal, more] of [['static', ''], ['shares', ''], ['static', 'root']]) {
    const values = execFileSync('bash', ['-c', `set -euo pipefail; . "${here}/versions.sh"; . "${here}/lib.sh"; . "${here}/parts.sh"; trap 'rm -rf "$WORK"' EXIT; echo ${seal} > "$WORK/seal"; echo id > "$WORK/key-id"; bao_values "$WORK" ${more}`], { encoding: 'utf8' });
    const objects = execFileSync('bash', ['-c', `helm template openbao "${chart}/openbao" -n openbao --skip-tests -f - | yq -o=json -I=0 .`], { encoding: 'utf8', input: values }).split('\n').filter(Boolean).map((l) => JSON.parse(l)).filter(Boolean);
    const text = JSON.stringify(objects); assert.doesNotMatch(text, /skip.?(tls.?)?verify|tls_disable\s*=\s*(1|true)|http:\/\//i, `${seal} ${more}`);
    const config = objects.find((o) => o.kind === 'ConfigMap' && Object.keys(o.data).some((k) => k.endsWith('.hcl'))).data; const hcl = Object.values(config).join('\n');
    const listeners = [...hcl.matchAll(/listener "tcp" \{([^}]*)\}/g)].map((m) => m[1]); assert.equal(listeners.length, more ? 2 : 1);
    for (const l of listeners) for (const want of [/tls_cert_file\s*=\s*"\/tls\/tls\.crt"/, /tls_key_file\s*=\s*"\/tls\/tls\.key"/, /tls_auto_reload\s*=\s*true/]) assert.match(l, want);
    const pod = objects.find((o) => o.kind === 'StatefulSet').spec.template.spec; const c = pod.containers[0]; const env = Object.fromEntries(c.env.map((e) => [e.name, e.value]));
    assert.deepEqual([env.BAO_ADDR, env.BAO_CACERT, env.BAO_TLS_SERVER_NAME], ['https://127.0.0.1:8200', '/openbao-ca/ca.crt', NAME]);
    assert.deepEqual(c.readinessProbe.httpGet, { path: '/v1/sys/health', port: 8200, scheme: 'HTTPS' });
    const mounts = Object.fromEntries(c.volumeMounts.map((m) => [m.name, m])); const volume = (name) => pod.volumes.find((v) => v.name === name).secret;
    assert.equal(volume('tls').secretName, 'openbao-tls'); assert.equal(volume('openbao-ca').secretName, 'openbao-ca-cert');
    for (const name of ['tls', 'openbao-ca']) { assert.equal(mounts[name].readOnly, true); assert.equal(mounts[name].subPath, undefined, 'a subPath never gets the new certificate'); }
  }
});
