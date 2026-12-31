# shellcheck shell=bash
# MongoDB 8: database per tenant (M1-M4). Sourced by ../check.sh after
# ../lib.sh; defines functions only.
#
# Client: mongosh inside the MongoDB container. Tenant users go through
# probe.js (same client, same connection-string form, password from the
# environment). Expected error codes are the design's predictions; any other
# code, or a success, fails the run.

MG_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

# root (MONGO_INITDB_ROOT_*), for setup and preflight only.
mg_root() { # <javascript>
  checked pc exec -i -e MONGO_INITDB_ROOT_PASSWORD "$MONGO" mongosh --quiet --nodb --eval \
    "db = new Mongo('mongodb://root:' + encodeURIComponent(process.env.MONGO_INITDB_ROOT_PASSWORD) + '@127.0.0.1:27017/admin?authSource=admin').getDB('admin'); $1"
}

mg_probe() { # <user> <password variable> <target db> <op>
  local pwvar="$2"
  MUSER="$1" MPW="${!pwvar}" TDB="$3" OP="$4" \
    pc exec -i -e MUSER -e MPW -e TDB -e OP "$MONGO" mongosh --quiet --nodb --eval "$(cat "${MG_DIR}/probe.js")"
}

# json_field <json> <key>: a scalar field of probe.js's one-line output.
json_field() {
  printf '%s' "$1" | grep -oE "\"$2\":(\"[^\"]*\"|[^,}]*)" | head -1 | cut -d: -f2- | tr -d '"'
}

mg_up() {
  pc run -d --name "$MONGO" -e MONGO_INITDB_ROOT_USERNAME=root -e MONGO_INITDB_ROOT_PASSWORD \
    "$MONGO_IMAGE" >/dev/null
}

mg_ready() {
  # Whole log read first: grep -q would close the pipe early (SIGPIPE + pipefail).
  local log; log="$(pc logs "$MONGO" 2>&1)"
  grep -q 'MongoDB init process complete; ready for start up.' <<<"$log" &&
    [ "$(mg_root 'print(db.runCommand({ ping: 1 }).ok)')" = "1" ]
}

mg_setup() {
  step "MG-SETUP" "seed rows and one user per tenant database (mongo/setup.js)"
  wait_for 120 "mongo" mg_ready || setup_fail "MongoDB did not become ready: $(pc logs --tail 5 "$MONGO" 2>&1 | tr '\n' ' ')"
  [ -f "${MG_DIR}/setup.js" ] || setup_fail "missing ${MG_DIR}/setup.js"
  capture pc exec -i -e MONGO_INITDB_ROOT_PASSWORD -e PW_TENANT_A -e PW_TENANT_B "$MONGO" \
    mongosh --quiet --nodb --eval "$(cat "${MG_DIR}/setup.js")"
  [ "$RC" -eq 0 ] || setup_fail "setup.js: ${OUT}"
  pass "setup.js applied (server $(mg_root 'print(db.version())'))"
}

mg_preflight() {
  local got
  step "MG-PREFLIGHT" "authorization on, users and roles, seeded documents as root"
  got="$(mg_root "print(db.adminCommand({ getCmdLineOpts: 1 }).parsed.security?.authorization)")"
  expect_eq "$got" "enabled" "security.authorization"
  for t in a b; do
    got="$(mg_root "print(JSON.stringify(db.getSiblingDB('tenant_${t}').getUsers().users.map(u => ({ user: u.user, db: u.db, roles: u.roles.map(r => r.role + '@' + r.db) }))))")"
    expect_eq "$got" "[{\"user\":\"tenant_${t}\",\"db\":\"tenant_${t}\",\"roles\":[\"readWrite@tenant_${t}\"]}]" "users of tenant_${t}"
  done
  got="$(mg_root "print(JSON.stringify(db.getUsers().users.map(u => u.user)))")"
  expect_eq "$got" '["root"]' "users of admin"
  expect_eq "$(mg_root "print(db.getSiblingDB('tenant_a').items.countDocuments({}))")" "$SEED_A" "seeded documents in tenant_a"
  expect_eq "$(mg_root "print(db.getSiblingDB('tenant_b').items.countDocuments({}))")" "$SEED_B" "seeded documents in tenant_b"
  pass "authorization enabled; tenant_a and tenant_b each hold one user with readWrite on its own database only; admin holds root only; seeds a=${SEED_A} b=${SEED_B}"
}

mg_assert() {
  local got r1

  step M1 "tenant_a reads tenant_a.items and inserts one document there (then deleted)"
  got="$(mg_probe tenant_a PW_TENANT_A tenant_a count)"
  expect_eq "$(json_field "$got" ok)" "true" "count as tenant_a (${got})"
  expect_eq "$(json_field "$got" count)" "$SEED_A" "documents in tenant_a"
  got="$(mg_probe tenant_a PW_TENANT_A tenant_a insert_delete)"
  expect_eq "$(json_field "$got" ok)" "true" "insert and delete as tenant_a (${got})"
  expect_eq "$(json_field "$got" inserted),$(json_field "$got" deleted),$(json_field "$got" count)" "1,1,${SEED_A}" "inserted, deleted, count after"
  pass "count=${SEED_A}; inserted 1, deleted 1, count back to ${SEED_A}"

  step M2 "tenant_b, same client and connection-string form, reads and inserts in tenant_b.items"
  got="$(mg_probe tenant_b PW_TENANT_B tenant_b count)"
  expect_eq "$(json_field "$got" ok)" "true" "count as tenant_b (${got})"
  expect_eq "$(json_field "$got" count)" "$SEED_B" "documents in tenant_b"
  got="$(mg_probe tenant_b PW_TENANT_B tenant_b insert_delete)"
  expect_eq "$(json_field "$got" ok)" "true" "insert and delete as tenant_b (${got})"
  expect_eq "$(json_field "$got" inserted),$(json_field "$got" deleted),$(json_field "$got" count)" "1,1,${SEED_B}" "inserted, deleted, count after"
  pass "count=${SEED_B}; inserted 1, deleted 1, count back to ${SEED_B}"

  step M3 "tenant_a running find on tenant_b.items fails with code 13 (Unauthorized); the same find on tenant_a.items succeeds"
  got="$(mg_probe tenant_a PW_TENANT_A tenant_a find)"
  expect_eq "$(json_field "$got" ok)" "true" "same-statement control: find on tenant_a as tenant_a (${got})"
  expect_eq "$(json_field "$got" found)" "$SEED_A" "documents found by the control"
  got="$(mg_probe tenant_a PW_TENANT_A tenant_b find)"
  expect_eq "$(json_field "$got" ok)" "false" "find succeeded (${got})"
  expect_eq "$(json_field "$got" code)" "13" "error code (${got})"
  r1="$got"
  pass "control: find on tenant_a found ${SEED_A}; refusal: ${r1}"

  step M4 "tenant_a running insertOne on tenant_b.items fails with code 13"
  got="$(mg_probe tenant_a PW_TENANT_A tenant_b insert)"
  expect_eq "$(json_field "$got" ok)" "false" "insert succeeded (${got})"
  expect_eq "$(json_field "$got" code)" "13" "error code (${got})"
  expect_eq "$(mg_root "print(db.getSiblingDB('tenant_b').items.countDocuments({}))")" "$SEED_B" "documents in tenant_b after the refused insert"
  pass "${got}; tenant_b still holds ${SEED_B} documents"
}
