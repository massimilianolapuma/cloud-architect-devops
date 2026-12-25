#!/usr/bin/env bash
# Sets the stage on the bootstrap: the backup plugin, a store with locked buckets, a shared server and three
# tenants of its own, and a first base backup of each server. Assertions: check.sh. Remove: down.sh.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
require_machine "$ROOT"
trap finish EXIT
started=$SECONDS

step "preflight"
kc get nodes >/dev/null || setup_fail "profile cad is not running: run task ref:gitops-bootstrap"
img="$(kc -n argocd get deployment argocd-repo-server -o jsonpath='{.spec.template.spec.containers[0].image}' 2>/dev/null || true)"
[ "$img" = "quay.io/argoproj/argocd:${ARGOCD_VERSION}" ] || setup_fail "Argo CD is '${img:-absent}', the pin is ${ARGOCD_VERSION}: run task ref:gitops-bootstrap"
kc -n cnpg-system get deployment -o json | jq -e --arg v "${CNPG_VERSION#v}" '[.items[].spec.template.spec.containers[0].image | endswith(":" + $v)] | any' >/dev/null || setup_fail "CloudNativePG is not ${CNPG_VERSION}"
there="$(kc get namespace -o name | grep -E '/(tenant-rec-.*|rec-.*)$' || true)"
[ -z "$there" ] || setup_fail "already there: ${there}. Run down.sh"
[ ! -e "$STATE" ] || setup_fail "${STATE} exists: run down.sh"
disk "the images (about 1.1 GB)"
limit="$(podman --connection "$MACHINE" stats --no-stream --format '{{.MemUsage}}' "$PROFILE" | sed -n 's|.*/ *\([0-9.]*\)GB$|\1|p' | awk '{printf "%d", $1 * 1000000000 / 1048576}')"
asked="$(kc get pods -A -o json | jq '[.items[] | select(.status.phase == "Running" or .status.phase == "Pending") | .spec.containers[].resources.requests.memory // "0"
  | if endswith("Gi") then .[:-2] | tonumber * 1024 elif endswith("Mi") then .[:-2] | tonumber else 0 end] | add | floor')"
# Git 16, store 128, s3 64, shared 320, a copy 320, two premium servers 640, provisioning Jobs 3 x 96.
note "requests now ${asked} MiB, the piece 1776 MiB at most, node container ${limit:-?} MiB"
[ $((asked + 1776)) -le "${limit:-0}" ] || setup_fail "the piece does not fit"

fence_open "$FENCE"
mkdir -m 700 "$STATE" "$GNUPGHOME"
step "cert-manager ${CERT_MANAGER_VERSION} and the Barman Cloud plugin ${BARMAN_PLUGIN_VERSION}"
sed "s|__GIT_SERVER_IMAGE__|${GIT_SERVER_IMAGE}|; s|__RUSTFS_IMAGE__|${RUSTFS_IMAGE}|; s|__SIDECAR_IMAGE__|${BARMAN_SIDECAR_IMAGE}|" "${REC}/manifests/base.yaml" > "${STATE}/base.yaml"
yq 'select(.kind == "Namespace")' "${STATE}/base.yaml" | kc apply -f -
mk image ls | sort | kc -n rec-store create configmap images-before --from-file=list=/dev/stdin >/dev/null
fetch() { # fetch <url> <sha256> <file>
  curl -fsSL --retry 3 -o "$3" "$1"
  [ "$(shasum -a 256 "$3" | cut -d' ' -f1)" = "$2" ] || setup_fail "$1 is not the file with SHA-256 $2"
}
fetch "$CERT_MANAGER_URL" "$CERT_MANAGER_SHA256" "${STATE}/cert-manager.yaml"
fetch "$BARMAN_PLUGIN_URL" "$BARMAN_PLUGIN_SHA256" "${STATE}/plugin.yaml"
installed=""
if kc get crd certificates.cert-manager.io >/dev/null 2>&1; then note "cert-manager is there: not installed, and down.sh will leave it"; else
  installed=cert-manager; kc annotate namespace rec-store "cad.recovery/installed=${installed}" --overwrite >/dev/null
  kc apply -f "${STATE}/cert-manager.yaml" >/dev/null
  for d in cert-manager cert-manager-cainjector cert-manager-webhook; do kc -n cert-manager rollout status "deployment/${d}" --timeout=300s; done
fi
if kc get crd objectstores.barmancloud.cnpg.io >/dev/null 2>&1; then note "the plugin is there: not installed, and down.sh will leave it"; else
  kc annotate namespace rec-store "cad.recovery/installed=${installed:+${installed}-}plugin" --overwrite >/dev/null
  until_ok 120 kc apply -f "${STATE}/plugin.yaml" >/dev/null || setup_fail "the plugin's manifest is not accepted"
  kc -n cnpg-system rollout status deployment/barman-cloud --timeout=300s
fi

step "store, Git server"
# A private CA for the store. Python 3.13 wants the authority key identifier, which needs the CA to have an identifier.
(
  umask 077; mkdir "${WORK}/tls"; cd "${WORK}/tls"
  openssl req -x509 -newkey rsa:2048 -nodes -days 7 -keyout ca.key -out ca.crt -subj /CN=rec-store-ca -addext basicConstraints=critical,CA:TRUE -addext subjectKeyIdentifier=hash -addext keyUsage=critical,keyCertSign,cRLSign
  openssl req -newkey rsa:2048 -nodes -keyout rustfs_key.pem -out s.csr -subj /CN=store
  printf 'subjectAltName=DNS:store.rec-store.svc\nextendedKeyUsage=serverAuth\nbasicConstraints=CA:FALSE\nauthorityKeyIdentifier=keyid\nsubjectKeyIdentifier=hash\n' > ext
  openssl x509 -req -in s.csr -CA ca.crt -CAkey ca.key -CAcreateserial -days 7 -extfile ext -out rustfs_cert.pem
) 2>/dev/null
kc -n rec-store create secret generic store-tls --from-file="${WORK}/tls/rustfs_cert.pem" --from-file="${WORK}/tls/rustfs_key.pem" >/dev/null
kc -n rec-store create configmap store-ca --from-file="${WORK}/tls/ca.crt" >/dev/null
kc -n rec-store create configmap s3 --from-file="${REC}/s3.py" >/dev/null
# Users and keys of this run, made here and moved through pipes. The key of each server exists twice from the
# start: for the server, and the custodian's copy, which only a recovery reads.
for u in root shared globex reader incidents copier product; do printf '%s.ak: "ak%s"\n%s.sk: "%s"\n' "$u" "$(openssl rand -hex 8)" "$u" "$(gen_secret)"; done \
  | yq '{"apiVersion": "v1", "kind": "Secret", "metadata": {"name": "store-users", "namespace": "rec-store"}, "stringData": .}' | kc apply -f - >/dev/null
for k in shared tenant-rec-globex; do printf '%s: "%s"\n' "$k" "$(openssl rand -base64 32)"; done \
  | yq '{"apiVersion": "v1", "kind": "List", "items": [{"apiVersion": "v1", "kind": "Secret", "metadata": {"name": "backup-keys", "namespace": "rec-store"}, "stringData": .}, {"apiVersion": "v1", "kind": "Secret", "metadata": {"name": "custodian-keys", "namespace": "rec-store"}, "stringData": .}]}' | kc apply -f - >/dev/null
printf 'platform:%s\n' "$(gen_secret)" | kc -n rec-platform create secret generic git-users --from-file=users=/dev/stdin >/dev/null
read -r api api_port <<<"$(kc get endpointslices -n default -l kubernetes.io/service-name=kubernetes -o json | jq -r '.items[0] | "\(.endpoints[0].addresses[0]) \(.ports[0].port)"')"
sed "s|__API__|${api}|; s|__API_PORT__|${api_port}|" "${STATE}/base.yaml" | kc apply -f - >/dev/null
kc -n rec-platform rollout status deployment/git --timeout=180s
kc -n rec-store rollout status deployment/store --timeout=300s
kc -n rec-store wait --for=condition=Ready pod/s3 --timeout=300s
until_ok 60 s3n root list scratch none || true # the store answers a little after its port is open
s3n root setup

step "the shared server, with its archive"
object_store rec-data backup shared backup-keys shared
sed "s|__PG_IMAGE__|${PG_IMAGE}|" "${REC}/manifests/shared.yaml" | kc apply -f -
until_ok 420 healthy rec-data shared || setup_fail "rec-data/shared is not healthy: $(kc -n rec-data get clusters.postgresql.cnpg.io shared -o jsonpath='{.status.phase}')"
shared_ca

step "tenants: rec-acme and rec-umbrella on the shared server, rec-globex on its own"
gpg --batch --quiet --pinentry-mode loopback --passphrase '' --quick-generate-key "rec-tenants <rec-tenants@example.invalid>" ed25519 sign never 2>/dev/null
gpg --batch --with-colons --list-keys rec-tenants 2>/dev/null | awk -F: '/^fpr:/ {print $10; exit}' > "${STATE}/key"
key="$(cat "${STATE}/key")"; key="${key: -16}"
gpg --batch --armor --export "$(cat "${STATE}/key")" > "${STATE}/key.asc"
kc -n argocd patch configmap argocd-gpg-keys-cm --type merge -p "$(jq -n --arg i "$key" --rawfile p "${STATE}/key.asc" '{data: {($i): $p}}')" >/dev/null
kc annotate namespace rec-store "cad.recovery/gpg-key=${key}" --overwrite >/dev/null
in_keyring() { kc -n argocd exec deploy/argocd-repo-server -c repo-server -- sh -c 'GNUPGHOME=/app/config/gpg/keys gpg --batch --with-colons --list-keys 2>/dev/null' </dev/null | grep "$(cat "${STATE}/key")" >/dev/null; }
until_ok 240 in_keyring || setup_fail "the key did not reach the repo-server"
connect
mkdir -p "${STATE}/platform/charts/tenant" "${STATE}/tenants/tenants"
CH="${ROOT}/reference/charts/tenant"
cp -R "${CH}/Chart.yaml" "${CH}/values.yaml" "${CH}/values.schema.json" "${CH}/templates" "${STATE}/platform/charts/tenant/"
printf '# This cluster, for reference/tenant-recovery.\nplatform:\n  apiServer: {cidr: %s/32, port: %s}\n  sharedDatabase: {namespace: rec-data, cluster: shared, host: shared-rw.rec-data.svc.cluster.local., caSecret: %s}\n  backup: {objectStore: backup, storeNamespace: rec-store, storePort: 9000}\n' \
  "$api" "$api_port" "$REC_CA" > "${STATE}/platform/charts/tenant/values-cluster.yaml"
push platform "the platform's tenant chart, with an archive for premium servers"
for x in "rec-acme standard" "rec-umbrella standard" "rec-globex premium"; do
  read -r id tier <<<"$x"
  printf 'id: "%s"\nenv: "prod"\ngeneration: 1\ntier: "%s"\nclass: "customer"\ncluster: "in-cluster"\nring: "%s"\nlifecycle: "active"\n' "$id" "$tier" "$tier" > "$(file_of "$id")"
  jq -n --arg n "$(now)" '{since: $n, lines: []}' | s3 incidents put evidence "lists/erasures/${id}.json"
done
jq -n --arg n "$(now)" '{since: $n, lines: []}' | s3 incidents put evidence lists/purges.json
push tenants "onboard three tenants"
sed "s/__KEY_ID__/${key}/" "${REC}/manifests/argocd.yaml" | kc apply -f -
# The server of a premium tenant waits for its ObjectStore, which no chart makes yet (X3 of the design).
ns_there() { kc get namespace tenant-rec-globex >/dev/null 2>&1; }
until_ok 240 ns_there || setup_fail "Argo CD did not make tenant-rec-globex: $(app_line rec-globex)"
object_store tenant-rec-globex backup globex backup-keys tenant-rec-globex
for id in rec-acme rec-umbrella rec-globex; do wait_applied "$id" 600; note "${id}: $(app_line "$id")"; done

step "data, recovery_check, the first base backups"
for x in "rec-acme rec-data shared 60000" "rec-umbrella rec-data shared 5000" "rec-globex tenant-rec-globex tenant-rec-globex 8000"; do
  read -r id ns server rows <<<"$x"; db="$(db_of "$id")"
  sql "$ns" "$server" "$db" <<EOF_SQL
SET ROLE "${db}";
CREATE TABLE orders (id int PRIMARY KEY, who text NOT NULL, body text, at timestamptz NOT NULL DEFAULT now());
INSERT INTO orders (id, who, body) SELECT g, '${id}', md5(g::text) || md5((g * 7)::text) FROM generate_series(1, ${rows}) g;
CREATE INDEX ON orders (who, body);
CREATE TABLE persons (id bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, name text UNIQUE);
INSERT INTO persons (name) SELECT 'person ' || md5('${id}' || g) FROM generate_series(1, 2000) g;
ANALYZE orders, persons;
EOF_SQL
done
sql rec-data shared postgres <<<"ALTER DATABASE tenant_rec_acme SET statement_timeout = '61s'"
for x in "rec-data shared" "tenant-rec-globex tenant-rec-globex"; do
  read -r ns server <<<"$x"
  sql "$ns" "$server" postgres <<<"CREATE DATABASE recovery_check"
  sql "$ns" "$server" recovery_check <<<"REVOKE CONNECT ON DATABASE recovery_check FROM PUBLIC; CREATE TABLE beat (at timestamptz PRIMARY KEY DEFAULT clock_timestamp()); INSERT INTO beat DEFAULT VALUES"
  backup "$ns" "$server" first
  note "${ns}/${server}: $(s3n reader backups "$server" | jq -sc .)"
done
disk "the proof"
FINISHED=yes
echo; echo "up in $((SECONDS - started)) s"
