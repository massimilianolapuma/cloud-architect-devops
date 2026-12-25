#!/usr/bin/env bash
# One step of the runbook (RUNBOOK.md, ADR 0017). REBUILD_BY is the name of who acts.
#   rebuild.sh <incident> 1 <time of the loss> <minutes that may be lost> [<start of the intrusion>]
#   rebuild.sh <incident> archive <name> <reason>                             the archive that step 2 opens, by name
#   rebuild.sh <incident> moment <time>                                       the moment to come back to
#   rebuild.sh <incident> data latest|<time> <reason>                         the same for the tenants' data; after an intrusion somebody has to
#   rebuild.sh <incident> accept <minutes>                                    somebody accepts a larger gap, by name
#   rebuild.sh <incident> order <tenant> <generation> <order> [<from>]        what a person said of a tenant
#   rebuild.sh <incident> <step> [arguments]                                  2 4 6 7 8 9 10 11 12 14 15
#     2 [name of an archive]; without it the recorded one, or the newest
#     11 <cluster>=lost|<file of read-cluster.sh>...     12 <list> <signature> <signature>
#   rebuild.sh <incident> show                                                the file, and the time of each step
# A step reads the incident file, refuses a state that it does not expect, ends with a line that begins with OK,
# and can be run again by somebody else. The incident file is in the store, outside the platform.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
require_machine "$ROOT"
trap finish EXIT
INC="${1:?usage: rebuild.sh <incident> <step> [arguments]}" STEP="${2:?which step?}"; shift 2
BY="${REBUILD_BY:-}"
if ! store_there || ! store_answers; then refuse "the store outside the platform does not answer"; fi
file() { # the incident file, which has to be the one of this incident
  local f; f="$(s3n incidents get evidence "incidents/${INC}.json")" || refuse "there is no incident ${INC}: open it with step 1"
  same "$(jq -r .incident <<<"$f")" "$INC" || refuse "the file of ${INC} in the store is the one of $(jq -r .incident <<<"$f")"
  printf '%s\n' "$f"
}
save() { local a; a="$(s3 incidents replace evidence "incidents/${INC}.json")"; case "$a" in ACCEPTED*) ;; *) fail "the incident file was not written: ${a}" ;; esac; }
K="${OPENED}/stick/openbao" AR="${OPENED}/archive"
RECOVERING="platform recovery ${INC}"

step_2() {
  local name; name="${1:-$(jq -r '.chosen.name // .archive.name // empty' <<<"$FILE")}"
  name="${name:-$(archive_newest)}"; [ -n "$name" ] || refuse "there is no archive in the store"
  archive_unseal "$name"
  FILE="$(rules archive "$FILE" "$ARCHIVE_SAYS" "$(j "$BY")" "$(j "$(now)")")" || { rm -rf "$OPENED/archive.tar" "$OPENED/stick"; exit 3; }
  archive_unpack
  SAID="$(jq -r '.archive | "signature good, \(.name), made at \(.madeAt), \(.minutes) minutes before the loss" + (if .reason then "; taken by its name by \(.chosenBy): \(.reason)" else "" end)' <<<"$FILE")"
}

step_4() {
  bash "${ROOT}/reference/testbed/profile.sh"; restore_context
  [ -z "$(kc get namespaces -l tenant.cad/id -o name)" ] || refuse "there are tenants on this cluster: it is not a new place"
  part_images
  SAID="$(kc get nodes -o json | jq -r '[.items[] | select(any(.status.conditions[]; .type == "Ready" and .status == "True"))] | length') node ready, no tenant on it"
}

git_head() { git ls-remote "http://127.0.0.1:${PF_PORT}/git/$1.git" refs/heads/main | cut -f1; }
bundle_head() { git bundle list-heads "${AR}/git/$1.bundle" refs/heads/main | cut -d' ' -f1; }
step_6() {
  local r size
  part_platform
  # Nobody may write: the only user is one that no repository knows.
  if ! secret_exists gitops git-server-users; then
    printf 'nobody:%s\n' "$(gen_secret)" | kc -n gitops create secret generic git-server-users --from-file=users=/dev/stdin >/dev/null
  fi
  part_git_and_registry
  for r in platform tenants releases releases-prod; do
    pf_start gitops svc/git 8080
    if [ -z "$(git_head "$r")" ]; then
      tar -C "${AR}/git" -cf - "${r}.bundle" | kc -n gitops exec -i deploy/git -- tar -C /tmp -xf -
      size="$(kc -n gitops exec deploy/git -- sh -c "wc -c < /tmp/${r}.bundle" </dev/null | tr -d ' ')"
      [ "$size" = "$(wc -c < "${AR}/git/${r}.bundle" | tr -d ' ')" ] || fail "${r}.bundle arrived cut short"
      kc -n gitops exec deploy/git -- sh -c "git -C /srv/git/${r}.git fetch --quiet /tmp/${r}.bundle refs/heads/main:refs/heads/main && rm /tmp/${r}.bundle" </dev/null
    fi
    same "$(git_head "$r")" "$(bundle_head "$r")" || refuse "${r}.git has another head than the archive: $(git_head "$r")"
  done
  # A push, tried: refused for want of a password, and nothing changed.
  try() { GIT_TERMINAL_PROMPT=0 GIT_ASKPASS=true git -c credential.helper= -c user.name=try -c user.email=try@cad.local -c commit.gpgsign=false -C "${WORK}/try" "$@"; }
  git clone --quiet "http://127.0.0.1:${PF_PORT}/git/tenants.git" "${WORK}/try"
  SAID="four repositories from the bundles, last commit of tenants.git $(try log -1 --format='%h of %cI'), a test push refused"
  try commit --quiet --allow-empty -m "a push that has to be refused"
  if try push --quiet origin HEAD:refs/heads/main 2> "${WORK}/refused"; then refuse "a test push was taken"; fi
  grep -qiE 'authentication|401|username' "${WORK}/refused" || refuse "a test push failed for another reason: $(tail -n 1 "${WORK}/refused")"
  same "$(git_head tenants)" "$(bundle_head tenants)" || refuse "a test push changed tenants.git"
}

# The ids of the public keys in the archive, as part_key_ids sets them from the cluster's Secrets.
archive_key_ids() {
  local n id
  gpg_values=()
  for n in "KEY_ID tenant-manager-gpg" "WRITER_KEY_ID release-writer-gpg" "WRITER_PROD_KEY_ID release-writer-prod-gpg" "EMERGENCY_KEY_ID release-emergency-gpg"; do
    read -r id n <<<"$n"
    printf -v "$id" '%s' "$(GNUPGHOME="${OPENED}/gpg" gpg --batch --with-colons --show-keys "${AR}/keys/${n}.asc" | awk -F: '/^fpr:/ { print substr($10, length($10) - 15); exit }')"
    gpg_values+=(--set-file "configs.gpg.keys.${!id}=${AR}/keys/${n}.asc")
  done
}
DENY_ALL='[{"kind":"deny","schedule":"0 0 * * *","duration":"24h","applications":["*"],"manualSync":false,"timeZone":"UTC"}]'
window() { kc -n argocd patch appproject tenants --type merge -p "{\"spec\":{\"syncWindows\":$1}}" >/dev/null; }
step_7() {
  local n image id compared=0 other="" unknown=""
  part_operators
  for n in release-writer-gpg release-writer-prod-gpg release-emergency-gpg; do kc apply --server-side --force-conflicts -f - < "${OPENED}/stick/${n}.json" >/dev/null; done
  archive_key_ids
  # The keys on the stick are those whose public halves the archive holds: an envelope of another year is not.
  for n in release-writer-gpg release-writer-prod-gpg release-emergency-gpg; do
    same "$(jq -r '.data["public-key"] | @base64d' "${OPENED}/stick/${n}.json")" "$(cat "${AR}/keys/${n}.asc")" || refuse "the envelope's ${n} is not the key that the archive knows"
  done
  # The controller that makes Applications stays at zero: a window stops syncs, not the deletion of a tenant
  # whose file is missing.
  part_argocd --set applicationSet.replicas=0
  part_registry_secret
  part_project
  window "$DENY_ALL"
  [ "$(kc -n argocd get applications -o name | wc -l | tr -d ' ')" = 0 ] || refuse "there are Applications already"
  [ "$(kc -n argocd get deployment argocd-applicationset-controller -o json | jq -r '"\(.spec.replicas) \(.status.readyReplicas // 0)"')" = "0 0" ] || refuse "the ApplicationSet controller runs"
  # The digests that ran before, for every image that was not built here.
  while read -r image id; do
    if grep -qxF "${image} ${id}" "${AR}/images.txt"; then compared=$((compared + 1))
    elif awk -v i="$image" '$1 == i { found = 1 } END { exit !found }' "${AR}/images.txt"; then other="${other}${image} "
    else unknown="${unknown}${image} "; fi
  done < <(kc get pods -A -o json | jq -r '.items[] | .status.containerStatuses[]? | select(.image | startswith("localhost/") | not) | "\(.image) \(.imageID)"' | sort -u)
  [ -z "$other" ] || refuse "images with another digest than before the loss: ${other}"
  [ "$compared" -gt 0 ] || refuse "no image could be compared with the archive"
  SAID="0 tenants, 0 automatic syncs; ${compared} images have the digests of the archive; not in the archive: ${unknown:-none}"
}

step_8() {
  local at gap s beat_ logs="{}" said=""
  disk "the databases" 2500
  install_plugin
  store_in_cluster
  for s in control-plane/registry openbao/openbao-db; do of_server "$s"; lend "$SRV"
    s3n "rebuild-${SRV}" newest "$SRV" > "${WORK}/newest-${SRV}"
    logs="$(jq --arg s "$SRV" --slurpfile n "${WORK}/newest-${SRV}" '.[$s] = $n[0].log.at' <<<"$logs")"
  done
  at="$(rules moment "$FILE" "$logs")"; gap="$(jq -r .gap <<<"$at")"
  # PostgreSQL refused the moment with a Z (trial T1).
  at="$(jq -r .moment <<<"$at" | sed 's/Z$/+00:00/; s/T/ /')"
  for s in control-plane/registry openbao/openbao-db; do of_server "$s"; recover "$s" "$(jq -r .folder "${WORK}/newest-${SRV}")" "$at"; done
  # What came back is as old as its last row, not as the hour of a file in the store.
  logs="{}"
  for s in control-plane/registry openbao/openbao-db; do of_server "$s"; beat_="$(last_beat "$NS" "$SRV")"; said="${said}${SRV} ${beat_}, "; logs="$(jq --arg s "$SRV" --arg b "$beat_" '.[$s] = (if $b == "" then null else $b end)' <<<"$logs")"; done
  rules reached "$FILE" "$(j platform)" "$logs" >/dev/null
  for s in control-plane/registry openbao/openbao-db; do stand_alone "$s"; done
  SAID="the moment is ${gap} minutes before the loss, accepted $(jq -r '[.accepted, .gapAccepted // 0] | max' <<<"$FILE"); last rows: ${said%, }"
}

copy() { printf '%s\n' "$BAO_ROOT_TOKEN" | BAO="$BAO" node "${PR}/openbao-copy.mjs" "$@"; }
step_9() {
  local report wrong stored code revoked
  healthy openbao openbao-db || refuse "step 8 has not brought OpenBao's database back"
  kc annotate namespace openbao "cad.bootstrap/keys=$(cat "${K}/name")" --overwrite >/dev/null
  step "OpenBao, with a second listener for two holders of a share"
  bao_install "$K" root; bao_restart "$K"
  [ "$(bao_status initialized)" = true ] || refuse "the database holds no OpenBao"
  bao_open "$K"
  root_token "$K"
  # Below /logical/ only: /core/versions/ holds the releases of OpenBao that opened this database.
  stored="$(sql openbao openbao-db openbao <<<"SELECT count(*) FROM openbao_kv_store WHERE (path || key) ~ '^/logical/.*/versions/'")"
  report="$(copy check "$stored" "${AR}/transit.json")"
  note "read: $(jq -c 'del(.tenantsWrong, .transit)' <<<"$report")"
  wrong="$(rules judge "$report")"
  if [ "$(jq length <<<"$wrong")" != 0 ]; then
    unset BAO_ROOT_TOKEN; kc -n openbao scale statefulset openbao --replicas=0 >/dev/null
    bao_gone() { [ -z "$(kc -n openbao get pod openbao-0 --ignore-not-found -o name || echo unknown)" ]; }
    until_ok 120 bao_gone || fail "this copy of OpenBao is not whole, and its Pod does not stop: $(jq -r 'join("; ")' <<<"$wrong")"
    refuse "this copy of OpenBao is not whole, and was stopped: $(jq -r 'join("; ")' <<<"$wrong"). Take another backup"
  fi
  revoked="$(copy revoke-others | jq -r '"\(.revoked) old tokens revoked, \(.left) left"')"
  case "$revoked" in *" 0 left") ;; *) fail "$revoked" ;; esac
  echo '{}' | bao_root POST auth/token/revoke-self
  code="$(curl -s -o /dev/null -w '%{http_code}' -H @<(printf 'X-Vault-Token: %s\n' "$BAO_ROOT_TOKEN") "${BAO}/v1/auth/token/lookup-self")"; unset BAO_ROOT_TOKEN
  [ "$code" = 403 ] || fail "the root token still answers: ${code}"
  step "OpenBao, without that listener"
  bao_install "$K"; bao_restart "$K"; bao_open "$K"
  if second_listener; then fail "the second listener is still there"; fi
  part_service_key
  same "$(secret_field control-plane tenant-manager-gpg public-key)" "$(cat "${AR}/keys/tenant-manager-gpg.asc")" || refuse "the service's key is not the one whose public key was kept outside"
  part_api_key
  # No credential of the repository yet: nobody writes before step 12.
  if ! secret_exists control-plane tenant-manager-git; then printf 'http://%s/git/tenants.git' "$GIT_SVC" | kc -n control-plane create secret generic tenant-manager-git --from-file=remote=/dev/stdin >/dev/null; fi
  PLACEHOLDER="$(cat "${AR}/placeholder")"
  part_tenant_manager --set recovery.enabled=true --set-string "recovery.contact=${RECOVERING}"
  pf_start control-plane svc/tenant-manager 80
  code="$(echo '{}' | curl -s -o /dev/null -w '%{http_code}' -X POST -H @<(printf 'Authorization: Bearer %s\n' "$(mint operator rebuild)") -H 'content-type: application/json' --data-binary @- "http://127.0.0.1:${PF_PORT}/tenants")"
  [ "$code" = 503 ] || refuse "a test change was answered ${code}: the service is not in recovery mode"
  SAID="$(jq -r '"\(.listed) keys listed, \(.read) read; \(.tokens) tokens, \(.tenants) tenants, \(.versionsNamed) versions: 0 wrong"' <<<"$report"); ${revoked}, root token revoked, second listener gone; the service signs with its old key; a test change: 503"
}
mint() { # mint <role> <subject>: a token of the proof's issuer for ten minutes, as reference/control-plane/lib.sh makes it
  # shellcheck disable=SC2016 # JavaScript
  secret_field control-plane tenant-manager-auth signing-key | node -e '
    const { createHmac } = require("crypto"), key = Buffer.from(require("fs").readFileSync(0, "utf8").trim(), "base64"), [role, sub] = process.argv.slice(1), now = Math.floor(Date.now() / 1000);
    const b = (o) => Buffer.from(JSON.stringify(o)).toString("base64url"), t = `${b({ alg: "HS256", typ: "JWT" })}.${b({ iss: "cad-proof", aud: "tenant-manager", sub, role, iat: now, nbf: now - 60, exp: now + 600 })}`;
    process.stdout.write(`${t}.${createHmac("sha256", key).update(t).digest("base64url")}`);' "$1" "$2"
}

step_10() {
  local digest got
  digest="$(cat "${AR}/placeholder")"
  step "the registry of charts, from the archive"
  manifest() { pf_start gitops svc/registry 5000; curl -fsS -H 'Accept: application/vnd.oci.image.manifest.v1+json' "http://127.0.0.1:${PF_PORT}/v2/charts/product/manifests/${digest}"; }
  if ! manifest >/dev/null 2>&1; then
    kc -n gitops exec -i deploy/registry -- tar -C /var/lib/registry -xf - < "${AR}/registry.tar"
    kc -n gitops rollout restart deployment/registry >/dev/null; kc -n gitops rollout status deployment/registry --timeout=180s
  fi
  got="sha256:$(manifest | shasum -a 256 | cut -d' ' -f1)"
  [ "$got" = "$digest" ] || refuse "the chart ${digest} came back as ${got}"
  PLACEHOLDER="$digest"; part_applicationsets
  SAID="a chart taken by its digest is that chart; the ApplicationSets are there, their controller is at zero"
}

# The service's own command, from this Mac, in recovery mode, on the registry and the repository of the new hub.
recovery() { # recovery compare|apply <arguments>
  local verb="$1" db user password writer home="${WORK}/signer" s i=0 fpr name; shift
  [ -s "${STATE}/tm/TenantManager.Api.dll" ] || dotnet publish "${ROOT}/reference/control-plane/tenant-manager/src/TenantManager.Api" -c Release -o "${STATE}/tm" --nologo -v quiet >/dev/null || setup_fail "the command did not build"
  (umask 077; mkdir -p "$home")
  secret_field control-plane tenant-manager-gpg private-key | GNUPGHOME="$home" gpg --batch --quiet --import 2>/dev/null
  for s in "${ENVELOPES}"/B/signers/*.asc; do GNUPGHOME="$home" gpg --batch --quiet --import "$s" 2>/dev/null; done
  pf_start control-plane svc/registry-rw 5432; db="$PF_PORT"
  pf_start gitops svc/git 8080
  user="$(secret_field control-plane registry-app username)"; password="$(secret_field control-plane registry-app password)"
  writer="$(secret_field gitops git-server-users users | sed -n 's/^tenant-manager://p')"
  jq '{incident, orders}' <<<"$FILE" > "${WORK}/orders.json"
  # Settings by environment: no secret in an argument, and none in the address of the repository. The subshell
  # keeps them away from everything else that this script starts.
  (
    if [ -n "$writer" ]; then
      GIT_CONFIG_VALUE_0="Authorization: Basic $(printf 'tenant-manager:%s' "$writer" | base64 | tr -d '\n')"
      export GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=http.extraHeader GIT_CONFIG_VALUE_0
    fi
    while read -r fpr name; do export "Recovery__Signers__${i}__Name=${name}" "Recovery__Signers__${i}__Fingerprint=${fpr}"; i=$((i + 1)); done < "${ENVELOPES}/B/signers/list"
    ConnectionStrings__Registry="Host=127.0.0.1;Port=${db};Username=${user};Password=${password};Database=registry;Timeout=10" \
      GitOps__Remote="http://127.0.0.1:${PF_PORT}/git/tenants.git" GitOps__WorkDir="${WORK}/recovery" GitOps__GnupgHome="$home" \
      GitOps__SigningKey="$(secret_field control-plane tenant-manager-gpg fingerprint)" Recovery__Enabled=true Recovery__Contact="$RECOVERING" \
      dotnet "${STATE}/tm/TenantManager.Api.dll" recovery "$verb" --incident-file "${WORK}/orders.json" --known-list "${AR}/known-list.json" \
      --registry-at "$MOMENT" --openbao-at "$MOMENT" "$@"
  )
  local rc=$?
  gpgconf --homedir "$home" --kill all >/dev/null 2>&1 || true
  return "$rc"
}
step_11() {
  local n list args=() c
  [ "$#" -gt 0 ] || refuse "name each cluster: <name>=lost, or =<file made by read-cluster.sh>"
  for c in "$@"; do args+=(--cluster "$c"); done
  FILE="$(jq '.clusters = $ARGS.positional' --args "$@" <<<"$FILE")"
  mkdir -p "${STATE}/lists"; n="$(find "${STATE}/lists" -name "${INC}-*.txt" | wc -l | tr -d ' ')"; list="${STATE}/lists/${INC}-$((n + 1)).txt"
  recovery compare "${args[@]}" --out "$list" || refuse "the comparison did not make a list that can be signed"
  SAID="list ${list}, to be signed by two people, after asking who gave orders since ${MOMENT}"
}
step_12() {
  local c args=()
  [ "$#" = 3 ] || refuse "name the list and the two signatures"
  while read -r c; do args+=(--cluster "$c"); done < <(jq -r '.clusters[]' <<<"$FILE")
  # From here on the writers of the repositories have a password, new ones; the service still writes nothing.
  if ! secret_field gitops git-server-users users | grep '^tenant-manager:' >/dev/null; then
    kc -n gitops delete secret git-server-users >/dev/null; kc -n control-plane delete secret tenant-manager-git >/dev/null
    part_git_users; kc -n gitops rollout restart deployment/git >/dev/null; kc -n gitops rollout status deployment/git --timeout=180s
  fi
  recovery apply "${args[@]}" --list "$1" --signature "$2" --signature "$3" > "${WORK}/apply" 2>&1 || { tail -n 3 "${WORK}/apply" >&2; refuse "back to step 11"; }
  SAID="$(tail -n 1 "${WORK}/apply" | sed 's/^OK //')"
}

all_synced() { # as many Applications as tenants with a file, each Synced with no failed operation and no error
  local want; want="$(git -C "${WORK}/t" ls-tree --name-only HEAD tenants/ | wc -l | tr -d ' ')"
  kc -n argocd get applications -l tenant.cad/id -o json | jq -e --argjson n "$want" '(.items | length) == $n and all(.items[];
    .status.sync.status == "Synced" and (.status.operationState == null or .status.operationState.phase == "Succeeded") and ([.status.conditions[]? | select(.type == "ComparisonError")] | length) == 0)' >/dev/null
}
step_14() {
  local to
  # The lost stamp: its shared server first, or the sync would make empty databases under the same names.
  lend shared; s3n rebuild-shared newest shared > "${WORK}/newest-shared"
  to="$(rules dataMoment "$FILE" "$(jq '{shared: .log.at}' "${WORK}/newest-shared")")"
  recover data/shared "$(jq -r .folder "${WORK}/newest-shared")" "$(jq -r .target <<<"$to" | sed 's/Z$/+00:00/; s/T/ /')"
  rules reached "$FILE" "$(j data)" "$(jq -n --arg b "$(last_beat data shared)" '{shared: (if $b == "" then null else $b end)}')" >/dev/null
  stand_alone data/shared
  note "shared server back, last row $(last_beat data shared): $(sql data shared postgres <<<"SELECT string_agg(datname, ' ' ORDER BY datname) FROM pg_database WHERE datname LIKE 'tenant\\_%'")"
  part_platform_repository
  PLACEHOLDER="$(cat "${AR}/placeholder")"
  # Recovery mode off, once, before the first sync.
  part_tenant_manager
  pf_start gitops svc/git 8080; git clone --quiet "http://127.0.0.1:${PF_PORT}/git/tenants.git" "${WORK}/t"
  kc -n argocd scale deployment/argocd-applicationset-controller --replicas=1 >/dev/null
  window null
  until_ok 900 all_synced || fail "the first sync did not end: $(kc -n argocd get applications -o json | jq -r '[.items[] | "\(.metadata.name) \(.status.sync.status) \(.status.operationState.phase // "-") \(.status.operationState.message // "" | .[0:160])"] | join("; ")')"
  SAID="the tenants' data comes from: $(jq -r .said <<<"$to"); $(kc -n argocd get applications -l tenant.cad/id -o json | jq -r '.items | length') tenants Synced, no failed operation, no ComparisonError; closed until each restore is recorded and somebody else resumes it"
}
step_15() {
  local s folder
  folder="$(tr '[:upper:]' '[:lower:]' <<<"$INC")"
  for s in $SERVERS; do of_server "$s"
    if ! kc -n "$NS" get clusters.postgresql.cnpg.io "$SRV" -o json | jq -e '.spec.plugins // [] | length > 0' >/dev/null; then beat "$s"; archive_on "$s" "$folder"; fi
  done
  pf_start control-plane svc/tenant-manager 80
  curl -fsS -H @<(printf 'Authorization: Bearer %s\n' "$(mint reader rebuild)") "http://127.0.0.1:${PF_PORT}/known-list" > "${WORK}/list.json" || refuse "the service gives no last known list"
  SAID="the three servers archive again, new archive $(archive_make "${WORK}/list.json")"
}

case "$STEP" in
  1)
    if s3n incidents get evidence "incidents/${INC}.json" >/dev/null 2>&1; then refuse "the incident ${INC} is open already"; fi
    # An empty third argument is a mistake, not a loss without an intrusion.
    rules open "$(jq -n --argjson attack "$([ "$#" -ge 3 ] && echo true || echo false)" --arg i "$INC" --arg l "${1:-}" --arg a "${2:-}" --arg b "$BY" --arg n "$(now)" --arg x "${3:-}" '{incident: $i, lostAt: $l, accepted: $a, by: $b, at: $n} + (if $attack then {intrusionAt: $x} else {} end)')" > "${WORK}/inc"
    s3 incidents put evidence "incidents/${INC}.json" < "${WORK}/inc"
    FINISHED=yes; echo "OK step 1: ${INC} opened by ${BY}, loss at $1, at most $2 minutes of data$(jq -r 'if .intrusionAt then "; intrusion since \(.intrusionAt): step 9 will be refused here, a new and empty OpenBao is not built" else "" end' "${WORK}/inc")"; exit 0 ;;
  archive) rules chooseArchive "$(file)" "$(j "${1:-}")" "$(j "${2:-}")" "$(j "$BY")" "$(j "$(now)")" > "${WORK}/inc"; save < "${WORK}/inc"; FINISHED=yes; echo "OK step 2 opens $1, by ${BY}: $2"; exit 0 ;;
  moment) rules setMoment "$(file)" "$(j "${1:-}")" "$(j "$BY")" > "${WORK}/inc"; save < "${WORK}/inc"; FINISHED=yes; echo "OK moment $1, by ${BY}"; exit 0 ;;
  data) rules chooseData "$(file)" "$(j "${1:-}")" "$(j "${2:-}")" "$(j "$BY")" "$(j "$(now)")" > "${WORK}/inc"; save < "${WORK}/inc"; FINISHED=yes; echo "OK the tenants' data comes back to: $1, by ${BY}: $2"; exit 0 ;;
  accept) rules acceptGap "$(file)" "$(j "${1:-}")" "$(j "$BY")" > "${WORK}/inc"; save < "${WORK}/inc"; FINISHED=yes; echo "OK a gap of $1 minutes, accepted by ${BY}"; exit 0 ;;
  order)
    rules order "$(file)" "$(j "${1:-}")" "$(j "${2:-}")" "$(j "${3:-}")" "$(j "$BY")" "$(j "$(now)")" "$(j "${4:-}")" > "${WORK}/inc"
    save < "${WORK}/inc"; FINISHED=yes; echo "OK order $3 for $1/$2, by ${BY}: back to step 11"; exit 0 ;;
  show) f="$(file)"; jq . <<<"$f"; rules times "$f" | jq -r '.[] | "step \(.step): \(.seconds) s, \(.by): \(.said)"'; FINISHED=yes; exit 0 ;;
  *[!0-9]*) refuse "there is no step ${STEP}" ;;
esac
rules begin "$(file)" "$STEP" "$(j "$BY")" "$(j "$(now)")" > "${WORK}/inc"; save < "${WORK}/inc"; FILE="$(cat "${WORK}/inc")"
MOMENT="$(jq -r '.moment // "unknown"' <<<"$FILE")" SAID=""
if [ "$STEP" -gt 2 ]; then
  [ -s "${OPENED}/which" ] || refuse "the archive is not open on this computer: step 2 first"
  same "$(cat "${OPENED}/which")" "$(jq -r '.archive | select(.name and .sha256) | "\(.name) \(.sha256)"' <<<"$FILE")" || refuse "the archive that is open here is not the one that ${INC} recorded: step 2 first"
fi
step "step ${STEP} of ${INC}, ${BY}"
"step_${STEP}" "$@"
rules end "$FILE" "$STEP" "$(j "$(now)")" "$(j "$SAID")" > "${WORK}/inc"; save < "${WORK}/inc"
FINISHED=yes
echo; echo "OK step ${STEP}: ${SAID}"
