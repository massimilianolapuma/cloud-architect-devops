#!/usr/bin/env bash
# Stage A of ADR 0018 (K5): two real tenant-manager with a PostgreSQL and a record store each, in containers of the
# machine cad; the services run here, so that they can be killed. No cluster: Jobs and Pods are a stand-in.
#   records.sh [--only <groups>]
# Takes the lock of the machine, removes what it made at the end. CAD_KEEP=1 keeps it after a failure.
set -euo pipefail
# shellcheck source-path=SCRIPTDIR source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
begin "stage A of the provider migration" 900

step "the image of the record store"
pm build --quiet --label "$LABEL" -t "$STORE_IMAGE" -f "${PM}/stage-a/store/Dockerfile" "$PM" >/dev/null
pm pull --quiet "$PG_IMAGE" >/dev/null

step "two registries, two record stores"
places="${WORK}/places.json"
echo '{}' > "$places"
for hub in site-a site-b; do
  random > "${WORK}/${hub}.pg"; random > "${WORK}/${hub}.git"
  secret "${hub}-pg" < "${WORK}/${hub}.pg"
  printf 'hub:%s\n' "$(cat "${WORK}/${hub}.git")" | secret "${hub}-git"
  pg="cad-pm-${hub}-registry" git="cad-pm-${hub}-records"
  pm run -d --name "$pg" --label "$LABEL" --memory 512m --tmpfs /var/lib/postgresql/data:rw,size=512m -p 127.0.0.1::5432 \
    --secret "cad-pm-${hub}-pg,target=pg" -e POSTGRES_PASSWORD_FILE=/run/secrets/pg -e POSTGRES_DB=registry "$PG_IMAGE" >/dev/null
  # The user of the image reads its secret; nobody else in there does.
  pm run -d --name "$git" --label "$LABEL" --memory 256m --cap-drop all --security-opt no-new-privileges -p 127.0.0.1::8080 \
    --secret "cad-pm-${hub}-git,target=users,uid=10001,mode=0400" -e "HUB=${hub}" "$STORE_IMAGE" >/dev/null
  wait_for 60 "the registry of ${hub}" pm exec "$pg" pg_isready -U postgres -d registry -h 127.0.0.1 || setup_fail "no registry for ${hub}"
  wait_for 30 "the record store of ${hub}" pm exec "$git" git -C /srv/git/records.git rev-parse --verify main || setup_fail "no record store for ${hub}"
  # Passwords go from file to file. The one of the store is in the address, which the service keeps out of every argument.
  jq --arg hub "$hub" --arg pg "$pg" --arg git "$git" --arg pgport "$(published "$pg" 5432)" --arg gitport "$(published "$git" 8080)" \
    --rawfile pw "${WORK}/${hub}.pg" --rawfile token "${WORK}/${hub}.git" --arg machine "$MACHINE" --arg script "${PM}/stage-a/registry.sh" '
    .[$hub] = {
      registry: {
        env: {ConnectionStrings__Registry: "Host=127.0.0.1;Port=\($pgport);Username=postgres;Password=\($pw);Database=registry;Timeout=10"},
        save: ["bash", $script, "save", $pg], restore: ["bash", $script, "restore", $pg]},
      store: {
        podman: ["podman", "--connection", $machine], container: $git, repo: "/srv/git/records.git",
        remote: "http://hub:\($token)@127.0.0.1:\($gitport)/git/records.git",
        hand: {remote: "http://127.0.0.1:\($gitport)/git/records.git",
               env: {GIT_CONFIG_COUNT: "1", GIT_CONFIG_KEY_0: "http.extraHeader", GIT_CONFIG_VALUE_0: ("Authorization: Basic " + ("hub:\($token)" | @base64))}}}}' \
    "$places" > "${places}.new"
  mv "${places}.new" "$places"
done

step "the cases"
limited 2400 node "${PM}/stage-a/records.mjs" "$places" "$@"
step "end"
# shellcheck disable=SC2034 # lib.sh reads it at the end
FINISHED=yes
echo "OK stage A: the records, the kills, the lost target and the registries that were put back"
