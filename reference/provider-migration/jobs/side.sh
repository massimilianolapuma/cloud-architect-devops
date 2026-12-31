# shellcheck shell=bash
# side_up <a|b>: one side of K2 to K4 on a network of its own: PostgreSQL with TLS, OpenBao, the stand-in of a cluster.
# Sourced after lib.sh, and called after `begin`, which makes WORK. One side can stand alone. The images are pulled before.
# shellcheck source-path=SCRIPTDIR source=certificates.sh
. "${PM}/jobs/certificates.sh"
side_up() {
  local hub="$1" name
  case "$hub" in a | b) ;; *) setup_fail "a side is a or b, not: ${hub}" ;; esac
  # The two files that both sides read, by the first of them.
  if ! ours secrets | grep -x cad-pm-bao-conf >/dev/null; then
    secret bao-conf < "${PM}/jobs/bao.hcl"
    secret stand-in < "${PM}/jobs/stand-in.mjs"
  fi
  certificates "$WORK" "$hub"
  for name in db-ca.crt db.crt db.key api-ca.crt api.crt api.key bao-ca.crt bao.crt bao.key; do secret "${hub}-${name%.crt}" < "${WORK}/${hub}-${name}"; done
  random | secret "${hub}-pg"
  pm network create --internal --label "$LABEL" "cad-pm-${hub}" >/dev/null
  # Other settings at the target, on purpose: equal data have to give equal lists there too (T5).
  local other=()
  if [ "$hub" = b ]; then other=(-c timezone=Asia/Tokyo -c "datestyle=German, DMY" -c intervalstyle=iso_8601 -c extra_float_digits=0 -c bytea_output=escape); fi
  pm run -d --name "cad-pm-${hub}-db" --label "$LABEL" --network "cad-pm-${hub}:alias=shared-rw.data,alias=wrong-rw.data" --memory 2g --shm-size 128m \
    --tmpfs /var/lib/postgresql/data:rw,size=1200m --secret "cad-pm-${hub}-pg,target=pg" -e POSTGRES_PASSWORD_FILE=/run/secrets/pg \
    --secret "cad-pm-${hub}-db,target=crt,uid=999,mode=0444" --secret "cad-pm-${hub}-db.key,target=key,uid=999,gid=999,mode=0400" "$PG_IMAGE" \
    -c ssl=on -c ssl_cert_file=/run/secrets/crt -c ssl_key_file=/run/secrets/key -c log_connections=on -c max_wal_size=256MB ${other[@]+"${other[@]}"} >/dev/null
  pm run -d --name "cad-pm-${hub}-bao" --label "$LABEL" --network "cad-pm-${hub}:alias=bao" --memory 512m --cap-drop all --user 100 --tmpfs /tmp:rw,size=256m,mode=1777 \
    --secret cad-pm-bao-conf,target=bao.hcl,mode=0444 --secret "cad-pm-${hub}-bao,target=crt,mode=0444" --secret "cad-pm-${hub}-bao.key,target=key,uid=100,mode=0400" --entrypoint bao "$OPENBAO_IMAGE" server -config=/run/secrets/bao.hcl >/dev/null
  pm run -d --name "cad-pm-${hub}-api" --label "$LABEL" --network "cad-pm-${hub}:alias=kubernetes.default.svc,alias=openbao.openbao.svc.cluster.local" --memory 256m \
    --cap-drop all --read-only --user 1000 -e BAO=https://bao:8200 --secret cad-pm-stand-in,target=stand-in.mjs,mode=0444 \
    --secret "cad-pm-${hub}-api,target=crt,mode=0444" --secret "cad-pm-${hub}-api.key,target=key,uid=1000,mode=0400" \
    --secret "cad-pm-${hub}-bao,target=bao-crt,mode=0444" --secret "cad-pm-${hub}-bao.key,target=bao-key,uid=1000,mode=0400" --secret "cad-pm-${hub}-bao-ca,target=bao-ca,mode=0444" "$NODE_IMAGE" node /run/secrets/stand-in.mjs >/dev/null
  wait_for 60 "PostgreSQL of ${hub}" pm exec "cad-pm-${hub}-db" pg_isready -h shared-rw.data -U postgres || setup_fail "no PostgreSQL for ${hub}"
}
