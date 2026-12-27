# shellcheck shell=bash
# shellcheck disable=SC2034 # used by the script that sources this file
# Helpers of one-hub.sh. Sourced, never run, after control-plane/lib.sh and the bootstrap's parts.sh. ID is the tenant that
# the case is about.
# ------------------------------------------------------------------ the other hub
PEER_PID=""
peer_up() { # peer_up [containers]: with real files from containers, or without
  jq -n --arg n "$A" --arg f "$FPR" --rawfile k <(secret_field control-plane tenant-manager-gpg public-key) '{name: $n, fingerprint: $f, publicKey: $k}' > "${PEER}/given.json"
  mkfifo "${PEER}/in"
  if [ "${1:-}" = containers ]; then
    mkdir -m 700 "${PEER}/side"; SIDE_UP=yes
    bash "${PM}/one-hub/side.sh" up "${PEER}/side" || setup_fail "the containers of the other hub do not start"
  fi
  (
    if [ "$SIDE_UP" = yes ]; then
      # shellcheck source=../versions.sh
      . "${PM}/versions.sh"
      export SIDE=b SIDE_WORK="${PEER}/side" LABEL=cad.piece=provider-migration PODMAN_CONNECTION="$MACHINE" JOB_IMAGE
    fi
    exec node "${PM}/one-hub/peer.mjs" "$PEER" "${PEER}/given.json" "${PEER}/ports.json" < "${PEER}/in" > "${PEER}/out" 2> "${PEER}/err"
  ) &
  PEER_PID=$!
  exec 8> "${PEER}/in"
  wait_for 240 "the other hub" grep -q '"ok":"ready"' "${PEER}/out" || { cat "${PEER}/err" >&2; setup_fail "the other hub does not start"; }
  B_URL="$(jq -r .url "${PEER}/ports.json")"
}
SIDE_UP=no
peer_gone() { ! kill -0 "$PEER_PID" 2>/dev/null; }
ANSWERS=1
said() { [ "$(wc -l < "${PEER}/out")" -gt "$ANSWERS" ]; }
peer() { # peer <command as JSON> [seconds]: sets PEER_SAID
  printf '%s\n' "$1" >&8
  wait_for "${2:-60}" "an answer of the other hub" said || setup_fail "the other hub does not answer: $(cat "${PEER}/err")"
  ANSWERS=$((ANSWERS + 1))
  PEER_SAID="$(tail -n 1 "${PEER}/out")"
  jq -e '.ok' <<<"$PEER_SAID" >/dev/null || fail "the other hub: ${PEER_SAID}"
}
b_api() { # b_api <expected status> <method> <path> [body]: sets B_BODY
  local code
  code="$(printf '%s' "${4:-}" | curl -sS -o "${WORK}/b.out" -w '%{http_code}' -X "$2" -H @<(printf 'Authorization: Bearer %s\n' "$(jq -r .operator "${PEER}/ports.json")") \
    -H 'Content-Type: application/json' --data-binary @- "${B_URL}$3")" || setup_fail "the other hub: curl on $2 $3"
  B_BODY="$(cat "${WORK}/b.out")"
  [ "$code" = "$1" ] || fail "${B}: $2 $3 answered ${code}, not $1: $(jq -r '.detail // ""' <<<"$B_BODY" 2>/dev/null)"
}
peer_down() { # its service with registry and record store, and its containers with their volumes; a second call does nothing
  local rc=0
  if [ -n "$PEER_PID" ]; then
    if kill -0 "$PEER_PID" 2>/dev/null; then echo end >&8; wait_for 30 "the other hub to end" peer_gone || kill "$PEER_PID" 2>/dev/null || true; fi
    wait "$PEER_PID" 2>/dev/null || true
    PEER_PID=""
  fi
  if [ "$SIDE_UP" = yes ]; then if bash "${PM}/one-hub/side.sh" down >/dev/null; then SIDE_UP=no; else rc=1; fi; fi
  return "$rc"
}
finish_all() { # nothing of this run stays on this computer; the cluster keeps its tenants for a look
  local rc=$?
  peer_down || rc=1
  finish
  exit "$rc"
}
trap finish_all EXIT

# ------------------------------------------------------------------ this hub
request() { # request <expected status> <method> <path> <token> [body]
  api "$2" "$3" "$4" "${5:-}"; expect_eq "$CODE" "$1" "$2 $3 ($(printf '%s' "$BODY" | jq -r '.detail // ""' 2>/dev/null || true))"
}
# A record is carried byte for byte: the line feed at its end belongs to it, and $(...) would take it away.
record_in() { jq -n --rawfile r "$1" '{record: $r}'; }
carry_to_b() { request 200 GET "/move-records/${ID}/$1" "$T_READER"; b_api 202 POST /move-records "$(record_in "${WORK}/api.out")"; }
carry_to_a() { b_api 200 GET "/move-records/${ID}/$1"; request 202 POST /move-records "$T_OPERATOR" "$(record_in "${WORK}/b.out")"; }
# apps_of <Application>: it, and the product's beside it once the hub has one for each tenant. Nothing if nobody can say.
apps_of() {
  local sets; sets="$(kc -n argocd get applicationsets -o name)" || return 1
  echo "$1"
  case "$1" in *--rehearsal) ;; *) if grep '/products-' <<<"$sets" >/dev/null; then echo "$1--product"; fi ;; esac
}
# app_is <Application>: at the head of the tenants repository, synced and healthy, as the service asks it. `Synced` can stand
# beside an error of the comparison. A product at the placeholder has nothing to sync, so it can be without any operation.
app_is() {
  kc -n argocd get application "$1" -o json 2>/dev/null | jq -e --arg h "$(head_sha)" '.metadata.deletionTimestamp == null and .operation == null and .status.sync.status == "Synced" and .status.health.status == "Healthy"
    and (.status.sync.revisions // [] | index($h)) != null and (.status.operationState.phase // "Succeeded") == "Succeeded" and all(.status.conditions[]?; .type != "ComparisonError" and .type != "InvalidSpecError")' >/dev/null
}
file_has() { fresh_clone; grep -qxF -- "$1" "${WORK}/tenants/tenants/${ID}.yaml"; }
# applied <word> [line]: the tenant file of ID says that move, and that line, and Argo CD has made the cluster so, in each
# Application of the tenant; one that is not there yet is pending. Without the
# first look an older file that is still in force would pass.
applied() {
  local apps a
  file_has "move: \"$1\"" && { [ -z "${2:-}" ] || file_has "$2"; } && apps="$(apps_of "tenant-${ID}")" || return 1
  for a in $apps; do app_is "$a" || return 1; done
}
why_not() { # why_not <Application>: a line for each Application of the tenant
  local a o
  for a in $(apps_of "$1" || echo "$1"); do
    if o="$(kc -n argocd get application "$a" -o json 2>/dev/null)"; then
      echo "${a}: $(jq -c '[.status.sync.status, .status.health.status, .status.operationState.phase, (.status.operationState.message // "" | .[:400]), [.status.conditions[]? | "\(.type): \(.message // "" | .[:200])"]]' <<<"$o")"
    else echo "${a}: not there"; fi
  done
}
# pods_wait: how many seconds the Job OUT waits for the tenant's Pods, as its chart says
pods_wait() { kc -n provisioning get job "$OUT" -o json | jq -r '.spec.template.spec.containers[0].args as $a | ($a | index("--pods-wait-seconds")) as $i | if $i == null then "0" else $a[$i + 1] end'; }
job_done() { [ "$(kc -n provisioning get job "$1" -o jsonpath='{.status.succeeded}' 2>/dev/null)" = 1 ]; }
job_failed() { kc -n provisioning get job "$1" -o json 2>/dev/null | jq -e 'any(.status.conditions[]?; .type == "Failed" and .status == "True")' >/dev/null; }
left_of_runs() { kc -n provisioning get jobs,pods,pvc,serviceaccounts -l "tenant.cad/id=${ID}" -o name | grep -v '/provision-' || true; } # of the moves; the provisioning Job is the tenant's
no_runs() { [ -z "$(left_of_runs)" ]; }
no_volumes() { [ "$(kc get pv -o json | jq '[.items[] | select(.spec.storageClassName == "move-files")] | length')" = 0 ]; }
gone() { [ -z "$(kc -n "$1" get "$2" "$3" -o name --ignore-not-found)" ]; } # gone <namespace> <kind> <name>
password_of() { owner_password "$1"; } # the operator's: the tenant's own, before a stop
opens() { # opens <id>: that password gets in, over the network of the database's Pod, with TLS
  password_of "$1" | kc -n data exec -i shared-1 -c postgres -- sh -c "read -r PGPASSWORD || true; export PGPASSWORD; psql -X -tA 'host=127.0.0.1 user=tenant_$(tr - _ <<<"$1") dbname=tenant_$(tr - _ <<<"$1") sslmode=require connect_timeout=5' -c 'SELECT 1'" >/dev/null 2>&1
}
shut() { ! opens "$1"; }
as_tenant() { # as_tenant <id>: SQL on standard input, as the tenant itself
  { password_of "$1"; echo; cat; } | kc -n data exec -i shared-1 -c postgres -- sh -c "read -r PGPASSWORD; export PGPASSWORD; psql -X -v ON_ERROR_STOP=1 -qtA 'host=127.0.0.1 user=tenant_$(tr - _ <<<"$1") dbname=tenant_$(tr - _ <<<"$1") sslmode=require'"
}
# ------------------------------------------------------------------ the logins of the releases (ADR 0014; L12, added on 2026-12-27, NOT RUN YET)
# The product of these proofs works as the owner, so every list keeps `owner`, and the releases are numbers that no build has.
login_role() { echo "tenant_$(tr - _ <<<"$1")__r_$(tr . _ <<<"$2")"; }       # <id> <release>
login_object() { echo "tenant-$1--r-$(tr . - <<<"$2")"; }                     # <id> <release>
logins_of() { api GET "/tenants/$1" "$T_READER"; [ "$CODE" = 200 ] && jq -ec 'if has("logins") then [.logins] else error("this service does not say the logins") end' <<<"$BODY" | jq -c '.[0]'; } # <id>
give_logins() { # give_logins <id> <list as JSON>: asked for by an operator, and seen applied
  request 202 PUT "/tenants/$1/logins" "$T_OPERATOR" "{\"logins\":$2}"
  wait_field "$1" .loginsWait false 900 "the logins of $1"
  expect_eq "$(logins_of "$1") $(field "$1" .state)" "$2 ready" "the logins and the state of $1"
}
# as_release <id> <release> <sql>: signed in as that release, with the password that the hub made
as_release() {
  secret_field data "$(login_object "$1" "$2")-db" password | kc -n data exec -i shared-1 -c postgres -- sh -c "read -r PGPASSWORD || true; export PGPASSWORD; psql -X -qtA 'host=127.0.0.1 user=$(login_role "$1" "$2") dbname=tenant_$(tr - _ <<<"$1") sslmode=require connect_timeout=5' -c '$3'" 2>&1
}
release_sessions() { shared postgres "SELECT count(*) FROM pg_stat_activity WHERE usename = '$(login_role "$1" "$2")'"; }
# What is left of a login: its role, and its objects beside the database.
left_of_login() { # <id> <release>. A cluster or a server that does not answer is not one without it
  local roles all
  roles="$(shared postgres "SELECT count(*) FROM pg_roles WHERE rolname = '$(login_role "$1" "$2")'")" && [ -n "$roles" ] || { echo "the server does not answer"; return 1; }
  all="$(kc -n data get databaseroles.postgresql.cnpg.io,passwords.generators.external-secrets.io,externalsecrets.external-secrets.io,secrets -o name)" && [ -n "$all" ] || { echo "the cluster does not answer"; return 1; }
  echo "${roles} $(grep -cE "/$(login_object "$1" "$2")(-db)?\$" <<<"$all" || true)"
}

carry_pod() { echo "carry-${ID}--$1"; }
# in_folder <run> <command...>, through the Pod that carries the files
in_folder() { local pod; pod="$(carry_pod "$1")"; shift; kc -n provisioning exec -i "$pod" -c carry -- "$@"; }
give_erasures() { # give_erasures <run>: the Job waits for this list, which a person brings
  wait_for 300 "the Pod $(carry_pod "$1")" kc -n provisioning wait --for=condition=Ready "pod/$(carry_pod "$1")" --timeout=5s || fail "no folder for ${1}: $(why_not "tenant-${ID}") $(why_not "tenant-${ID}--rehearsal")"
  jq -nc '{since: "2026-01-01T00:00:00Z", lines: [{at: "2026-02-01T00:00:00Z", table: "persons", column: "id", value: "of-the-proof"}]}' | in_folder "$1" sh -c 'cat > /move/erasures.json.new && mv /move/erasures.json.new /move/erasures.json'
}
# OpenBao, as the account of the move: `kubectl create token` stands for the Job's own token.
bao_forward svc/openbao
sign_in() { # sign_in <token of an account>: the HTTP status; the OpenBao token in ${WORK}/bao.token
  bao_curl -sS -o "${WORK}/bao.out" -w '%{http_code}' -X POST --data-binary @<(jq -n --rawfile j "$1" '{role: "tenant-move", jwt: ($j | rtrimstr("\n"))}') "${BAO}/v1/auth/kubernetes/login" && { jq -r '.auth.client_token // empty' "${WORK}/bao.out" > "${WORK}/bao.token"; rm -f "${WORK}/bao.out"; }
}
bao_may() { # bao_may <method> <path> [body]: the HTTP status with that token
  bao_curl -sS -o "${WORK}/bao.said" -w '%{http_code}' -X "$1" -H @<(printf 'X-Vault-Token: %s\n' "$(cat "${WORK}/bao.token")") --data-binary "${3:-}" "${BAO}/v1/$2"
}
account_token() { kc -n provisioning create token "$1" --duration=10m > "${WORK}/sa.token"; }
entry_stop() { bao_may GET "secret/data/moves/tenant-${ID}" >/dev/null; jq -r '.data.data.stop // "none"' "${WORK}/bao.said"; }

# ------------------------------------------------------------------ both halves begin so
set_up() { # set_up [containers]
  step "preflight"
  request 200 GET /tenants "$T_READER"
  expect_eq "$(jq length <<<"$BODY")" 0 "tenants in the registry (task testbed:down, then task controlplane:up)"
  request 404 GET "/tenants/${ID}/move/highest-generation" "$T_READER" # the service knows no move yet
  kc get validatingadmissionpolicy tenant-fence >/dev/null || setup_fail "no fence: task controlplane:up from this branch"
  expect_eq "$(fence_proofs)" "" "the fence lets a proof through"

  step "the record store of this hub, the other hub, and the settings of moves"
  kc create namespace cad-records --dry-run=client -o yaml | kc apply -f - >/dev/null
  kc -n cad-records create configmap record-store --from-file="${PM}/store/init.sh" --from-file="${PM}/store/pre-receive" --dry-run=client -o yaml | kc apply -f - >/dev/null
  sed "s|__GIT_SERVER_IMAGE__|${GIT_SERVER_IMAGE}|; s|__HUB__|${A}|" "${PM}/one-hub/records.yaml" | kc apply -f - >/dev/null
  kc -n cad-records wait --for=condition=Ready pod/records --timeout=120s >/dev/null || setup_fail "the record store does not start: $(kc -n cad-records logs records | tail -n 3)"
  peer_up "$@"
  printf 'git://records.cad-records.svc.cluster.local.:9418/records.git' | kc -n control-plane create secret generic move-store --from-file=remote=/dev/stdin --dry-run=client -o yaml | kc apply -f - >/dev/null
  kc -n control-plane create configmap move-keys --from-file=peer.asc=<(jq -r .publicKey "${PEER}/ports.json") --from-file=emergency.asc=<(jq -r .emergency.publicKey "${PEER}/ports.json") --dry-run=client -o yaml | kc apply -f - >/dev/null
  PLACEHOLDER="$(kc -n control-plane get deployment tenant-manager -o json | jq -r '.spec.template.spec.containers[0].env[] | select(.name == "Observer__PlaceholderChart") | .value')"
  part_tenant_manager --set "moves.hub=${A},moves.onboardsFirst=${A},moves.peer.name=${B},moves.peer.fingerprint=$(jq -r .fingerprint "${PEER}/ports.json"),moves.emergencyKey=$(jq -r .emergency.fingerprint "${PEER}/ports.json"),moves.keysConfigMap=move-keys,moves.storeSecret=move-store" >/dev/null
  tm_forward
  request 404 GET "/move-records/${ID}/1/arrival" "$T_READER"
  shown M1 "tenant-manager runs with the settings of moves, reads its own record store, and knows its peer by its key" "tenant-manager, its chart and the record store" "the store is a Pod without a credential; $STAND_IN"
}

# tenants_up <id>...: these and STAY, onboarded at cad, each with the product; these with data, and STAY with a writer
tenants_up() {
  local id
  release_setup
  for id in "$@" "$STAY"; do request 202 POST /tenants "$T_OPERATOR" "$(onboard_body "$id" standard test)"; done
  for id in "$@" "$STAY"; do wait_field "$id" .state ready 1200 "onboarding"; done
  BUILD="$(next_build)"; CHART="$(publish_build "$BUILD")"; promote_test "$BUILD"
  for id in "$@" "$STAY"; do wait_field "$id" .product.chart "$CHART" 900 "the product of ${id}"; wait_for 300 "a Pod of ${id}" kc -n "tenant-${id}" wait --for=condition=Available deployment/app --timeout=5s; done
  for id in "$@"; do as_tenant "$id" <<'EOF_SQL'
CREATE TABLE orders (id bigint PRIMARY KEY, who text NOT NULL, body text); INSERT INTO orders SELECT g, 'x', md5(g::text) FROM generate_series(1, 100000) g;
CREATE SEQUENCE invoice_no; SELECT setval('invoice_no', 4711, false);
EOF_SQL
  done
  NEAR_WAS="$(near_is)"
  probe_pod "tenant-${STAY}" probe db-credentials
  kc -n "tenant-${STAY}" get pod probe -o json | jq '{apiVersion, kind, metadata: {name: "writer", namespace: .metadata.namespace, labels: .metadata.labels}, spec: (.spec | del(.nodeName, .serviceAccount, .serviceAccountName, .priority, .preemptionPolicy, .tolerations)
    | .containers[0].command = ["dotnet", "/app/TenantProvisioner.dll", "probe", "write-loop", "--credential-dir", "/credential", "--db-ca-file", "/db-ca/ca.crt", "--interval-ms", "200"])}' | kc apply -f - >/dev/null
  WRITES_FROM=$SECONDS
  wait_for 180 "the writer of ${STAY}" writes 25 || setup_fail "${STAY} does not write"
}
writes() { [ "$(kc -n "tenant-${STAY}" logs writer 2>/dev/null | grep -c '^ok ')" -ge "$1" ]; }
# Its rows, and the Pods of its product: the Pod of a migration comes and goes with each release.
near_is() { as_tenant "$NEAR" <<<"SELECT count(*) || ' ' || md5(string_agg(id || who || body, ',' ORDER BY id)) FROM orders"; kc -n "tenant-${NEAR}" get pods -l app.kubernetes.io/name=app -o json | jq -r '[.items[].metadata.uid] | sort | join(",")'; }

# ------------------------------------------------------------------ a tenant leaves cad
no_pods_of_product() { [ "$(app_pods "$ID")" = 0 ]; }
arrive_there() { # ID is prepared at the other hub, `arrival` is in both stores; sets TO
  request 200 GET "/tenants/${ID}/move/highest-generation" "$T_READER"; HIGHEST="$(jq .highestGeneration <<<"$BODY")"
  b_api 202 POST "/tenants/${ID}/move/arrival" "$(jq -n --arg from "$A" --argjson g "$HIGHEST" --arg c "$CHART" --argjson l "$(logins_of "$ID")" '{from: $from, sourceGeneration: $g, build: $c, displayName: "Moves", env: "test", tier: "standard", class: "customer", ring: "standard", encryptedColumns: []} + (if $l then {logins: $l} else {} end)')"
  TO="$(jq .generation <<<"$B_BODY")"
  peer "{\"do\":\"pair\",\"id\":\"${ID}\",\"generation\":${TO}}"
  b_api 202 POST "/tenants/${ID}/move/arrival/record" '{}'
  carry_to_a "${TO}/arrival"
}
depart() { # with LINE, the result of the stop: from `copied` to `taken`. What the other hub says of its Jobs is only said
  local HASH LISTS GONE
  request 202 POST "/tenants/${ID}/move/copied" "$T_OPERATOR" "{\"to\":\"${B}\",\"generation\":${TO},\"stop\":${STOP}}"
  carry_to_b "${TO}/copied-${STOP}"
  HASH="sha256:$(printf '%s' "$LINE" | shasum -a 256 | cut -d' ' -f1)"; LISTS="sha256:$(grep -oE 'lists-sha256=[0-9a-f]{64}' <<<"$LINE" | cut -d= -f2)"; GONE="sha256:$(printf 'erasures' | shasum -a 256 | cut -d' ' -f1)"
  peer "$(jq -nc --arg id "$ID" --argjson g "$TO" --argjson n "$STOP" --arg s "$HASH" --arg l "$LISTS" --arg e "$GONE" '{do: "job", id: $id, generation: $g, mode: "in", number: $n, result: {source: $s, lists: $l, fieldsOpen: true, erasures: $e}}')"
  peer "$(jq -nc --arg id "$ID" --argjson g "$TO" --argjson n "$STOP" --arg s "$HASH" --arg e "$GONE" '{do: "job", id: $id, generation: $g, mode: "erasures", number: $n, result: {source: $s, erasures: $e, erasuresAdded: true}}')"
  b_api 409 POST "/tenants/${ID}/move/acceptance" '{}' # no departure yet
  request 202 POST "/tenants/${ID}/move/departure" "$T_OPERATOR" "{\"to\":\"${B}\",\"generation\":${TO}}"
  request 409 DELETE "/tenants/${ID}/move/stop" "$T_OPERATOR"
  request 409 DELETE "/tenants/${ID}/suspension" "$T_OPERATOR"
  wait_for 600 "the file departed applied" applied departed || fail "departed: $(why_not "tenant-${ID}")"
  expect_eq "$(role_login "$ID") $(app_pods "$ID")" "f 0" "login and Pods of a tenant that departed"
  wait_for 120 "Jobs, folder and account of the move to go" no_runs || fail "left in provisioning: $(left_of_runs | tr '\n' ' ')"
  wait_for 120 "the volumes with the files to go" no_volumes || fail "a volume with files of a move stays"
  carry_to_b "${TO}/departure"
  b_api 202 POST "/tenants/${ID}/move/acceptance" '{}'
  carry_to_a "${TO}/taken"
  expect_eq "$(field "$ID" '.move.taken')" true "the source knows that it was taken"
}
order_stop() {
  request 202 POST "/tenants/${ID}/move/stop" "$T_OPERATOR" "{\"generation\":${TO},\"encryptedColumns\":[]}"; STOP="$(jq .move.stop <<<"$BODY")"; OUT="move-${ID}--out-${STOP}"
  wait_for 600 "the product at zero" no_pods_of_product || fail "the product runs in a stop: $(why_not "tenant-${ID}")"
  # The last wave: the entry of the stop and the account of the move are there before it.
  wait_for 600 "the Job ${OUT}" out_there || fail "no Job out: $(why_not "tenant-${ID}")"
}
out_there() { kc -n provisioning get job "$OUT" >/dev/null 2>&1; }

# ------------------------------------------------------------------ a tenant is accepted at cad
# The files stay until the tenant is ready: only a file without `accepting` takes them away.
folder_there() { [ -n "$(kc -n provisioning get pvc -l "tenant.cad/id=${ID}" -o name)" ]; }
right_of_move() { left_of_runs | grep -E '^(serviceaccount/|job.batch/|pod/carry-)' || true; } # not the Pod of a Job, which goes a moment after it
watch_acceptance() { # until the tenant is ready. What is looked at first may only be there if what is looked at next is gone
  local end=$((SECONDS + 1200)) pods folder left state
  while :; do
    guard
    pods="$(app_pods "$ID")"; left="$(right_of_move)"
    if [ "$pods" != 0 ] && [ -n "$left" ]; then fail "the product runs beside $(tr '\n' ' ' <<<"$left")"; fi
    folder=yes; folder_there || folder=no
    state="$(field "$ID" .state)"
    if [ "$state" = ready ]; then break; fi
    [ "$folder" = yes ] || fail "the folder of the move went before the tenant was ready (${state})"
    [ "$SECONDS" -lt "$end" ] || fail "the tenant after the acceptance: ${state}, $(why_not "tenant-${ID}")"
    sleep 3
  done
  expect_eq "$(right_of_move)" "" "account, Jobs and the Pod carry of a tenant that is ready"
}

others_are_well() {
  local ok bad last lost
  step "the tenants that did not move (P5)"
  expect_eq "$(near_is)" "$NEAR_WAS" "${NEAR}: data and Pods"
  opens "$NEAR" || fail "${NEAR}: its password does not open"
  kc -n "tenant-${STAY}" logs writer > "${WORK}/writer.log"
  read -r ok bad last <<<"$(awk '$1 == "ok" { ok++; last = $2 } $1 == "err" { bad++ } END { print ok + 0, bad + 0, last + 0 }' "${WORK}/writer.log")"
  # Every write that the writer was told is good has to be there.
  awk '$1 == "ok" { print $2 }' "${WORK}/writer.log" | sort > "${WORK}/told"; as_tenant "$STAY" <<<"SELECT seq FROM writes WHERE seq <= ${last}" | sort > "${WORK}/there"
  lost="$(comm -23 "${WORK}/told" "${WORK}/there" | wc -l | tr -d ' ')"
  expect_eq "$lost" 0 "writes of ${STAY} that were confirmed and are not there"
  expect_eq "$bad" 0 "writes of ${STAY} that were refused"
  expect_eq "$(kc -n "tenant-${STAY}" get pods -l app.kubernetes.io/name=app -o json | jq '[.items[].status.containerStatuses[].restartCount] | add')" 0 "restarts of ${STAY}"
  shown P5 "${STAY} wrote ${ok} times in $((SECONDS - WRITES_FROM)) s, 0 refused, 0 lost; ${NEAR} is as it was, with the same Pods" "everything" "none"
}
audit_is_clean() { # audit_is_clean <value>...: none of them, nor the password of NEAR, is in the log
  local uses w
  kc -n openbao exec openbao-0 -c openbao -- cat /openbao/audit/audit.log > "${WORK}/audit.log"
  uses="$(jq -c --arg a "tenant-${ID}" 'select(.type == "response" and .auth.metadata.service_account_name == $a and ((.request.path | startswith("transit/")) or (.request.path | startswith("secret/data/moves/"))))' "${WORK}/audit.log")"
  [ -n "$uses" ] || fail "the audit log has no use of the right of a move"
  expect_eq "$(jq -s '[.[] | select(.auth.metadata.role != "tenant-move" or .auth.metadata.service_account_namespace != "provisioning" or (.time | not))] | length' <<<"$uses")" 0 "uses without role, namespace or time"
  for w in "$@" "$(password_of "$NEAR")"; do if grep -qF -- "$w" "${WORK}/audit.log"; then fail "a token or a password is in the audit log"; fi; done
  shown T3.11 "$(wc -l <<<"$uses" | tr -d ' ') uses of keys and entry by ${ID}, each with role, account, path and time, and no token or password in the log" "OpenBao" "none"
}
