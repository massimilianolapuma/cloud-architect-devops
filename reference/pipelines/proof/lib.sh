# shellcheck shell=bash
# shellcheck disable=SC2034 # variables used by the scripts that source this file
# Helpers of up.sh, check.sh, failures.sh and down.sh. Sourced, never run. Every kubectl and helm call
# names context cad, every podman call the connection cad.
PP="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "${PP}/../../.." && pwd)"
PRODUCT="$(cd "${PP}/../product" && pwd)"
# shellcheck source=../../gitops/bootstrap/lib.sh
. "${ROOT}/reference/gitops/bootstrap/lib.sh"
# shellcheck source=versions.sh
. "${PP}/versions.sh"

# Keys, clone and results of one run, between up.sh and down.sh.
STATE="${TMPDIR:-/tmp}/cad-pipelines"
NS=pl-registry               # only a Service that points to the registry container
PROD=pl-shop-prod
DEV=pl-shop-dev
OPEN=cad-pipelines-open      # may reach the internet: pulls, act
CLOSED=cad-pipelines-closed  # no way out: everything that signs or verifies
TOOLS=cad-pipelines-tools
REG=registry.pl-registry:5000
REG2=registry2.pl-registry:5000
# On the Mac's disk, not on the machine's: Trivy's database is about 2 GB, the tools 0.5. Kept between runs.
CACHE="${HOME}/Library/Caches/cad-pipelines"
TRIVY_CACHE="${CACHE}/trivy"
BIN="${CACHE}/bin"
TOOLS_PATH=/tools:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
MOUNTS=(-v "${BIN}:/tools:ro" -v "${TRIVY_CACHE}:/trivy" -e "PATH=${TOOLS_PATH}")
FREE_MIB=450                 # free space the machine needs before the piece starts
REG_IP=192.168.49.200        # addresses of the two registries on the network of the node
REG2_IP=192.168.49.201
LIMIT=120                    # seconds, for every single wait

pm() { podman --connection "$MACHINE" "$@"; }
pass() { echo "PASS $*"; }
note() { echo "  $*"; }
record() { echo "RECORDED $*"; }

# macOS has no `timeout`.
tmo() { perl -e 'alarm shift; exec @ARGV or die "$ARGV[0]: $!\n"' "$@"; }

# --- a limit for the whole run, which says where it stopped -----------------------------------------
STEP="start"
step() { STEP="$*"; echo; echo "==> $* ($(date +%H:%M:%S))"; }
watchdog() { # watchdog <seconds since the start of the run>
  local left=$(($1 - $(date +%s) + $(cat "${STATE}/started")))
  [ "$left" -gt 0 ] || fail "the limit of $1 s for the whole run is over"
  trap 'echo "FAIL: the limit of the whole run was reached at: ${STEP}" >&2; exit 1' TERM
  (sleep "$left"; kill -TERM $$; pkill -TERM -P $$) >/dev/null 2>&1 &
  DOG=$!
  disown "$DOG"
}
# In bash 3.2 an unset variable ends a script with status 0 when a trap is set (reference/gitops-promotion).
FINISHED=no
finish() {
  local rc=$?
  if [ -n "${DOG:-}" ]; then pkill -P "$DOG" 2>/dev/null; kill "$DOG" 2>/dev/null; fi
  cleanup
  if [ "$FINISHED" != yes ]; then echo "FAIL: stopped at: ${STEP}" >&2; [ "$rc" != 0 ] || rc=1; fi
  exit "$rc"
}

# Copies the tools out of the images that ../tools/Containerfile names by digest: one list for both. An
# image that was not there before is removed again.
tools_unpack() {
  local file="${PP}/../tools/Containerfile" sum name src image had c
  sum="$(shasum -a 256 "$file" | cut -d' ' -f1)"
  [ "$(cat "${BIN}/.from" 2>/dev/null)" != "$sum" ] || return 0
  rm -rf "$BIN"; mkdir -p "$BIN"
  sed -n 's/^COPY --from=\([a-z]*\) \([^ ]*\) .*/\1 \2/p' "$file" > "${WORK}/copies"
  while read -r name src; do
    image="$(sed -n "s/^FROM \([^ ]*@sha256:[0-9a-f]*\) AS ${name}\$/\1/p" "$file" | sed 's/:[^:@/]*@/@/')"
    had=yes; pm image exists "$image" || { had=no; pm pull -q "$image" >/dev/null </dev/null; }
    c="$(pm create "$image" x </dev/null)"
    pm cp "${c}:${src}" "${BIN}/${name}" </dev/null
    pm rm -v "$c" >/dev/null </dev/null
    [ "$had" = yes ] || pm rmi "$image" >/dev/null </dev/null
    note "${name} from ${image}"
  done < "${WORK}/copies"
  chmod 755 "$BIN"/*; echo "$sum" > "${BIN}/.from"
}

# --- the tools container: on the closed network, with the throwaway state at /w ----------------------
# t [NAME=value...] -- <command...>, in the clone of the product.
t() {
  local e=()
  while [ "$1" != -- ]; do e+=(-e "$1"); shift; done; shift
  tmo "$LIMIT" podman --connection "$MACHINE" exec -w /w/repo ${e[@]+"${e[@]}"} "$TOOLS" "$@"
}
tools_env() { # the settings of the tasks (README), for `podman run`
  cat <<EOF_ENV
SSL_CERT_FILE=/w/tls/ca.crt
REGISTRY=${REG}
REGISTRY_AUTH=none
REPOSITORY=example/shop
BASE_IMAGE=${REG}/mirror/busybox@$(cat "${STATE}/mirror")
PLATFORM=linux/arm64
CUT_KEY_FILE=/w/keys/cut.asc
PUBLIC_KEY_FILE=/w/keys/release.pub
COSIGN_PASSWORD=
EVIDENCE_STORE=file:///w/evidence
BUILDER_ID=https://forge.invalid/example/shop/release
RUN_URL=https://forge.invalid/example/shop/runs/1
TRIVY_CACHE_DIR=/trivy
TRIVY_SKIP_DB_UPDATE=true
TRIVY_SKIP_JAVA_DB_UPDATE=true
TRIVY_OFFLINE_SCAN=true
STARTED_BY=rita
FORGE=none
GNUPGHOME=/gnupg
EOF_ENV
}
# Cosign with the empty signing configuration, for the variants that the tasks refuse to make.
csign() { t -- cosign sign --yes --key "$1" --signing-config /w/empty.json "$2" >/dev/null 2>&1; }
cattest() { t -- cosign attest --yes --key "$1" --signing-config /w/empty.json --type slsaprovenance1 --predicate "$2" "$3" >/dev/null 2>&1; }


# variant <name>: another image in the repository shop/orders, tagged with its name; prints its reference.
variant() {
  t -- sh -euc "d=\$(mktemp -d); mkdir \$d/www; echo '$1' > \$d/www/variant.txt; tar -cf \$d/l.tar -C \$d www
    crane append --base '$(cat "${STATE}/good")' --new_layer \$d/l.tar --new_tag '${REG}/shop/orders:$1' 2>/dev/null; rm -r \$d"
}

# --- admission --------------------------------------------------------------------------------------
# A Pod of the piece; the second image, if any, is an init container.
pod() { # pod <namespace> <name> <image> [init image]
  jq -n --arg ns "$1" --arg n "$2" --arg i "$3" --arg init "${4:-}" '
    def c($name; $image): {name: $name, image: $image, command: ["sleep", "600"],
      resources: {requests: {cpu: "5m", memory: "8Mi"}, limits: {cpu: "50m", memory: "16Mi"}},
      securityContext: {allowPrivilegeEscalation: false, capabilities: {drop: ["ALL"]}}};
    {apiVersion: "v1", kind: "Pod", metadata: {name: $n, namespace: $ns},
     spec: ({automountServiceAccountToken: false, terminationGracePeriodSeconds: 0,
       securityContext: {runAsNonRoot: true, runAsUser: 65532, seccompProfile: {type: "RuntimeDefault"}},
       containers: [c("app"; $i)]} + (if $init == "" then {} else {initContainers: [c("init"; $init) + {command: ["true"]}]} end))}'
}
# Only the answer of admission: a dry run on the server passes the webhooks and starts nothing.
ask() { pod "$1" "x${RANDOM}" "$2" "${3:-}" | kc --request-timeout=40s create --dry-run=server -f - 2>&1; }
admitted() { # admitted <what> <namespace> <image> [init image]
  local what="$1" out; shift
  out="$(ask "$@")" || fail "${what}: refused, admission was expected: ${out}"
  pass "${what}: admitted"
}
refused() { # refused <what> <message of the policy> <namespace> <image> [init image]
  local what="$1" message="$2" out; shift 2
  if out="$(ask "$@")"; then fail "${what}: admitted, a refusal was expected"; fi
  case "$out" in *"$message"*) pass "${what}: refused with \"${message}\"" ;; *) fail "${what}: refused for another reason: ${out}" ;; esac
}
# The policy's own messages (policy.yaml).
SIGNATURE="not signed by a key that this namespace trusts"
PROVENANCE="no provenance of this product signed by a key that this namespace trusts"
SOURCE="is not named by digest from the product's repository or the approved mirror"

# --- shared settings, saved in the cluster so that down.sh can put them back after a crash ------------
# Kyverno has to trust the certificate of the registry (and, for failures.sh, to forget sooner). The Helm
# values from before are kept in a ConfigMap; down.sh applies them again.
SAVED=cad-pipelines-kyverno-before
kyverno_upgrade() { # kyverno_upgrade <helm arguments...>
  hc upgrade kyverno kyverno --repo "$KYVERNO_CHART_REPO" --version "$KYVERNO_CHART_VERSION" -n kyverno --reset-values "$@" --wait --timeout 300s >/dev/null 2>"${WORK}/helm" || { cat "${WORK}/helm" >&2; return 1; }
  kc -n kyverno rollout status deployment/kyverno-admission-controller --timeout="${LIMIT}s" >/dev/null
}
kyverno_change() { # kyverno_change [memory]
  hc get values kyverno -n kyverno -o json > "${WORK}/before.json"
  kc -n kyverno get deployment kyverno-admission-controller -o json | jq '{spec: {replicas: .spec.replicas, strategy: .spec.strategy}}' > "${WORK}/deployment.json"
  kc -n kyverno get configmap "$SAVED" >/dev/null 2>&1 || kc -n kyverno create configmap "$SAVED" --from-file=values.json="${WORK}/before.json" --from-file=deployment.json="${WORK}/deployment.json" >/dev/null
  local more=()
  [ -z "${1:-}" ] || more=(--set "admissionController.container.extraArgs.imageVerifyCacheTTLDuration=$1")
  kyverno_upgrade -f "${WORK}/before.json" --set-file "admissionController.caCertificates.data=${STATE}/tls/ca.crt" ${more[@]+"${more[@]}"}
}
# An outage: the replica ends and the next one finds no node. The Deployment still asks for one, as after
# the loss of a node. Scaling to zero is something else: Kyverno then takes its webhooks away (X2).
kyverno_outage() {
  kc -n kyverno patch deployment kyverno-admission-controller --type merge -p '{"spec": {"strategy": {"type": "Recreate", "rollingUpdate": null}, "template": {"spec": {"nodeSelector": {"cad-pipelines/no-such-node": "yes"}}}}}' >/dev/null
  wait_for "$LIMIT" "the end of Kyverno" kyverno_is_off
}
kyverno_is_off() { [ -z "$(kc -n kyverno get pods -l app.kubernetes.io/component=admission-controller --field-selector status.phase=Running -o name)" ]; }
kyverno_on() { # replicas, strategy and node selector as they were
  kc -n kyverno get configmap "$SAVED" -o jsonpath='{.data.deployment\.json}' | jq '.spec.template.spec.nodeSelector = {"cad-pipelines/no-such-node": null}' > "${WORK}/on.json"
  kc -n kyverno patch deployment kyverno-admission-controller --type merge --patch-file "${WORK}/on.json" >/dev/null
  kc -n kyverno rollout status deployment/kyverno-admission-controller --timeout="${LIMIT}s" >/dev/null
}
kyverno_restore() {
  kc -n kyverno get configmap "$SAVED" >/dev/null 2>&1 || return 0
  kc -n kyverno get configmap "$SAVED" -o jsonpath='{.data.values\.json}' > "${WORK}/before.json"
  kyverno_on
  kyverno_upgrade -f "${WORK}/before.json"
  kc -n kyverno delete configmap "$SAVED" >/dev/null
  note "Kyverno has its values from before"
}
# The node pulls from the piece's registry through one directory of containerd's configuration, which is
# read at each pull: nothing is restarted.
CERTS="/etc/containerd/certs.d/${REG}"
node_sh() { tmo "$LIMIT" minikube -p "$PROFILE" ssh -- "$1"; }
node_registry_off() { node_sh "sudo rm -rf '${CERTS}'"; }

# --- the policies -------------------------------------------------------------------------------------
# With REPOSITORY_TOO=yes the policy reads the repository in the provenance (policy/render.mjs).
apply_policy() { # apply_policy <env> <key name...>: the first apply after a start of Kyverno can fail
  local where="$1" k keys=(); shift
  for k in "$@"; do keys+=(--key "${k}=${STATE}/keys/${k}.pub"); done
  [ "${REPOSITORY_TOO:-no}" = no ] || keys+=(--repository example/shop)
  node "${PP}/../policy/render.mjs" --name "pl-shop-${where}" --env "$where" --registry "$REG" --project shop "${keys[@]}" > "${STATE}/policy-${where}.yaml"
  wait_for "$LIMIT" "the policies of ${where}" kc apply -f "${STATE}/policy-${where}.yaml" || { kc apply -f "${STATE}/policy-${where}.yaml" >&2 || true; fail "the policies of ${where} are not accepted"; }
}
policy_answers() { case "$(ask "$1" "$2")" in *"$SIGNATURE"*) return 0 ;; *) return 1 ;; esac; }
