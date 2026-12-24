# shellcheck shell=bash
# The daily archive and the envelopes (PR-D2). Sourced by lib.sh's callers.
#   archive_people     the keys: who signs the archive, who can open it, who signs the list, and the envelopes
#   archive_make       one signed and encrypted file, with everything that a rebuild takes from outside
#   archive_open       envelope, then archive: refuses what is not signed by the key on paper
# In an installation a Job on the recovery cluster makes it, from servers recovered from the newest backup. Here
# it is made from the living servers, by this script (RESULTS.md).
archive_people() {
  local a keys b
  (umask 077; mkdir -p "${STATE}/people" "${ENVELOPES}/A" "${ENVELOPES}/B")
  # The signing key of the archive is the recovery cluster's. The key that opens it is only in the envelope.
  a="$(person_key "${STATE}/hub-archive" archive)"
  (umask 077; mkdir -p "${WORK}/opener"); GNUPGHOME="${WORK}/opener" gpg --batch --quiet --pinentry-mode loopback --passphrase '' --quick-gen-key 'opener <opener@cad.local>' rsa3072 encr never 2>/dev/null
  GNUPGHOME="${WORK}/opener" gpg --batch --armor --export opener@cad.local | GNUPGHOME="${STATE}/hub-archive" gpg --batch --quiet --import 2>/dev/null
  # Envelope A, a stick: the key that opens the archive, OpenBao's key and shares with their id, the emergency
  # key and the pipeline's two keys (which an installation has elsewhere). Envelope B, on paper: its passphrase
  # and the fingerprint of the archive's signer.
  keys="$(bao_keys)"; touch "${keys}/keep"
  (
    umask 077; mkdir -p "${WORK}/stick/openbao"
    GNUPGHOME="${WORK}/opener" gpg --batch --armor --export-secret-keys opener@cad.local > "${WORK}/stick/opener.asc"
    cp "${keys}"/seal "${keys}"/key-id "${keys}"/shares.json "${WORK}/stick/openbao/"; [ ! -e "${keys}/seal.key" ] || cp "${keys}/seal.key" "${WORK}/stick/openbao/"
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
    echo "$(person_key "${STATE}/people/${b}" "$b") ${b}" >> "${ENVELOPES}/B/signers/list"
    GNUPGHOME="${STATE}/people/${b}" gpg --batch --armor --export "${b}@cad.local" > "${ENVELOPES}/B/signers/${b}.asc"
  done
  note "envelopes: a stick that opens only with the passphrase on paper; archive signed by ${a: -16}"
}
archive_make() { # archive_make <file with the last known list>: prints the archive's name
  local d="${WORK}/archive" r n token s
  rm -rf "$d"; mkdir -p "$d/git" "$d/db" "$d/keys"
  cp "$1" "$d/known-list.json"
  pf_start gitops svc/git 8080
  for r in platform tenants releases releases-prod; do
    git clone --quiet --mirror "http://127.0.0.1:${PF_PORT}/git/${r}.git" "${WORK}/m-${r}" 2>/dev/null
    git -C "${WORK}/m-${r}" bundle create --quiet "$d/git/${r}.bundle" --all
    rm -rf "${WORK}/m-${r}"
  done
  for s in control-plane/registry openbao/openbao-db; do of_server "$s"
    kc -n "$NS" exec "${SRV}-1" -c postgres -- pg_dump -Fc -Z1 -d "$([ "$SRV" = registry ] && echo registry || echo openbao)" > "$d/db/${SRV}.dump" </dev/null
    pg_restore_list() { kc -n "$NS" exec -i "${SRV}-1" -c postgres -- pg_restore --list < "$d/db/${SRV}.dump" | grep -c 'TABLE DATA'; }
    [ "$(pg_restore_list)" -gt 0 ] || fail "the dump of ${s} holds no table"
  done
  # The charts that are in use, by their digests, and the placeholder.
  kc -n gitops exec deploy/registry -- tar -C /var/lib/registry -cf - . > "$d/registry.tar" </dev/null
  kc -n control-plane get deployment tenant-manager -o json | jq -r '.spec.template.spec.containers[0].env[] | select(.name == "Observer__PlaceholderChart") | .value' > "$d/placeholder"
  secret_field control-plane tenant-manager-gpg public-key > "$d/keys/tenant-manager-gpg.asc"
  for n in release-writer-gpg release-writer-prod-gpg release-emergency-gpg; do secret_field gitops "$n" public-key > "$d/keys/${n}.asc"; done
  # Transit versions and public keys, with a role that reads nothing else.
  bao_connect
  token="$(printf '{"role":"platform-archiver","jwt":"%s"}' "$(kc -n control-plane create token platform-archiver --duration=10m)" | curl -fsS -X POST --data-binary @- "${BAO}/v1/auth/kubernetes/login" | jq -r .auth.client_token)"
  printf '%s\n' "$token" | BAO="$BAO" node "${PR}/openbao-copy.mjs" transit > "$d/transit.json"
  kc get pods -A -o json | jq -r '.items[] | .status.containerStatuses[]? | "\(.image) \(.imageID)"' | sort -u > "$d/images.txt"
  cat "${BOOT}/versions.sh" "${PR}/../tenant-recovery/versions.sh" > "$d/versions.sh"
  now > "$d/made-at"
  n="platform-$(date -u +%Y%m%dT%H%M%SZ).tar.gpg"
  tar -C "$d" -cf - . | GNUPGHOME="${STATE}/hub-archive" gpg --batch --quiet --trust-model always --sign --local-user archive@cad.local --encrypt --recipient opener@cad.local --output "${WORK}/${n}"
  s3 archiver put archive "$n" < "${WORK}/${n}"
  rm -rf "$d" "${WORK:?}/${n}"
  echo "$n"
}
archive_open() { # archive_open [name]: into OPENED. Sets ARCHIVE and ARCHIVE_AT
  local version signed
  gpg_down; rm -rf "$OPENED"; (umask 077; mkdir -p "$OPENED/gpg" "$OPENED/stick" "$OPENED/archive")
  gpg --homedir "$OPENED/gpg" --batch --quiet --pinentry-mode loopback --passphrase-file "${ENVELOPES}/B/passphrase" --decrypt "${ENVELOPES}/A/stick.gpg" 2>/dev/null | tar -C "$OPENED/stick" -xf - \
    || refuse "the envelope does not open: the stick and the passphrase are not of one pair"
  GNUPGHOME="$OPENED/gpg" gpg --batch --quiet --import "$OPENED/stick/opener.asc" 2>/dev/null
  GNUPGHOME="$OPENED/gpg" gpg --batch --quiet --import "${ENVELOPES}/B/archive-signer.asc" 2>/dev/null
  ARCHIVE="${1:-$(s3n opener list archive platform- | tail -n 1)}"
  [ -n "$ARCHIVE" ] || refuse "there is no archive in the store"
  # Of a name the first version: whoever may write can add another one under it, and cannot take the first away.
  version="$(s3n opener versions archive "$ARCHIVE" | jq -r 'select(.kind == "Version") | .version' | head -n 1)"
  s3n opener get archive "$ARCHIVE" "$version" > "$OPENED/archive.gpg"
  signed="$(GNUPGHOME="$OPENED/gpg" gpg --batch --status-fd 3 --trust-model always --output "$OPENED/archive.tar" --decrypt "$OPENED/archive.gpg" 3>&1 >/dev/null 2>/dev/null)" || true
  # A good signature by the key on paper, and by no other.
  if ! awk -v f="$(cat "${ENVELOPES}/B/archive-signer")" '$2 == "GOODSIG" { good++ } $2 == "VALIDSIG" && $NF == f { ours++ } $2 == "DECRYPTION_OKAY" { open++ } END { exit !(good == 1 && ours == 1 && open == 1) }' <<<"$signed"; then
    rm -f "$OPENED/archive.tar"; refuse "the archive ${ARCHIVE} has no good signature by the key on paper: nothing of it is used"
  fi
  tar -C "$OPENED/archive" -xf "$OPENED/archive.tar"; rm -f "$OPENED/archive.tar" "$OPENED/archive.gpg"
  ARCHIVE_AT="$(cat "$OPENED/archive/made-at")"
}
