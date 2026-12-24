#!/usr/bin/env bash
# P1, on the stage of up.sh: three tenants with data, what changes after the moment that a rebuild will come back
# to, the two archives, and what the archive's credential may not do. What P2 and P3 compare with goes to
# ${STATE}/expect, outside the repository.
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
for id in pr-acme pr-initech; do onboard "$id"; done
for id in pr-acme pr-initech; do wait_state "$id" ready $(($(date +%s) + 900)) "onboarding"; done
rows pr-acme 5000; rows pr-initech 1000
# An archive from before the third tenant: P2 tears a copy with it.
known_list "${WORK}/list-1.json"
archive_make "${WORK}/list-1.json" > "${E}/archive-old"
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
secret_field data tenant-pr-acme-db password > "${E}/pr-acme.password-1"
kc -n data delete secret tenant-pr-acme-db >/dev/null
changed() { [ "$(secret_field data tenant-pr-acme-db password)" != "$(cat "${E}/pr-acme.password-1")" ] && echo "SELECT 1" | tenant_sql pr-acme; }
wait_for 300 "the new password of pr-acme" changed || fail "pr-acme got no new password"
secret_field data tenant-pr-acme-db password > "${E}/pr-acme.password-2"
kc -n provisioning delete job -l tenant.cad/id=pr-acme --wait=true >/dev/null
delivered() { [ "$(secret_field tenant-pr-acme db-credentials password)" = "$(cat "${E}/pr-acme.password-2")" ]; }
wait_for 420 "the new password in OpenBao" delivered || fail "the new password of pr-acme did not reach the tenant through OpenBao"
for s in $SERVERS; do beat "$s"; done
# shellcheck disable=SC2086 # three servers
close_log $SERVERS
now > "${E}/lost"
archive_make "${WORK}/list-2.json" > "${E}/archive"
fresh_clone; git -C "${WORK}/tenants" log -1 --format=%H main > "${E}/head"
note "the loss: $(cat "${E}/lost"); archive $(cat "${E}/archive")"
pass "P1b after the moment: pr-initech suspended in Git only, a new password for pr-acme; every log file is in the store"

step "P1 the archive's credential, and a changed archive"
A="$(cat "${E}/archive")"
if echo x | s3 archiver put archive "$A" 2> "${WORK}/refused"; then fail "an archive was written over by its own credential"; fi
note "the same name again: $(cat "${WORK}/refused")"
note "the same name again, without asking whether it is taken: $(echo x | s3 archiver replace archive "$A")"
V="$(s3n opener versions archive "$A" | jq -r .version | head -n 1)"
expect_eq "$(s3n archiver remove archive "$A" "$V" | cut -d' ' -f1)" REFUSED "the archiver removes the archive"
expect_eq "$(s3n root remove archive "$A" "$V" | cut -d' ' -f1)" REFUSED "the store's administrator removes the archive"
if s3n archiver get archive "$A" >/dev/null 2>&1; then fail "the archiver can read an archive"; fi
# Control: where there is no lock, the same call removes the file.
echo x | s3 root put scratch control; CV="$(s3n root versions scratch control | jq -r .version | head -n 1)"
expect_eq "$(s3n root remove scratch control "$CV")" ACCEPTED "control: a file without a lock is removed"
expect_eq "$(s3n root list scratch control)" "" "control: the file is gone"
archive_open "$A"
expect_eq "$(cat "${OPENED}/archive/placeholder")" "$(kc -n control-plane get deployment tenant-manager -o json | jq -r '.spec.template.spec.containers[0].env[] | select(.name == "Observer__PlaceholderChart") | .value')" "what the archive holds"
# Two false ones, with names of tomorrow: one byte changed, and one whole and signed by somebody else.
s3n opener get archive "$A" "$V" > "${WORK}/real"
node -e 'const fs = require("fs"), b = fs.readFileSync(process.argv[1]); b[b.length >> 1] ^= 1; process.stdout.write(b);' "${WORK}/real" | s3 archiver put archive platform-29990101T000000Z.tar.gpg
(
  umask 077; mkdir "${WORK}/thief"
  person_key "${WORK}/thief" archive >/dev/null
  # Its public half is in the stick's key.
  gpg --homedir "${OPENED}/gpg" --batch --armor --export opener@cad.local | GNUPGHOME="${WORK}/thief" gpg --batch --quiet --import 2>/dev/null
  tar -C "${OPENED}/archive" -cf - . | GNUPGHOME="${WORK}/thief" gpg --batch --quiet --trust-model always --sign --local-user archive@cad.local --encrypt --recipient opener@cad.local --output "${WORK}/false"
  gpgconf --homedir "${WORK}/thief" --kill all >/dev/null 2>&1 || true
)
s3 archiver put archive platform-29990102T000000Z.tar.gpg < "${WORK}/false"
for f in platform-29990101T000000Z.tar.gpg platform-29990102T000000Z.tar.gpg; do
  if out="$( (archive_open "$f") 2>&1)"; then fail "the false archive ${f} was opened"; fi
  case "$out" in *"no good signature by the key on paper"*) note "$out" ;; *) fail "${f} was refused for another reason: ${out}" ;; esac
  [ ! -e "${OPENED}/archive/made-at" ] || fail "something of ${f} was unpacked"
done
gpg_down; rm -rf "$OPENED"
pass "P1c the archiver can add, not read, replace or remove; an archive with a changed byte and one signed by another key are refused, and nothing of them is unpacked"
s3n root list backup > "${E}/objects"; s3n root list archive >> "${E}/objects"
note "objects in the store: $(wc -l < "${E}/objects" | tr -d ' ')"
memory="$(podman --connection "$MACHINE" stats --no-stream --format '{{.Name}} {{.MemUsage}}' "$PROFILE" "$STORE" | paste -sd ';' -)"
note "memory: ${memory}"
