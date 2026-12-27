// The functions of the shell scripts that decide something, with the cluster, the store and OpenBao replaced.
import test from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const here = import.meta.dirname;
/** Runs bash after lib.sh, with a TMPDIR and a folder of keys of its own. kubectl and podman fail unless replaced. */
function bash(script, { dir = mkdtempSync(join(tmpdir(), 'pr-')), before = '' } = {}) {
  mkdirSync(join(dir, 'keys'), { recursive: true });
  const r = spawnSync('bash', ['-c', `set -euo pipefail\nkubectl() { return 1; }\npodman() { return 1; }\n${before}\n. "${here}/lib.sh"\ntrap 'rc=$?; rm -rf "$WORK"; exit $rc' EXIT\n${script}`],
    { encoding: 'utf8', env: { ...process.env, TMPDIR: dir, CAD_KEYS_DIR: join(dir, 'keys') } });
  return { code: r.status, out: r.stdout.trim(), err: r.stderr, dir };
}
const folder = (dir, name, files) => { mkdirSync(join(dir, 'keys', name), { recursive: true }); for (const [f, t] of Object.entries(files)) writeFileSync(join(dir, 'keys', name, f), t); };
const tmp = () => mkdtempSync(join(tmpdir(), 'pr-'));

test('a new OpenBao removes the key folders of its own profile whose cluster is gone, and no other', () => {
  const dir = tmp();
  folder(dir, 'openbao-1', { seal: 'static', owner: 'cad old\n' }); folder(dir, 'openbao-2', { seal: 'static', owner: 'cad now\n' }); folder(dir, 'openbao-3', { seal: 'static', owner: 'cad-b old\n' });
  folder(dir, 'openbao-4', { seal: 'static' }); folder(dir, 'openbao-5', { seal: 'static', owner: 'cad old\n', keep: '' }); folder(dir, 'openbao-6', { seal: 'static', owner: 'cad\n' });
  const r = bash('kc() { case "$*" in *kube-system*) printf now ;; *annotate*) echo "$*" > "$TMPDIR/said" ;; *) return 1 ;; esac; }\nbao_keys_new static >/dev/null', { dir });
  assert.equal(r.code, 0, r.err);
  const left = readdirSync(join(dir, 'keys')).sort(), made = left.find((n) => n.endsWith('-cad')) ?? '';
  assert.deepEqual(left.filter((n) => n !== made), ['openbao-2', 'openbao-3', 'openbao-4', 'openbao-5', 'openbao-6']); assert.match(made, /^openbao-\d{8}T\d{6}Z-cad$/);
  assert.equal(readFileSync(join(dir, 'keys', made, 'owner'), 'utf8'), 'cad now\n'); assert.match(readFileSync(join(dir, 'said'), 'utf8'), new RegExp(made));
});
test('a cluster that cannot be read makes no new keys and removes none', () => {
  const dir = tmp(); folder(dir, 'openbao-1', { seal: 'static', owner: 'cad old\n' });
  assert.notEqual(bash('kc() { return 1; }\nbao_keys_new static', { dir }).code, 0); assert.deepEqual(readdirSync(join(dir, 'keys')), ['openbao-1']);
  const r = bash('wait_for() { return 0; }\nbao_install() { echo INSTALLED; }\nkc() { return 1; }\npart_openbao', { dir });
  assert.notEqual(r.code, 0); assert.match(r.err, /cannot be read/); assert.doesNotMatch(r.out, /INSTALLED/); assert.deepEqual(readdirSync(join(dir, 'keys')), ['openbao-1']);
});
const openbao = (note) => `wait_for() { return 0; }\nbao_install() { :; }\nbao_start() { BAO=x; }\nbao_open() { :; }\nbao_status() { echo true; }\nkc() { echo '{"metadata":{"annotations":${JSON.stringify(note)}}}'; }\npart_openbao`;
test('an OpenBao whose configuration did not come to its end is refused', () => {
  const dir = tmp(); folder(dir, 'openbao-1', { seal: 'static' });
  const r = bash(openbao({ 'cad.bootstrap/keys': 'openbao-1' }), { dir }); assert.notEqual(r.code, 0); assert.match(r.err, /root token may be alive/);
  assert.notEqual(bash(openbao({ 'cad.bootstrap/keys': 'openbao-1', 'cad.bootstrap/configured': 'openbao-0' }), { dir }).code, 0);
  const ok = bash(openbao({ 'cad.bootstrap/keys': 'openbao-1', 'cad.bootstrap/configured': 'openbao-1' }), { dir }); assert.equal(ok.code, 0, ok.err);
});

// logins: { <id>: { living, bao, own } }, each { '1-8': <password> }; without `bao` OpenBao has no such entry (404).
const pair = (password) => ({ username: 'u', password, host: 'h', port: '5432', dbname: 'd' });
const b64 = (o) => Object.fromEntries(Object.entries(o).map(([k, v]) => [k, Buffer.from(v).toString('base64')]));
const secrets = (ids, { bao = {}, living = {}, own = {}, opens = true, logins = {}, loginOpens = true, answer = 404 }) => `
${ids.map((i) => `printf '%s' '${JSON.stringify({ items: ['db-credentials', 'db-ca', ...Object.keys(logins[i]?.living ?? {}).map((n) => `db-${n}`)].map((name) => ({ metadata: { name } })) })}' > "$TMPDIR/names.tenant-${i}"`).join('\n')}
${Object.entries(logins).flatMap(([i, l]) => [...Object.entries(l.living ?? {}).map(([n, v]) => `printf '%s' '${JSON.stringify({ data: b64(typeof v === 'string' ? pair(v) : v) })}' > "$TMPDIR/one.tenant-${i}.db-${n}"`),
    ...Object.entries(l.own ?? {}).map(([n, v]) => `printf '%s' '${v}' > "$TMPDIR/data.tenant-${i}--r-${n}-db"`),
    ...(l.bao ? [`printf '%s' '${JSON.stringify(Object.fromEntries(Object.entries(l.bao).map(([n, v]) => [`r-${n}`, pair(v)])))}' > "$TMPDIR/logins.${i}"`] : [])]).join('\n')}
ANSWER=${answer} LOGIN_OPENS=${loginOpens ? 1 : ''}
bao_connect() { BAO=http://x; }
kc() { echo "kc $*" >> "$TMPDIR/args"; case "$*" in *exec*__r_*) cat >/dev/null; [ -n "$LOGIN_OPENS" ] && echo 1 ;; *"get secrets -o json"*) cat "$TMPDIR/names.$2" ;; *"get secret db-"*) cat "$TMPDIR/one.$2.$5" ;; *"get databaseroles"*) sed -E 's/.* tenant-([a-z]+) .*/{"spec":{"passwordSecret":{"name":"tenant-\\1--owner-db"}}}/' <<<"$*" ;; *"create token"*) echo jwt ;; *"get secrets -A"*) printf '%s' '${JSON.stringify({ items: ids.map((i) => ({ metadata: { namespace: `tenant-${i}` } })) })}' ;; *) return 1 ;; esac; }
secret_field() { local f="$TMPDIR/$1.$2"; [ -s "$f" ] && cat "$f"; }
tenant_sql() { cat >/dev/null; ${opens ? 'echo 1' : 'return 1'}; }
curl() { local url="\${!#}" id; echo "curl $*" >> "$TMPDIR/args"; case "$url" in */logins) id="\${url##*tenants/tenant-}"; id="\${id%/logins}"; case "$*" in *POST*) jq -c .data > "$TMPDIR/new"; mv "$TMPDIR/new" "$TMPDIR/logins.$id" ;; *) if [ -s "$TMPDIR/logins.$id" ]; then jq -c '{data: {data: .}}' "$TMPDIR/logins.$id"; echo 200; else printf '{"errors":[]}\\n%s\\n' "$ANSWER"; fi ;; esac ;; *login) cat >/dev/null; echo '{"auth":{"client_token":"t"}}' ;; *) id="\${url##*tenants/tenant-}"; id="\${id%/db}"; case "$*" in *POST*) jq -r .data.password > "$TMPDIR/new"; mv "$TMPDIR/new" "$TMPDIR/bao.$id" ;; *) [ -s "$TMPDIR/bao.$id" ] && jq -Rn '{data: {data: {password: input}}}' < "$TMPDIR/bao.$id" ;; esac ;; esac; }
${Object.entries(bao).map(([i, v]) => `echo '${v}' > "$TMPDIR/bao.${i}"`).join('\n')}
${Object.entries(living).map(([i, v]) => `printf '%s' '${v}' > "$TMPDIR/tenant-${i}.db-credentials"`).join('\n')}
${Object.entries(own).map(([i, v]) => `printf '%s' '${v}' > "$TMPDIR/data.tenant-${i}--owner-db"`).join('\n')}
living_secrets; echo "$LIVING_SAID"`;
test('living Secrets: what is newer is written back, and the number compared is said', () => {
  const r = bash(secrets(['a', 'b'], { bao: { a: 'old', b: 'same' }, living: { a: 'new', b: 'same' }, own: { a: 'new', b: 'same' } }));
  assert.equal(r.code, 0, r.err); assert.equal(r.out, '2 living values compared, 1 newer than OpenBao and written back, 0 left'); assert.equal(readFileSync(join(r.dir, 'bao.a'), 'utf8'), 'new\n');
});
test('living Secrets: the logins of the releases too, each by its hash; what is newer is written back beside the others', () => {
  const db = { bao: { a: 'x', b: 'y' }, living: { a: 'x', b: 'y' }, own: { a: 'x', b: 'y' } };
  const run = (logins, more = {}) => { const r = bash(secrets(['a', 'b'], { ...db, logins, ...more })); return { ...r, held: (i) => JSON.parse(readFileSync(join(r.dir, `logins.${i}`), 'utf8')), args: () => readFileSync(join(r.dir, 'args'), 'utf8') }; };
  let r = run({ a: { living: { '1-8': 'new-8', '1-9': 'same-9' }, bao: { '1-8': 'old-8', '1-9': 'same-9', '1-7': 'gone-7' }, own: { '1-8': 'new-8', '1-9': 'same-9' } } });
  assert.equal(r.code, 0, r.err); assert.equal(r.out, '4 living values compared, 1 newer than OpenBao and written back, 0 left');
  assert.deepEqual(r.held('a'), { 'r-1-8': pair('new-8'), 'r-1-9': pair('same-9'), 'r-1-7': pair('gone-7') });
  assert.match(r.args(), /exec .* tenant_a__r_1_8 tenant_a$/m); assert.doesNotMatch(r.args() + r.err, /new-8|old-8|same-9/); // no value where others see it
  r = run({ a: { living: { '1-8': 'v' }, bao: { '1-8': 'v' }, own: { '1-8': 'other' } } }); assert.equal(r.out, '3 living values compared, 0 newer than OpenBao and written back, 0 left', r.err); // equal: nothing is asked
  for (const bao of [undefined, { '1-7': 'z' }]) { // OpenBao from before the list, or from before this login
    r = run({ b: { living: { '1-8': 'v' }, bao, own: { '1-8': 'v' } } }); assert.equal(r.out, '3 living values compared, 1 newer than OpenBao and written back, 0 left', r.err); assert.deepEqual(r.held('b')['r-1-8'], pair('v'));
  }
  const one = { a: { living: { '1-8': 'new' }, bao: { '1-8': 'old' }, own: { '1-8': 'new' } } };
  for (const [why, logins, more, said] of [
    ['the login does not open', one, { loginOpens: false }, /a, login 1-8: neither value/], ['the operator has a third value', { a: { ...one.a, own: { '1-8': 'third' } } }, {}, /a, login 1-8: neither value/],
    ['the operator has none', { a: { ...one.a, own: {} } }, {}, /a, login 1-8: neither value/], ['OpenBao refuses', { a: { ...one.a, bao: undefined } }, { answer: 403 }, /a: OpenBao does not say its logins/],
    ['a living one without a password', { a: { ...one.a, living: { '1-8': pair('') } } }, {}, /a, login 1-8: its living Secret cannot be read/],
  ]) { r = run(logins, more); assert.notEqual(r.code, 0, why); assert.match(r.err, said, why); }
  r = bash(`${secrets(['a'], db).replace('living_secrets;', 'rm "$TMPDIR/names.tenant-a"; living_secrets;')}`); assert.notEqual(r.code, 0); assert.match(r.err, /a: its living logins cannot be read/);
});
test('living Secrets: nothing read is not nothing to do', () => {
  for (const [why, script, said] of [
    ['no Secret', secrets([], {}), /nothing was compared/], ['kubectl fails', `kc() { return 1; }\nliving_secrets`, /cannot be read/],
    ['both reads fail', secrets(['a'], {}), /OpenBao gives no credential/], ['the living one cannot be read', secrets(['a'], { bao: { a: 'x' } }), /its living Secret cannot be read/],
    ['neither value opens the database', secrets(['a'], { bao: { a: 'old' }, living: { a: 'new' }, own: { a: 'new' }, opens: false }), /neither value/],
    ['the database has a third value', secrets(['a'], { bao: { a: 'old' }, living: { a: 'new' }, own: { a: 'third' } }), /neither value/],
  ]) { const r = bash(script); assert.notEqual(r.code, 0, why); assert.match(r.err, said, why); }
});
test('an archive is not made where a failure would not be seen', () => {
  const r = bash('x="$(archive_make /dev/null)"; echo "made $x"'); assert.notEqual(r.code, 0); assert.match(r.err, /where a failure is not seen/);
});
// Above 64 KiB `kubectl exec` never came back when the program had ended with a part of its input unread (2026-12-27: 8 of 8).
test('the look at a dump leaves nothing of it unread, and still says when it is not whole', () => {
  const look = (restore) => bash(`kc() { while [ "$1" != -- ]; do shift; done; shift; local rc=0; PATH="$WORK/bin:$PATH" "$@" || rc=$?; [ "$(cat | wc -c | tr -d ' ')" = 0 ] || echo UNREAD >> "$WORK/unread"; return $rc; }
mkdir "$WORK/bin"; printf '#!/bin/bash\\n${restore}\\n' > "$WORK/bin/pg_restore"; chmod +x "$WORK/bin/pg_restore"; head -c 200000 /dev/zero > "$WORK/dump"; rc=0
whole_dump openbao openbao-db "$WORK/dump" >/dev/null || rc=$?; [ ! -e "$WORK/unread" ] || echo unread; echo "ended $((rc > 0))"`).out;
  assert.equal(look('head -c 100 >/dev/null; echo TABLE DATA'), 'ended 0');
  assert.equal(look('head -c 100 >/dev/null; echo TABLE DATA; exit 1'), 'ended 1'); assert.equal(look('head -c 100 >/dev/null; echo nothing'), 'ended 1');
});
// The list says at its beginning from what it was made, since 2026-12-27 also "keys in OpenBao": that is no tenant's line.
test('T2 reads the dates and the old keys of tenants from a list, and not its beginning', () => {
  const t2 = readFileSync(join(here, 't2.sh'), 'utf8'), one = (name) => t2.split('\n').find((l) => l.startsWith(`${name}() {`));
  const list = 'Made from\n  registry of now\n  keys in OpenBao: 10 names, sha256:b8\n\nt2-held  HELD  1 x\n  date    not before 2027\nt2-reuse  OPEN  2 x\n  keys    those of generation 1\n  data    there\n';
  const r = bash(`${one('dates')}\nprintf '%s' '${list}' > "$WORK/list"; dates "$WORK/list"`); assert.equal(r.out, 't2-held   date    not before 2027\nt2-reuse   keys    those of generation 1');
});
test('an archive that cannot be signed has no name', () => {
  const r = bash('gpg() { cat >/dev/null; return 2; }\nmkdir "$WORK/d"; n="$(archive_seal "$WORK/d" 2026-12-24T03:00:00Z)" || { echo "refused:$n"; exit 0; }; echo "named $n"'); assert.equal(r.out, 'refused:');
});
test('a tar that was cut short is not whole, wherever it was cut', () => {
  const r = bash(`mkdir "$WORK/t"; for i in 1 2 3; do printf "%0600d" "$i" > "$WORK/t/$i"; done; tar -C "$WORK/t" -cf "$WORK/x" 1 2 3
    whole_tar "$WORK/x" && echo whole
    for n in 512 1024 2048 1500 4608; do head -c "$n" "$WORK/x" > "$WORK/cut"; ! whole_tar "$WORK/cut" || echo "passed at $n"; done; : > "$WORK/cut"; ! whole_tar "$WORK/cut" || echo "passed empty"`);
  assert.equal(r.out, 'whole', r.err);
});
test('a bundle is whole when a clone of it has the head', () => {
  const r = bash(`export GIT_CONFIG_GLOBAL=/dev/null; cd "$WORK"; git init --quiet -b main r; git -C r -c user.name=a -c user.email=a@b commit --quiet --allow-empty -m a; h="$(git -C r rev-parse HEAD)"; git -C r bundle create --quiet "$WORK/b" --all
    whole_bundle "$WORK/b" "$h" && echo whole; ! whole_bundle "$WORK/b" "" || echo "no head"; ! whole_bundle "$WORK/b" "\${h%?}x" || echo "another head"; head -c 150 "$WORK/b" > "$WORK/c"; ! whole_bundle "$WORK/c" "$h" || echo cut`);
  assert.equal(r.out, 'whole', r.err);
});
test('the opened envelopes go as a whole, and closing twice is no fault', () => {
  const r = bash('mkdir -p "$OPENED/stick" "$OPENED/gpg"; echo k > "$OPENED/stick/shares.json"; archive_close; archive_close; [ ! -e "$OPENED" ] && echo gone'); assert.equal(r.out, 'gone', r.err); assert.ok(!existsSync(join(r.dir, 'cad-pr/opened')));
});
test('a second listener that could not be asked for is not one that is gone', () => {
  assert.equal(bash('kc() { echo "8200=0 8210=1 "; }\nno_second_listener && echo gone').out, 'gone');
  for (const kc of ['return 1', 'echo "8200=0 8210=0 "', 'echo "8200=0 8210=2 "', ':', 'echo "8200=1 8210=1 "']) assert.notEqual(bash(`kc() { ${kc}; }\nno_second_listener`).code, 0, kc);
});
test("tenant-manager's password at the Git server and in its remote", () => {
  const s = (users, remote) => bash(`secret_field() { case "$2" in git-server-users) ${users} ;; *) ${remote} ;; esac; }\ngit_writers_agree`).code === 0;
  const users = 'printf "platform:x\\ntenant-manager:pw\\n"', remote = 'printf "http://tenant-manager:pw@%s/git/tenants.git" "$GIT_SVC"';
  assert.equal(s(users, remote), true);
  for (const [u, r] of [['return 1', remote], [users, 'return 1'], ['return 1', 'return 1'], ['echo nobody:x', remote], [users, 'echo http://git/tenants.git']]) assert.equal(s(u, r), false, `${u} / ${r}`);
});
test('a server taken over while it is not healthy gets the secret of today, a healthy one is left alone', () => {
  const s = (healthy) => bash(`mkdir -p "$STORE_DIR"; echo '{"ak":"rebuild-registry","sk":"today"}' > "$STORE_DIR/rebuild-registry.json"
    kc() { printf at; }\nn=0; healthy() { n=$((n + 1)); ${healthy ? 'true' : '[ $n -gt 1 ]'}; }\nobject_store() { cat >/dev/null; echo "secret for $1/$2"; }\nrecover control-plane/registry g1 at`).out;
  assert.match(s(false), /secret for control-plane\/rebuild-registry/); assert.doesNotMatch(s(true), /secret for/);
});
test('a server that restarts for its sidecar is waited for before anything is asked of it', () => {
  const r = bash(`echo 0 > "$TMPDIR/n"; mkdir -p "$STORE_DIR"; echo '{}' > "$STORE_DIR/registry.json"; sleep() { :; }; object_store() { cat >/dev/null; }; healthy() { true; }
up() { [ "$(cat "$TMPDIR/n")" -ge 3 ]; }
kc() { case "$*" in *"get pod"*) echo $(($(cat "$TMPDIR/n") + 1)) > "$TMPDIR/n"; if up; then echo '{"spec":{"containers":[{"name":"plugin-barman-cloud"}]}}'; else echo '{"spec":{"containers":[]}}'; fi ;; esac; }
sql() { local q; q="$(cat)"; up || { echo 'the database system is shutting down' >&2; return 2; }; case "$q" in *INSERT*) echo BEAT ;; *pg_switch_wal*) echo t ;; *) echo 1 ;; esac; }
backup() { echo BACKUP; }
archive_on control-plane/registry x`);
  assert.equal(r.code, 0, r.err); assert.equal(r.out, 'BEAT\nBACKUP');
});
test('a base backup that failed is made again; one that ended is not', () => {
  const s = (first) => bash(`echo ${first} > "$TMPDIR/phase"\nkc() { case "$*" in *delete*) echo DELETED; : > "$TMPDIR/phase" ;; *apply*) cat >/dev/null; echo completed > "$TMPDIR/phase"; echo MADE >&2 ;; *) cat "$TMPDIR/phase" ;; esac; }\nbackup ns srv x`);
  assert.equal(s('failed').code, 0); assert.match(s('failed').err, /MADE/);
  const never = bash('kc() { case "$*" in *apply*) cat >/dev/null ;; *delete*) : ;; *) echo failed ;; esac; }\nbackup ns srv x'); assert.notEqual(never.code, 0);
});
test('a try that was called dead does not begin another act on a database', () => {
  const s = (act, rc) => bash(`mkdir -p "$STORE_DIR"; echo '{}' > "$STORE_DIR/rebuild-registry.json"; still() { [ ${rc} = 0 ] || exit ${rc}; }\ns3n() { echo ACT; }\nobject_store() { cat >/dev/null; echo ACT; }\nhealthy() { true; }\n`
    + `kc() { case "$*" in *apply*) cat >/dev/null; echo ACT >&2 ;; *patch*|*delete*) echo ACT >&2 ;; *annotations*) : ;; *) return 1 ;; esac; }\n${act}`);
  for (const act of ['recover control-plane/registry g1 at', 'stand_alone control-plane/registry']) {
    const dead = s(act, 3), alive = s(act, 0); assert.equal(dead.code, 3); assert.doesNotMatch(dead.out + dead.err, /ACT/, act); assert.equal(alive.code, 0, alive.err); assert.match(alive.err, /ACT/, act);
  }
});

/** A StatefulSet in a file, with the version that every write raises and a conditional write has to name. What stands
 *  in $TMPDIR/after-read happens once, right after somebody has read it. */
const FAKE = String.raw`
sts="$TMPDIR/sts"
write() { jq "$@" "$sts" | jq '.metadata.resourceVersion |= (tonumber + 1 | tostring)' > "$sts.new"; mv "$sts.new" "$sts"; }
mark() { write --arg m "$1" '.metadata.annotations["cad.recovery/try"] = $m'; }
kc() {
  local all="$*" v; v="${'$'}{all##*--resource-version=}"
  case "$all" in
    *"get statefulset"*) [ ! -e "$sts" ] || cat "$sts"; if [ -e "$TMPDIR/after-read" ]; then . "$TMPDIR/after-read"; rm -f "$TMPDIR/after-read"; fi ;;
    *"get pod"*) [ "$(jq .spec.replicas "$sts")" = 0 ] || echo pod/openbao-0 ;;
    *annotate*|*scale*)
      [ "$v" = "$(jq -r .metadata.resourceVersion "$sts")" ] || { echo Conflict >&2; return 1; }
      case "$all" in *annotate*) v="${'$'}{all##*cad.recovery/try=}"; mark "${'$'}{v%% *}" ;; *) write '.spec.replicas = 0' ;; esac ;;
  esac
}
state() { jq -r '"\(.metadata.annotations["cad.recovery/try"]) \(.spec.replicas)"' "$sts"; }
BAO=http://x
`;
const sts = (mark, curl = 'return 7') => `${mark === null ? '' : `echo '${JSON.stringify({ metadata: { resourceVersion: '7', annotations: mark ? { 'cad.recovery/try': mark } : {} }, spec: { replicas: 1 } })}' > "$TMPDIR/sts"`}\n${FAKE}\ncurl() { ${curl}; }`;
test('OpenBao is taken by one try, also when two of them reach for it', () => {
  assert.equal(bash(`${sts('old')}\nbao_take mine; state`).out, 'mine 1'); assert.equal(bash(`${sts('')}\nbao_take mine; state`).out, 'mine 1');
  const status = bash(`${sts('old')}\necho 'write .status=1' > "$TMPDIR/after-read"; bao_take mine; state`); assert.equal(status.out, 'mine 1', status.err); // only its status moved
  const other = bash(`${sts('old')}\necho 'mark other' > "$TMPDIR/after-read"; (bao_take mine) || echo refused; state`);
  assert.equal(other.out, 'refused\nother 1', other.err); assert.match(other.err, /another try has taken OpenBao/);
  assert.notEqual(bash('kc() { return 1; }\nbao_take mine').code, 0);
});
test('an OpenBao that has just been installed is taken only while nobody has it', () => {
  assert.equal(bash(`${sts('')}\nbao_take mine new; state`).out, 'mine 1'); assert.equal(bash(`${sts('mine')}\nbao_take mine new; state`).out, 'mine 1');
  const r = bash(`${sts('other')}\n(bao_take mine new) || echo refused; state`); assert.equal(r.out, 'refused\nother 1'); assert.match(r.err, /another try has taken OpenBao/);
});
test('an act on OpenBao needs the mark of this try', () => {
  assert.equal(bash(`${sts('mine')}\nbao_mine mine; echo on`).out, 'on');
  for (const s of [`${sts('other')}`, `${sts('')}`, `${sts(null)}`, 'kc() { return 1; }']) assert.notEqual(bash(`${s}\nbao_mine mine; echo on`).code, 0);
  assert.equal(bash(`${sts('mine')}\nstill() { exit 3; }\nbao_mine mine; echo on`).code, 3); // called dead
});
test('a try stops the OpenBao that it has, and no other one', () => {
  const mine = bash(`${sts('mine')}\nbao_stop mine; state`); assert.equal(mine.out, 'mine 0', mine.err); assert.match(mine.err, /OpenBao was stopped/);
  const other = bash(`${sts('other')}\nbao_stop mine; state`); assert.equal(other.out, 'other 1'); assert.match(other.err, /belongs to another try.*left alone/);
  const between = bash(`${sts('mine')}\necho 'mark other' > "$TMPDIR/after-read"; bao_stop mine; state`); assert.equal(between.out, 'other 1', between.err); // taken after the look
  assert.equal(bash(`${sts(null)}\nbao_stop mine`).code, 0); // never installed
  const away = bash('kc() { return 1; }\nuntil_ok() { return 1; }\nbao_stop mine'); assert.notEqual(away.code, 0); assert.match(away.err, /OpenBao may be open.*scale statefulset openbao --replicas=0/s);
});
test('the root token of a try is revoked before the stop, or its owner is told', () => {
  const s = (curl) => bash(`${sts('mine', curl)}\nBAO_ROOT_TOKEN=s.x; bao_stop mine; echo "[\${BAO_ROOT_TOKEN:-none}]"; state`);
  const ok = s('case "$*" in *revoke-self*) echo "revoked at $(jq .spec.replicas "$sts")" >&2 ;; *lookup-self*) printf 403 ;; esac'); assert.equal(ok.out, '[none]\nmine 0', ok.err); assert.match(ok.err, /revoked at 1/); assert.doesNotMatch(ok.err, /could not be revoked/);
  for (const bad of ['return 7', 'case "$*" in *lookup-self*) printf 200 ;; esac']) { const r = s(bad); assert.equal(r.out, '[none]\nmine 0', r.err); assert.match(r.err, /root token of this try could not be revoked/); assert.doesNotMatch(r.err, /s\.x/); }
});
test('steps 11 and 12 of a rebuild hand the witness of the moves to the comparison, and to the writing', () => {
  const text = readFileSync(join(here, 'rebuild.sh'), 'utf8'), part = (n) => new RegExp(`^step_${n}\\(\\) \\{[^]*?^\\}`, 'm').exec(text)[0];
  const start = `INC=INC-1 MOMENT=unknown FILE='{"clusters":["a=lost","b=f"],"moves":"none:Bea"}'\nrecovery() { echo "SAID $*" >&2; }; still() { :; }; git_writers_agree() { :; }; kc() { :; }; read_transit_keys() { return 1; }\n${/^applied_says.*$/m.exec(text)[0]}\n${/^names_of_keys.*$/m.exec(text)[0]}\n${part(11)}\n${part(12)}\n`;
  let r = bash(`${start}step_11 --move-records "none:Bea" a=lost b=f; echo "$MADE" | jq -c .`); assert.equal(r.code, 0, r.err);
  assert.match(r.err, /SAID compare --move-records none:Bea --cluster a=lost --cluster b=f --out /); assert.match(r.out, /\{"moves":"none:Bea","clusters":\["a=lost","b=f"\]\}/);
  for (const args of ['', 'a=lost', '--move-records', '--move-records none a=lost', '--move-records none:Bea', '--move-records a=lost b=lost']) { r = bash(`${start}step_11 ${args}`); assert.notEqual(r.code, 0, args); assert.doesNotMatch(r.err, /SAID/, args); }
  r = bash(`${start}recovery() { echo "SAID $*" >> "$TMPDIR/said"; echo "WARNING y"; echo "FOR THE OTHER HUB: /f"; echo "OK x"; }\nstep_12 l s t; echo "[$SAID]"`); assert.equal(r.code, 0, r.err);
  assert.match(r.out, /\[x\nFOR THE OTHER HUB: \/f\]/, 'what goes on the screen and into the incident file');
  assert.equal(readFileSync(join(r.dir, 'said'), 'utf8'), 'SAID apply --move-records none:Bea --cluster a=lost --cluster b=f --list l --signature s --signature t\n');
});
test('the Secret that opens the owner\'s role is the one that its object names, before and after `owner` left the logins (ADR 0014)', () => {
  const ask = (answer) => bash(`kc() { echo "$*" >&2; ${answer}; }\nowner_secret acme; echo "[$(owner_password acme)]"`);
  for (const name of ['tenant-acme-db', 'tenant-acme--owner-db']) {
    const r = ask(`case "$*" in *"get databaseroles.postgresql.cnpg.io tenant-acme "*) echo '{"spec":{"passwordSecret":{"name":"${name}"}}}' ;; *"get secret ${name} "*) printf %s ${Buffer.from('pw').toString('base64')} ;; *) return 1 ;; esac`);
    assert.equal(r.code, 0, r.err); assert.equal(r.out, `${name}\n[pw]`);
  }
  for (const answer of ['return 1', `echo '{"spec":{}}'`]) assert.notEqual(ask(answer).code, 0, answer);
});
test('no proof names the owner\'s Secret by itself', () => {
  for (const f of ['lib.sh', 'before.sh', 'after.sh', 'failures.sh', 't2.sh', '../provider-migration/one-hub/lib.sh', '../provider-migration/one-hub-target.sh']) {
    const named = readFileSync(join(here, f), 'utf8').split('\n').filter((l) => /tenant-(\$\{?\w+\}?|pr-\w+)-db\b/.test(l) && !/^\s*#|grep -x secret\/tenant-/.test(l)); // but where it looks that the one of before is gone
    assert.deepEqual(named, [], f);
  }
});
test('step 9 tells the check of OpenBao what a move left: the copy, the one that is being removed, the life before', () => {
  const sql = /^registry_rows\(\).*$/m.exec(readFileSync(join(here, 'rebuild.sh'), 'utf8'))[0];
  for (const [name, from] of [['copyGone', "hub_move->>'CopyGone'"], ['oldCopy', "hub_move->>'OldCopy'"], ['livedAs', "hub_move->'Before'->>'Generation'"]]) { assert.ok(sql.includes(`'${name}'`), name); assert.ok(sql.includes(from), from); }
  // The names are those that the service writes.
  const row = readFileSync(join(here, '../control-plane/tenant-manager/src/TenantManager.Api/Domain/HubMove.cs'), 'utf8');
  for (const p of [/public bool CopyGone /, /public bool OldCopy /, /public DepartedBefore\? Before /, /record DepartedBefore\(int Generation,/]) assert.match(row, p);
});
test('step 9 tells it the list of logins too, also out of a registry from before the columns', () => {
  const sql = /^registry_rows\(\).*$/m.exec(readFileSync(join(here, 'rebuild.sh'), 'utf8'))[0];
  // Read through to_jsonb: the registry comes back from a backup, and a column that it does not have would stop step 9.
  assert.ok(sql.includes("'logins', to_jsonb(t)->'logins'"), sql); assert.ok(sql.includes("'loginsLeave', to_jsonb(t)->'logins_leave'"), sql); assert.match(sql, /FROM tenants t"/);
  const schema = readFileSync(join(here, '../control-plane/tenant-manager/src/TenantManager.Api/Registry/schema.sql'), 'utf8');
  for (const c of ['logins', 'logins_leave']) assert.match(schema, new RegExp(`ADD COLUMN IF NOT EXISTS ${c} jsonb`));
});
test('the names of the keys in OpenBao: a list, or nothing and a failure, never an empty list in its place', () => {
  const run = (login, status, body) => bash(`. "${here}/read-transit-keys.sh"; BAO=http://b
kc() { echo "$*" >> "$TMPDIR/asked"; echo a.jwt; }
curl() { case "$*" in *auth/kubernetes/login*) cat >> "$TMPDIR/asked"; echo '${login}' ;; *"-X LIST"*/v1/transit/keys) local out; while [ $# -gt 0 ]; do [ "$1" = -o ] && out="$2"; shift; done; ${status === 0 ? 'return 7' : `printf '%s' '${body}' > "$out"; printf ${status}`} ;; *) echo "asked for $*" >&2; return 9 ;; esac; }
transit_names`);
  const signed = '{"auth":{"client_token":"t"}}';
  const good = run(signed, 200, '{"data":{"keys":["tenant-b","tenant-a--move-2","release"]}}'); assert.equal(good.code, 0, good.err);
  assert.deepEqual(JSON.parse(good.out), { kind: 'TransitKeyNames', keys: ['release', 'tenant-a--move-2', 'tenant-b'] });
  assert.match(readFileSync(join(good.dir, 'asked'), 'utf8'), /create token platform-key-names[^]*"role":"platform-key-names"/);
  assert.deepEqual(JSON.parse(run(signed, 404, '{"errors":[]}').out).keys, []); // Transit is there and has none
  for (const [login, status, body] of [['{"errors":["permission denied"]}', 200, '{"data":{"keys":[]}}'], [signed, 403, '{"errors":["permission denied"]}'], [signed, 404, '{"errors":["no handler for route"]}'], [signed, 200, '{}'], [signed, 200, '{"data":{"keys":null}}'], [signed, 503, 'sealed'], [signed, 0, '']]) {
    const r = run(login, status, body); assert.notEqual(r.code, 0, `${status} ${body}`); assert.equal(r.out, ''); assert.match(r.err, /read-transit-keys: /);
  }
});
test('a rebuild gives the comparison the names of the keys, the same ones to the writing, and goes on without them', () => {
  const text = readFileSync(join(here, 'rebuild.sh'), 'utf8'), part = (n) => new RegExp(`^step_${n}\\(\\) \\{[^]*?^\\}`, 'm').exec(text)[0];
  const start = `INC=INC-1 MOMENT=unknown CTX=cad FILE='{"clusters":["a=lost"],"moves":"none:Bea"}'\nrecovery() { echo "SAID $*" >> "$TMPDIR/said"; echo "OK x"; }; still() { :; }; git_writers_agree() { :; }; kc() { :; }\n${/^applied_says.*$/m.exec(text)[0]}\n${/^names_of_keys.*$/m.exec(text)[0]}\n${part(11)}\n${part(12)}\n`;
  const r = bash(`${start}read_transit_keys() { echo '{"kind":"TransitKeyNames","keys":[]}'; }\nstep_11 --move-records none:Bea a=lost; L="$(ls "\${STATE}"/lists/*.json)"; step_12 "\${L%.keys.json}.txt" s t`); assert.equal(r.code, 0, r.err);
  const [compare, apply] = readFileSync(join(r.dir, 'said'), 'utf8').trim().split('\n'), file = / --transit-keys (\S+\.keys\.json)/;
  assert.match(compare, file); assert.equal(file.exec(apply)[1], file.exec(compare)[1]);
  const without = bash(`${start}read_transit_keys() { return 1; }\nstep_11 --move-records none:Bea a=lost; ls "\${STATE}/lists"`); assert.equal(without.code, 0, without.err);
  assert.doesNotMatch(readFileSync(join(without.dir, 'said'), 'utf8'), /transit-keys/); assert.match(without.out, /NOT read/); assert.doesNotMatch(without.out, /json/);
});
