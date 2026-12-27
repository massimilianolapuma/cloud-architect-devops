// The parts of restore.sh that decide something about the logins of the releases (ADR 0014), with the database replaced.
import test from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { readFileSync } from 'node:fs';

const text = readFileSync(new URL('restore.sh', import.meta.url), 'utf8');
const part = (name) => new RegExp(`^${name}\\(\\) \\{[^]*?^\\}`, 'm').exec(text)?.[0] ?? assert.fail(`no function ${name}`);
/** Runs it; the servers answer from `answers`, in order, and everything that they are asked is printed. */
function run({ owned = '0', databases = 'tenant_acme__damaged_inc41\ntenant_acme__damaged_inc42' } = {}) {
  return spawnSync('bash', ['-c', `set -euo pipefail
DB=tenant_acme DAMAGED=tenant_acme__damaged_inc42; fail() { echo "FAIL: $*"; exit 1; }
sql() { local q; q="$(cat)"; echo "sql $* <- $q" >&2; printf '%s\\n' "$DATABASES"; }
admin() { local q; q="$(cat)"; echo "admin $* <- $q" >&2; case "$q" in *"count(*)"*) echo "$OWNED" ;; esac; }
${part('take_release_rights')}
take_release_rights rec-data shared; echo done`], { encoding: 'utf8', env: { ...process.env, OWNED: owned, DATABASES: databases } });
}
test('step 9 takes the rights of the releases\' logins out of every damaged database of the tenant, and out of no other', () => {
  const r = run(); assert.equal(r.status, 0, r.stdout + r.stderr);
  const asked = r.stderr.split(/^(?=sql |admin )/m);
  assert.match(asked[0], /^sql rec-data shared postgres <- .*datname ~ '\^tenant_acme__damaged_inc\[0-9\]\+\$'/s);
  const dropped = asked.filter((a) => a.includes('DROP OWNED BY'));
  assert.deepEqual(dropped.map((a) => a.split(' ')[3]), ['tenant_acme__damaged_inc41', 'tenant_acme__damaged_inc42']); // never in the living one
  for (const d of dropped) assert.match(d, /format\('DROP OWNED BY %I', rolname\).*rolname ~ '\^tenant_acme__r_\[0-9\]\+_\[0-9\]\+\$' \\gexec/s);
});
test('a login that owns something stops the step before anything is dropped: DROP OWNED would delete it', () => {
  const r = run({ owned: '1' });
  assert.equal(r.status, 1); assert.match(r.stdout, /^FAIL: .*owns/); assert.doesNotMatch(r.stderr, /DROP OWNED/);
});
test('a list of databases without the damaged one was not read right: it is not nothing to do', () => {
  for (const databases of ['', 'tenant_acme__damaged_inc41']) { const r = run({ databases }); assert.equal(r.status, 1, databases); assert.match(r.stdout, /^FAIL: .*tenant_acme__damaged_inc42/); }
});
test('step 9 does it while the damaged database is the administrator\'s, and not on the way back', () => {
  const nine = part('step_9'), at = (s) => { const i = nine.indexOf(s); assert.ok(i > 0, s); return i; };
  assert.ok(at('RESULT="the name opens: damaged') < at('take_release_rights')); assert.ok(at('OWNER TO postgres') < at('take_release_rights')); assert.ok(at('take_release_rights') < at('RESULT="the name opens: restored'));
});
