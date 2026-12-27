#!/usr/bin/env bash
# P1, on the stage of up.sh: three tenants with data, what changes after the moment that a rebuild will come back
# to, and the two archives. What P2 and P3 compare with goes to ${STATE}/expect, outside the repository.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
rm -rf "$WORK" # the next file makes its own
# The API, its tokens and the clones: the helpers of the control plane's own proof.
# shellcheck source=../control-plane/lib.sh
. "${ROOT}/reference/control-plane/lib.sh"
store_answers || setup_fail "there is no stage: run up.sh"
E="${STATE}/expect"
(umask 077; mkdir -p "$E")
tm_forward

step "P1 three tenants with data"
api GET /tenants "$T_READER"; expect_eq "$(printf '%s' "$BODY" | jq length)" 0 "tenants in the registry (task testbed:down, then task controlplane:up)"
[ -z "$(head_sha)" ] || setup_fail "tenants.git is not empty: task testbed:down, then task controlplane:up"
onboard() { api POST /tenants "$T_OPERATOR" "$(onboard_body "$1" standard test)"; expect_eq "$CODE" 202 "POST /tenants $1"; }
rows() { # rows <id> <number>
  tenant_sql "$1" <<EOF_ROWS
CREATE TABLE orders (id int PRIMARY KEY, body text NOT NULL);
INSERT INTO orders SELECT g, md5('$1' || g) FROM generate_series(1, $2) g;
EOF_ROWS
}
known_list() { api GET /known-list "$T_READER"; expect_eq "$CODE" 200 "GET /known-list"; printf '%s' "$BODY" > "$1"; }
for id in pr-acme pr-initech gone-pr; do onboard "$id"; done
for id in pr-acme pr-initech gone-pr; do wait_state "$id" ready $(($(date +%s) + 900)) "onboarding"; done
rows pr-acme 5000; rows pr-initech 1000
# L13 of ADR 0014, added on 2026-12-27, NOT RUN YET: pr-acme has the login of a release, and its owner has left the list. It has no
# product, so nobody works there as the owner.
api PUT /tenants/pr-acme/logins "$T_OPERATOR" '{"logins":["1.8"]}'; expect_eq "$CODE" 202 "the logins of pr-acme"
wait_field pr-acme .loginsWait false 900 "the logins of pr-acme"
expect_eq "$(field pr-acme .state) $(owner_secret pr-acme)" "ready tenant-pr-acme--owner-db" "pr-acme with its list: state, and the Secret of its owner"
secrets_of_data="$(kc -n data get secrets -o name)" || fail "the Secrets of data cannot be read"
grep -x secret/tenant-pr-acme--owner-db <<<"$secrets_of_data" >/dev/null || fail "the look does not find even the Secret that the owner has now"
if grep -x secret/tenant-pr-acme-db <<<"$secrets_of_data" >/dev/null; then fail "the owner's Secret of before is still there"; fi
secret_field data tenant-pr-acme--r-1-8-db password > "${E}/pr-acme.release-1"
# An archive from before the third tenant: P2 tears a copy with it.
known_list "${WORK}/list-1.json"
archive_make "${WORK}/list-1.json"; echo "$ARCHIVE_NAME" > "${E}/archive-old"
# Purged after that archive and before the moment: P2 reads OpenBao beside the archive that still has its key.
api DELETE /tenants/gone-pr "$T_OFF1"; expect_eq "$CODE" 202 "offboarding of gone-pr"
api POST /tenants/gone-pr/offboarding/approval "$T_OFF2"; expect_eq "$CODE" 202 "approval of it by somebody else"
wait_state gone-pr deleted $(($(date +%s) + 900)) "the purge of gone-pr"
onboard pr-globex; wait_state pr-globex ready $(($(date +%s) + 900)) "onboarding"; rows pr-globex 3000
for id in pr-acme pr-globex pr-initech; do tenant_sql "$id" < "${PR}/sql/sums.sql" > "${E}/${id}.sums"; note "${id}: $(cat "${E}/${id}.sums")"; done
pass "P1a three tenants ready, each with its rows"

step "P1 the moment, and what changes after it"
known_list "${WORK}/list-2.json"
beat control-plane/registry openbao/openbao-db
sleep 3; now > "${E}/moment"; sleep 3
note "the moment that the rebuild comes back to: $(cat "${E}/moment")"
# After it, a suspension that only Git holds: neither the registry's copy nor the last known list has it.
api POST /tenants/pr-initech/suspension "$T_OPERATOR"; expect_eq "$CODE" 202 "suspension of pr-initech"
applied() { [ "$(field pr-initech .suspension)" = applied ]; }
wait_for 600 "the suspension of pr-initech" applied || fail "the suspension of pr-initech was not applied"
# After it, a new password for pr-acme. The Secret is immutable, so it is deleted and made again; the
# provisioning Job, made again too, brings the new value to OpenBao.
owner_password pr-acme > "${E}/pr-acme.password-1"
kc -n data delete secret "$(owner_secret pr-acme)" >/dev/null
changed() { [ "$(owner_password pr-acme)" != "$(cat "${E}/pr-acme.password-1")" ] && echo "SELECT 1" | tenant_sql pr-acme; }
wait_for 300 "the new password of pr-acme" changed || fail "pr-acme got no new password"
owner_password pr-acme > "${E}/pr-acme.password-2"
kc -n provisioning delete job -l tenant.cad/id=pr-acme --wait=true >/dev/null
delivered() { [ "$(secret_field tenant-pr-acme db-credentials password)" = "$(cat "${E}/pr-acme.password-2")" ]; }
wait_for 420 "the new password in OpenBao" delivered || fail "the new password of pr-acme did not reach the tenant through OpenBao"
# A database that no tenant has: step 14 has to ask what becomes of it.
sql data shared postgres <<<"CREATE ROLE tenant_pr_stray LOGIN"; sql data shared postgres <<<"CREATE DATABASE tenant_pr_stray OWNER tenant_pr_stray"
for s in $SERVERS; do beat "$s"; done
# shellcheck disable=SC2086 # three servers
close_log $SERVERS
archive_make "${WORK}/list-2.json"; echo "$ARCHIVE_NAME" > "${E}/archive"
sleep 1; now > "${E}/lost"
fresh_clone; git -C "${WORK}/tenants" log -1 --format=%H main > "${E}/head"
note "the loss: $(cat "${E}/lost"); archive $(cat "${E}/archive")"
pass "P1b after the moment: pr-initech suspended in Git only, a new password for pr-acme; every log file is in the store"
