#!/usr/bin/env bash
# Brings up what check.sh of the operator-access proof expects, on the bootstrap of
# reference/gitops/bootstrap (one OpenBao shared with the control-plane proof, OA-D20/OA-D26):
# its own namespaces and RBAC, its own CloudNativePG cluster with two tenant databases and
# pgaudit, RustFS, and, through the OpenBao role operator-access-admin, the database
# connections and roles and the Kubernetes role. Idempotent; restores the kube context.
# Never stops or restarts the profile: a profile without the audit flags is a setup error.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
. "${HERE}/lib.sh"

require_machine "$OA_ROOT"
trap cleanup EXIT
started=$SECONDS

step "profile ${PROFILE}: running, with the API-server audit flags (OA-D27)"
mk status >/dev/null 2>&1 || setup_fail "minikube profile ${PROFILE} is not running: run task ref:gitops-bootstrap"
bash "${OA_ROOT}/reference/testbed/profile.sh"

step "shared components: CloudNativePG operator at the pin, OpenBao unsealed, the role of OA-D26"
cnpg_img="$(kc -n cnpg-system get deployment cnpg-cloudnative-pg -o jsonpath='{.spec.template.spec.containers[0].image}' 2>/dev/null || true)"
case "$cnpg_img" in
  *":${CNPG_VERSION#v}") echo "CloudNativePG operator ${cnpg_img}" ;;
  "") setup_fail "no CloudNativePG operator: run task ref:gitops-bootstrap" ;;
  *) setup_fail "CloudNativePG operator ${cnpg_img}, the pin is ${CNPG_VERSION}" ;;
esac
bao_open
wait_for 60 "OpenBao API" bao_curl -fsS -o /dev/null "${BAO}/v1/sys/seal-status"
[ "$(bao_curl -fsS "${BAO}/v1/sys/seal-status" | jq -r .sealed)" = "false" ] \
  || setup_fail "OpenBao is sealed: run task testbed:down, then task ref:gitops-bootstrap"
admin_login
echo "operator-access-admin logged in"

step "memory: does the piece fit? (design point 6)"
read -r node_used node_limit <<EOF_MEM
$(node_memory)
EOF_MEM
others="$(mem_requests_mib "($OA_POD_SELECT) | not")"
echo "node container ${node_used} MiB used of ${node_limit} MiB; requests of the other pods ${others} MiB; the piece's ${OA_REQUESTS_MIB} MiB"
[ $((others + OA_REQUESTS_MIB)) -le "$node_limit" ] \
  || setup_fail "the piece does not fit: requests ${others} + ${OA_REQUESTS_MIB} MiB > node limit ${node_limit} MiB"
[ $((node_limit - node_used)) -ge "$OA_REQUESTS_MIB" ] || kc -n oa-data get clusters.postgresql.cnpg.io oa-pg >/dev/null 2>&1 \
  || setup_fail "the piece does not fit: ${node_used} of ${node_limit} MiB in use, the piece requests ${OA_REQUESTS_MIB} MiB"

step "namespaces, RBAC, secrets of the run (generated only when absent; never printed)"
kc apply -f "${HERE}/manifests/namespaces.yaml"
kc apply -f "${HERE}/manifests/rbac.yaml"
kc apply -f "${HERE}/manifests/issuer-policy.yaml"
if ! secret_exists operator-access oa-rustfs; then
  printf '%s\n%s\n' "oa$(openssl rand -hex 8)" "$(gen_secret)" | jq -Rn '[inputs] as [$a, $s]
    | {apiVersion: "v1", kind: "Secret", metadata: {name: "oa-rustfs", namespace: "operator-access", labels: {app: "oa-rustfs"}},
       type: "Opaque", stringData: {"access-key": $a, "secret-key": $s}}' | kc create -f - >/dev/null
  echo "created operator-access/oa-rustfs"
fi
for t in a b; do
  if ! secret_exists oa-data "oa-${t}-owner"; then
    printf '%s\n%s\n' "oa_${t}_owner" "$(gen_secret)" | jq -Rn --arg n "oa-${t}-owner" '[inputs] as [$u, $p]
      | {apiVersion: "v1", kind: "Secret", metadata: {name: $n, namespace: "oa-data"}, type: "kubernetes.io/basic-auth",
         stringData: {username: $u, password: $p}}' | kc create -f - >/dev/null
    echo "created oa-data/oa-${t}-owner (the tenant's own role, E6 control)"
  fi
done

step "workloads: CloudNativePG cluster oa-pg (${OA_PG_IMAGE}), RustFS (${OA_RUSTFS_IMAGE}), two workload Pods"
sed -e "s|__PG_IMAGE__|${OA_PG_IMAGE}|" -e "s|__RUSTFS_IMAGE__|${OA_RUSTFS_IMAGE}|" -e "s|__PAUSE_IMAGE__|${OA_PAUSE_IMAGE}|" \
  "${HERE}/manifests/workloads.yaml" | kc apply -f -
end=$((SECONDS + 900))
until cluster_ready oa-data oa-pg; do
  guard_pods
  [ "$SECONDS" -lt "$end" ] || setup_fail "cluster oa-data/oa-pg not healthy after 15 minutes"
  sleep 5
done
kc -n operator-access rollout status deployment/oa-rustfs --timeout=300s
kc -n tenant-oa-a wait --for=condition=Ready pod/oa-workload --timeout=300s
kc -n tenant-oa-b wait --for=condition=Ready pod/oa-workload --timeout=300s
guard_pods
echo "PostgreSQL $(echo 'SHOW server_version' | pgx postgres); pgaudit $(echo "SELECT extversion FROM pg_extension WHERE extname = 'pgaudit'" | pgx postgres)"

step "databases, group roles, the engine's users (statements with passwords run with pgaudit off)"
owner_a="$(secret_field oa-data oa-a-owner password)"; owner_b="$(secret_field oa-data oa-b-owner password)"
pgx postgres <<SQL
SET pgaudit.log = 'none';
SELECT 'CREATE DATABASE tenant_oa_a' WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = 'tenant_oa_a')\gexec
SELECT 'CREATE DATABASE tenant_oa_b' WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = 'tenant_oa_b')\gexec
REVOKE CONNECT ON DATABASE tenant_oa_a, tenant_oa_b, postgres, app, template1 FROM PUBLIC;
DO \$\$ BEGIN
  IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'oa_a_l1') THEN CREATE ROLE oa_a_l1 NOLOGIN; END IF;
  IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'oa_b_l1') THEN CREATE ROLE oa_b_l1 NOLOGIN; END IF;
  IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'oa_bao_a') THEN CREATE ROLE oa_bao_a LOGIN CREATEROLE; END IF;
  IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'oa_bao_b') THEN CREATE ROLE oa_bao_b LOGIN CREATEROLE; END IF;
  IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'oa_a_owner') THEN CREATE ROLE oa_a_owner LOGIN; END IF;
  IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'oa_b_owner') THEN CREATE ROLE oa_b_owner LOGIN; END IF;
END \$\$;
GRANT CONNECT ON DATABASE tenant_oa_a TO oa_a_l1, oa_bao_a, oa_a_owner;
GRANT CONNECT ON DATABASE tenant_oa_b TO oa_b_l1, oa_bao_b, oa_b_owner;
-- The engine's user of each tenant may grant that tenant's group role, without holding it.
GRANT oa_a_l1 TO oa_bao_a WITH ADMIN TRUE, INHERIT FALSE, SET FALSE;
GRANT oa_b_l1 TO oa_bao_b WITH ADMIN TRUE, INHERIT FALSE, SET FALSE;
-- Its revocation statements end the generated role's sessions.
GRANT pg_signal_backend TO oa_bao_a, oa_bao_b;
SQL
pgx postgres < <(printf "SET pgaudit.log = 'none';\nALTER ROLE oa_a_owner PASSWORD '%s';\nALTER ROLE oa_b_owner PASSWORD '%s';\n" "$owner_a" "$owner_b")
unset owner_a owner_b
for t in a b; do
  pgx "tenant_oa_${t}" <<SQL
SET pgaudit.log = 'none';
CREATE TABLE IF NOT EXISTS records (id int PRIMARY KEY, note text NOT NULL);
INSERT INTO records VALUES (1, 'oa-${t} row') ON CONFLICT DO NOTHING;
GRANT SELECT ON records TO oa_${t}_l1, oa_${t}_owner;
SQL
done
echo "tenant_oa_a, tenant_oa_b; roles oa_a_l1, oa_b_l1 (group), oa_bao_a, oa_bao_b (engine), oa_a_owner, oa_b_owner (tenants)"

step "OpenBao, through operator-access-admin: database connections (root rotated), database roles, Kubernetes role"
creation="$(cat "${HERE}/sql/creation.sql")"; revocation="$(cat "${HERE}/sql/revocation.sql")"
# Sent with the role, where the chapter's table puts it. Seen on 2026-12-10: OpenBao 2.7.3
# answers 204, stores no such field on the role and uses its default template (RESULTS.md).
USERNAME_TEMPLATE='{{ printf "%s-%s-%s" .RoleName (.DisplayName | truncate 20) (random 6) | truncate 63 }}'
for t in a b; do
  bao "$ADMIN_TOKEN" GET "oa-db/config/oa-${t}" </dev/null
  if [ "$BAO_CODE" = "200" ]; then
    echo "connection oa-${t}: exists; kept (its root credential was rotated when it was made)"
  else
    pw="$(gen_secret)"
    echo "SET pgaudit.log = 'none'; ALTER ROLE oa_bao_${t} PASSWORD '${pw}';" | pgx postgres
    roles='["oa-a-l1","oa-a-obs"]'; [ "$t" = "a" ] || roles='["oa-b-l1"]'
    bao "$ADMIN_TOKEN" POST "oa-db/config/oa-${t}" < <(jq -n --rawfile pw <(printf '%s' "$pw") --arg t "$t" --arg host "$PG_HOST" --argjson roles "$roles" '{
        plugin_name: "postgresql-database-plugin",
        connection_url: ("postgresql://{{username}}:{{password}}@" + $host + ":5432/tenant_oa_" + $t + "?sslmode=require"),
        username: ("oa_bao_" + $t), password: $pw, allowed_roles: $roles,
        password_authentication: "scram-sha-256", verify_connection: true}')
    unset pw
    [ "$BAO_CODE" = "200" ] || [ "$BAO_CODE" = "204" ] || setup_fail "connection oa-${t}: ${BAO_CODE} $(bao_errors)"
    bao "$ADMIN_TOKEN" POST "oa-db/rotate-root/oa-${t}" </dev/null
    [ "$BAO_CODE" = "200" ] || [ "$BAO_CODE" = "204" ] || setup_fail "rotate-root oa-${t}: ${BAO_CODE} $(bao_errors)"
    echo "connection oa-${t}: tenant_oa_${t} as oa_bao_${t}, scram-sha-256; root credential rotated (known to OpenBao only)"
  fi
done
db_role() { # db_role <role> <connection> <group role> <ttl>
  bao "$ADMIN_TOKEN" POST "oa-db/roles/$1" < <(jq -n --arg db "$2" --arg c "$creation" --arg r "$revocation" --arg g "$3" --arg ttl "$4" --arg tpl "$USERNAME_TEMPLATE" '{
      db_name: $db,
      creation_statements: ($c | gsub("__GROUP_ROLE__"; $g) | split("\n") | map(select(length > 0))),
      revocation_statements: ($r | gsub("__GROUP_ROLE__"; $g) | split("\n") | map(select(length > 0))),
      default_ttl: $ttl, max_ttl: $ttl, username_template: $tpl}')
  [ "$BAO_CODE" = "204" ] || [ "$BAO_CODE" = "200" ] || setup_fail "database role $1: ${BAO_CODE} $(bao_errors)"
  echo "database role $1: connection $2, group role $3, lifetime $4"
}
# Lifetimes of the run: about a minute for E5 (two, so E3 and E4 fit before the expiry),
# three for E12. The chapter's values (1h by default, 8h at most) are not exercised.
db_role oa-a-l1 oa-a oa_a_l1 120s
db_role oa-a-obs oa-a oa_a_l1 180s
db_role oa-b-l1 oa-b oa_b_l1 120s
bao "$ADMIN_TOKEN" POST oa-k8s/roles/oa-a-l1 \
  < <(jq -n --arg tpl '{{ printf "oa-bao-%s-%s-%s" (.RoleName | truncate 8) (unix_time) (random 16) | lowercase }}' '{
      allowed_kubernetes_namespaces: ["tenant-oa-a"], kubernetes_role_name: "oa-l1", kubernetes_role_type: "Role",
      token_default_ttl: "10m", token_max_ttl: "10m", name_template: $tpl}')
[ "$BAO_CODE" = "204" ] || [ "$BAO_CODE" = "200" ] || setup_fail "Kubernetes role oa-a-l1: ${BAO_CODE} $(bao_errors)"
echo "Kubernetes role oa-a-l1: namespace tenant-oa-a, Role oa-l1, 10 minutes, names oa-bao-*"
unset ADMIN_TOKEN

echo
echo "operator-access up in $((SECONDS - started)) s"
