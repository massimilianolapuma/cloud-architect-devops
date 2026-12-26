#!/usr/bin/env bash
# On request, on the stage of up.sh: what the order of the runbook is for, by leaving parts of it out.
#   F1  the comparison left out: an older registry on newer files. The rule on the recorded head holds; two people
#       who confirm that head without comparing open a closed tenant
#   F2  a living stamp let in too early: External Secrets writes an old password over the good one; and the order
#       of step 14, which does not
#   F3  the service's key in the wrong hands: its commits are refused, a seal by the new key, the next suspension
# Not here: an image key replaced while a Pod runs (RESULTS.md, "Not exercised").
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
rm -rf "$WORK" # the next file makes its own
# shellcheck source=../control-plane/lib.sh
. "${ROOT}/reference/control-plane/lib.sh"
store_answers || setup_fail "there is no stage: run up.sh"
started=$SECONDS
tm_forward
K="$(bao_keys)"
A=pr-one B=pr-two
role_of() { echo "tenant_$(tr - _ <<<"$1")"; }
may_login() { sql data shared postgres <<<"SELECT rolcanlogin FROM pg_roles WHERE rolname = '$(role_of "$1")'"; }
login_is() { [ "$(may_login "$1")" = "$2" ]; }
file_says() { fresh_clone; sed -n 's/^lifecycle: "\(.*\)"$/\1/p' "${WORK}/tenants/tenants/$1.yaml"; }
suspend() { api POST "/tenants/$1/suspension" "$T_OPERATOR"; expect_eq "$CODE" 202 "suspension of $1"; }
suspension_applied() { [ "$(field "$1" .suspension)" = applied ]; }
service() { kc -n control-plane rollout restart deployment/tenant-manager >/dev/null; kc -n control-plane rollout status deployment/tenant-manager --timeout=300s >/dev/null; tm_forward; }
# back_to <namespace/server> <moment>: this server alone, in the living profile, from its backup
back_to() {
  of_server "$1"
  s3n root newest "$SRV" > "${WORK}/newest"
  kc -n "$NS" delete clusters.postgresql.cnpg.io "$SRV" --wait=true --timeout=180s >/dev/null
  gone() { [ -z "$(kc -n "$NS" get pvc -l "cnpg.io/cluster=${SRV}" -o name)" ]; }
  # It waits for its open sessions, three minutes at most.
  wait_for 420 "the volume of ${SRV} to go" gone || fail "the volume of ${SRV} is still there"
  recover "$1" "$(jq -r .folder "${WORK}/newest")" "$2"
  stand_alone "$1"
}
moment() { beat "$@"; sleep 3; AT="$(date -u '+%Y-%m-%d %H:%M:%S+00:00')"; sleep 3; } # sets AT; in $(...) a beat that fails would not be seen

step "two tenants"
for id in "$A" "$B"; do api POST /tenants "$T_OPERATOR" "$(onboard_body "$id" standard test)"; expect_eq "$CODE" 202 "POST /tenants ${id}"; done
for id in "$A" "$B"; do wait_state "$id" ready $(($(date +%s) + 900)) "onboarding"; done

step "F1 the registry comes back older than Git, and nobody compares"
moment control-plane/registry; M1="$AT"
suspend "$A"; wait_for 600 "the suspension of ${A}" suspension_applied "$A" || fail "F1: the suspension was not applied"
expect_eq "$(may_login "$A") $(file_says "$A")" "f suspended" "${A}, closed"
beat control-plane/registry; close_log control-plane/registry
back_to control-plane/registry "$M1"
service # in normal mode: the recovery mode was forgotten
expect_eq "$(state_of "$A")" ready "${A} in the older registry"
HEAD_1="$(head_sha)"
blocked() { api GET /reconciliation "$T_READER"; [ "$CODE" = 200 ] && [[ "$(printf '%s' "$BODY" | jq -r '.blocked // ""')" == *"is not the one that this registry recorded"* ]]; }
wait_for 240 "the service to refuse the head" blocked || fail "F1: the service does not refuse a head that its registry did not record"
end=$((SECONDS + 330)) # more than two rounds of the reconciler, which would write the file
while [ "$SECONDS" -lt "$end" ]; do guard; [ "$(head_sha)" = "$HEAD_1" ] || fail "F1: something was written from the older registry"; login_is "$A" f || fail "F1: ${A} opened"; sleep 10; done
pass "F1a the net holds: with the comparison left out nothing was written for 330 s, and ${A} stayed closed"
for t in "$T_OFF1" "$T_OFF2"; do api POST /repository-head/confirmation "$t" "{\"head\":\"${HEAD_1}\"}"; expect_eq "$CODE" 202 "confirmation of the head"; done
wait_for 900 "${A} to open" login_is "$A" t || fail "F1: expected to see ${A} opened by two people who did not compare, and it did not open"
expect_eq "$(file_says "$A")" active "the file of ${A}"
pass "F1b two people confirmed the head without a comparison, and the closed tenant was opened: this is what step 11 is for"

step "F2 OpenBao comes back older, and a living stamp is let in at once"
moment openbao/openbao-db; M2="$AT"
OLD_SUM="$(secret_field data "tenant-${B}-db" password | shasum)"
kc -n data delete secret "tenant-${B}-db" >/dev/null
new_password() { [ "$(secret_field data "tenant-${B}-db" password | shasum)" != "$OLD_SUM" ] && echo "SELECT 1" | tenant_sql "$B"; }
wait_for 300 "a new password for ${B}" new_password || fail "F2: no new password"
kc -n provisioning delete job -l "tenant.cad/id=${B}" --wait=true >/dev/null
living_sum() { secret_field "tenant-${B}" db-credentials password | shasum; }
is_good() { same "$(secret_field "tenant-${B}" db-credentials password)" "$(secret_field data "tenant-${B}-db" password)"; }
wait_for 420 "the new password at the tenant" is_good || fail "F2: the new password did not arrive"
beat openbao/openbao-db; close_log openbao/openbao-db
older_openbao() { kc -n openbao scale statefulset openbao --replicas=0 >/dev/null; kc -n openbao wait --for=delete pod/openbao-0 --timeout=120s >/dev/null 2>&1 || true; }
older_openbao; back_to openbao/openbao-db "$M2"
bao_restart "$K"; bao_open "$K" >/dev/null
nudge() { kc -n "tenant-${B}" annotate secretstore/openbao externalsecret/db-credentials "cad.recovery/nudge=$(date +%s)" --overwrite >/dev/null; }
overwritten() { nudge; [ "$(living_sum)" = "$OLD_SUM" ]; }
wait_for 420 "External Secrets to read the older OpenBao" overwritten || fail "F2: expected to see the old password written over the new one"
note "External Secrets says: $(kc -n "tenant-${B}" get externalsecret db-credentials -o json | jq -r '.status.conditions[] | "\(.type) \(.status) \(.reason)"')"
pass "F2a let in too early: the living Secret of ${B} went back to the password from before the moment, with no error"
# The right order: External Secrets stopped, each living Secret compared, the value that opens the database written
# back, then External Secrets again. The old value is what OpenBao holds now, so this is the same situation.
kc -n external-secrets scale deployment/external-secrets --replicas=0 >/dev/null
secret_field data "tenant-${B}-db" password | jq -R '{data: {password: (. | @base64)}}' > "${WORK}/living" # the living stamp still has the good one
kc -n "tenant-${B}" patch secret db-credentials --type merge --patch-file "${WORK}/living" >/dev/null; rm -f "${WORK}/living"
is_good || setup_fail "F2: the living Secret could not be set for the second half"
living_secrets; expect_eq "$LIVING_SAID" "2 living values compared, 1 newer than OpenBao and written back, 0 left" "step 14 on a living stamp"
kc -n external-secrets scale deployment/external-secrets --replicas=1 >/dev/null; kc -n external-secrets rollout status deployment/external-secrets --timeout=180s >/dev/null
end=$((SECONDS + 150)); while [ "$SECONDS" -lt "$end" ]; do nudge; is_good || fail "F2: the good password was overwritten after the comparison"; sleep 10; done
synced() { [ "$(kc -n "tenant-${B}" get externalsecret db-credentials -o json | jq -r '.status.conditions[] | select(.type == "Ready") | .status')" = True ]; }
synced || fail "F2: External Secrets does not read OpenBao, so nothing was shown"
pass "F2b in the order of step 14 the newer value was found and written back, and External Secrets left it alone for 150 s while it read OpenBao"

step "F3 the service's key is stolen"
suspend "$B"; wait_for 600 "the suspension of ${B}" suspension_applied "$B" || fail "F3: the suspension was not applied"
OLD_FPR="$FPR" OLD_HOME="$GNUPG_DIR"
# After a theft the old id leaves the project first, with its push credential; then a new key, made in OpenBao.
bao_install "$K" root >/dev/null; bao_restart "$K"; bao_open "$K" >/dev/null; root_token "$K"
gpg_key 'tenant-manager <tenant-manager@cad.local>' | jq '{data: .}' | bao_root POST secret/data/platform/tenant-manager-gpg >/dev/null
echo '{}' | bao_root POST auth/token/revoke-self; unset BAO_ROOT_TOKEN
bao_install "$K" >/dev/null; bao_restart "$K"; bao_open "$K" >/dev/null
no_second_listener || fail "F3: the second listener is still there"
new_key() { kc -n control-plane annotate secretstore/platform externalsecret/tenant-manager-gpg "cad.recovery/nudge=$(date +%s)" --overwrite >/dev/null; [ "$(secret_field control-plane tenant-manager-gpg fingerprint)" != "$OLD_FPR" ]; }
wait_for 300 "the new key" new_key || fail "F3: the new key did not arrive"
NEW_FPR="$(secret_field control-plane tenant-manager-gpg fingerprint)"
kc -n argocd patch configmap argocd-gpg-keys-cm --type merge -p "$(jq -n --arg i "${NEW_FPR: -16}" --rawfile p <(secret_field control-plane tenant-manager-gpg public-key) '{data: {($i): $p}}')" >/dev/null
for p in tenants products; do
  kc -n argocd get appproject "$p" -o json | jq --arg o "${OLD_FPR: -16}" --arg n "${NEW_FPR: -16}" '{spec: {sourceIntegrity: (.spec.sourceIntegrity | (.git.policies[].gpg.keys) |= map(if . == $o then $n else . end))}}' > "${WORK}/keys"
  kc -n argocd patch appproject "$p" --type merge --patch-file "${WORK}/keys" >/dev/null
done
# The thief opens the tenant, with the old key and the old push credential.
fresh_clone
sed -i '' 's/^lifecycle: .*/lifecycle: "active"/' "${WORK}/tenants/tenants/${B}.yaml"
GNUPGHOME="$OLD_HOME" git -C "${WORK}/tenants" -c user.name=tenant-manager -c user.email=tenant-manager@cad.local commit --quiet -a "-S${OLD_FPR}" -m "tenant(${B}): resume"
g_push -C "${WORK}/tenants" push --quiet origin HEAD:refs/heads/main
refused() { kc -n argocd get application "tenant-${B}" -o json | jq -e '[.status.conditions[]? | select(.type == "ComparisonError") | .message | test("key|signature|integrity"; "i")] | any' >/dev/null; }
wait_for 300 "Argo CD to refuse the commit" refused || fail "F3: Argo CD does not refuse a commit by the old key"
note "$(kc -n argocd get application "tenant-${B}" -o json | jq -r '[.status.conditions[] | select(.type == "ComparisonError") | .message] | first' | cut -c1-220)"
end=$((SECONDS + 150)); while [ "$SECONDS" -lt "$end" ]; do login_is "$B" f || fail "F3: the thief's commit opened ${B}"; sleep 5; done
service # with the new key; it refuses the head too
api POST "/tenants/${A}/suspension" "$T_OPERATOR"; expect_eq "$CODE" 202 "a suspension asked for before the seal"
sleep 60; expect_eq "$(file_says "$A")" active "the file of ${A}: nothing can be suspended before the seal"
pass "F3a a commit by the stolen key was refused and opened nobody; until the seal the service writes nothing either"
# Two people read the history and take the thief's change back; then the seal, by the new key, approves what is below it.
(
  umask 077; H="${WORK}/new-home"; mkdir "$H"
  secret_field control-plane tenant-manager-gpg private-key | GNUPGHOME="$H" gpg --batch --quiet --import 2>/dev/null
  sed -i '' 's/^lifecycle: .*/lifecycle: "suspended"/' "${WORK}/tenants/tenants/${B}.yaml"
  GNUPGHOME="$H" git -C "${WORK}/tenants" -c user.name=ada -c user.email=ada@cad.local commit --quiet -a "-S${NEW_FPR}" -m "seal: history read by Ada and Bea, one change of the stolen key taken back" -m "Argocd-gpg-seal: history read by Ada and Bea"
  gpgconf --homedir "$H" --kill all >/dev/null 2>&1 || true
)
g_push -C "${WORK}/tenants" push --quiet origin HEAD:refs/heads/main
SEAL="$(head_sha)"
for t in "$T_OFF1" "$T_OFF2"; do api POST /repository-head/confirmation "$t" "{\"head\":\"${SEAL}\"}"; expect_eq "$CODE" 202 "confirmation of the seal"; done
wait_for 600 "the suspension of ${A} after the seal" suspension_applied "$A" || fail "F3: the service does not suspend after the seal"
expect_eq "$(may_login "$A") $(may_login "$B")" "f f" "logins of both tenants"
if refused; then fail "F3: the error is still there after the seal"; fi
pass "F3b after a seal by the new key, confirmed by two people, the waiting suspension was written and applied; ${B} never opened"
echo; echo "OK F1 to F3 passed in $((SECONDS - started)) s"
