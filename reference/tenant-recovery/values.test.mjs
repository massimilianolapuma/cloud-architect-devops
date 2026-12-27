// The values that up.sh gives the platform's tenant chart: the chart has to render with them. On 2026-12-27 it did not, on the
// cluster, because the CA of OpenBao was missing.
import test from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { join } from 'node:path';

const here = import.meta.dirname, chart = join(here, '../charts/tenant');
const bash = (script) => execFileSync('bash', ['-c', `set -euo pipefail\nkubectl() { return 1; }\n. "${here}/lib.sh"\ntrap 'rm -rf "$WORK"' EXIT\n${script}`], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] });
test('the tenant chart renders with the values of this piece, for each tier, and asks OpenBao with its CA', () => {
  const values = bash('rec_values 192.0.2.9 6443 Q0E=');
  for (const tier of ['standard', 'premium']) {
    const text = execFileSync('bash', ['-c', `helm template t "${chart}" -f <(printf 'id: rec-x\\nenv: test\\ngeneration: 1\\ntier: ${tier}\\nclass: customer\\ncluster: in-cluster\\nring: standard\\nlifecycle: active\\n') -f "${chart}/values.yaml" -f - --set-string expectedId=rec-x,expectedCluster=in-cluster`], { input: values, encoding: 'utf8' });
    assert.match(text, /caBundle: Q0E=/); assert.match(text, /secretName: openbao-ca-cert/); assert.match(text, /secretName: (rec-shared-ca-cert|ca-tenant-rec-x)/);
  }
});
test('without the CA of OpenBao the values are not written', () => { assert.throws(() => bash('rec_values 192.0.2.9 6443 ""')); });
