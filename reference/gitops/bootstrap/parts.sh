# shellcheck shell=bash
# shellcheck disable=SC2034 # variables used by the scripts that source this file
# The parts of the bootstrap, in the order of up.sh. Sourced by up.sh, which makes a new platform, and by
# reference/platform-recovery/rebuild.sh, which calls the same parts in another order and brings the
# databases, the repositories and OpenBao back from their backups (ADR 0017). Needs lib.sh and versions.sh.
BOOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "${BOOT}/../../.." && pwd)"
PROMOTION="${ROOT}/reference/gitops-promotion"
GIT_SVC="git.gitops.svc.cluster.local.:8080"

# Has this hub tenants with one Application each, the product in it? Then new ApplicationSets alone would make every
# product anew, and run its migration again: that is a change-over (reference/gitops/split).
part_layout() {
  local there sets apps
  there="$(kc get crd applications.argoproj.io --ignore-not-found -o name)" || setup_fail "the cluster does not answer"
  [ -n "$there" ] || return 0
  sets="$(kc -n argocd get applicationsets -o json)" && apps="$(kc -n argocd get applications -o json)" || setup_fail "the Applications cannot be read"
  if jq -e 'any(.items[]; .spec.template.spec.project == "products")' <<<"$sets" >/dev/null; then return 0; fi
  if jq -e 'any(.items[]; .spec.project == "tenants")' <<<"$apps" >/dev/null; then
    setup_fail "this hub has tenants with one Application each: change it over (reference/gitops/split/README.md), or run task testbed:down, then this again"
  fi
}

# The three images built in the node.
part_images() {
  step "images, built in the cluster"
  # The rule of the release repositories belongs to reference/gitops-promotion; the build gets a copy.
  mkdir "${WORK}/git-server"
  cp "${BOOT}"/git-server/* "${PROMOTION}/git-server/releases-pre-receive" "${WORK}/git-server/"
  mk image build -t "$GIT_SERVER_IMAGE" "${WORK}/git-server"
  mk image build -t "$TENANT_MANAGER_IMAGE" "${ROOT}/reference/control-plane/tenant-manager"
  mk image build -t "$PROVISIONER_IMAGE" "${ROOT}/reference/control-plane/provisioning"
  mk image ls --format table | grep -E 'cad/|IMAGE' || true
  # `minikube image build` exits 0 when a build fails (seen on 2026-12-23, when the machine's DNS
  # did not answer AAAA queries).
  built="$(mk image ls)"
  for image in "$GIT_SERVER_IMAGE" "$TENANT_MANAGER_IMAGE" "$PROVISIONER_IMAGE"; do
    grep -qF "$image" <<<"$built" || setup_fail "image ${image} was not built: see the build output above"
  done
}

# CloudNativePG and External Secrets.
part_operators() {
  step "CloudNativePG operator ${CNPG_VERSION} (chart ${CNPG_CHART_VERSION})"
  hc upgrade --install cnpg cloudnative-pg --repo "$CNPG_CHART_REPO" --version "$CNPG_CHART_VERSION" \
    -n cnpg-system --create-namespace -f "${BOOT}/values/cnpg.yaml" --wait --timeout 10m

  step "External Secrets ${ESO_VERSION} (chart ${ESO_CHART_VERSION})"
  hc upgrade --install external-secrets external-secrets --repo "$ESO_CHART_REPO" --version "$ESO_CHART_VERSION" \
    -n external-secrets --create-namespace -f "${BOOT}/values/external-secrets.yaml" --wait --timeout 10m
}

# Namespaces, network policies, the StorageClass of tenant data.
part_platform() {
  local default_provisioner default_binding
  step "platform namespaces, network policies, StorageClasses tenant-data-retain and move-files"
  kc apply -f "${BOOT}/manifests/namespaces.yaml"
  kc apply -f "${BOOT}/manifests/platform-policies.yaml"
  read -r default_provisioner default_binding <<<"$(kc get storageclass -o json | jq -r '[.items[]
    | select(.metadata.annotations["storageclass.kubernetes.io/is-default-class"] == "true") | "\(.provisioner) \(.volumeBindingMode)"][0] // ""')"
  [ -n "$default_provisioner" ] || setup_fail "no default StorageClass in profile ${PROFILE}"
  echo "default StorageClass: provisioner ${default_provisioner}, volumes bound ${default_binding}"
  sed "s|__DEFAULT_PROVISIONER__|${default_provisioner}|; s|__DEFAULT_BINDING_MODE__|${default_binding}|" "${BOOT}/manifests/storageclass.yaml" | kc apply -f -
}

# part_database <name>...: the PostgreSQL clusters of manifests/postgres.yaml, made new and empty.
part_database() {
  local name
  for name in "$@"; do
    step "PostgreSQL cluster ${name}, new"
    N="$name" yq 'select(.metadata.name == strenv(N))' "${BOOT}/manifests/postgres.yaml" | kc apply -f -
  done
}

# The certificate of the shared server's CA, without its key, in `provisioning`. After the operators and the server
# are there, and again after the server was made anew: its CA is another one then, and every provisioning Job fails
# until this has run or an hour has gone by.
part_shared_ca() {
  local ns name
  step "the certificate of the shared server's CA, for the provisioning Jobs"
  wait_for 600 "the CA of data/shared" secret_exists data shared-ca || setup_fail "CloudNativePG has made no Secret data/shared-ca"
  shared_ca_is() { # shared_ca_is <namespace> <secret>
    local ca; ca="$(secret_field data shared-ca 'ca\.crt')" && [ -n "$ca" ] && [ "$ca" = "$(secret_field "$1" "$2" 'ca\.crt')" ]
  }
  while read -r ns name; do
    NS="$ns" yq 'select(.metadata.namespace == strenv(NS))' "${BOOT}/manifests/shared-ca.yaml" | kc apply -f -
    kc -n "$ns" annotate externalsecret "$name" "force-sync=$(date +%s)" --overwrite >/dev/null
    wait_for 180 "${ns}/${name}" shared_ca_is "$ns" "$name" || setup_fail "External Secrets does not bring ${ns}/${name}: $(kc -n "$ns" get externalsecret "$name" -o json | jq -r '[.status.conditions[]? | .message] | join("; ")')"
  done <<'EOF_CA'
data shared-ca-public
provisioning shared-ca-cert
EOF_CA
}

# Do tenant-manager's password at the Git server and in its remote agree? They are two Secrets, written one after the other.
git_writers_agree() {
  local pw
  pw="$(secret_field gitops git-server-users users 2>/dev/null | sed -n 's/^tenant-manager://p')" && [ -n "$pw" ] || return 1
  [ "$(secret_field control-plane tenant-manager-git remote 2>/dev/null)" = "http://tenant-manager:${pw}@${GIT_SVC}/git/tenants.git" ]
}
# The push password of each writer of the Git server, and tenant-manager's remote.
part_git_users() {
  local TM_GIT_PW PLATFORM_GIT_PW
  if ! secret_exists gitops git-server-users; then
    TM_GIT_PW="$(gen_secret)"
    PLATFORM_GIT_PW="$(gen_secret)"
    printf 'tenant-manager:%s\nplatform:%s\nrelease-writer:%s\nrelease-writer-prod:%s\n' "$TM_GIT_PW" "$PLATFORM_GIT_PW" "$(gen_secret)" "$(gen_secret)" \
      | kc -n gitops create secret generic git-server-users --from-file=users=/dev/stdin
    printf 'http://tenant-manager:%s@%s/git/tenants.git' "$TM_GIT_PW" "$GIT_SVC" \
      | kc -n control-plane create secret generic tenant-manager-git --from-file=remote=/dev/stdin
    unset TM_GIT_PW
    echo "created git-server-users and tenant-manager-git"
  elif ! secret_exists control-plane tenant-manager-git; then
    # A run killed between the two.
    TM_GIT_PW="$(secret_field gitops git-server-users users | sed -n 's/^tenant-manager://p')"
    [ -n "$TM_GIT_PW" ] || setup_fail "git-server-users has no user tenant-manager: run task testbed:down, then this again"
    printf 'http://tenant-manager:%s@%s/git/tenants.git' "$TM_GIT_PW" "$GIT_SVC" \
      | kc -n control-plane create secret generic tenant-manager-git --from-file=remote=/dev/stdin
    unset TM_GIT_PW
    echo "git-server-users exists; tenant-manager-git made from it"
  else
    echo "git-server-users exists; kept"
  fi
}

# gpg_key <user id>: a signing key as JSON (private-key, fingerprint, public-key) on standard output, made for
# this run in a temporary GnuPG home outside the repository, which is removed at once.
gpg_key() {
  local gh fpr
  gh="$(mktemp -d "${WORK}/g.XXXXXX")"
  chmod 700 "$gh"
  GNUPGHOME="$gh" gpg --batch --quiet --pinentry-mode loopback --passphrase '' \
    --quick-gen-key "$1" ed25519 sign never 2>/dev/null
  fpr="$(GNUPGHOME="$gh" gpg --batch --with-colons --list-keys 2>/dev/null | awk -F: '/^fpr:/ { print $10; exit }')"
  jq -n --arg f "$fpr" --rawfile k <(GNUPGHOME="$gh" gpg --batch --armor --export-secret-keys "$fpr") \
    --rawfile p <(GNUPGHOME="$gh" gpg --batch --armor --export "$fpr") '{"private-key": $k, fingerprint: $f, "public-key": $p}'
  gpgconf --homedir "$gh" --kill all >/dev/null 2>&1 || true
  rm -rf "$gh"
}
# signing_key <namespace> <secret> <user id>: such a key in a Secret, moved there through a pipe.
signing_key() {
  if secret_exists "$1" "$2"; then echo "$2 exists; kept"; return 0; fi
  gpg_key "$3" | jq --arg ns "$1" --arg n "$2" '{apiVersion: "v1", kind: "Secret", type: "Opaque", metadata: {name: $n, namespace: $ns}, stringData: .}' \
    | kc create -f - >/dev/null
  echo "created $2 (fingerprint $(secret_field "$1" "$2" fingerprint))"
}

# The keys of the release repositories (ADR 0012): one per repository for the release writer, and the
# emergency key, which both trust. In an installation the writer's keys are the pipeline's, and the emergency
# key opens only with two people; here all three stand in the cluster, for the proof.
part_release_keys() {
  signing_key gitops release-writer-gpg 'release-writer <release-writer@cad.local>'
  signing_key gitops release-writer-prod-gpg 'release-writer-prod <release-writer-prod@cad.local>'
  signing_key gitops release-emergency-gpg 'release-emergency <release-emergency@cad.local>'
}

# key_id <namespace> <secret>: the id that Argo CD knows the key by
key_id() { local fpr; fpr="$(secret_field "$1" "$2" fingerprint)" && [ "${#fpr}" = 40 ] || return 1; echo "${fpr: -16}"; }
# The ids and the public keys that Argo CD gets: KEY_ID, WRITER_KEY_ID, ... and gpg_values.
part_key_ids() {
  KEY_ID="$(key_id control-plane tenant-manager-gpg)"
  WRITER_KEY_ID="$(key_id gitops release-writer-gpg)"
  WRITER_PROD_KEY_ID="$(key_id gitops release-writer-prod-gpg)"
  EMERGENCY_KEY_ID="$(key_id gitops release-emergency-gpg)"
  local k ns name fpr
  gpg_values=()
  for k in "control-plane tenant-manager-gpg" "gitops release-writer-gpg" "gitops release-writer-prod-gpg" "gitops release-emergency-gpg"; do
    read -r ns name <<<"$k"
    secret_field "$ns" "$name" public-key > "${WORK}/${name}.asc"
    fpr="$(key_id "$ns" "$name")"
    gpg_values+=(--set-file "configs.gpg.keys.${fpr}=${WORK}/${name}.asc")
  done
}

# The key that signs API tokens.
part_api_key() {
  if ! secret_exists control-plane tenant-manager-auth; then
    openssl rand -base64 32 | tr -d '\n' \
      | kc -n control-plane create secret generic tenant-manager-auth --from-file=signing-key=/dev/stdin
    echo "created tenant-manager-auth"
  else
    echo "tenant-manager-auth exists; kept"
  fi
}

# --- OpenBao --------------------------------------------------------------------------------------------------
# Its storage is a PostgreSQL database, so it has the backups of a database (ADR 0017). It is opened in one of
# two ways, one setting, CAD_BAO_SEAL, for the life of an installation:
#   static   a key of 32 bytes, given to the Pod's memory at each start; OpenBao then opens by itself. It stands
#            for a key mounted from the provider's secret store. Never in a Kubernetes Secret.
#   shares   two of three shares, entered at each start, as on premises.
# The key or the shares are in a folder outside the repository and outside the profile, CAD_KEYS_DIR, one
# folder for each OpenBao ever initialised. They stand for what people hold in an installation.
KEYS_ROOT="${CAD_KEYS_DIR:-${HOME}/.cad-platform-keys}"
# The folder says whose it is in the file `owner`: the profile, and the cluster by the id of its namespace kube-system,
# which a profile made again does not have.
bao_note() { # bao_note <keys|configured>: what the namespace openbao says; nothing if it says nothing. A kubectl that fails is a failure
  local all; all="$(kc get namespace openbao -o json)" || return 1
  jq -r --arg k "cad.bootstrap/$1" '.metadata.annotations[$k] // empty' <<<"$all"
}
bao_cluster() { local id; id="$(kc get namespace kube-system -o jsonpath='{.metadata.uid}')" && [ -n "$id" ] || return 1; echo "$id"; }
bao_keys() { # the folder of the OpenBao of this profile
  local name; name="$(bao_note keys)" || setup_fail "the namespace openbao cannot be read"
  [ -n "$name" ] || setup_fail "this profile's OpenBao names no folder of keys: it is of an earlier bootstrap. Run task testbed:down, then this again"
  [ -s "${KEYS_ROOT}/${name}/seal" ] || setup_fail "${KEYS_ROOT}/${name} is not there: this OpenBao cannot be opened again. Run task testbed:down, then this again"
  echo "${KEYS_ROOT}/${name}"
}
# bao_keys_owner <name>: this cluster has that folder now, if it is on this computer
bao_keys_owner() {
  local id; id="$(bao_cluster)" || setup_fail "the cluster's identity cannot be read"
  if [ -d "${KEYS_ROOT}/$1" ]; then (umask 077; printf '%s %s\n' "$PROFILE" "$id" > "${KEYS_ROOT}/$1/owner"); fi
}
# bao_keys_old <cluster>: the folders of this profile whose cluster is gone, one per line. A profile has one cluster
# at a time, so that is every other one. Never a folder that does not say whose it is, nor one that is kept.
bao_keys_old() {
  local dir profile cluster
  [ -n "$1" ] || return 1
  for dir in "$KEYS_ROOT"/openbao-*; do
    if [ ! -d "$dir" ] || [ -e "${dir}/keep" ] || [ ! -s "${dir}/owner" ]; then continue; fi
    read -r profile cluster < "${dir}/owner"
    if [ "$profile" = "$PROFILE" ] && [ -n "$cluster" ] && [ "$cluster" != "$1" ]; then echo "$dir"; fi
  done
}
bao_keys_new() { # bao_keys_new <static|shares>: a folder for an OpenBao that will be initialised
  local dir name old cluster
  case "$1" in static | shares) ;; *) setup_fail "CAD_BAO_SEAL is static or shares, not '$1'" ;; esac
  case "${KEYS_ROOT}/" in "${ROOT}/"*) setup_fail "CAD_KEYS_DIR is inside the repository: ${KEYS_ROOT}" ;; esac
  cluster="$(bao_cluster)" || setup_fail "the cluster's identity cannot be read"
  # They open nothing any more, unless somebody kept a backup: then `keep`.
  while read -r old; do if [ -n "$old" ]; then rm -rf "$old"; fi; done <<<"$(bao_keys_old "$cluster")"
  name="openbao-$(date -u +%Y%m%dT%H%M%SZ)-${PROFILE}"; dir="${KEYS_ROOT}/${name}"
  [ ! -e "$dir" ] || setup_fail "${dir} is there already"
  (umask 077; mkdir -p "$dir"; echo "$1" > "${dir}/seal"; echo "${name#openbao-}" > "${dir}/key-id"
    if [ "$1" = static ]; then openssl rand 32 > "${dir}/seal.key"; fi)
  chmod 700 "$KEYS_ROOT"
  bao_keys_owner "$name"
  kc annotate namespace openbao "cad.bootstrap/keys=${name}" >/dev/null
  echo "keys of this OpenBao: ${dir} (${1})"
}
# --- its certificate ---
# The contract is the Secret openbao/openbao-tls (tls.crt, tls.key), and openbao-ca-cert (ca.crt only) wherever somebody
# asks OpenBao. Here a CA of the platform signs it. The key of that CA is in the folder of keys, outside the cluster, and
# in the envelope of the archive. An installation can let cert-manager write the same Secrets instead (README.md).
# named_curve: the openssl of a Mac writes the whole curve into the key otherwise, and clients refuse such a certificate.
BAO_NAMES="${BAO_NAME} openbao.openbao.svc openbao.openbao"
# bao_issue <folder of keys> <days> <names>: a new certificate. OpenBao takes it by itself (tls_auto_reload), and stays open.
bao_issue() {
  local d name names=""
  for name in $3; do names="${names:+${names},}DNS:${name}"; done
  d="$(mktemp -d "${WORK}/tls.XXXXXX")"
  (
    umask 077
    printf '[req]\ndistinguished_name=dn\nprompt=no\n[dn]\nCN=openbao\n[leaf]\nbasicConstraints=critical,CA:FALSE\nkeyUsage=critical,digitalSignature\nextendedKeyUsage=serverAuth\nsubjectAltName=%s\n' "$names" > "${d}/cnf"
    openssl req -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -pkeyopt ec_param_enc:named_curve -nodes -sha256 -config "${d}/cnf" -keyout "${d}/key" -out "${d}/csr" 2>/dev/null
    openssl x509 -req -sha256 -days "$2" -in "${d}/csr" -CA "$1/openbao-ca.crt" -CAkey "$1/openbao-ca.key" -set_serial "0x$(openssl rand -hex 16)" -extfile "${d}/cnf" -extensions leaf -out "${d}/crt" 2>/dev/null
  ) || setup_fail "no certificate for OpenBao was made"
  jq -n --rawfile c "${d}/crt" --rawfile k "${d}/key" '{apiVersion: "v1", kind: "Secret", type: "kubernetes.io/tls", metadata: {name: "openbao-tls", namespace: "openbao"}, data: {"tls.crt": ($c | @base64), "tls.key": ($k | @base64)}}' \
    | kc apply --server-side --force-conflicts --field-manager=bootstrap -f - >/dev/null || setup_fail "the certificate of OpenBao was not stored"
  rm -rf "$d"
}
bao_certificate_good() { # bao_certificate_good <folder of keys> <certificate>: of this CA, with the name, for 30 days more
  openssl verify -CAfile "$1/openbao-ca.crt" "$2" >/dev/null 2>&1 && openssl x509 -checkend $((30 * 86400)) -noout -in "$2" >/dev/null 2>&1 \
    && openssl x509 -noout -text -in "$2" | grep -qE "DNS:${BAO_NAME//./\\.}(,|\$)"
}
# bao_certificate <folder of keys>: the CA if there is none, the certificate if it is missing or ends within 30 days, and
# the CA's certificate for who asks. With CAD_BAO_CERT_NEW=1 a new certificate in any case.
bao_certificate() {
  local ca="$1/openbao-ca" now ns
  if [ ! -e "${ca}.crt" ] && [ ! -e "${ca}.key" ]; then
    (
      umask 077
      printf '[req]\ndistinguished_name=dn\nprompt=no\n[dn]\nCN=CA of OpenBao %s\n[ca]\nbasicConstraints=critical,CA:TRUE,pathlen:0\nkeyUsage=critical,keyCertSign,cRLSign\nsubjectKeyIdentifier=hash\n' "$(date -u +%Y%m%dT%H%M%SZ)" > "${WORK}/ca.cnf"
      openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -pkeyopt ec_param_enc:named_curve -nodes -sha256 -days 3650 -config "${WORK}/ca.cnf" -extensions ca -keyout "${ca}.key.new" -out "${ca}.crt.new" 2>/dev/null
      mv "${ca}.key.new" "${ca}.key"; mv "${ca}.crt.new" "${ca}.crt"
    ) || setup_fail "no CA for OpenBao was made"
    echo "a new CA for the certificate of OpenBao: ${ca}.crt, its key beside it and not in the cluster"
  fi
  if [ ! -s "${ca}.crt" ] || [ ! -s "${ca}.key" ]; then setup_fail "of the CA of OpenBao only one half is there: ${ca}.crt and ${ca}.key belong together. Bring the other one, or take both away for a new CA"; fi
  now="$(kc -n openbao get secret openbao-tls --ignore-not-found -o json)" || setup_fail "the certificate of OpenBao cannot be read"
  if [ -n "$now" ]; then jq -r '.data["tls.crt"] | @base64d' <<<"$now" > "${WORK}/openbao-now.crt"; fi
  if [ -z "$now" ] || [ -n "${CAD_BAO_CERT_NEW:-}" ] || ! bao_certificate_good "$1" "${WORK}/openbao-now.crt"; then
    bao_issue "$1" 90 "$BAO_NAMES"; echo "a new certificate for OpenBao, for 90 days"
  fi
  for ns in openbao provisioning control-plane; do
    jq -n --arg ns "$ns" --rawfile c "${ca}.crt" '{apiVersion: "v1", kind: "Secret", metadata: {name: "openbao-ca-cert", namespace: $ns}, data: {"ca.crt": ($c | @base64)}}'
  done | jq -s '{apiVersion: "v1", kind: "List", items: .}' | kc apply --server-side --force-conflicts --field-manager=bootstrap -f - >/dev/null || setup_fail "the CA of OpenBao was not stored"
}
# The CA as the tenants' SecretStores and the fence get it: base64 in one line.
bao_ca_bundle() {
  local b; b="$(kc -n openbao get secret openbao-ca-cert -o 'jsonpath={.data.ca\.crt}')" && [ -n "$b" ] || setup_fail "the CA of OpenBao cannot be read (openbao/openbao-ca-cert)"
  printf '%s' "$b" | tr -d '\n'
}
# bao_values <folder of keys> [root]: the Helm values. With `root` a second listener, on 127.0.0.1 only, lets the
# holders of two shares make a root token, which OpenBao refuses by default. For the length of a rebuild.
bao_values() {
  local seal="" listener=""
  case "$(cat "$1/seal")" in static | shares) ;; *) setup_fail "$1/seal says neither static nor shares" ;; esac
  if [ "$(cat "$1/seal")" = static ]; then
    seal="$(printf 'seal "static" {\n  current_key_id = "%s"\n  current_key = "file:///key/seal.key"\n}' "$(cat "$1/key-id")")"
  fi
  if [ "${2:-}" = root ]; then
    listener="$(printf 'listener "tcp" {\n  tls_cert_file = "/tls/tls.crt"\n  tls_key_file = "/tls/tls.key"\n  tls_auto_reload = true\n  address = "127.0.0.1:8210"\n  cluster_address = "127.0.0.1:8211"\n  disable_unauthed_generate_root_endpoints = false\n}')"
  fi
  SEAL="$seal" LISTENER="$listener" yq '
    .server.standalone.config |= (sub("# __SEAL__", strenv(SEAL)) | sub("# __ROOT_LISTENER__", strenv(LISTENER)))
    | with(select(strenv(SEAL) == ""); del(.server.extraInitContainers))' "${BOOT}/values/openbao.yaml"
}
bao_pod() { kc -n openbao get pod openbao-0 -o json 2>/dev/null; }
bao_waits_for_key() { bao_pod | jq -e '.status.initContainerStatuses[0].state.running != null' >/dev/null; }
bao_runs() { bao_pod | jq -e '.status.phase == "Running" and .metadata.deletionTimestamp == null' >/dev/null; }
bao_status() { bao_curl -fsS "${BAO}/v1/sys/seal-status" | jq -r ".$1"; }
bao_connect() { bao_forward pod/openbao-0; wait_for 120 "OpenBao API" bao_curl -fsS -o /dev/null "${BAO}/v1/sys/seal-status"; }
# bao_start <folder of keys>: gives a waiting Pod its key, waits until the server answers. BAO is its address.
bao_start() {
  if [ "$(cat "$1/seal")" = static ]; then
    started_or_waiting() { bao_waits_for_key || bao_runs; }
    wait_for 300 "pod openbao-0" started_or_waiting || setup_fail "pod openbao-0 does not start"
    if bao_waits_for_key; then
      # From a file outside the cluster into the Pod's memory. The size is compared: `cat` in a Pod has cut
      # files short and ended with 0 (trial T1).
      kc -n openbao exec -i openbao-0 -c wait-key -- sh -c 'umask 077; cat > /key/seal.key; [ "$(wc -c < /key/seal.key)" -eq 32 ] && touch /key/given' < "$1/seal.key" \
        || setup_fail "the key did not reach the Pod"
      echo "key $(cat "$1/key-id") given to the Pod's memory"
    fi
  fi
  wait_for 300 "pod openbao-0 running" bao_runs || setup_fail "pod openbao-0 does not run"
  bao_connect
}
bao_enter_shares() { # bao_enter_shares <folder of keys>: two of the three
  local n
  for n in 0 1; do
    jq --argjson n "$n" '{key: .[$n]}' "$1/shares.json" | bao_curl -fsS -X PUT --data-binary @- "${BAO}/v1/sys/unseal" | jq -r '"share entered: sealed \(.sealed), \(.progress) of \(.t)"'
  done
}
# bao_open <folder of keys>: an initialised OpenBao that is sealed, for example after its Pod was made again.
bao_open() {
  opened() { [ "$(bao_status sealed)" = false ]; }
  active() { bao_curl -fsS -o /dev/null "${BAO}/v1/sys/health"; } # open and serving: right after the last share it answers 500
  if ! opened; then
    if [ "$(cat "$1/seal")" = shares ]; then bao_enter_shares "$1"; fi
    wait_for 60 "OpenBao to open" opened || setup_fail "OpenBao stays sealed: $(kc -n openbao logs openbao-0 --tail=20 | grep -E 'ERROR|rror ' | tail -n 1 | cut -c1-200)"
  fi
  wait_for 60 "OpenBao to serve" active || setup_fail "OpenBao is open and does not serve"
  kc -n openbao wait --for=condition=Ready pod/openbao-0 --timeout=120s
}
bao_root() { # bao_root <method> <path>, JSON body (if any) on standard input
  bao_curl -fsS -X "$1" -H @<(printf 'X-Vault-Token: %s\n' "$BAO_ROOT_TOKEN") \
    -H 'Content-Type: application/json' --data-binary @- "${BAO}/v1/$2"
}
bao_install() { # bao_install <folder of keys> [root]
  bao_certificate "$1"
  bao_values "$@" > "${WORK}/openbao-values.yaml"
  hc upgrade --install openbao openbao --repo "$OPENBAO_CHART_REPO" --version "$OPENBAO_CHART_VERSION" \
    -n openbao --create-namespace -f "${WORK}/openbao-values.yaml"
}
# bao_restart <folder of keys>: a new Pod, because the chart changes a running one only when it is deleted. After
# a change of the configuration, or to start one that was scaled to zero.
bao_restart() {
  local was; was="$(kc -n openbao get pod openbao-0 --ignore-not-found -o name)" || setup_fail "the Pod of OpenBao cannot be read"
  kc -n openbao scale statefulset openbao --replicas=1 >/dev/null
  if [ -n "$was" ]; then kc -n openbao delete pod openbao-0 --wait=true --timeout=120s >/dev/null; fi
  bao_start "$1"
}
part_openbao() {
  local keys init named configured
  step "OpenBao ${OPENBAO_VERSION} (chart ${OPENBAO_CHART_VERSION}), standalone, on its own PostgreSQL"
  wait_for 600 "CloudNativePG cluster openbao/openbao-db" cluster_ready openbao openbao-db || setup_fail "the database of OpenBao is not healthy"
  named="$(bao_note keys)" || setup_fail "the namespace openbao cannot be read" # or a failed read would make new keys
  if [ -z "$named" ]; then
    if kc -n openbao get statefulset openbao >/dev/null 2>&1; then bao_keys >/dev/null; fi # says what to do
    bao_keys_new "${CAD_BAO_SEAL:-static}"
  elif [ -n "$(bao_note configured)" ] && ! secret_exists openbao openbao-tls; then
    # Its Pod would go on without TLS, and nobody asks it that way any more.
    setup_fail "this OpenBao runs without TLS: it is of an earlier bootstrap. Run task testbed:down, then this again. For an installation: README.md, \"From OpenBao without TLS\""
  fi
  keys="$(bao_keys)"
  [ "${CAD_BAO_SEAL:-$(cat "${keys}/seal")}" = "$(cat "${keys}/seal")" ] || setup_fail "this OpenBao is opened by $(cat "${keys}/seal"): the setting is for a new one (task testbed:down first)"
  bao_install "$keys"
  bao_start "$keys"
  if [ "$(bao_status initialized)" = "false" ]; then
    # The root token stays in this script's environment and is revoked at its end. The shares go to the folder:
    # they open this OpenBao, or, beside a static key, only allow a new root token.
    if [ "$(cat "${keys}/seal")" = static ]; then init='{"recovery_shares":3,"recovery_threshold":2}'; else init='{"secret_shares":3,"secret_threshold":2}'; fi
    init="$(printf '%s' "$init" | bao_curl -fsS -X PUT --data-binary @- "${BAO}/v1/sys/init")"
    (umask 077; printf '%s' "$init" | jq '(.recovery_keys_base64 // []) + (.keys_base64 // [])' > "${keys}/shares.json")
    [ "$(jq length "${keys}/shares.json")" = 3 ] || setup_fail "OpenBao did not give three shares"
    BAO_ROOT_TOKEN="$(printf '%s' "$init" | jq -r '.root_token')"
    unset init
    bao_open "$keys"
    bao_configure
    echo '{}' | bao_root POST auth/token/revoke-self
    unset BAO_ROOT_TOKEN
    # The last act. A run killed before it leaves an OpenBao whose first root token may live, and nobody has it any more.
    kc annotate namespace openbao "cad.bootstrap/configured=$(basename "$keys")" --overwrite >/dev/null
    echo "initialised, opened and configured; root token revoked"
  else
    configured="$(bao_note configured)" || setup_fail "the namespace openbao cannot be read"
    [ "$configured" = "$(basename "$keys")" ] || setup_fail "this OpenBao is initialised, and nothing says that its configuration came to its end: up.sh was killed in between, and a root token may be alive, or it is of an earlier bootstrap. Run task testbed:down, then this again"
    bao_open "$keys"
    echo "OpenBao is initialised and open; configuration kept"
  fi
}

bao_policy() { # bao_policy <name> [accessor of the Kubernetes sign-in]: from openbao/<name>.hcl
  jq -n --rawfile p "${BOOT}/openbao/$1.hcl" --arg a "${2:-}" '{policy: ($p | gsub("__ACCESSOR__"; $a))}' | bao_root PUT "sys/policies/acl/$1"
}
kv_ready() { bao_root GET secret/config </dev/null; } # it refuses writes for a moment after it was mounted
# What a new OpenBao holds, written with its first root token.
bao_configure() {
  local p accessor oa_accessor approver_ids user name eid
  echo '{"type":"kubernetes"}' | bao_root POST sys/auth/kubernetes
  # By name, with the certificate and the token that OpenBao finds in its Pod: a copy opened in a new cluster
  # then takes that cluster's sign-ins at once. By address it refused them (trial T1).
  echo '{"kubernetes_host":"https://kubernetes.default.svc"}' | bao_root POST auth/kubernetes/config
  echo '{"type":"kv","options":{"version":"2"}}' | bao_root POST sys/mounts/secret
  echo '{"type":"transit"}' | bao_root POST sys/mounts/transit
  # The provisioning Job.
  bao_policy provisioner
  echo '{"bound_service_account_names":["provisioner"],"bound_service_account_namespaces":["provisioning"],"token_policies":["provisioner"],"token_ttl":900}' \
    | bao_root POST auth/kubernetes/role/provisioner
  # Every tenant's SecretStore: one role, for the service account tenant-secrets in a namespace tenant-*, and one
  # policy, whose path is the namespace that signed in. A short life: a token outlives its namespace.
  accessor="$(bao_root GET sys/auth </dev/null | jq -r '(.data // .)["kubernetes/"].accessor')"
  # Two entries of that path: the owner's credential, and the logins of the releases (ADR 0014).
  jq -n --arg a "$accessor" '{policy: (["db", "logins"] | map("path \"secret/data/tenants/{{identity.entity.aliases." + $a + ".metadata.service_account_namespace}}/" + . + "\" { capabilities = [\"read\"] }\n") | add)}' \
    | bao_root PUT sys/policies/acl/tenant-credential
  echo '{"bound_service_account_names":["tenant-secrets"],"bound_service_account_namespaces":["tenant-*"],"token_policies":["tenant-credential"],"token_ttl":120,"token_max_ttl":120}' \
    | bao_root POST auth/kubernetes/role/tenant-credential
  # The runs of a move: the same with the service account's name, in `provisioning`, where no product runs.
  [ -n "$accessor" ] && [ "$accessor" != null ] || setup_fail "OpenBao names no accessor of the Kubernetes sign-in"
  bao_policy tenant-move "$accessor"
  echo '{"bound_service_account_names":["tenant-*"],"bound_service_account_namespaces":["provisioning"],"token_policies":["tenant-move"],"token_ttl":120,"token_max_ttl":120}' \
    | bao_root POST auth/kubernetes/role/tenant-move
  wait_for 60 "the key-value engine" kv_ready || setup_fail "the key-value engine does not answer"
  # The service's signing key lives here and nowhere else in a lasting way: it comes back with OpenBao's backup.
  # External Secrets brings it to the service, with a role that reads this one entry.
  gpg_key 'tenant-manager <tenant-manager@cad.local>' | jq '{data: .}' | bao_root POST secret/data/platform/tenant-manager-gpg >/dev/null
  jq -n '{policy: "path \"secret/data/platform/tenant-manager-gpg\" { capabilities = [\"read\"] }\n"}' \
    | bao_root PUT sys/policies/acl/platform-tenant-manager-gpg
  echo '{"bound_service_account_names":["platform-secrets"],"bound_service_account_namespaces":["control-plane"],"token_policies":["platform-tenant-manager-gpg"],"token_ttl":900}' \
    | bao_root POST auth/kubernetes/role/platform-tenant-manager-gpg
  # The daily archive keeps the version and the public key of every Transit key outside (ADR 0017). Reading a
  # key's entry never gives a private or a symmetric key.
  jq -n '{policy: "path \"sys/mounts\" { capabilities = [\"read\"] }\npath \"transit/keys\" { capabilities = [\"list\"] }\npath \"transit/keys/*\" { capabilities = [\"read\"] }\n"}' \
    | bao_root PUT sys/policies/acl/platform-archiver
  echo '{"bound_service_account_names":["platform-archiver"],"bound_service_account_namespaces":["control-plane"],"token_policies":["platform-archiver"],"token_ttl":600}' \
    | bao_root POST auth/kubernetes/role/platform-archiver
  # The names of the keys in Transit, for the comparison (platform-recovery/read-transit-keys.sh): the list and nothing else.
  bao_policy platform-key-names
  echo '{"bound_service_account_names":["platform-key-names"],"bound_service_account_namespaces":["control-plane"],"token_policies":["platform-key-names"],"token_ttl":120,"token_max_ttl":120}' \
    | bao_root POST auth/kubernetes/role/platform-key-names
  # reference/operator-access (OA-D26). Everything that can be fixed in advance is created
  # here, with the root token, from the files in openbao/: the piece's ACL policies, its two
  # secrets engines with the response keys left in clear in the audit log, the Kubernetes
  # engine's connection, its userpass mount and users (policies fixed here; passwords random
  # and not kept), one entity and alias per user, and the approvers' group. The role
  # operator-access-admin (policy oa-admin) keeps only what needs run-time values.
  for p in oa-admin oa-req-oa-a oa-req-oa-b oa-approver; do bao_policy "$p"; done
  echo '{"type":"database","config":{"audit_non_hmac_response_keys":["username"]}}' | bao_root POST sys/mounts/oa-db
  echo '{"type":"kubernetes","config":{"audit_non_hmac_response_keys":["service_account_name","service_account_namespace"]}}' \
    | bao_root POST sys/mounts/oa-k8s
  echo '{"kubernetes_host":"https://kubernetes.default.svc"}' | bao_root POST oa-k8s/config
  echo '{"type":"userpass"}' | bao_root POST sys/auth/oa-userpass
  oa_accessor="$(bao_curl -fsS -H @<(printf 'X-Vault-Token: %s\n' "$BAO_ROOT_TOKEN") "${BAO}/v1/sys/auth" | jq -r '.data["oa-userpass/"].accessor // .["oa-userpass/"].accessor')"
  approver_ids=()
  while read -r user; do
    name="$(printf '%s' "$user" | jq -r .name)"
    # The password is random and dropped at once: the piece sets its own per run.
    printf '%s' "$user" | jq -c --rawfile pw <(gen_secret) '{password: ($pw | rtrimstr("\n")), token_policies, token_ttl, token_max_ttl}' \
      | bao_root POST "auth/oa-userpass/users/${name}"
    echo '{}' | bao_root POST "identity/entity/name/${name}" >/dev/null
    eid="$(bao_curl -fsS -H @<(printf 'X-Vault-Token: %s\n' "$BAO_ROOT_TOKEN") "${BAO}/v1/identity/entity/name/${name}" | jq -r .data.id)"
    jq -n --arg n "$name" --arg c "$eid" --arg a "$oa_accessor" '{name: $n, canonical_id: $c, mount_accessor: $a}' \
      | bao_root POST identity/entity-alias >/dev/null
    if [ "$(printf '%s' "$user" | jq -r .approver_group)" = "true" ]; then approver_ids+=("$eid"); fi
    echo "userpass user ${name}: policies $(printf '%s' "$user" | jq -r '.token_policies | join(",")'), entity ${eid}"
  done < <(jq -c '.[]' "${BOOT}/openbao/oa-users.json")
  printf '%s\n' "${approver_ids[@]}" | jq -R . | jq -sc '{type: "internal", member_entity_ids: .}' \
    | bao_root POST identity/group/name/oa-approvers >/dev/null
  echo '{"bound_service_account_names":["operator-access-admin"],"bound_service_account_namespaces":["operator-access"],"token_policies":["oa-admin"],"token_ttl":3600}' \
    | bao_root POST auth/kubernetes/role/operator-access-admin
  bao_curl -fsS -H @<(printf 'X-Vault-Token: %s\n' "$BAO_ROOT_TOKEN") "${BAO}/v1/sys/audit" \
    | jq -r '.data // . | to_entries[] | select(.value | type == "object" and has("type")) | "audit device \(.key) type \(.value.type) file_path \(.value.options.file_path)"' || true
}

# The service's signing key, from OpenBao to a Secret of the control plane.
part_service_key() {
  step "the service's signing key, from OpenBao through External Secrets"
  kc apply -f "${BOOT}/manifests/service-key.yaml"
  service_key_there() { secret_exists control-plane tenant-manager-gpg; }
  wait_for 240 "the Secret tenant-manager-gpg" service_key_there || setup_fail "External Secrets does not bring the service's key: $(kc -n control-plane get externalsecret tenant-manager-gpg -o json | jq -r '[.status.conditions[]? | .message] | join("; ")')"
  echo "tenant-manager-gpg: fingerprint $(secret_field control-plane tenant-manager-gpg fingerprint)"
}

# The Git server and the registry of charts.
part_git_and_registry() {
  step "Git server ($(basename "$GIT_SERVER_IMAGE")), chart registry ($(basename "$REGISTRY_IMAGE"))"
  kc apply -f "${BOOT}/manifests/git-server.yaml" -f "${BOOT}/manifests/registry.yaml"
  kc -n gitops rollout status deployment/registry --timeout=300s
  # The image tag does not change between builds of the proof: restart to run the build
  # above. The repositories are on the volume and survive the restart.
  kc -n gitops rollout restart deployment/git
  kc -n gitops rollout status deployment/git --timeout=300s
}

# Argo CD with the public keys. Further Helm arguments may follow.
part_argocd() {
  step "Argo CD ${ARGOCD_VERSION} (chart ${ARGOCD_CHART_VERSION}), public keys of the service, the release writer and the emergency in argocd-gpg-keys-cm"
  hc upgrade --install argocd argo-cd --repo "$ARGOCD_CHART_REPO" --version "$ARGOCD_CHART_VERSION" \
    -n argocd --create-namespace -f "${BOOT}/values/argocd.yaml" \
    "${gpg_values[@]}" "$@" --wait --timeout 10m
}

# cluster_values <address> <port> <CA of OpenBao>: the values of this cluster for the tenant chart. CAD_PODS_WAIT_SECONDS: how long a stop
# waits for the tenant's last Pod, if not as long as the chart says (a proof does not wait 45 minutes).
cluster_values() {
  local wait="${CAD_PODS_WAIT_SECONDS:-}" ca="${3:-}"
  [ -n "$ca" ] || setup_fail "the values of the cluster are not written without the CA of OpenBao"
  case "$wait" in "" | 0 | [1-9] | [1-9][0-9] | [1-9][0-9][0-9] | [12][0-9][0-9][0-9]) ;; *) setup_fail "CAD_PODS_WAIT_SECONDS is a whole number from 0 to 2700, not '${wait}'" ;; esac
  [ "${wait:-0}" -le 2700 ] || setup_fail "CAD_PODS_WAIT_SECONDS is at most 2700, not ${wait}"
  printf '# Written by reference/gitops/bootstrap/up.sh for cluster %s.\nplatform:\n  apiServer:\n    cidr: %s/32\n    port: %s\n  sharedDatabase:\n    caSecret: shared-ca-cert\n  openbao:\n    caSecret: openbao-ca-cert\n    caBundle: %s\n' \
    "$PROFILE" "$1" "$2" "$ca"
  if [ -n "$wait" ]; then printf '  provisioning:\n    podsWaitSeconds: %s\n' "$wait"; fi
}
# part_fence <address> <port> <CA of OpenBao>: the policies around a tenant's Applications, with this cluster's API server and CA
part_fence() {
  local ca="${3:-}"; [ -n "$ca" ] || setup_fail "the fence is not written without the CA of OpenBao"
  sed "s|^  apiServerCidr: .*|  apiServerCidr: $1/32|; s|^  apiServerPort: .*|  apiServerPort: \"$2\"|; s|^  openbaoCaBundle: .*|  openbaoCaBundle: ${ca}|" \
    "${ROOT}/reference/gitops/fence/tenant-fence.yaml" | kc apply -f -
  kc apply -f "${ROOT}/reference/gitops/fence/product-fence.yaml"
}
# The platform repository: the tenant chart and this cluster's values. The fence goes first: no Application may
# render the chart without it.
part_platform_repository() {
  local api_endpoint api_addr api_port bao_ca repo PLATFORM_GIT_PW
  step "platform repository: the tenant chart and this cluster's values"
  PLATFORM_GIT_PW="$(secret_field gitops git-server-users users | sed -n 's/^platform://p')"
  api_endpoint="$(kc get endpointslices -n default -l kubernetes.io/service-name=kubernetes -o json \
    | jq -r '.items[0] | "\(.endpoints[0].addresses[0]) \(.ports[0].port)"')"
  read -r api_addr api_port <<EOF_API
${api_endpoint}
EOF_API
  echo "API server endpoint: ${api_addr}:${api_port}"
  [ -n "$api_addr" ] && [ "$api_addr" != null ] && [ -n "$api_port" ] || setup_fail "the API server's endpoint cannot be read"
  bao_ca="$(bao_ca_bundle)"
  part_fence "$api_addr" "$api_port" "$bao_ca"
  pf_start gitops svc/git 8080
  GIT_URL="http://127.0.0.1:${PF_PORT}/git"
  repo="${WORK}/platform"
  git_local() { git -c "user.name=platform" -c "user.email=platform@cad.local" -c commit.gpgsign=false -C "$repo" "$@"; }
  wait_for 60 "git server" git ls-remote "${GIT_URL}/platform.git"
  git clone --quiet "${GIT_URL}/platform.git" "$repo" 2>/dev/null
  git_local checkout --quiet -B main
  rm -rf "${repo}/charts/tenant"
  mkdir -p "${repo}/charts/tenant"
  cp -R "${ROOT}/reference/charts/tenant/Chart.yaml" "${ROOT}/reference/charts/tenant/values.yaml" \
    "${ROOT}/reference/charts/tenant/values.schema.json" "${ROOT}/reference/charts/tenant/templates" "${repo}/charts/tenant/"
  cluster_values "$api_addr" "$api_port" "$bao_ca" > "${repo}/charts/tenant/values-cluster.yaml"
  git_local add -A .
  if git_local diff --cached --quiet; then
    echo "platform repository unchanged"
  else
    git_local commit --quiet -m "platform: tenant chart $(yq -r .version "${ROOT}/reference/charts/tenant/Chart.yaml")"
    GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=http.extraHeader \
      GIT_CONFIG_VALUE_0="Authorization: Basic $(printf 'platform:%s' "$PLATFORM_GIT_PW" | base64 | tr -d '\n')" \
      git -C "$repo" push --quiet origin main
    echo "platform repository: pushed $(git_local rev-parse --short HEAD)"
  fi
  unset PLATFORM_GIT_PW
}

# start_releases <repository> <signing key's Secret> <environment>...
start_releases() {
  local r="$1" key="$2" dir gh fpr env password; shift 2
  if [ -n "$(git ls-remote "${GIT_URL}/${r}.git" refs/heads/main)" ]; then echo "${r}.git has main; kept"; return 0; fi
  dir="${WORK}/${r}"; gh="$(mktemp -d "${WORK}/g.XXXXXX")"
  secret_field gitops "$key" private-key | GNUPGHOME="$gh" gpg --batch --quiet --import 2>/dev/null
  fpr="$(secret_field gitops "$key" fingerprint)"
  password="$(secret_field gitops git-server-users users | sed -n "s/^${key%-gpg}://p")"
  [ -n "$password" ] || setup_fail "git-server-users has no user ${key%-gpg}: it was made by an earlier bootstrap; run task testbed:down, then this again"
  git init --quiet -b main "$dir"
  for env in "$@"; do mkdir -p "${dir}/${env}"; printf 'env: "%s"\nsteps:\n' "$env" > "${dir}/${env}/waves.yaml"; done
  git -C "$dir" add -- "$@"
  GNUPGHOME="$gh" git -C "$dir" -c gpg.format=openpgp -c "user.name=release-writer" -c "user.email=release-writer@cad.local" \
    commit --quiet "--gpg-sign=${fpr}" -m "start"
  gpgconf --homedir "$gh" --kill all >/dev/null 2>&1 || true
  GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=http.extraHeader \
    GIT_CONFIG_VALUE_0="Authorization: Basic $(printf '%s:%s' "${key%-gpg}" "$password" | base64 | tr -d '\n')" \
    git -C "$dir" push --quiet "${GIT_URL}/${r}.git" main
  echo "${r}.git: pushed $(git -C "$dir" rev-parse --short HEAD), signed with ${fpr: -16}"
}
# A first commit in each release repository, signed by its writer.
part_releases() {
  step "release repositories: a first commit, signed by the writer of each (a generator fails on a repository without main)"
  start_releases releases release-writer-gpg dev test preprod
  start_releases releases-prod release-writer-prod-gpg prod
}

# The placeholder chart: PLACEHOLDER is its digest.
# By the version of the chart: a registry that lives, or came back from an archive, may hold an older one.
part_placeholder() {
  local version
  version="$(yq -r .version "${PROMOTION}/charts/placeholder/Chart.yaml")"
  step "chart registry: the placeholder, the chart of a tenant without a release file"
  pf_start gitops svc/registry 5000
  CHARTS_URL="http://127.0.0.1:${PF_PORT}/charts/product"
  wait_for 60 "chart registry" curl -fsS -o /dev/null "http://127.0.0.1:${PF_PORT}/v2/"
  # An archive holds the time it was made, so packaging again gives another digest: the first one stays.
  PLACEHOLDER="$(curl -sS -o /dev/null -D - -H 'Accept: application/vnd.oci.image.manifest.v1+json' "http://127.0.0.1:${PF_PORT}/v2/charts/product/manifests/${version}" \
    | tr -d '\r' | awk 'tolower($1) == "docker-content-digest:" { print $2 }')"
  if [ -z "$PLACEHOLDER" ]; then
    helm package "${PROMOTION}/charts/placeholder" -d "$WORK" >/dev/null
    PLACEHOLDER="$(node --input-type=module -e '
      const [oci, url, tgz] = process.argv.slice(1);
      const { packChart, pushChart } = await import(oci);
      process.stdout.write(await pushChart(url, packChart(tgz)));' "${PROMOTION}/writer/oci.mjs" "$CHARTS_URL" "${WORK}/product-${version}.tgz")"
  fi
  case "$PLACEHOLDER" in sha256:*) echo "placeholder: ${PLACEHOLDER}" ;; *) setup_fail "no digest for the placeholder chart: '${PLACEHOLDER}'" ;; esac
}

# Argo CD's entry for the registry of charts.
part_registry_secret() {
  kc apply -f - <<'EOF_REGISTRY'
apiVersion: v1
kind: Secret
metadata: {name: product-registry, namespace: argocd, labels: {argocd.argoproj.io/secret-type: repository}}
stringData: {type: oci, name: product-registry, url: "oci://registry.gitops.svc.cluster.local.:5000/charts/product", insecureOCIForceHttp: "true"}
EOF_REGISTRY
}

# The AppProjects, from their templates and the key ids. First the two rights that the tenant chart binds.
part_project() {
  local f
  step "AppProjects tenants and products (sourceIntegrity strict)"
  kc apply -f "${BOOT}/manifests/tenant-access.yaml" || return 1
  for f in appproject appproject-products; do sed "s/__SERVICE_KEY_ID__/${KEY_ID}/; s/__WRITER_KEY_ID__/${WRITER_KEY_ID}/; s/__WRITER_PROD_KEY_ID__/${WRITER_PROD_KEY_ID}/; s/__EMERGENCY_KEY_ID__/${EMERGENCY_KEY_ID}/" \
    "${BOOT}/manifests/${f}.yaml" | kc apply -f - || return 1; done
}

# The ApplicationSets: two for the platform's part of the tenants, two for their products, one for the rehearsals of moves.
part_applicationsets() {
  step "ApplicationSets tenants-nonprod, tenants-prod, products-nonprod, products-prod and rehearsals"
  bash "${ROOT}/reference/gitops/applicationsets.sh" "$PLACEHOLDER" | kc apply -f -
  kc apply -f "${ROOT}/reference/gitops/rehearsals.yaml"
}

# tenant-manager. Further Helm arguments may follow. closeSettleSeconds: more than this Argo CD keeps what it read (30 s and
# 5 s of jitter, values/argocd.yaml) and 20 s of a release writer that has looked already. logins: this hub has two Applications for each
# tenant, the fence and the tenant chart of now from its first day, so a tenant with a list can always be closed.
part_tenant_manager() {
  step "tenant-manager"
  hc upgrade --install tenant-manager "${ROOT}/reference/charts/tenant-manager" -n control-plane \
    -f "${ROOT}/reference/charts/tenant-manager/examples/proof.yaml" --set "observer.placeholderChart=${PLACEHOLDER}" \
    --set argocd.productsProject=products --set logins.enabled=true --set observer.closeSettleSeconds=60 "$@" --wait --timeout 5m
  # The image tag does not change between builds of the proof: restart to run the build above.
  kc -n control-plane rollout restart deployment/tenant-manager
  kc -n control-plane rollout status deployment/tenant-manager --timeout=300s
}
