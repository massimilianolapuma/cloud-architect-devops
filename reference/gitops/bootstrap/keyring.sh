# shellcheck shell=bash
# keyring.sh: sourced. A public key that is added while Argo CD runs, and the proof that Argo CD has it.
# The repo-server reads the folder of argocd-gpg-keys-cm at an event of the file system. If the kubelet replaces the
# folder meanwhile, it logs "Could not sync keyring" and does not try again (seen on 2026-12-31 with v3.6.7): the key
# is in the ConfigMap and in the Pod, and every commit signed with it is refused. A start reads the folder again.
# Needs kc().

_repo_server() { kc -n argocd exec deploy/argocd-repo-server -c repo-server -- sh -c "$1" </dev/null 2>/dev/null; }

# argocd_missing_keys <ring|source> <fingerprint>...: the ones that are not there. Fails when the repo-server does not answer.
argocd_missing_keys() {
  local where="$1" have f; shift
  case "$where" in
    ring) have="$(_repo_server 'GNUPGHOME=/app/config/gpg/keys gpg --batch --with-colons --list-keys')" || return 1 ;;
    source) have="$(_repo_server 'ls /app/config/gpg/source')" || return 1 ;;
  esac
  for f in "$@"; do
    case "$where:$have" in ring:*"$f"* | source:*"${f: -16}"*) ;; *) printf '%s\n' "$f" ;; esac
  done
}

# argocd_has_keys <seconds> <fingerprint>...: waits until all of them are in the keyring. A key that is in the folder
# and not in the keyring 15 s later was lost: the repo-server is restarted, once.
argocd_has_keys() {
  local end=$((SECONDS + $1)) lost=0 restarted=no missing; shift
  while :; do
    if missing="$(argocd_missing_keys ring "$@")"; then
      [ -n "$missing" ] || return 0
      # shellcheck disable=SC2086
      if [ "$restarted" = no ] && missing="$(argocd_missing_keys source $missing)" && [ -z "$missing" ]; then
        [ "$lost" -gt 0 ] || lost=$SECONDS
        if [ $((SECONDS - lost)) -ge "${KEYRING_GRACE:-15}" ]; then
          echo "  Argo CD has the file of a new key and did not read it: the repo-server is restarted"
          kc -n argocd rollout restart deployment/argocd-repo-server >/dev/null || return 1
          kc -n argocd rollout status deployment/argocd-repo-server --timeout=180s >/dev/null || return 1
          restarted=yes
        fi
      fi
    fi
    [ "$SECONDS" -lt "$end" ] || return 1
    sleep "${KEYRING_PAUSE:-2}"
  done
}
