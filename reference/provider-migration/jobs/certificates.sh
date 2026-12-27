# shellcheck shell=bash
# certificates <folder> <hub>: a CA for the database, one for the API server and one for OpenBao of a hub, and a certificate of each, as
# CloudNativePG and Kubernetes make them. Keys stay in the folder of the run, of mode 600, and in Podman's secrets.
certificate() { # certificate <folder> <name> <DNS name in it>...
  local f="$1/$2" name="$2" names; shift 2; names="$(printf ",DNS:%s" "$@")"
  printf '[req]\ndistinguished_name=dn\nprompt=no\n[dn]\nCN=%s\n[ca]\nbasicConstraints=critical,CA:TRUE\nkeyUsage=critical,keyCertSign,cRLSign\nsubjectKeyIdentifier=hash\n[leaf]\nbasicConstraints=critical,CA:FALSE\nkeyUsage=critical,digitalSignature,keyEncipherment\nextendedKeyUsage=serverAuth\nsubjectAltName=%s\n' "$name" "${names#,}" > "$f.cnf"
  sed 's/^CN=.*/&-ca/' "$f.cnf" > "$f-ca.cnf" # another name, or the certificate would look like one that signed itself
  openssl req -x509 -newkey rsa:2048 -nodes -sha256 -days 2 -config "$f-ca.cnf" -extensions ca -keyout "$f-ca.key" -out "$f-ca.crt" 2>/dev/null
  openssl req -newkey rsa:2048 -nodes -config "$f.cnf" -keyout "$f.key" -out "$f.csr" 2>/dev/null
  openssl x509 -req -sha256 -days 2 -in "$f.csr" -CA "$f-ca.crt" -CAkey "$f-ca.key" -set_serial "0x$(openssl rand -hex 8)" -extfile "$f.cnf" -extensions leaf -out "$f.crt" 2>/dev/null
  rm -f "$f-ca.key" "$f.csr" "$f.cnf" "$f-ca.cnf"
}
certificates() {
  certificate "$1" "$2-db" shared-rw.data
  certificate "$1" "$2-api" kubernetes.default.svc
  certificate "$1" "$2-bao" openbao.openbao.svc.cluster.local bao # what the Jobs ask, and what the way to OpenBao asks
}
