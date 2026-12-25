# shellcheck shell=bash
# shellcheck disable=SC2034 # variables used by the scripts that source this file
# The backup store OUTSIDE the profile: a container on the machine cad, with a volume and a network of its own,
# so that it is there while the cluster is not. RustFS stands in for a store in another region or site. Sourced
# by lib.sh. Nothing here changes the machine: one container, one volume, one network, four Podman secrets, all
# named cad-platform-recovery*, and store_down removes them.
STORE=cad-platform-recovery-store
STORE_LABEL=cad.piece=platform-recovery
STORE_NET=cad-platform-recovery
STORE_NAME=store.platform-store.svc # the name that the cluster uses, in the certificate
pm() { podman --connection "$MACHINE" "$@"; }
s3() { STORE_URL="https://127.0.0.1:$(cat "${STORE_DIR}/port")" STORE_DIR="$STORE_DIR" node "${PR}/s3.mjs" "$@"; }
s3n() { s3 "$@" </dev/null; }
store_there() { pm container exists "$STORE"; }
store_answers() { s3n incidents list evidence incidents/ >/dev/null 2>&1; }
# On this machine Podman lets no packet pass between two of its networks, so the container joins the profile's
# network too when the cluster needs it. It survives the deletion of the profile in that state (T3).
store_joins_profile() {
  if [ -z "$(store_ip)" ]; then pm network connect "$PROFILE" "$STORE"; fi
  [ -n "$(store_ip)" ] || setup_fail "the store is not on the network of the profile"
}
store_ip() { pm inspect "$STORE" --format json | jq -r --arg n "$PROFILE" '.[0].NetworkSettings.Networks[$n].IPAddress // empty'; }
store_leaves_profile() { # after the profile is gone. Its network could not be removed while the store was on it
  if store_there && [ -n "$(store_ip)" ]; then pm network disconnect "$PROFILE" "$STORE"; fi
  if ! pm container exists "$PROFILE" && pm network exists "$PROFILE"; then pm network rm "$PROFILE" >/dev/null; fi
}
store_port() { pm port "$STORE" 9000/tcp | head -n 1 | sed 's/.*://' > "${STORE_DIR}/port"; }

store_files() { # certificates, users and backup keys of this run; none of them enters the repository
  (
    umask 077; mkdir -p "${STORE_DIR}/keys"; cd "$STORE_DIR"
    openssl req -x509 -newkey rsa:2048 -nodes -days 7 -keyout ca.key -out ca.crt -subj /CN=platform-store-ca -addext basicConstraints=critical,CA:TRUE -addext subjectKeyIdentifier=hash -addext keyUsage=critical,keyCertSign,cRLSign
    openssl req -newkey rsa:2048 -nodes -keyout tls.key -out tls.csr -subj /CN=store
    printf 'subjectAltName=DNS:%s,DNS:localhost,IP:127.0.0.1\nextendedKeyUsage=serverAuth\nbasicConstraints=CA:FALSE\nauthorityKeyIdentifier=keyid\nsubjectKeyIdentifier=hash\n' "$STORE_NAME" > ext
    openssl x509 -req -in tls.csr -CA ca.crt -CAkey ca.key -CAcreateserial -days 7 -extfile ext -out tls.crt
  ) 2>/dev/null
  local u k
  for u in root registry openbao-db shared archiver opener incidents; do
    (umask 077; printf 'ak%s\n%s\n' "$(openssl rand -hex 8)" "$(gen_secret)" | jq -Rn '[inputs] as [$a, $s] | {ak: $a, sk: $s}' > "${STORE_DIR}/${u}.json")
  done
  # The backup key of each server. In an installation the custodian holds the copy that a recovery uses.
  for k in registry openbao-db shared; do (umask 077; openssl rand -base64 32 > "${STORE_DIR}/keys/${k}"); done
}
store_up() {
  local s
  if store_there; then setup_fail "the container ${STORE} is there already: run down.sh"; fi
  store_files
  pm network create --label "$STORE_LABEL" "$STORE_NET" >/dev/null
  pm volume create --label "$STORE_LABEL" "$STORE" >/dev/null
  # Through standard input into Podman's own secrets: nothing in an argument or in `podman inspect`.
  jq -j .ak "${STORE_DIR}/root.json" | pm secret create --label "$STORE_LABEL" "${STORE}-ak" - >/dev/null
  jq -j .sk "${STORE_DIR}/root.json" | pm secret create --label "$STORE_LABEL" "${STORE}-sk" - >/dev/null
  pm secret create --label "$STORE_LABEL" "${STORE}-crt" - < "${STORE_DIR}/tls.crt" >/dev/null
  pm secret create --label "$STORE_LABEL" "${STORE}-key" - < "${STORE_DIR}/tls.key" >/dev/null
  pm run -d --name "$STORE" --label "$STORE_LABEL" --network "$STORE_NET" -p 127.0.0.1::9000 \
    --user 10001:10001 --cap-drop all --security-opt no-new-privileges --memory 512m --cpus 1 -v "${STORE}:/data:U" --tmpfs /logs:size=64m,mode=1777 \
    --secret "${STORE}-ak,type=env,target=RUSTFS_ACCESS_KEY" --secret "${STORE}-sk,type=env,target=RUSTFS_SECRET_KEY" \
    --secret "${STORE}-crt,target=/tls/rustfs_cert.pem,uid=10001,mode=0400" --secret "${STORE}-key,target=/tls/rustfs_key.pem,uid=10001,mode=0400" \
    -e RUSTFS_VOLUMES=/data -e RUSTFS_ADDRESS=:9000 -e RUSTFS_CONSOLE_ENABLE=false -e RUSTFS_OBS_LOG_DIRECTORY=/logs -e RUSTFS_TLS_PATH=/tls \
    --entrypoint rustfs "docker.io/${RUSTFS_IMAGE}" >/dev/null
  store_port
  store_setup() { s3n root setup > "${WORK}/setup"; }
  wait_for 90 "the store" store_setup || { pm logs --tail 20 "$STORE" >&2; s3n root setup; setup_fail "the store does not answer"; }
  sed 's/^/  /' "${WORK}/setup"
}
store_down() {
  local s
  pm rm -f -v "$STORE" >/dev/null 2>&1 || true
  if pm volume exists "$STORE"; then pm volume rm "$STORE" >/dev/null; fi
  for s in ak sk crt key; do if pm secret exists "${STORE}-${s}"; then pm secret rm "${STORE}-${s}" >/dev/null; fi; done
  if pm network exists "$STORE_NET"; then pm network rm "$STORE_NET" >/dev/null; fi
  ! store_there || fail "the container ${STORE} is still there"
}
# store_in_cluster: the name of the store inside the profile, a Service without Pods that points at the container.
store_in_cluster() {
  store_joins_profile
  kc apply -f - >/dev/null <<EOF_SERVICE
apiVersion: v1
kind: Namespace
metadata: {name: platform-store, labels: {cad.piece: platform-recovery, pod-security.kubernetes.io/enforce: restricted}}
---
apiVersion: v1
kind: Service
metadata: {name: store, namespace: platform-store}
spec: {ports: [{port: 9000}]}
---
apiVersion: discovery.k8s.io/v1
kind: EndpointSlice
metadata: {name: store-1, namespace: platform-store, labels: {kubernetes.io/service-name: store}}
addressType: IPv4
endpoints: [{addresses: ["$(store_ip)"]}]
ports: [{port: 9000, protocol: TCP}]
EOF_SERVICE
}
