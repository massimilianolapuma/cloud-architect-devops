# shellcheck shell=bash
# The daily archive and the envelopes (PR-D2). Sourced by lib.sh's callers.
#   archive_people     the keys: who signs the archive, who can open it, who signs the list, and the envelopes
#   archive_make       one signed and encrypted file, with everything that a rebuild takes from outside
#   archive_seal       signs and encrypts a folder under a name that is inside it too
#   archive_unseal     envelope, then one archive: refuses what is not signed by the key on paper
#   archive_unpack     what was unsealed, once the rules have accepted it (rebuild.mjs, archive)
# A signature says who made a file, not that it is the file its name in the store claims. So the name and the hour
# are inside, and are compared before anything else of it is read.
# In an installation a Job on the recovery cluster makes it, from servers recovered from the newest backup. Here
# it is made from the living servers, by this script (RESULTS.md).
archive_people() {
  local a keys b f
  (umask 077; mkdir -p "${STATE}/people" "${ENVELOPES}/A" "${ENVELOPES}/B")
  # The signing key of the archive is the recovery cluster's. The key that opens it is only in the envelope.
  a="$(person_key "${STATE}/hub-archive" archive)" || fail "no key for the archive"
  (umask 077; mkdir -p "${WORK}/opener"); GNUPGHOME="${WORK}/opener" gpg --batch --quiet --pinentry-mode loopback --passphrase '' --quick-gen-key 'opener <opener@cad.local>' rsa3072 encr never 2>/dev/null
  GNUPGHOME="${WORK}/opener" gpg --batch --armor --export opener@cad.local | GNUPGHOME="${STATE}/hub-archive" gpg --batch --quiet --import 2>/dev/null
  # Envelope A, a stick: the key that opens the archive, OpenBao's key and shares with their id, the CA of its certificate, the emergency
  # key and the pipeline's two keys (which an installation has elsewhere). Envelope B, on paper: its passphrase
  # and the fingerprint of the archive's signer.
  keys="$(bao_keys)"; touch "${keys}/keep"; basename "$keys" > "${STATE}/keys-kept" # down.sh takes this mark away, and no other
  (
    umask 077; mkdir -p "${WORK}/stick/openbao"
    GNUPGHOME="${WORK}/opener" gpg --batch --armor --export-secret-keys opener@cad.local > "${WORK}/stick/opener.asc"
    cp "${keys}"/seal "${keys}"/key-id "${keys}"/shares.json "${keys}"/openbao-ca.crt "${keys}"/openbao-ca.key "${WORK}/stick/openbao/"; [ ! -e "${keys}/seal.key" ] || cp "${keys}/seal.key" "${WORK}/stick/openbao/"
    basename "$keys" > "${WORK}/stick/openbao/name"
    for b in release-writer-gpg release-writer-prod-gpg release-emergency-gpg; do kc -n gitops get secret "$b" -o json | jq '{apiVersion, kind, type, metadata: {name: .metadata.name, namespace: .metadata.namespace}, data}' > "${WORK}/stick/${b}.json"; done
    gen_secret > "${ENVELOPES}/B/passphrase"; echo "$a" > "${ENVELOPES}/B/archive-signer"
    GNUPGHOME="${STATE}/hub-archive" gpg --batch --armor --export "$a" > "${ENVELOPES}/B/archive-signer.asc"
    tar -C "${WORK}/stick" -cf - . | gpg --homedir "${STATE}/hub-archive" --batch --quiet --pinentry-mode loopback --passphrase-file "${ENVELOPES}/B/passphrase" --symmetric --cipher-algo AES256 --output "${ENVELOPES}/A/stick.gpg"
  )
  gpgconf --homedir "${WORK}/opener" --kill all >/dev/null 2>&1 || true
  rm -rf "${WORK}/stick" "${WORK}/opener"
  # Two people who sign the list of a rebuild. Their public keys and fingerprints are on paper too.
  (umask 077; mkdir -p "${ENVELOPES}/B/signers"; : > "${ENVELOPES}/B/signers/list")
  for b in rita sara; do
    f="$(person_key "${STATE}/people/${b}" "$b")" || fail "no key for ${b}"
    echo "${f} ${b}" >> "${ENVELOPES}/B/signers/list"
    GNUPGHOME="${STATE}/people/${b}" gpg --batch --armor --export "${b}@cad.local" > "${ENVELOPES}/B/signers/${b}.asc"
  done
  note "envelopes: a stick that opens only with the passphrase on paper; archive signed by ${a: -16}"
}
archive_name() { echo "platform-$(tr -d ':-' <<<"$1").tar.gpg"; } # archive_name <hour>: 2026-12-24T03:00:00Z
archive_seal() { # archive_seal <folder> <hour>: writes ${WORK}/<name>, prints the name
  local n; n="$(archive_name "$2")"
  # It is called in $(...), where bash goes on after a command that fails.
  { echo "$n" > "$1/name" && echo "$2" > "$1/made-at"; } || return 1
  tar -C "$1" -cf - . | GNUPGHOME="${STATE}/hub-archive" gpg --batch --quiet --trust-model always --sign --local-user archive@cad.local --encrypt --recipient opener@cad.local --output "${WORK}/${n}" || return 1
  echo "$n"
}
ARCHIVE_PARTS=16 # list, 4 bundles, 2 dumps, charts, placeholder, 4 public keys, Transit, images, versions
# A copy that was cut short has a good beginning: `kubectl exec` has cut streams and ended with 0 (trial T1).
whole_tar() { [ "$(tail -c 1024 "$1" | tr -d '\0' | wc -c | tr -d ' ')" = 0 ] && [ "$(wc -c < "$1")" -gt 1024 ] && tar -tf "$1" >/dev/null; } # the end of a tar is two empty blocks
# The rest of the input is read too: with more than 64 KiB left unread `kubectl exec` does not come back (2026-12-27).
# shellcheck disable=SC2016 # for the shell in the Pod
READ_ALL='"$@"; rc=$?; cat >/dev/null; exit $rc'
whole_dump() { # whole_dump <namespace> <server> <file>: PostgreSQL reads every row of it, not only its table of contents
  kc -n "$1" exec -i "$2-1" -c postgres -- sh -c "$READ_ALL" _ pg_restore --list < "$3" > "${WORK}/toc" && grep 'TABLE DATA' "${WORK}/toc" >/dev/null \
    && kc -n "$1" exec -i "$2-1" -c postgres -- sh -c "$READ_ALL" _ pg_restore -f /dev/null < "$3"; }
whole_bundle() { # whole_bundle <file> <head of main>: a clone of it checks every object
  rm -rf "${WORK}/bundled" && git clone --quiet --mirror "$1" "${WORK}/bundled" 2>/dev/null && [ -n "$2" ] && [ "$(git -C "${WORK}/bundled" rev-parse refs/heads/main)" = "$2" ]; }
# archive_make <file with the last known list>: one archive in the store, read back. Sets ARCHIVE_NAME. Never call it
# in $(...), in an `if` or before `||`: bash then goes on after a command that fails, and the name says nothing.
# shellcheck disable=SC2034 # ARCHIVE_NAME: for whoever calls it
archive_make() {
  local d="${WORK}/archive" r n token s empty version stored
  ARCHIVE_NAME=""
  case "$-" in *e*) ;; *) fail "archive_make was called where a failure is not seen" ;; esac
  rm -rf "$d"; mkdir -p "$d/git" "$d/db" "$d/keys"
  jq -e '.tenants | type == "array"' "$1" >/dev/null || fail "$1 is not a last known list"
  cp "$1" "$d/known-list.json"
  pf_start gitops svc/git 8080
  for r in platform tenants releases releases-prod; do
    git clone --quiet --mirror "http://127.0.0.1:${PF_PORT}/git/${r}.git" "${WORK}/m-${r}" 2>/dev/null
    git -C "${WORK}/m-${r}" bundle create --quiet "$d/git/${r}.bundle" --all
    whole_bundle "$d/git/${r}.bundle" "$(git -C "${WORK}/m-${r}" rev-parse refs/heads/main)" || fail "the bundle of ${r}.git is not whole"
    rm -rf "${WORK}/m-${r}"
  done
  for s in control-plane/registry openbao/openbao-db; do of_server "$s"
    kc -n "$NS" exec "${SRV}-1" -c postgres -- pg_dump -Fc -Z1 -d "$([ "$SRV" = registry ] && echo registry || echo openbao)" > "$d/db/${SRV}.dump" </dev/null
    whole_dump "$NS" "$SRV" "$d/db/${SRV}.dump" || fail "the dump of ${s} is not whole"
  done
  # The charts that are in use, by their digests, and the placeholder.
  kc -n gitops exec deploy/registry -- tar -C /var/lib/registry -cf - . > "$d/registry.tar" </dev/null
  whole_tar "$d/registry.tar" || fail "the copy of the charts is not whole"
  kc -n control-plane get deployment tenant-manager -o json | jq -r '.spec.template.spec.containers[0].env[] | select(.name == "Observer__PlaceholderChart") | .value' > "$d/placeholder"
  secret_field control-plane tenant-manager-gpg public-key > "$d/keys/tenant-manager-gpg.asc"
  for n in release-writer-gpg release-writer-prod-gpg release-emergency-gpg; do secret_field gitops "$n" public-key > "$d/keys/${n}.asc"; done
  # Transit versions and public keys, with a role that reads nothing else.
  bao_connect
  token="$(kc -n control-plane create token platform-archiver --duration=10m)"
  token="$(printf '{"role":"platform-archiver","jwt":"%s"}' "$token" | bao_curl -fsS -X POST --data-binary @- "${BAO}/v1/auth/kubernetes/login" | jq -er .auth.client_token)"
  printf '%s\n' "$token" | BAO="$BAO" BAO_CA_FILE="$BAO_CA_FILE" node "${PR}/openbao-copy.mjs" transit > "$d/transit.json"
  kc get pods -A -o json | jq -r '.items[] | .status.containerStatuses[]? | "\(.image) \(.imageID)"' | sort -u > "$d/images.txt"
  cat "${BOOT}/versions.sh" "${PR}/../tenant-recovery/versions.sh" > "$d/versions.sh"
  # An archive with an empty part would be found out on the day of a rebuild.
  empty="$(find "$d" -type f -size 0 | sed "s#^$d/##" | paste -sd ' ' -)"; [ -z "$empty" ] || fail "the archive has empty parts: ${empty}"
  [ "$(find "$d" -type f | wc -l | tr -d ' ')" = "$ARCHIVE_PARTS" ] || fail "the archive does not have its ${ARCHIVE_PARTS} parts"
  n="$(archive_seal "$d" "$(now)")" || fail "the archive was not signed"
  s3 archiver put archive "$n" < "${WORK}/${n}"
  # What the store holds under this name, as a rebuild will read it: the first version. The archiver itself may not read.
  version="$(archive_first "$n")"; [ -n "$version" ] || fail "the store does not have ${n}"
  s3n opener get archive "$n" "$version" > "${WORK}/stored"
  stored="$(shasum -a 256 < "${WORK}/stored")"; same "$stored" "$(shasum -a 256 < "${WORK}/${n}")" || fail "the store holds something else under ${n}"
  rm -rf "$d" "${WORK:?}/${n}" "${WORK}/stored" "${WORK}/bundled"
  ARCHIVE_NAME="$n"
}
# archive_first <name>: its first version. Whoever may write can add another one under the name, and cannot take the first away.
archive_first() { s3n opener versions archive "$1" | jq -rs --arg n "$1" '[.[] | select(.kind == "Version" and .key == $n) | .version][0] // empty'; }
archive_newest() { s3n opener list archive platform- | tail -n 1; }
archive_unseal() { # archive_unseal <name>: leaves the tar, not unpacked. Sets ARCHIVE_SAYS, for the rule `archive`
  local version signed sha
  archive_close; (umask 077; mkdir -p "$OPENED/gpg" "$OPENED/stick" "$OPENED/archive")
  gpg --homedir "$OPENED/gpg" --batch --quiet --pinentry-mode loopback --passphrase-file "${ENVELOPES}/B/passphrase" --decrypt "${ENVELOPES}/A/stick.gpg" 2>/dev/null | tar -C "$OPENED/stick" -xf - \
    || refuse "the envelope does not open: the stick and the passphrase are not of one pair"
  GNUPGHOME="$OPENED/gpg" gpg --batch --quiet --import "$OPENED/stick/opener.asc" 2>/dev/null
  GNUPGHOME="$OPENED/gpg" gpg --batch --quiet --import "${ENVELOPES}/B/archive-signer.asc" 2>/dev/null
  version="$(archive_first "$1")"
  [ -n "$version" ] || refuse "there is no archive $1 in the store"
  s3n opener get archive "$1" "$version" > "$OPENED/archive.gpg"
  sha="$(shasum -a 256 "$OPENED/archive.gpg" | cut -d' ' -f1)"
  signed="$(GNUPGHOME="$OPENED/gpg" gpg --batch --status-fd 3 --trust-model always --output "$OPENED/archive.tar" --decrypt "$OPENED/archive.gpg" 3>&1 >/dev/null 2>/dev/null)" || true
  rm -f "$OPENED/archive.gpg"
  # A good signature by the key on paper, and by no other.
  if ! awk -v f="$(cat "${ENVELOPES}/B/archive-signer")" '$2 == "GOODSIG" { good++ } $2 == "VALIDSIG" && $NF == f { ours++ } $2 == "DECRYPTION_OKAY" { open++ } END { exit !(good == 1 && ours == 1 && open == 1) }' <<<"$signed"; then
    rm -f "$OPENED/archive.tar"
    refuse "the archive $1 has no good signature by the key on paper: nothing of it is used. To take another one by its name: rebuild.sh <incident> archive <name> <reason>, then step 2 again. In the store: $(s3n opener list archive platform- | tail -n 5 | paste -sd ' ' -)"
  fi
  ARCHIVE_SAYS="$(jq -n --arg n "$1" --arg s "$sha" --arg i "$(tar -xOf "$OPENED/archive.tar" ./name 2>/dev/null || true)" --arg m "$(tar -xOf "$OPENED/archive.tar" ./made-at 2>/dev/null || true)" '{name: $n, inner: $i, madeAt: $m, sha256: $s}')"
}
# archive_close: the opened envelopes hold OpenBao's key and shares, and the key of every archive, in clear.
archive_close() {
  if [ -d "$OPENED/gpg" ]; then gpgconf --homedir "$OPENED/gpg" --kill all >/dev/null 2>&1 || true; fi
  rm -rf "${OPENED:?}"
  [ ! -e "$OPENED" ] || fail "the opened envelopes are still in ${OPENED}: remove that folder"
}
archive_unpack() { # says which archive this is, for the steps that come later
  tar -C "$OPENED/archive" -xf "$OPENED/archive.tar"; rm -f "$OPENED/archive.tar"
  jq -r '"\(.name) \(.sha256)"' <<<"$ARCHIVE_SAYS" > "$OPENED/which"
}
