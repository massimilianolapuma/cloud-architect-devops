#!/usr/bin/env bash
# P1, last part: what the credential of the archive may not do, and the archives that step 2 has to refuse. Each
# refusal has the honest one as its control. It leaves the false ones in the store: P2 meets them.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
require_machine "$ROOT"
trap finish EXIT
E="${STATE}/expect"
pass() { echo "PASS $*"; }
expect_eq() { [ "$1" = "$2" ] || fail "$3: expected '$2', got '$1'"; }
[ -s "${E}/lost" ] || setup_fail "there is no archive to compare with: run before.sh"

step "P1 the archive's credential, and a changed archive"
A="$(cat "${E}/archive")"
if echo x | s3 archiver put archive "$A" 2> "${WORK}/refused"; then fail "an archive was written over by its own credential"; fi
note "the same name again: $(cat "${WORK}/refused")"
# The store does take a second version under the name. It cannot take the first away, and the first is the one that is read.
AGAIN="$(echo x | s3 archiver replace archive "$A")"; note "the same name again, without asking whether it is taken: ${AGAIN}"
case "$AGAIN" in "ACCEPTED as version "*) ;; *) fail "expected a second version under the name: ${AGAIN}" ;; esac
V="$(s3n opener versions archive "$A" | jq -r .version | head -n 1)"
expect_eq "$(s3n archiver remove archive "$A" "$V" | cut -d' ' -f1)" REFUSED "the archiver removes the archive"
expect_eq "$(s3n root remove archive "$A" "$V" | cut -d' ' -f1)" REFUSED "the store's administrator removes the archive"
if s3n archiver get archive "$A" >/dev/null 2>&1; then fail "the archiver can read an archive"; fi
# Control: where there is no lock, the same call removes the file.
echo x | s3 root put scratch control; CV="$(s3n root versions scratch control | jq -r .version | head -n 1)"
expect_eq "$(s3n root remove scratch control "$CV")" ACCEPTED "control: a file without a lock is removed"
expect_eq "$(s3n root list scratch control)" "" "control: the file is gone"
archive_unseal "$A"; archive_unpack # with the second version in the store
expect_eq "$(cat "${OPENED}/archive/placeholder")" "$(kc -n control-plane get deployment tenant-manager -o json | jq -r '.spec.template.spec.containers[0].env[] | select(.name == "Observer__PlaceholderChart") | .value')" "what the archive holds"
cp -R "${OPENED}/archive" "${WORK}/honest"
BEGAN="$(cat "${WORK}/honest/made-at")" # before archive_seal writes other hours into that folder
# step2 <incident> [arguments]: one try of step 2. good and bad say what has to come of it.
LOG="${WORK}/log" WHO=Ada
rebuild() { REBUILD_BY="$WHO" bash "${PR}/rebuild.sh" "$@" > "$LOG" 2>&1; }
good() { rebuild "$@" || { tail -n 5 "$LOG" >&2; fail "refused: rebuild.sh $*"; }; note "$(tail -n 1 "$LOG" | cut -c1-230)"; }
bad() { # bad <pattern> <arguments>
  local why="$1"; shift
  if rebuild "$@"; then fail "accepted: rebuild.sh $*"; fi
  grep -E "$why" "$LOG" >/dev/null || { tail -n 5 "$LOG" >&2; fail "refused for another reason: rebuild.sh $*"; }
  [ ! -e "$OPENED" ] || fail "something of the envelopes is open after a refusal: rebuild.sh $*"
  note "$(grep -E "$why" "$LOG" | tail -n 1 | cut -c1-260)"
}
LOST="$(cat "${E}/lost")" OLD="$(cat "${E}/archive-old")"
good INC-P1 1 "$LOST" 15
good INC-P1 2 # the control: the honest one, which is the newest now
expect_eq "$(cut -d' ' -f1 "${OPENED}/which")" "$A" "the archive that was opened"
# As whoever holds the archiver's credential. Yesterday's file, truly signed, under a newer name.
later() { node -e 'console.log(new Date(Date.parse(process.argv[1]) + Number(process.argv[2]) * 1000).toISOString().replace(".000", ""))' "$LOST" "$1"; }
s3n opener get archive "$OLD" > "${WORK}/old.gpg"
REPLAY="$(archive_name "$(later 1)")"; s3 archiver put archive "$REPLAY" < "${WORK}/old.gpg"
good INC-P1R 1 "$LOST" 15
bad "${REPLAY} is signed as ${OLD}: an older archive under a newer name" INC-P1R 2
grep "rebuild.sh INC-P1R archive <name> <reason>" "$LOG" >/dev/null || fail "the refusal does not say how to go on"
# Dated after the loss, and tomorrow, signed by the true key: a clock that was wrong, or a stolen key.
LATE="$(archive_seal "${WORK}/honest" "$(later 2)")"; s3 archiver put archive "$LATE" < "${WORK}/${LATE}"
bad "${LATE} was made after the loss" INC-P1R 2
TOMORROW="$(archive_seal "${WORK}/honest" "$(later 86400)")"; s3 archiver put archive "$TOMORROW" < "${WORK}/${TOMORROW}"
WHO=Bea # Ada has failed twice
bad "${TOMORROW} is dated later than now" INC-P1R 2
bad "is dated later than now" INC-P1R 2 "$TOMORROW"
# The way on: by name, with a reason, never in silence.
WHO=Cleo; good INC-P1R archive "$A" "the three newer ones are false: a replay and two wrong dates"
good INC-P1R 2
# An old honest one, all that is visible when somebody hides the newer files.
WHO=Ada; good INC-P1G 1 "$LOST" 0
bad "${OLD} was made [0-9]+ minutes before the loss, accepted 0: are newer ones hidden" INC-P1G 2 "$OLD"
WHO=Cleo; good INC-P1G archive "$OLD" "the newer files are gone from the store, seen with the custodian"
good INC-P1G 2
# A second step 2 with another archive.
WHO=Bea; good INC-P1 2 # on another computer: the recorded one, although newer names are there now
bad "INC-P1 was opened with ${A}" INC-P1 2 "$OLD"
expect_eq "$(INC="INC-P1"; incident read | jq -r .archive.name)" "$A" "the archive on record after the refusal"
bad "step 2 has not ended" INC-P1 4
# Eight people give an order in the same moment: the real store has to refuse a number that is taken, eight times over.
JOBS=()
for n in 1 2 3 4 5 6 7 8; do REBUILD_BY="Person ${n}" bash "${PR}/rebuild.sh" INC-P1G order pr-acme "$n" suspend > "${WORK}/order-${n}" 2>&1 & JOBS+=("$!"); done
for n in "${JOBS[@]}"; do wait "$n" || { cat "${WORK}"/order-* >&2; fail "an order given at the same time as others was not taken"; }; done
expect_eq "$(INC="INC-P1G"; incident read | jq -r '[.orders[].by] | sort | unique | length')" 8 "orders in the file, of eight given at once"
note "eight orders at the same time: all eight are in the incident file"
# After an intrusion nothing comes back from the time of the intruder. Here it began in the second of the archive.
WHO=Ada; bad "'' is not a date" INC-P1I 1 "$LOST" 60 ""
bad "whole minutes" INC-P1I 1 "$LOST" Infinity
good INC-P1I 1 "$LOST" 60 "$BEGAN"
WHO=Cleo; good INC-P1I archive "$A" "to see it refused, although a person names it"
bad "${A} was made after the intrusion began" INC-P1I 2
bad "is not before the intrusion" INC-P1I moment "$BEGAN"
good INC-P1I moment "$(cat "${E}/moment")"
bad "is not before the intrusion" INC-P1I data "$BEGAN" "to see it refused"
bad "say the reason" INC-P1I data latest
good INC-P1I data "$(cat "${E}/moment")" "the intruder could write to the tenants' data"
bad "step 9 cannot be run here after an intrusion.* is not built" INC-P1I 9
good INC-P1I archive "$OLD" "the last one from before the intrusion"
good INC-P1I 2
# Two whose signature is not good: one byte changed, and one whole, signed by somebody else.
s3n opener get archive "$A" "$V" > "${WORK}/real"
node -e 'const fs = require("fs"), b = fs.readFileSync(process.argv[1]); b[b.length >> 1] ^= 1; process.stdout.write(b);' "${WORK}/real" | s3 archiver put archive platform-29990101T000000Z.tar.gpg
(
  umask 077; mkdir "${WORK}/thief"
  person_key "${WORK}/thief" archive >/dev/null
  gpg --homedir "${STATE}/hub-archive" --batch --armor --export opener@cad.local | GNUPGHOME="${WORK}/thief" gpg --batch --quiet --import 2>/dev/null
  tar -C "${WORK}/honest" -cf - . | GNUPGHOME="${WORK}/thief" gpg --batch --quiet --trust-model always --sign --local-user archive@cad.local --encrypt --recipient opener@cad.local --output "${WORK}/false"
  gpgconf --homedir "${WORK}/thief" --kill all >/dev/null 2>&1 || true
)
s3 archiver put archive platform-29990102T000000Z.tar.gpg < "${WORK}/false"
WHO=Ada; good INC-P1S 1 "$LOST" 15
bad "platform-29990101T000000Z.tar.gpg has no good signature by the key on paper" INC-P1S 2 platform-29990101T000000Z.tar.gpg
bad "platform-29990102T000000Z.tar.gpg has no good signature by the key on paper" INC-P1S 2 # the newest name of all
gpg_down; rm -rf "$OPENED" "${WORK}/honest"
pass "P1c the archiver can add an archive, not read or remove one; a second version under a name is taken by the store, and the first is still the one that opens; refused, with nothing left open: an old archive under a newer name, one dated after the loss or later than now, one older than the accepted gap, another one than the recorded, one with a changed byte, one signed by another key; after an intrusion an archive, a moment and OpenBao itself from its time; a person goes on by name and with a reason"
s3n root list backup > "${E}/objects"; s3n root list archive >> "${E}/objects"
note "objects in the store: $(wc -l < "${E}/objects" | tr -d ' ')"
memory="$(podman --connection "$MACHINE" stats --no-stream --format '{{.Name}} {{.MemUsage}}' "$PROFILE" "$STORE" | paste -sd ';' -)"
note "memory: ${memory}"
FINISHED=yes
