#!/usr/bin/env bash
# K2, K3 and K4 of ADR 0018: the Jobs of a move with the provisioner's real image, two PostgreSQL with TLS, two OpenBao
# with the policies of the bootstrap, and a stand-in for each cluster. Containers of the machine cad only.
#   jobs.sh [--only base,oaep,...]      the first case after `base` is OAEP with SHA-256
# Takes the lock of the machine, removes what it made at the end. CAD_KEEP=1 keeps it after a failure.
set -euo pipefail
# shellcheck source-path=SCRIPTDIR source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
# shellcheck source-path=SCRIPTDIR source=jobs/certificates.sh
. "${PM}/jobs/certificates.sh"
begin "K2 to K4 of the provider migration" 2500 # measured on 2026-12-25: 1,775 for the images of a first run
before="$(free_mib)"

step "the image of the provisioner, from its own Dockerfile"
pm build --quiet --label "$LABEL" -t "$JOB_IMAGE" "${ROOT}/reference/control-plane/provisioning" >/dev/null
for image in "$PG_IMAGE" "$OPENBAO_IMAGE" "$NODE_IMAGE"; do pm pull --quiet "$image" >/dev/null; done
note "free disk: ${before} MiB before the images, $(free_mib) after them"

step "two sides, on two networks without a way out"
secret bao-conf < "${PM}/jobs/bao.hcl"
secret stand-in < "${PM}/jobs/stand-in.mjs"
for hub in a b; do
  certificates "$WORK" "$hub"
  for name in db-ca.crt db.crt db.key api-ca.crt api.crt api.key; do secret "${hub}-${name%.crt}" < "${WORK}/${hub}-${name}"; done
  random | secret "${hub}-pg"
  pm network create --internal --label "$LABEL" "cad-pm-${hub}" >/dev/null
  # Other settings at the target, on purpose: equal data have to give equal lists there too (T5).
  other=()
  if [ "$hub" = b ]; then other=(-c timezone=Asia/Tokyo -c "datestyle=German, DMY" -c intervalstyle=iso_8601 -c extra_float_digits=0 -c bytea_output=escape); fi
  pm run -d --name "cad-pm-${hub}-db" --label "$LABEL" --network "cad-pm-${hub}:alias=shared-rw.data,alias=wrong-rw.data" --memory 2g --shm-size 128m \
    --tmpfs /var/lib/postgresql/data:rw,size=1200m --secret "cad-pm-${hub}-pg,target=pg" -e POSTGRES_PASSWORD_FILE=/run/secrets/pg \
    --secret "cad-pm-${hub}-db,target=crt,uid=999,mode=0444" --secret "cad-pm-${hub}-db.key,target=key,uid=999,gid=999,mode=0400" "$PG_IMAGE" \
    -c ssl=on -c ssl_cert_file=/run/secrets/crt -c ssl_key_file=/run/secrets/key -c log_connections=on -c max_wal_size=256MB ${other[@]+"${other[@]}"} >/dev/null
  pm run -d --name "cad-pm-${hub}-bao" --label "$LABEL" --network "cad-pm-${hub}:alias=bao" --memory 512m --cap-drop all --user 100 --tmpfs /tmp:rw,size=256m,mode=1777 \
    --secret cad-pm-bao-conf,target=bao.hcl,mode=0444 --entrypoint bao "$OPENBAO_IMAGE" server -config=/run/secrets/bao.hcl >/dev/null
  pm run -d --name "cad-pm-${hub}-api" --label "$LABEL" --network "cad-pm-${hub}:alias=kubernetes.default.svc,alias=openbao.openbao.svc.cluster.local" --memory 256m \
    --cap-drop all --read-only --user 1000 -e BAO=http://bao:8200 --secret cad-pm-stand-in,target=stand-in.mjs,mode=0444 \
    --secret "cad-pm-${hub}-api,target=crt,mode=0444" --secret "cad-pm-${hub}-api.key,target=key,uid=1000,mode=0400" "$NODE_IMAGE" node /run/secrets/stand-in.mjs >/dev/null
  wait_for 60 "PostgreSQL of ${hub}" pm exec "cad-pm-${hub}-db" pg_isready -h shared-rw.data -U postgres || setup_fail "no PostgreSQL for ${hub}"
done

step "the cases"
LABEL="$LABEL" PODMAN_CONNECTION="$MACHINE" JOB_IMAGE="$JOB_IMAGE" limited 3600 node "${PM}/jobs/proof.mjs" "$WORK" "$@"
step "end"
# shellcheck disable=SC2034 # lib.sh reads it at the end
FINISHED=yes
echo "OK K2 to K4: the lists, the load, the password with its kills, and the right of a move"
