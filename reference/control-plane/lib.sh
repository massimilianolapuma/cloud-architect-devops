# shellcheck shell=bash
# shellcheck disable=SC2034 # variables used by the scripts that source this file
# Helpers of check.sh and check-failures.sh. Sourced, never run: it checks the machine and the profile,
# opens the port-forwards and mints the tokens of the run.

CP="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "${CP}/../.." && pwd)"
BOOT="${ROOT}/reference/gitops/bootstrap"
# shellcheck source=../gitops/bootstrap/versions.sh
. "${BOOT}/versions.sh"
# shellcheck source=../gitops/bootstrap/lib.sh
. "${BOOT}/lib.sh"

require_machine "$ROOT"
GNUPG_DIR=""
finish() {
  if [ -n "$GNUPG_DIR" ]; then gpgconf --homedir "$GNUPG_DIR" --kill all >/dev/null 2>&1 || true; fi
  cleanup
}
trap finish EXIT
mk status >/dev/null 2>&1 || setup_fail "minikube profile ${PROFILE} is not running: run task controlplane:up"

SHARED_HOST="shared-rw.data.svc.cluster.local."
PROBE_IMAGE="$PROVISIONER_IMAGE"
WEB_IMAGE="nginxinc/nginx-unprivileged:1.31-alpine"
CLIENT_IMAGE="curlimages/curl:8.23.0"
N=0
pass() { N=$((N + 1)); echo "PASS $*"; }
expect_eq() { [ "$1" = "$2" ] || fail "$3: expected '$2', got '$1'"; }
note() { echo "  $*"; }
MEASURE=()
measure() { MEASURE+=("$*"); echo "  measured: $*"; }

# ------------------------------------------------------------------ guards (PC18)
# A Pod left Pending for memory, or a container OOMKilled, stops the proof as a setup
# failure. Called from every wait loop.
guard() {
  local bad
  bad="$(kc get pods -A -o json | jq -r '.items[]
    | (.metadata.namespace + "/" + .metadata.name) as $p
    | ( [(.status.containerStatuses // []) + (.status.initContainerStatuses // []) | .[]
          | select(.state.terminated.reason == "OOMKilled" or .lastState.terminated.reason == "OOMKilled")
          | "\($p)/\(.name) OOMKilled"]
      + [ select(.status.phase == "Pending") | .status.conditions[]?
          | select(.type == "PodScheduled" and .status == "False" and ((.message // "") | test("Insufficient memory")))
          | "\($p) Pending: \(.message)"] ) | .[]')"
  [ -z "$bad" ] || setup_fail "memory: ${bad}"
}

# ------------------------------------------------------------------ tenant-manager API
TM_PORT=""
tm_forward() { pf_start control-plane svc/tenant-manager 80; TM_PORT="$PF_PORT"; }
SIGNING_KEY="$(secret_field control-plane tenant-manager-auth signing-key)"
# mint <role> <subject>: an HS256 token for the proof's issuer and audience (bootstrap
# README, "For Task 11"). The key goes to node on standard input.
mint() {
  printf '%s' "$SIGNING_KEY" | node --input-type=module -e '
import { createHmac } from "node:crypto";
import { readFileSync } from "node:fs";
const key = Buffer.from(readFileSync(0, "utf8").trim(), "base64");
const [role, sub] = process.argv.slice(1);
const now = Math.floor(Date.now() / 1000);
const b64 = (o) => Buffer.from(JSON.stringify(o)).toString("base64url");
const body = `${b64({ alg: "HS256", typ: "JWT" })}.${b64({ iss: "cad-proof", aud: "tenant-manager", sub, role, iat: now, nbf: now - 60, exp: now + 4 * 3600 })}`;
process.stdout.write(`${body}.${createHmac("sha256", key).update(body).digest("base64url")}`);
' "$1" "$2"
}
T_READER="$(mint reader reader-1)"
T_OPERATOR="$(mint operator operator-1)"
T_RELEASER="$(mint releaser releaser-1)"
T_OFF1="$(mint offboarder offboarder-1)"
T_OFF2="$(mint offboarder offboarder-2)"
unset SIGNING_KEY

# api <method> <path> <token or -> [json body]: sets CODE and BODY. Retries once through a
# new port-forward if the old one is gone (curl exit 7).
api() {
  local method="$1" path="$2" token="$3" body="${4:-}" rc attempt
  for attempt in 1 2; do
    rc=0
    if [ "$token" = "-" ]; then
      CODE="$(printf '%s' "$body" | curl -sS -o "${WORK}/api.out" -w '%{http_code}' -X "$method" \
        -H 'Content-Type: application/json' --data-binary @- "http://127.0.0.1:${TM_PORT}${path}")" || rc=$?
    else
      CODE="$(printf '%s' "$body" | curl -sS -o "${WORK}/api.out" -w '%{http_code}' -X "$method" \
        -H @<(printf 'Authorization: Bearer %s\n' "$token") \
        -H 'Content-Type: application/json' --data-binary @- "http://127.0.0.1:${TM_PORT}${path}")" || rc=$?
    fi
    if [ "$rc" -eq 0 ]; then BODY="$(cat "${WORK}/api.out")"; return 0; fi
    [ "$attempt" -eq 1 ] && [ "$rc" -eq 7 ] || setup_fail "tenant-manager API: curl exit ${rc} on ${method} ${path}"
    tm_forward
  done
}
tenant_json() { api GET "/tenants/$1" "$T_READER"; [ "$CODE" = 200 ] || setup_fail "GET /tenants/$1 answered ${CODE}"; printf '%s' "$BODY"; }
state_of() { tenant_json "$1" | jq -r .state; }
generation_of() { tenant_json "$1" | jq -r .generation; }
# onboard_body <id> <tier> [environment]
onboard_body() { jq -cn --arg id "$1" --arg tier "$2" --arg env "${3:-prod}" '{id: $id, displayName: ("Tenant " + $id), env: $env, tier: $tier}'; }

# wait_state <id> <state> <deadline epoch> <what>: polls every 5 s; a `failed` that is not
# awaited fails the run; prints the seconds waited.
wait_state() {
  local id="$1" want="$2" deadline="$3" what="$4" s
  while :; do
    guard
    s="$(state_of "$id")"
    [ "$s" = "$want" ] && return 0
    [ "$s" = failed ] && [ "$want" != failed ] && fail "${what}: tenant ${id} is failed"
    [ "$(date +%s)" -lt "$deadline" ] || fail "${what}: tenant ${id} still ${s} at its deadline"
    sleep 5
  done
}

# ------------------------------------------------------------------ git (tenants.git)
pf_start gitops svc/git 8080
GIT_URL="http://127.0.0.1:${PF_PORT}/git/tenants.git"
GIT_AUTH="$(printf 'tenant-manager:%s' "$(secret_field gitops git-server-users users | sed -n 's/^tenant-manager://p')" | base64 | tr -d '\n')"
FPR="$(secret_field control-plane tenant-manager-gpg fingerprint)"
GNUPG_DIR="$(mktemp -d "${WORK}/g.XXXXXX")"
chmod 700 "$GNUPG_DIR"
# The service's key, imported for A8 (a commit signed with it outside the service) and to
# check signatures. It goes from the Secret to gpg through a pipe; GNUPG_DIR is removed at exit.
secret_field control-plane tenant-manager-gpg private-key | GNUPGHOME="$GNUPG_DIR" gpg --batch --quiet --import 2>/dev/null
g() { GNUPGHOME="$GNUPG_DIR" git -c "user.name=check" -c "user.email=check@cad.local" -c commit.gpgsign=false "$@"; }
g_push() { GNUPGHOME="$GNUPG_DIR" GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=http.extraHeader \
  GIT_CONFIG_VALUE_0="Authorization: Basic ${GIT_AUTH}" git "$@"; }
head_sha() { git ls-remote "$GIT_URL" refs/heads/main | cut -f1; }
fresh_clone() { rm -rf "${WORK}/tenants"; g clone --quiet "$GIT_URL" "${WORK}/tenants"; }
# signed_log: "<sha> <signature status> <signing fingerprint> <subject>", oldest first
signed_log() { fresh_clone; g -C "${WORK}/tenants" log --reverse --format='%H %G? %GF %s' main; }

# ------------------------------------------------------------------ OpenBao, after bao_forward
bao_login() { # bao_login <namespace> <service account> <role>: prints a token
  local jwt
  jwt="$(kc -n "$1" create token "$2" --duration=10m)"
  printf '{"role":"%s","jwt":"%s"}' "$3" "$jwt" | bao_curl -fsS -X POST --data-binary @- "${BAO}/v1/auth/kubernetes/login" | jq -r .auth.client_token
}

# ------------------------------------------------------------------ databases and probes
psql_in() { # psql_in <namespace> <pod> <database> <sql>: as postgres over the local socket
  kc -n "$1" exec "$2" -c postgres -- psql -X -v ON_ERROR_STOP=1 -tA -d "$3" -c "$4"
}
shared() { psql_in data shared-1 "$1" "$2"; }

# db_ca <namespace>: the certificates of the CAs of the servers that a probe there connects to, in the ConfigMap
# probe-db-ca: the shared server, and the tenant's own if there is one. Only ca.crt is read: the Secrets hold the
# CAs' keys too. The probe refuses to connect without it.
db_ca() {
  local ns="$1" pem c
  pem="$(kc -n data get secret shared-ca -o json | jq -er '.data["ca.crt"] | @base64d')" || setup_fail "no ca.crt in data/shared-ca"
  for c in $(kc -n "$ns" get clusters.postgresql.cnpg.io -o json | jq -r '.items[].metadata.name'); do
    pem="${pem}"$'\n'"$(kc -n "$ns" get secret "${c}-ca" -o json | jq -er '.data["ca.crt"] | @base64d')" || setup_fail "no ca.crt in ${ns}/${c}-ca"
  done
  jq -n --arg ns "$ns" --arg pem "$pem" '{apiVersion: "v1", kind: "ConfigMap", metadata: {name: "probe-db-ca", namespace: $ns,
    labels: {"app.kubernetes.io/part-of": "control-plane-check"}}, data: {"ca.crt": $pem}}' | kc apply -f - >/dev/null
}

probe_pod() { # probe_pod <namespace> <pod name> <secret name>
  db_ca "$1"
  cat <<YAML | kc apply -f - >/dev/null
apiVersion: v1
kind: Pod
metadata:
  name: $2
  namespace: $1
  labels: {app.kubernetes.io/part-of: control-plane-check}
spec:
  restartPolicy: Never
  automountServiceAccountToken: false
  securityContext: {runAsNonRoot: true, runAsUser: 1654, seccompProfile: {type: RuntimeDefault}}
  containers:
    - name: probe
      image: ${PROBE_IMAGE}
      imagePullPolicy: Never
      command: [sleep, "86400"]
      resources:
        requests: {cpu: 10m, memory: 64Mi}
        limits: {cpu: 500m, memory: 160Mi}
      securityContext: {allowPrivilegeEscalation: false, readOnlyRootFilesystem: true, capabilities: {drop: [ALL]}}
      volumeMounts:
        - {name: credential, mountPath: /credential, readOnly: true}
        - {name: db-ca, mountPath: /db-ca, readOnly: true}
        - {name: tmp, mountPath: /tmp}
  volumes:
    - {name: credential, secret: {secretName: $3}}
    - {name: db-ca, configMap: {name: probe-db-ca}}
    - {name: tmp, emptyDir: {sizeLimit: 16Mi}}
YAML
  kc -n "$1" wait --for=condition=Ready "pod/$2" --timeout=180s >/dev/null || setup_fail "probe pod $1/$2 not ready"
}
# probe <namespace> <pod> <probe arguments...>: the provisioner image's probe commands
probe() { local ns="$1" pod="$2"; shift 2; kc -n "$ns" exec "$pod" -- dotnet /app/TenantProvisioner.dll probe "$@" --credential-dir /credential --db-ca-file /db-ca/ca.crt; }

# copy_secret <namespace> <from> <to>: the values go through a pipe, never printed
copy_secret() {
  kc -n "$1" get secret "$2" -o json | jq --arg n "$3" \
    '{apiVersion: "v1", kind: "Secret", type: .type, metadata: {name: $n, namespace: .metadata.namespace, labels: {"app.kubernetes.io/part-of": "control-plane-check"}}, data: .data}' \
    | kc apply -f - >/dev/null
}

# ------------------------------------------------------------------ what the API says of a tenant
field() { tenant_json "$1" | jq -r "$2"; } # field <id> <jq expression>
events_of() { api GET "/tenants/$1/events" "$T_READER"; [ "$CODE" = 200 ] || setup_fail "GET /tenants/$1/events answered ${CODE}"; printf '%s' "$BODY"; }
# wait_field <id> <jq expression> <value> <seconds> <what>: polls every 5 s
wait_field() {
  local id="$1" expr="$2" want="$3" end=$((SECONDS + $4)) what="$5" got
  while :; do
    guard
    got="$(field "$id" "$expr")"
    [ "$got" = "$want" ] && return 0
    [ "$SECONDS" -lt "$end" ] || fail "${what}: ${id} has ${expr} '${got}', not '${want}', after $4 s"
    sleep 5
  done
}
# stays <seconds> <what> <command...>: the command has to hold for the whole time, looked at every 5 s
stays() {
  local end=$((SECONDS + $1)) what="$2"; shift 2
  while [ "$SECONDS" -lt "$end" ]; do guard; "$@" || fail "$what"; sleep 5; done
}
# commits_of <id>: what the service committed for the tenant, the oldest first, in one line
commits_of() { signed_log | sed -n "s/^.* tenant($1): \(.*\)$/\1/p" | paste -sd , -; }
# Both Applications of a tenant: the platform's part, and the product's (reference/gitops/products-applicationset.yaml).
app_json() { kc -n argocd get application "$1" -o json; }
apps_left() { kc -n argocd get applications -o json | jq -r --arg a "tenant-$1" '[.items[].metadata.name | select(. == $a or . == $a + "--product")] | sort | join(" ")'; }
apps_gone() { local left; left="$(apps_left "$1")" && [ -z "$left" ]; }
end_pod() { kc -n "tenant-$1" delete pod "$2" --ignore-not-found --wait=true --timeout=120s >/dev/null || setup_fail "the Pod $2 of tenant-$1 does not end"; }
# purge_order <id> <generation>: the purge came after the approval and after an applied suspension that no
# resume had lifted, in the registry's events and in the repository's commits. The suspension may be older
# than the approval: a tenant that is suspended already is not suspended again.
ORDER='[.[] | select(.generation == $g) | .kind] as $k
  | ($k | index("purge-started")) as $p | ($k | index("offboarding-approved")) as $a | ($k | index("purge-verified")) as $v
  | if $p == null or $a == null or $v == null then "an event is missing: \($k | join(","))"
    elif $a > $p then "purge before the approval" elif $v < $p then "verified before it started"
    else ([$k[:$p][] | select(. == "suspension-applied" or . == "resumed")] | last) as $s
      | if $s == "suspension-applied" then "ok" else "no suspension in force when the purge started: \($k | join(","))" end end'
purge_order() {
  local commits
  expect_eq "$(events_of "$1" | jq -r --argjson g "$2" "$ORDER")" ok "order of the events of $1"
  commits="$(signed_log | grep -oE " tenant\($1\): (suspend|purge)$" | awk '{ print $2 }' | tail -n 2 | paste -sd , -)"
  expect_eq "$commits" "suspend,purge" "last commits of $1 before its removal"
}

# ------------------------------------------------------------------ the product (ADR 0012)
# The release writer and the sample chart of reference/gitops-promotion on the bootstrap's repositories.
# The clones and the evidence of the run live in WORK. The approval record stands for a forge's.
PROMOTION="${ROOT}/reference/gitops-promotion"
PRODUCT_IMAGE_DIGEST="$(. "${PROMOTION}/versions.sh" && echo "$GP_PRODUCT_DIGEST")"
RELEASE="${WORK}/release"
release_setup() {
  local k port password
  mkdir -p "${RELEASE}/evidence" "${RELEASE}/tgz"
  for k in release-writer-gpg release-emergency-gpg; do secret_field gitops "$k" private-key | GNUPGHOME="$GNUPG_DIR" gpg --batch --quiet --import 2>/dev/null; done
  WRITER_FPR="$(secret_field gitops release-writer-gpg fingerprint)"
  EMERGENCY_FPR="$(secret_field gitops release-emergency-gpg fingerprint)"
  password="$(secret_field gitops git-server-users users | sed -n 's/^release-writer://p')"
  pf_start gitops svc/git 8080; port="$PF_PORT"
  for k in releases tenants; do
    git init --quiet -b main "${RELEASE}/${k}"
    # In the clone's own configuration, in WORK (mode 700, removed at exit), never an argument.
    printf '[remote "origin"]\n\turl = http://127.0.0.1:%s/git/%s.git\n\tfetch = +refs/heads/*:refs/remotes/origin/*\n' "$port" "$k" >> "${RELEASE}/${k}/.git/config"
  done
  printf '[http]\n\textraHeader = Authorization: Basic %s\n' "$(printf 'release-writer:%s' "$password" | base64 | tr -d '\n')" >> "${RELEASE}/releases/.git/config"
  git init --quiet -b main "${RELEASE}/environments"
  mkdir "${RELEASE}/environments/test"
  printf 'message: "test"\n' > "${RELEASE}/environments/test/values.yaml"
  g -C "${RELEASE}/environments" add -A
  g -C "${RELEASE}/environments" commit --quiet -m "configuration"
  g -C "${RELEASE}/environments" remote add origin "${RELEASE}/environments"
  pf_start gitops svc/registry 5000
  CHARTS_URL="http://127.0.0.1:${PF_PORT}/charts/product"
}
# next_build: 1.6.1, or the patch after the last build that the environment test had
next_build() {
  local last
  g -C "${RELEASE}/releases" fetch --quiet origin
  last="$(g -C "${RELEASE}/releases" show origin/main:test/waves.yaml | sed -n 's/.*"build":"1\.6\.\([0-9]*\)".*/\1/p' | tail -n 1)"
  echo "1.6.$(( ${last:-0} + 1 ))"
}
# publish_build <version> [<release before it>] [own]: packages the sample product, stores it, writes its evidence; prints the
# digest. own: the workload signs in as its release, as every one after the owner has left the list (ADR 0014). The release
# before is what the writer compares when a tenant goes to another release; the patches of 1.6 need none.
publish_build() {
  node --input-type=module -e '
import { writeFileSync } from "node:fs";
const [piece, out, url, image, version, previous, own] = process.argv.slice(1);
const { packageProduct } = await import(`${piece}/charts/build.mjs`);
const { packChart, pushChart } = await import(`${piece}/writer/oci.mjs`);
const commit = version.replace(/[^0-9]/g, "").padEnd(40, "0"); // invented: there is no product repository here
const chart = await pushChart(url, packChart(packageProduct({ version, commit, imageDigest: image, out: `${out}/tgz`, ownLogin: own === "own" })));
writeFileSync(`${out}/evidence/${version}.json`, JSON.stringify({ build: version, previous: previous || null, commit, chart, images: { app: image }, checks: "passed", cutBy: "rita", authors: ["ugo"], passed: { dev: { chart }, test: { chart } } }));
process.stdout.write(chart);' "$PROMOTION" "$RELEASE" "$CHARTS_URL" "$PRODUCT_IMAGE_DIGEST" "$1" "${2:-}" "${3:-}"
}
# promote_test <version>: the writer puts the build in environment test, for every tenant there
promote_test() {
  jq -n --arg b "$1" '{action: "promote", env: "test", build: $b, step: "all", startedBy: "sara", approvedBy: "piero", url: "https://ci.example.invalid/approval"}' > "${RELEASE}/approval.json"
  GNUPGHOME="$GNUPG_DIR" node "${PROMOTION}/writer/release-writer.mjs" promote --env test --build "$1" --step all --releases "${RELEASE}/releases" \
    --key "$WRITER_FPR" --emergency-key "$EMERGENCY_FPR" --tenants "local=${RELEASE}/tenants" --tenants-key "local=${FPR}" \
    --environments "${RELEASE}/environments" --evidence "${RELEASE}/evidence" --charts "$CHARTS_URL" --actor sara --approval "${RELEASE}/approval.json" \
    | sed 's/^/  /'
}
replicas() { kc -n "tenant-$1" get deployment app -o jsonpath='{.spec.replicas}/{.status.readyReplicas}' 2>/dev/null; } # wanted/ready
app_pods() { kc -n "tenant-$1" get pods -l app.kubernetes.io/name=app -o name | wc -l | tr -d ' '; }
migrations() { kc -n "tenant-$1" get jobs -l app.kubernetes.io/part-of=product -o json | jq -r '[.items[] | "\(.metadata.name) \(.status.active // 0) \(.status.succeeded // 0)"] | join(",")'; } # name, running, ended well
# slow_migration <id> <seconds>: the sample's next migration takes that long (charts/product/templates/migration.yaml); 0: as before
slow_migration() {
  local db; db="tenant_$(echo "$1" | tr - _)"
  shared "$db" "DROP TABLE IF EXISTS proof_slow" >/dev/null
  if [ "$2" != 0 ]; then shared "$db" "CREATE TABLE proof_slow AS SELECT $2 AS seconds; GRANT SELECT ON proof_slow TO ${db}" >/dev/null; fi
}
# drain <seconds>: how long a Pod of the next build takes to end, in the environment test
drain() {
  # The release writer leaves its clone on a commit, not on main.
  g -C "${RELEASE}/environments" checkout --quiet --force main
  printf 'message: "test"\ndrainSeconds: %s\n' "$1" > "${RELEASE}/environments/test/values.yaml"
  g -C "${RELEASE}/environments" commit --quiet -am "drain $1 s"
}
role_login() { shared postgres "SELECT rolcanlogin FROM pg_roles WHERE rolname = 'tenant_$(echo "$1" | tr - _)'"; }
sessions() { shared postgres "SELECT count(*) FROM pg_stat_activity WHERE usename = 'tenant_$(echo "$1" | tr - _)'"; }

# ------------------------------------------------------------------ the logins of the releases (ADR 0014)
# A login is named by its release, `1.7`, or `owner`. In what follows <id> is a standard tenant.
db_of() { echo "tenant_$(tr - _ <<<"$1")"; }
login_role() { if [ "$2" = owner ]; then db_of "$1"; else echo "$(db_of "$1")__r_$(tr . _ <<<"$2")"; fi; }
login_object() { if [ "$2" = owner ]; then echo "tenant-$1"; else echo "tenant-$1--r-$(tr . - <<<"$2")"; fi; }
# The Secret that the role has its password from: for the owner it is another one once `owner` has left the list.
login_secret() { kc -n data get databaserole "$(login_object "$1" "$2")" -o jsonpath='{.spec.passwordSecret.name}' --ignore-not-found; }
# login_says <id> <login>: what the server says to it, over TCP, with the password of its Secret: `in`, `closed` (the password
# is right and the role may not log in), `wrong password`, `no database` (no CONNECT), `no Secret`, or the words themselves. By
# its words and not by an exit code. The password goes through standard input.
login_says() {
  local secret out
  secret="$(login_secret "$1" "$2")" || { echo "unread"; return 0; }
  if [ -z "$secret" ] || ! secret_exists data "$secret"; then echo "no Secret"; return 0; fi
  out="$({ secret_field data "$secret" password; echo; } | kc -n data exec -i shared-1 -c postgres -- sh -c \
    "read -r PGPASSWORD; export PGPASSWORD; psql -X -qtA -h 127.0.0.1 -U $(login_role "$1" "$2") -d $(db_of "$1") -c \"SELECT 'in'\"" 2>&1)" || true
  case "$out" in
    in) echo in ;;
    *"is not permitted to log in"*) echo closed ;;
    *"password authentication failed"*) echo "wrong password" ;;
    *"permission denied for database"*) echo "no database" ;;
    *) printf 'unclear: %s\n' "$(tr '\n' ' ' <<<"$out" | cut -c1-200)" ;;
  esac
}
all_say() { local id="$1" word="$2" l; shift 2; for l in "$@"; do [ "$(login_says "$id" "$l")" = "$word" ] || return 1; done; } # all_say <id> <word> <login>...
# expect_logins <id> <word> <what> <login>...: waits up to a minute, then each has to say it, and the first that does not is named
expect_logins() {
  local id="$1" word="$2" what="$3" l; shift 3
  wait_for 60 "${what}: every login of ${id} to say '${word}'" all_say "$id" "$word" "$@" || true
  for l in "$@"; do expect_eq "$(login_says "$id" "$l")" "$word" "${what}: the login ${l} of ${id}"; done
}
login_sums() { local id="$1" l; shift; for l in "$@"; do printf '%s ' "$(secret_field data "$(login_secret "$id" "$l")" password | shasum -a 256 | cut -c1-12)"; done; } # tells two passwords apart, and shows none
login_roles() { shared postgres "SELECT coalesce(string_agg(rolname, ' ' ORDER BY rolname), '') FROM pg_roles WHERE rolname ~ '^$(db_of "$1")(__r_[0-9]+_[0-9]+)?\$'"; } # the owner and every login that lives
# Every object in `data` of a login or of a password, also one that is about to go.
login_objects() { kc -n data get databaseroles.postgresql.cnpg.io,externalsecrets.external-secrets.io,passwords.generators.external-secrets.io,secrets -o json | jq -r --arg t "tenant-$1" '[.items[] | select(.metadata.name == $t or .metadata.name == $t + "-db" or (.metadata.name | startswith($t + "--"))) | "\(.kind)/\(.metadata.name)\(if .metadata.deletionTimestamp then " deleting" else "" end)"] | sort | join(" ")'; }
file_lists() { fresh_clone; yq -o=json -I=0 '[.logins, .loginsLeave]' "${WORK}/tenants/tenants/$1.yaml"; } # [who stays, who leaves] in the tenant file
put_logins() { # put_logins <id> <token> <list as JSON> <expected status>
  api PUT "/tenants/$1/logins" "$2" "{\"logins\": $3}"; expect_eq "$CODE" "$4" "PUT /tenants/$1/logins $3 ($(printf '%s' "$BODY" | jq -r '.detail // ""' 2>/dev/null || true))"
}
# wait_logins <id> <list as JSON> <what>: until the service has seen the list applied, with every file of it. The tenant is
# `ready` at every look: a list is no state of its own.
wait_logins() {
  local id="$1" list="$2" what="$3" end=$((SECONDS + 900)) got
  while :; do
    guard; got="$(field "$id" '"\(.state) \(.loginsWait) \(.logins | tojson) \(.loginsLate // "")"')"
    [ "${got%% *}" = ready ] || fail "${what}: ${id} is not ready while its logins change: ${got}"
    [ "$got" = "ready false ${list} " ] && return 0
    [ "$SECONDS" -lt "$end" ] || fail "${what}: the logins of ${id} are not settled as ${list} after 900 s: ${got}"
    sleep 5
  done
}
# What the pipeline does in an environment where tenants have lists: it saves the hub's answer, and works with that. Both
# commands are called in this shell, not in a subshell: a way to the service that was cut is opened again there.
save_hub() { api GET /tenants "$T_READER"; [ "$CODE" = 200 ] || setup_fail "GET /tenants answered ${CODE}"; printf '%s' "$BODY" > "${WORK}/hub.json"; }
pipeline() { # pipeline <environment> <release-writer|logins> <arguments>...
  local env="$1" script="$2"; shift 2
  GNUPGHOME="$GNUPG_DIR" node "${PROMOTION}/writer/${script}.mjs" "$@" --env "$env" --releases "${RELEASE}/releases" --key "$WRITER_FPR" --emergency-key "$EMERGENCY_FPR" \
    --tenants "local=${RELEASE}/tenants" --tenants-key "local=${FPR}" --environments "${RELEASE}/environments" --evidence "${RELEASE}/evidence" --charts "$CHARTS_URL" --state "local=${WORK}/hub.json"
}
ask_login() { # ask_login <environment> <id> <build>: the login of its release, asked for with the token of a releaser
  save_hub; (umask 077; printf '%s' "$T_RELEASER" > "${WORK}/releaser")
  pipeline "$1" logins logins --build "$3" --tenant "$2" --api "local=http://127.0.0.1:${TM_PORT}/" --token "local=${WORK}/releaser" | sed 's/^/  /'
}
promote_in() { # promote_in <environment> <build>: with what save_hub saved; prints what the writer says, and its status is the writer's
  jq -n --arg e "$1" --arg b "$2" '{action: "promote", env: $e, build: $b, step: "all", startedBy: "sara", approvedBy: "piero", url: "https://ci.example.invalid/approval"}' > "${RELEASE}/approval.json"
  pipeline "$1" release-writer promote --build "$2" --step all --actor sara --approval "${RELEASE}/approval.json"
}
