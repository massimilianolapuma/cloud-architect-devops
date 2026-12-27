#!/usr/bin/env bash
# The names of the keys in OpenBao's Transit, as `recovery compare` and `recovery apply` read them (--transit-keys <file>).
#
#   read-transit-keys.sh <kube context> > transit-keys.json        reads only names; the same file for compare and apply
#
# The role behind it, platform-key-names, may list names and nothing else: it reads no key and deletes none. If the names
# cannot be read, nothing is printed and the exit status is not 0: an answer that is no list would look like an OpenBao
# without a key. Then compare without the option, and the list says that nobody read them.
transit_names() { # after bao_connect, for an OpenBao that answers
  local jwt token code
  jwt="$(kc -n control-plane create token platform-key-names --duration=10m)" || { echo "read-transit-keys: no token for control-plane/platform-key-names" >&2; return 1; }
  token="$(printf '{"role":"platform-key-names","jwt":"%s"}' "$jwt" | bao_curl -sS -X POST --data-binary @- "${BAO}/v1/auth/kubernetes/login" | jq -r '.auth.client_token // empty')" || token=""
  [ -n "$token" ] || { echo "read-transit-keys: OpenBao refuses the sign-in: does it have the role platform-key-names?" >&2; return 1; }
  code="$(bao_curl -sS -o "${WORK}/names" -w '%{http_code}' -X LIST -H @<(printf 'X-Vault-Token: %s\n' "$token") "${BAO}/v1/transit/keys")" || { echo "read-transit-keys: OpenBao does not answer" >&2; return 1; }
  # Transit without a key answers 404 with no error; one that is not there, 404 with one.
  if [ "$code" = 404 ] && jq -e '.errors == []' "${WORK}/names" >/dev/null 2>&1; then echo '{"data":{"keys":[]}}' > "${WORK}/names"; code=200; fi
  if [ "$code" != 200 ] || ! jq -e '.data.keys | type == "array" and all(.[]; type == "string")' "${WORK}/names" >/dev/null 2>&1; then
    echo "read-transit-keys: LIST transit/keys: ${code}, and no list" >&2; return 1
  fi
  echo "read-transit-keys: $(jq '.data.keys | length' "${WORK}/names") names" >&2
  jq -c '{kind: "TransitKeyNames", keys: (.data.keys | sort)}' "${WORK}/names"
}

if [ "${BASH_SOURCE[0]}" = "$0" ]; then
  set -euo pipefail
  CAD_PROFILE="${1:?usage: read-transit-keys.sh <kube context>}" # sets CTX, or refuses
  BOOTSTRAP="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/../gitops/bootstrap"
  # shellcheck source=../gitops/bootstrap/versions.sh
  . "${BOOTSTRAP}/versions.sh"
  # shellcheck source=../gitops/bootstrap/lib.sh
  . "${BOOTSTRAP}/lib.sh"
  # shellcheck source=../gitops/bootstrap/parts.sh
  . "${BOOTSTRAP}/parts.sh"
  trap cleanup EXIT
  bao_connect >&2
  transit_names
fi
