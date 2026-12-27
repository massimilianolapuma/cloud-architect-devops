#!/usr/bin/env bash
# P3, after step 14 of a rebuild: people record the restores and resume the tenants, and what is there is compared
# with what before.sh wrote down.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
rm -rf "$WORK" # the next file makes its own
# shellcheck source=../control-plane/lib.sh
. "${ROOT}/reference/control-plane/lib.sh"
E="${STATE}/expect"
[ -s "${E}/lost" ] || setup_fail "there is nothing to compare with: run before.sh"
tm_forward
# opens <id> <file with a password>: whether the tenant's role gets in with it, over TCP
opens() { local role; role="tenant_$(tr - _ <<<"$1")"
  kc -n data exec -i shared-1 -c postgres -- sh -c 'read -r PGPASSWORD || true; export PGPASSWORD; psql -X -tA "host=127.0.0.1 sslmode=require user=$1 dbname=$1 connect_timeout=5" -c "SELECT 1"' _ "$role" < "$2" >/dev/null 2>&1; }
closed() { # closed <id>: no login, whatever the password; no Secret for a product
  owner_password "$1" > "${WORK}/pw"; echo >> "${WORK}/pw"
  if opens "$1" "${WORK}/pw"; then fail "$1 is closed and its role gets in"; fi
  expect_eq "$(sql data shared postgres <<<"SELECT rolcanlogin FROM pg_roles WHERE rolname = 'tenant_$(tr - _ <<<"$1")'")" f "$1: its role may log in"
  expect_eq "$(kc -n "tenant-$1" get secret db-credentials -o name --ignore-not-found)" "" "$1: a credential for a product"
}
SIGNING_KEY="$(secret_field control-plane tenant-manager-auth signing-key)" # the helpers have dropped it
T_SAME="$(mint operator offboarder-1)" # the person who records the restores, with the operator's role
unset SIGNING_KEY

# L13 of ADR 0014, added on 2026-12-27, NOT RUN YET: the list came back with the tenants repository.
release_opens() { # with the password of that file, over TCP
  { cat "$1"; echo; } | kc -n data exec -i shared-1 -c postgres -- sh -c 'read -r PGPASSWORD; export PGPASSWORD; psql -X -tA "host=127.0.0.1 sslmode=require user=tenant_pr_acme__r_1_8 dbname=tenant_pr_acme connect_timeout=5" -c "SELECT 1"' >/dev/null 2>&1; }

step "P3 every tenant is closed until its restore is recorded and somebody else resumes it"
for id in pr-acme pr-globex pr-initech; do
  expect_eq "$(field "$id" .state)" suspended "$id after the first sync"
  closed "$id" # already now; the service looks at the cluster in rounds, and says so a little later
  confirmed() { [ "$(field "$id" .suspension)" = applied ]; }
  wait_for 300 "the service's word for ${id}" confirmed || fail "${id}: the service does not confirm the suspension"
  api DELETE "/tenants/${id}/suspension" "$T_OPERATOR"; expect_eq "$CODE" 409 "resume of ${id} before its restore is recorded"
done
expect_eq "$(sql data shared postgres <<<"SELECT rolcanlogin FROM pg_roles WHERE rolname = 'tenant_pr_acme__r_1_8'")" f "L13: the login of release 1.8 while pr-acme is closed"
api POST /data-restorations "$T_OPERATOR" '{"tenants":[{"id":"pr-acme","generation":1}]}'; expect_eq "$CODE" 403 "an operator records a restore"
# The databases are looked at first, as the tenant would see them, by the only way in while a login is off: the catalogue.
for id in pr-acme pr-globex; do
  expect_eq "$(sql data shared postgres <<<"SELECT count(*) FROM pg_database WHERE datname = 'tenant_$(tr - _ <<<"$id")'")" 1 "database of ${id}"
done
api POST /data-restorations "$T_OFF1" '{"tenants":[{"id":"pr-acme","generation":1},{"id":"pr-globex","generation":1}]}'; expect_eq "$CODE" 202 "the restores of pr-acme and pr-globex recorded"
for id in pr-acme pr-globex; do
  api DELETE "/tenants/${id}/suspension" "$T_SAME"; expect_eq "$CODE" 409 "resume of ${id} by the person who recorded its restore"
  api DELETE "/tenants/${id}/suspension" "$T_OPERATOR"; expect_eq "$CODE" 202 "resume of ${id} by somebody else"
done
for id in pr-acme pr-globex; do wait_state "$id" ready $(($(date +%s) + 900)) "the resume of ${id}"; done
pass "P3a two tenants ready; none opened before its restore was recorded, nor for the person who recorded it"

step "P3 the data, the passwords, the closed tenant"
for id in pr-acme pr-globex; do
  expect_eq "$(tenant_sql "$id" < "${PR}/sql/sums.sql")" "$(cat "${E}/${id}.sums")" "rows and checksum of ${id}"
  one_password() { [ "$(secret_field "tenant-${id}" db-credentials password)" = "$(owner_password "$id")" ]; }
  wait_for 300 "the credential of ${id}" one_password || fail "${id}: the product's credential is not the database's"
  secret_field "tenant-${id}" db-credentials password > "${WORK}/pw"; echo >> "${WORK}/pw"
  opens "$id" "${WORK}/pw" || fail "${id}: the product's credential does not open its database"
  note "${id}: $(cat "${E}/${id}.sums"); the product's credential opens"
done
for n in 1 2; do
  { cat "${E}/pr-acme.password-${n}"; echo; } > "${WORK}/old"
  if opens pr-acme "${WORK}/old"; then fail "password ${n} of pr-acme from before the loss still opens"; fi
done
wait_field pr-acme .loginsWait false 900 "L13: the logins of pr-acme"
expect_eq "$(field pr-acme '.logins | tojson') $(owner_secret pr-acme)" '["1.8"] tenant-pr-acme--owner-db' "L13: the list of pr-acme, and the Secret of its owner"
secrets_of_data="$(kc -n data get secrets -o name)" || fail "the Secrets of data cannot be read"
grep -x secret/tenant-pr-acme--owner-db <<<"$secrets_of_data" >/dev/null || fail "L13: the look does not find even the Secret that the owner has now"
if grep -x secret/tenant-pr-acme-db <<<"$secrets_of_data" >/dev/null; then fail "L13: the owner's Secret of before the list was made again"; fi
secret_field data tenant-pr-acme--r-1-8-db password > "${WORK}/release"
release_opens "${WORK}/release" || fail "L13: release 1.8 does not sign in after the rebuild"
if release_opens "${E}/pr-acme.release-1"; then fail "L13: the password of release 1.8 from before the loss still opens"; fi
in_openbao() { [ "$(secret_field tenant-pr-acme db-1-8 password)" = "$(cat "${WORK}/release")" ]; }
wait_for 300 "the credential of release 1.8" in_openbao || fail "L13: the product would get another password for release 1.8 than the database has"
pass "L13 a list of logins and an owner that had left come back: the login has a new password that opens, the old one does not, and \`owner\` is not in the list again"
closed pr-initech
expect_eq "$(field pr-initech .state)" suspended "pr-initech"
fresh_clone; expect_eq "$(sed -n 's/^lifecycle: "\(.*\)"$/\1/p' "${WORK}/tenants/tenants/pr-initech.yaml")" suspended "pr-initech in Git"
expect_eq "$(sql data shared postgres <<<"SELECT count(*) FROM pg_database WHERE datname = 'tenant_pr_initech'")" 1 "the database of pr-initech, kept"
pass "P3b rows and checksums as before the loss; the passwords open, the two from before do not; pr-initech, suspended in Git only, is closed"

step "P3 a tenant is suspended and resumed, as in step 15"
api POST /tenants/pr-globex/suspension "$T_OPERATOR"; expect_eq "$CODE" 202 "suspension of pr-globex"
is_applied() { [ "$(field pr-globex .suspension)" = applied ]; }
wait_for 600 "the suspension" is_applied || fail "the suspension of pr-globex was not applied"
closed pr-globex
api DELETE /tenants/pr-globex/suspension "$T_OPERATOR"; expect_eq "$CODE" 202 "resume of pr-globex"
wait_state pr-globex ready $(($(date +%s) + 900)) "the resume of pr-globex"
expect_eq "$(signed_log | awk -v f="$FPR" '!(($2 == "G" || $2 == "U") && toupper($3) == toupper(f))' | wc -l | tr -d ' ')" 0 "commits of tenants.git that the service's key did not sign"
pass "P3c the rebuilt platform suspends and resumes; every commit of tenants.git, from before and after the loss, is signed by the one key that came back with OpenBao"
