#!/usr/bin/env bash
# The certificate of OpenBao, by itself: made anew when less than 30 days are left, or with `new` in any case. OpenBao
# takes it without a restart, so it stays open. up.sh does the same. It needs the folder of keys, where the CA's key is.
#   openbao-certificate.sh [new]
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "${HERE}/../../.." && pwd)"
# shellcheck source=versions.sh
. "${HERE}/versions.sh"
# shellcheck source=lib.sh
. "${HERE}/lib.sh"
# shellcheck source=parts.sh
. "${HERE}/parts.sh"
case "${1:-}" in "") ;; new) CAD_BAO_CERT_NEW=1 ;; *) echo "usage: openbao-certificate.sh [new]" >&2; exit 2 ;; esac
require_machine "$ROOT"
trap cleanup EXIT
bao_certificate "$(bao_keys)"
secret_field openbao openbao-tls 'tls\.crt' | openssl x509 -noout -serial -enddate
