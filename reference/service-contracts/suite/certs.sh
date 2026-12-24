#!/usr/bin/env bash
# certs.sh <empty folder>: throwaway certificates for the TLS tests. A CA (ca.crt); a server certificate of
# that CA for localhost, 127.0.0.1 and db.cad.test (server.crt, server.key) and one for another name (elsewhere.crt,
# elsewhere.key); a CA that has signed nothing (other.crt). Valid for two days, never for anything else.
set -euo pipefail
cd "${1:?folder}"; umask 077
ext() { printf '[req]\ndistinguished_name=dn\n[dn]\n[ca]\nbasicConstraints=critical,CA:TRUE\nkeyUsage=critical,keyCertSign,cRLSign\nsubjectKeyIdentifier=hash\n[srv]\nbasicConstraints=CA:FALSE\nkeyUsage=critical,digitalSignature,keyEncipherment\nextendedKeyUsage=serverAuth\nsubjectAltName=%s\n' "$1"; }
q() { openssl "$@" 2>/dev/null; }
for ca in ca other; do
  ext DNS:unused > cnf
  q req -x509 -newkey rsa:2048 -nodes -sha256 -days 2 -config cnf -extensions ca -subj "/CN=cad-svccon-test-${ca}" -keyout "${ca}.key" -out "${ca}.crt"
done
leaf() { # leaf <name> <subject alternative names>
  ext "$2" > cnf
  q req -new -newkey rsa:2048 -nodes -sha256 -config cnf -subj "/CN=cad-svccon-$1" -keyout "$1.key" -out "$1.csr"
  q x509 -req -sha256 -days 2 -in "$1.csr" -CA ca.crt -CAkey ca.key -set_serial "0x$(openssl rand -hex 8)" -extfile cnf -extensions srv -out "$1.crt"
}
leaf server "DNS:localhost,DNS:db.cad.test,IP:127.0.0.1"
leaf elsewhere DNS:elsewhere.example.com
rm cnf ./*.csr ca.key other.key
