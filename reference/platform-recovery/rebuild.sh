#!/usr/bin/env bash
# One step of the runbook (RUNBOOK.md, ADR 0017). REBUILD_BY is the name of who acts.
#   rebuild.sh <incident> 1 <time of the loss> <minutes that may be lost> [<start of the intrusion>]
#   rebuild.sh <incident> archive <name> <reason>                             the archive that step 2 opens, by name
#   rebuild.sh <incident> moment <time>                                       the moment to come back to
#   rebuild.sh <incident> data latest|<time> <reason>                         the same for the tenants' data; after an intrusion somebody has to
#   rebuild.sh <incident> accept <minutes>                                    somebody accepts a larger gap, by name
#   rebuild.sh <incident> extra <database> remove|stay <reason>               a database that no living tenant has (step 14)
#   rebuild.sh <incident> leftover <tenant> <generation> <reason>             old keys that an earlier recovery left (step 9)
#   rebuild.sh <incident> order <tenant> <generation> <order> [<from>]        what a person said of a tenant
#   rebuild.sh <incident> <step> [arguments]                                  2 4 6 7 8 9 10 11 12 14 15
#     2 [name of an archive]; without it the recorded one, or the newest
#     11 --move-records store|"store:<name> and <name>"|none:<name> <cluster>=lost|<file of read-cluster.sh>...     12 <list> <signature> <signature>
#   rebuild.sh <incident> dead <step> <reason>                                its try was killed: somebody else may begin
#   rebuild.sh <incident> close                                               the opened envelopes go from this computer
#   rebuild.sh <incident> show                                                the file, and the time of each step
# A step reads the incident file, refuses a state that it does not expect, ends with a line that begins with OK,
# and can be run again by somebody else. One step runs at a time. The incident file is in the store, outside the
# platform; every write of it goes through incident.mjs, so that nobody's order is lost while a step runs.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
require_machine "$ROOT"
TRY="" # the id of this try, once the incident file has it
leave() { # an end without OK: nothing that this try opened stays open, and the incident file says that it failed
  local rc=$? mark=0
  set +e
  if [ "$FINISHED" != yes ] && [ -n "$TRY" ]; then
    # OpenBao carries the mark of the try that has it. That decides, whatever the store or the incident file says.
    if [ "$STEP" = 9 ]; then bao_stop "$TRY"; fi
    if [ "$STEP" = 2 ]; then (archive_close); fi
    incident failed "$(j "$TRY")" "$(j "$(now)")" >/dev/null; mark=$?
    case "$mark" in
      0) ;;
      3) (archive_close); echo "this try of step ${STEP} does not count any more: the envelopes on this computer are closed" >&2 ;;
      *) echo "the incident file still says that step ${STEP} runs. When the store answers: rebuild.sh ${INC} dead ${STEP} <reason>" >&2 ;;
    esac
  fi
  (exit "$rc"); finish
}
# In front of each act that cannot be taken back. What is left: a try that is called dead after this look still does
# the act that follows, to its end. Never call it in $(...): there it could not end the step.
still() { [ -z "$TRY" ] || incident still "$(j "$TRY")" >/dev/null || exit $?; }
trap leave EXIT
trap 'exit 130' INT HUP
trap 'exit 143' TERM
INC="${1:?usage: rebuild.sh <incident> <step> [arguments]}" STEP="${2:?which step?}"; shift 2
BY="${REBUILD_BY:-}"
if ! store_there || ! store_answers; then refuse "the store outside the platform does not answer"; fi
K="${OPENED}/stick/openbao" AR="${OPENED}/archive"
RECOVERING="platform recovery ${INC}"

step_2() {
  local name; name="${1:-$(jq -r '.chosen.name // .archive.name // empty' <<<"$FILE")}"
  name="${name:-$(archive_newest)}"; [ -n "$name" ] || refuse "there is no archive in the store"
  archive_unseal "$name"
  FILE="$(rules archive "$FILE" "$ARCHIVE_SAYS" "$(j "$BY")" "$(j "$(now)")")" || exit 3 # and `leave` closes what is open
  archive_unpack
  MADE="$(jq -n --argjson a "$ARCHIVE_SAYS" '{opened: $a}')"
  SAID="$(jq -r '.archive | "signature good, \(.name), made at \(.madeAt), \(.minutes) minutes before the loss" + (if .reason then "; taken by its name by \(.chosenBy): \(.reason)" else "" end)' <<<"$FILE")"
}

step_4() {
  local tenants ready
  bash "${ROOT}/reference/testbed/profile.sh"; restore_context
  tenants="$(kc get namespaces -l tenant.cad/id -o name)" || fail "the namespaces cannot be read"
  [ -z "$tenants" ] || refuse "there are tenants on this cluster: it is not a new place"
  part_images
  ready="$(kc get nodes -o json | jq '[.items[] | select(any(.status.conditions[]; .type == "Ready" and .status == "True"))] | length')" || fail "the nodes cannot be read"
  [ "$ready" -gt 0 ] || fail "no node is ready"
  SAID="${ready} node ready, no tenant on it"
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
      still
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
  local n id v
  gpg_values=()
  for n in "KEY_ID tenant-manager-gpg" "WRITER_KEY_ID release-writer-gpg" "WRITER_PROD_KEY_ID release-writer-prod-gpg" "EMERGENCY_KEY_ID release-emergency-gpg"; do
    read -r id n <<<"$n"
    printf -v "$id" '%s' "$(GNUPGHOME="${OPENED}/gpg" gpg --batch --with-colons --show-keys "${AR}/keys/${n}.asc" | awk -F: '/^fpr:/ { print substr($10, length($10) - 15); exit }')"
    v="${!id}"; [ "${#v}" = 16 ] || fail "the archive's public key ${n} cannot be read"
    gpg_values+=(--set-file "configs.gpg.keys.${!id}=${AR}/keys/${n}.asc")
  done
}
step_7() {
  local n image id compared=0 other="" unknown="" apps sets
  part_operators
  for n in release-writer-gpg release-writer-prod-gpg release-emergency-gpg; do kc apply --server-side --force-conflicts -f - < "${OPENED}/stick/${n}.json" >/dev/null; done
  archive_key_ids
  # The keys on the stick are those whose public halves the archive holds: an envelope of another year is not.
  for n in release-writer-gpg release-writer-prod-gpg release-emergency-gpg; do
    same "$(jq -r '.data["public-key"] | @base64d' "${OPENED}/stick/${n}.json")" "$(cat "${AR}/keys/${n}.asc")" || refuse "the envelope's ${n} is not the key that the archive knows"
  done
  # The controller that makes Applications stays at zero: a window stops syncs, not the deletion of a tenant
  # whose file is missing.
  still
  part_argocd --set applicationSet.replicas=0
  part_registry_secret
  part_project
  window products "$DENY_ALL"; window tenants "$DENY_ALL"
  apps="$(kc -n argocd get applications -o name)" || fail "the Applications cannot be read"
  [ -z "$apps" ] || refuse "there are Applications already"
  sets="$(kc -n argocd get deployment argocd-applicationset-controller -o json | jq -r '"\(.spec.replicas) \(.status.readyReplicas // 0)"')" || fail "the ApplicationSet controller cannot be read"
  [ "$sets" = "0 0" ] || refuse "the ApplicationSet controller runs"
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

copy() { printf '%s\n' "$BAO_ROOT_TOKEN" | BAO="$BAO" BAO_CA_FILE="$BAO_CA_FILE" node "${PR}/openbao-copy.mjs" "$@"; }
# the registry's tenants, as JSON: [{id, state, tier, movePhase, generation, dataGone, copyGone, oldCopy, livedAs, logins, loginsLeave}];
# copyGone, oldCopy and livedAs are what a move between hubs left here (openbao-copy.mjs, PARTS). The last two are the logins of the releases,
# through to_jsonb: a backup from before ADR 0014 does not have the columns, and says null
registry_rows() { sql control-plane registry registry <<<"SELECT coalesce(json_agg(json_build_object('id', id, 'state', state, 'tier', tier, 'movePhase', move_phase, 'generation', generation, 'dataGone', data_gone, 'copyGone', coalesce((hub_move->>'CopyGone')::boolean, false), 'oldCopy', coalesce((hub_move->>'OldCopy')::boolean, false), 'livedAs', (hub_move->'Before'->>'Generation')::int, 'logins', to_jsonb(t)->'logins', 'loginsLeave', to_jsonb(t)->'logins_leave') ORDER BY id), '[]') FROM tenants t"; }
step_9() {
  local report wrong stored code revoked
  healthy openbao openbao-db || refuse "step 8 has not brought OpenBao's database back"
  healthy control-plane registry || refuse "step 8 has not brought the registry back"
  still
  kc annotate namespace openbao "cad.bootstrap/keys=$(cat "${K}/name")" "cad.bootstrap/configured-" --overwrite >/dev/null
  bao_keys_owner "$(cat "${K}/name")"
  step "OpenBao, with a second listener for two holders of a share"
  # Taken before anything of it changes; in a new cluster, as soon as it is there: its Pod waits for a key.
  bao_take "$TRY"
  bao_install "$K" root; bao_take "$TRY" new; bao_mine "$TRY"; bao_restart "$K"
  [ "$(bao_status initialized)" = true ] || refuse "the database holds no OpenBao"
  bao_open "$K"
  root_token "$K"
  # Below /logical/ only: /core/versions/ holds the releases of OpenBao that opened this database.
  stored="$(sql openbao openbao-db openbao <<<"SELECT count(*) FROM openbao_kv_store WHERE (path || key) ~ '^/logical/.*/versions/'")"
  # The registry came back to the same moment, so it says which tenants have to be in OpenBao, and which were purged.
  registry_rows > "${WORK}/registry.json" || fail "the registry cannot be read"
  report="$(copy check "$stored" "$AR" "${WORK}/registry.json")" || fail "OpenBao cannot be read whole"
  note "read: $(jq -c 'del(.tenantsWrong, .transit)' <<<"$report")"
  wrong="$(rules judge "$report" "$FILE")"
  if [ "$(jq length <<<"$wrong")" != 0 ]; then
    bao_stop "$TRY" || fail "this copy of OpenBao is not whole, and its Pod does not stop"
    refuse "this copy of OpenBao is not whole, and was stopped: $(jq -r 'join("; ")' <<<"$wrong"). Take another backup"
  fi
  bao_mine "$TRY"
  revoked="$(copy revoke-others | jq -r '"\(.revoked) old tokens revoked, \(.left) left"')"
  case "$revoked" in *" 0 left") ;; *) fail "$revoked" ;; esac
  echo '{}' | bao_root POST auth/token/revoke-self
  code="$(bao_curl -s -o /dev/null -w '%{http_code}' -H @<(printf 'X-Vault-Token: %s\n' "$BAO_ROOT_TOKEN") "${BAO}/v1/auth/token/lookup-self")"; unset BAO_ROOT_TOKEN
  [ "$code" = 403 ] || fail "the root token still answers: ${code}"
  step "OpenBao, without that listener"
  bao_mine "$TRY"; bao_install "$K"; bao_mine "$TRY"; bao_restart "$K"; bao_open "$K"
  no_second_listener || fail "the second listener is still there"
  part_service_key
  same "$(secret_field control-plane tenant-manager-gpg public-key)" "$(cat "${AR}/keys/tenant-manager-gpg.asc")" || refuse "the service's key is not the one whose public key was kept outside"
  part_api_key
  # No credential of the repository yet: nobody writes before step 12.
  if ! secret_exists control-plane tenant-manager-git; then printf 'http://%s/git/tenants.git' "$GIT_SVC" | kc -n control-plane create secret generic tenant-manager-git --from-file=remote=/dev/stdin >/dev/null; fi
  PLACEHOLDER="$(cat "${AR}/placeholder")"
  bao_mine "$TRY"
  part_tenant_manager --set recovery.enabled=true --set-string "recovery.contact=${RECOVERING}"
  pf_start control-plane svc/tenant-manager 80
  code="$(echo '{}' | curl -s -o /dev/null -w '%{http_code}' -X POST -H @<(printf 'Authorization: Bearer %s\n' "$(mint operator rebuild)") -H 'content-type: application/json' --data-binary @- "http://127.0.0.1:${PF_PORT}/tenants")"
  [ "$code" = 503 ] || refuse "a test change was answered ${code}: the service is not in recovery mode"
  kc annotate namespace openbao "cad.bootstrap/configured=$(cat "${K}/name")" --overwrite >/dev/null
  SAID="$(jq -r '"\(.listed) keys listed, \(.read) read; \(.tokens) tokens, \(.versionsNamed) versions, \(.living) living tenants with both parts: 0 wrong; \(.purgedSince) purged since the archive, \(.otherGeneration) ids used again"' <<<"$report"); ${revoked}, root token revoked, second listener gone; the service signs with its old key; a test change: 503"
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
  manifest() { curl -fsS -H 'Accept: application/vnd.oci.image.manifest.v1+json' "http://127.0.0.1:${PF_PORT}/v2/charts/product/manifests/${digest}"; }
  # Always, also in a second try: one manifest that answers does not say that every chart arrived.
  still
  kc -n gitops exec -i deploy/registry -- tar -C /var/lib/registry -xf - < "${AR}/registry.tar"
  kc -n gitops rollout restart deployment/registry >/dev/null; kc -n gitops rollout status deployment/registry --timeout=180s
  pf_start gitops svc/registry 5000 # not inside $(...): nobody would end it
  got="sha256:$(manifest | shasum -a 256 | cut -d' ' -f1)"
  [ "$got" = "$digest" ] || refuse "the chart ${digest} came back as ${got}"
  PLACEHOLDER="$digest"; part_applicationsets
  SAID="a chart taken by its digest is that chart; the ApplicationSets are there, their controller is at zero"
}

# The service's own command, from this Mac, in recovery mode, on the registry and the repository of the new hub.
# It is called before `||`, where bash ignores a command that fails: so each one is checked by name.
recovery() { # recovery compare|apply <arguments>
  local verb="$1" db user password writer home="${WORK}/signer" s i=0 fpr name; shift
  [ -s "${STATE}/tm/TenantManager.Api.dll" ] || dotnet publish "${ROOT}/reference/control-plane/tenant-manager/src/TenantManager.Api" -c Release -o "${STATE}/tm" --nologo -v quiet >/dev/null || setup_fail "the command did not build"
  (umask 077; mkdir -p "$home")
  secret_field control-plane tenant-manager-gpg private-key | GNUPGHOME="$home" gpg --batch --quiet --import 2>/dev/null || fail "the service's key was not read"
  for s in "${ENVELOPES}"/B/signers/*.asc; do GNUPGHOME="$home" gpg --batch --quiet --import "$s" 2>/dev/null || fail "${s} is not a public key"; done
  pf_start control-plane svc/registry-rw 5432; db="$PF_PORT"
  pf_start gitops svc/git 8080
  user="$(secret_field control-plane registry-app username)"; password="$(secret_field control-plane registry-app password)"
  [ -n "$user" ] && [ -n "$password" ] || fail "the registry's credential was not read"
  writer="$(secret_field gitops git-server-users users | sed -n 's/^tenant-manager://p')"
  jq '{incident, orders}' <<<"$FILE" > "${WORK}/orders.json" || fail "the orders were not written"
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
read_transit_keys() { "${PR}/read-transit-keys.sh" "$CTX"; } # the names, with a role that reads no key
names_of_keys() { [ ! -s "${1%.txt}.keys.json" ] || printf '%s' "${1%.txt}.keys.json"; } # names_of_keys <list>: the file of names that belongs to it
step_11() {
  local n list args=() c
  [ "${1:-}" = --move-records ] || refuse "say first who knows of the moves between hubs: --move-records store, \"store:<name> and <name>\" or none:<name> (RUNBOOK.md, step 11)"
  rules moveRecords "$(j "${2:-}")" >/dev/null || exit 3
  MOVES="$2"; args=(--move-records "$MOVES"); shift 2
  [ "$#" -gt 0 ] || refuse "name each cluster: <name>=lost, or =<file made by read-cluster.sh>"
  for c in "$@"; do args+=(--cluster "$c"); done
  MADE="$(jq -n --arg m "$MOVES" '{moves: $m, clusters: $ARGS.positional}' --args "$@")"
  mkdir -p "${STATE}/lists"; n="$(find "${STATE}/lists" -name "${INC}-*.txt" | wc -l | tr -d ' ')"; list="${STATE}/lists/${INC}-$((n + 1)).txt"
  # Which keys in OpenBao belong to nobody. It is a report: without the names the list is made all the same, and says so.
  if read_transit_keys > "${list%.txt}.keys.json"; then args+=(--transit-keys "$(names_of_keys "$list")")
  else rm -f "${list%.txt}.keys.json"; note "the names of the keys in OpenBao were NOT read: the list says so"; fi
  recovery compare "${args[@]}" --out "$list" || refuse "the comparison did not make a list that can be signed"
  SAID="list ${list}, to be signed by two people, after asking who gave orders since ${MOMENT}"
}
step_12() {
  local c args=()
  [ "$#" = 3 ] || refuse "name the list and the two signatures"
  args=(--move-records "$(jq -er .moves <<<"$FILE")") || refuse "step 11 did not record who knows of the moves between hubs: run it again"
  while read -r c; do args+=(--cluster "$c"); done < <(jq -r '.clusters[]' <<<"$FILE")
  c="$(names_of_keys "$1")"; [ -z "$c" ] || args+=(--transit-keys "$c") # those that the signed list was made with
  # From here on the writers of the repositories have a password, new ones; the service still writes nothing.
  # A try killed between the two Secrets, or before the restart, is brought to its end.
  if ! git_writers_agree; then
    still
    kc -n gitops delete secret git-server-users --ignore-not-found >/dev/null; kc -n control-plane delete secret tenant-manager-git --ignore-not-found >/dev/null
    part_git_users
    git_writers_agree || fail "the writers' passwords and tenant-manager's do not agree"
  fi
  kc -n gitops rollout restart deployment/git >/dev/null; kc -n gitops rollout status deployment/git --timeout=180s
  still
  recovery apply "${args[@]}" --list "$1" --signature "$2" --signature "$3" > "${WORK}/apply" 2>&1 || { tail -n 3 "${WORK}/apply" >&2; refuse "back to step 11"; }
  SAID="$(applied_says "${WORK}/apply")"
}

# The last line, and every file that a person now carries to the other hub: on the screen and, with the end of the step, in the incident file.
applied_says() { tail -n 1 "$1" | sed 's/^OK //'; grep '^FOR THE OTHER HUB: ' "$1" || true; }

# strangers: databases and roles tenant_* of the shared server that no living tenant of the registry
# should have there: a purged one, or a premium one, whose data has moved. Argo CD
# would never look at them, and nobody would know of their data. Refused until a person has said what becomes of each.
# A login's rights in its database went with that database, if it had to go too: so the server is asked again before each
# name. Beside a living database they are taken away first, because PostgreSQL drops no role that has any.
strangers() {
  local found rows said n db owns
  tenant_things() { sql data shared postgres <<<"SELECT coalesce(json_agg(x), '[]') FROM (SELECT 'database' AS kind, datname AS name FROM pg_database WHERE datname LIKE 'tenant\\_%' UNION ALL SELECT 'role', rolname FROM pg_roles WHERE rolname LIKE 'tenant\\_%') x"; }
  found="$(tenant_things)" || fail "the databases of the shared server cannot be read"
  rows="$(registry_rows)" || fail "the registry cannot be read"
  said="$(rules extras "$FILE" "$found" "$rows")" || exit 3
  # The names have passed the rule: tenant_, letters, digits, underscores.
  for n in $(jq -r '.remove[]' <<<"$said"); do
    still
    found="$(tenant_things)" || fail "the databases of the shared server cannot be read"
    db="${n%__r_*}"
    if [ "$db" != "$n" ] && jq -e --arg d "$db" --arg n "$n" 'any(.[]; .kind == "database" and .name == $d) and any(.[]; .kind == "role" and .name == $n)' <<<"$found" >/dev/null; then
      # As in take_release_rights of ../tenant-recovery/restore.sh: DROP OWNED deletes what the login owns, and that is the tenant's.
      owns="$(sql data shared "$db" <<<"SET search_path = pg_catalog; SELECT count(*) FROM pg_shdepend s JOIN pg_roles r ON r.oid = s.refobjid WHERE s.refclassid = 'pg_authid'::regclass AND s.deptype = 'o' AND s.dbid = (SELECT oid FROM pg_database WHERE datname = current_database()) AND r.rolname = '${n}'")" || fail "what ${n} owns in ${db} cannot be read"
      [ "$owns" = 0 ] || fail "${n} owns something in ${db}: DROP OWNED would delete it. A person gives it to another owner first, or says that ${n} stays"
      sql data shared "$db" <<<"DROP OWNED BY \"${n}\""
    fi
    sql data shared postgres <<<"DROP DATABASE IF EXISTS \"${n}\" WITH (FORCE)"; sql data shared postgres <<<"DROP ROLE IF EXISTS \"${n}\""
    note "removed, by order: ${n}"
  done
  for n in $(jq -r '.stay[]' <<<"$said"); do
    if jq -e --arg n "$n" 'any(.[]; .kind == "role" and .name == $n)' <<<"$found" >/dev/null; then sql data shared postgres <<<"ALTER ROLE \"${n}\" NOLOGIN"; fi
    note "stays, by order, and nobody logs in: ${n}"
  done
  found="$(tenant_things)" || fail "the databases of the shared server cannot be read"
  jq -e --argjson s "$said" '[.[].name] | any(. as $n | $s.remove | index($n)) | not' <<<"$found" >/dev/null || fail "a database that had to go is still there"
  STRANGERS="$(jq -r '"\(.remove | length) databases removed by order, \(.stay | length) kept" + (if (.missing | length) > 0 then "; not on the server: \(.missing | join(" "))" else "" end)' <<<"$said")"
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
  strangers
  still
  # The server that came back has a new CA.
  part_shared_ca
  still
  part_platform_repository
  PLACEHOLDER="$(cat "${AR}/placeholder")"
  # Recovery mode off, once, before the first sync.
  still
  part_tenant_manager
  pf_start gitops svc/git 8080; git clone --quiet "http://127.0.0.1:${PF_PORT}/git/tenants.git" "${WORK}/t"
  still
  kc -n argocd scale deployment/argocd-applicationset-controller --replicas=1 >/dev/null
  first_sync
  SAID="the tenants' data comes from: $(jq -r .said <<<"$to"); ${STRANGERS}; ${FIRST_SYNC}, no failed operation, no ComparisonError; closed until each restore is recorded and somebody else resumes it"
}
step_15() {
  local s folder
  folder="$(tr '[:upper:]' '[:lower:]' <<<"$INC")"
  for s in $SERVERS; do of_server "$s"
    # The base backup that ended says that a server is done, not the plugin: a try may have stopped between them.
    if [ "$(backup_phase "$NS" "${SRV}-${folder}")" != completed ]; then still; archive_on "$s" "$folder"; fi
  done
  pf_start control-plane svc/tenant-manager 80
  curl -fsS -H @<(printf 'Authorization: Bearer %s\n' "$(mint reader rebuild)") "http://127.0.0.1:${PF_PORT}/known-list" > "${WORK}/list.json" || refuse "the service gives no last known list"
  still
  archive_make "${WORK}/list.json"
  SAID="the three servers archive again, new archive ${ARCHIVE_NAME}, read back from the store; the opened envelopes are gone from this computer"
}

said() { FINISHED=yes; echo "OK $*"; exit 0; }
me="$(j "$BY")" on="$(j "$(now)")"
case "$STEP" in
  1)
    # An empty third argument is a mistake, not a loss without an intrusion.
    FILE="$(incident open "$(jq -n --argjson attack "$([ "$#" -ge 3 ] && echo true || echo false)" --arg i "$INC" --arg l "${1:-}" --arg a "${2:-}" --arg b "$BY" --arg n "$(now)" --arg x "${3:-}" '{incident: $i, lostAt: $l, accepted: $a, by: $b, at: $n} + (if $attack then {intrusionAt: $x} else {} end)')")"
    said "step 1: ${INC} opened by ${BY}, loss at $1, at most $2 minutes of data$(jq -r 'if .intrusionAt then "; intrusion since \(.intrusionAt): step 9 will be refused here, a new and empty OpenBao is not built" else "" end' <<<"$FILE")" ;;
  archive) incident chooseArchive "$(j "${1:-}")" "$(j "${2:-}")" "$me" "$on" >/dev/null; said "step 2 opens $1, by ${BY}: $2" ;;
  moment) incident setMoment "$(j "${1:-}")" "$me" >/dev/null; said "moment $1, by ${BY}" ;;
  data) incident chooseData "$(j "${1:-}")" "$(j "${2:-}")" "$me" "$on" >/dev/null; said "the tenants' data comes back to: $1, by ${BY}: $2" ;;
  accept) incident acceptGap "$(j "${1:-}")" "$me" >/dev/null; said "a gap of $1 minutes, accepted by ${BY}" ;;
  extra) incident chooseExtra "$(j "${1:-}")" "$(j "${2:-}")" "$(j "${3:-}")" "$me" "$on" >/dev/null; said "$1: $2, by ${BY}: $3" ;;
  dead) incident dead "$(j "${1:-}")" "$(j "${2:-}")" "$me" "$on" >/dev/null; said "step $1 is not running any more, by ${BY}: $2" ;;
  leftover) incident chooseLeftover "$(j "${1:-}")" "$(j "${2:-}")" "$(j "${3:-}")" "$me" "$on" >/dev/null; said "what is left of $1/$2 in OpenBao may pass, by ${BY}: $3" ;;
  order) incident order "$(j "${1:-}")" "$(j "${2:-}")" "$(j "${3:-}")" "$me" "$on" "$(j "${4:-}")" >/dev/null; said "order $3 for $1/$2, by ${BY}: back to step 11" ;;
  close) archive_close; said "nothing of the envelopes is open on this computer; step 2 opens them again" ;;
  show) FILE="$(incident read)"; jq . <<<"$FILE"; rules times "$FILE" | jq -r '.[] | "step \(.step): \(.seconds) s, \(.by): \(.said)"'; FINISHED=yes; exit 0 ;;
  *[!0-9]*) refuse "there is no step ${STEP}" ;;
esac
id="$(openssl rand -hex 8)"
FILE="$(incident begin "$STEP" "$me" "$on" "$(j "$id")")"; TRY="$id"
MOMENT="$(jq -r '.moment // "unknown"' <<<"$FILE")" SAID="" MADE="{}"
if [ "$STEP" -gt 2 ]; then
  [ -s "${OPENED}/which" ] || refuse "the archive is not open on this computer: step 2 first"
  same "$(cat "${OPENED}/which")" "$(jq -r '.archive | select(.name and .sha256) | "\(.name) \(.sha256)"' <<<"$FILE")" || refuse "the archive that is open here is not the one that ${INC} recorded: step 2 first"
fi
step "step ${STEP} of ${INC}, ${BY}"
"step_${STEP}" "$@"
incident finish "$(j "$TRY")" "$(j "$(now)")" "$(j "$SAID")" "$MADE" >/dev/null
FINISHED=yes
if [ "$STEP" = 15 ]; then archive_close; fi
echo; echo "OK step ${STEP}: ${SAID}"
