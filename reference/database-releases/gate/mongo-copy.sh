#!/usr/bin/env bash
# The gate on MongoDB: mongodump of the affected collection, read back under a scratch name and compared.
#   mongo-copy.sh <build> <attempt> <store folder>      exit 11: the copy lacks a live value
#   mongo-copy.sh --read <file>                         prints the values of a copy
# MG_RUN reaches the tools of the server's image. The password goes in through the environment.
set -euo pipefail
db="${DR_DB:?}"; scratch="scratch_${db}"; object=code
tool() { # tool <command and arguments>: with the password in a file of the container, removed at once
  # shellcheck disable=SC2016
  ${MG_RUN:-} sh -c 'umask 077; f=$(mktemp); trap "rm \"${f:?}\"" EXIT; printf "password: \"%s\"\n" "$DR_PASSWORD" > "$f"; c=$1; shift; "$c" --config="$f" "$@"' x "$@"
}
js() { ${MG_RUN:-} mongosh --quiet --norc "mongodb://127.0.0.1:27017/${db}?directConnection=true" --eval "db.auth('backup_${db}', process.env.DR_PASSWORD); const live = db, copy = db.getSiblingDB('${scratch}'); $1"; }
login=(--quiet --host=127.0.0.1 --port=27017 "--username=backup_${db}" "--authenticationDatabase=${db}")
restore() { tool mongorestore "${login[@]}" --archive --drop --noIndexRestore "--nsInclude=${db}.item" "--nsFrom=${db}.item" "--nsTo=${scratch}.item"; }
finish() { js 'copy.item.drop()' >/dev/null || true; }
trap finish EXIT
if [ "$1" = --read ]; then
  restore < "$2"; js "print(JSON.stringify(copy.item.find({code: {\$exists: true}}).sort({_id: 1}).toArray().map((x) => [x._id, x.code])))"; exit 0
fi
build="${1:?build}"; attempt="${2:?attempt}"; store="${3:?store}"
name="${db}.${object}.${build}-${attempt}.$(date -u +%Y%m%dT%H%M%SZ).$$.archive"
tool mongodump "${login[@]}" --archive "--db=${db}" --collection=item > "${store}/${name}"
restore < "${store}/${name}"
if [ -n "${DR_BREAK_COPY:-}" ]; then js 'copy.item.deleteOne({code: {$exists: true}})' >/dev/null; fi
missing="$(js 'let n = 0; live.item.find({code: {$exists: true}}).forEach((x) => { if (!copy.item.findOne({_id: x._id, code: x.code})) n += 1; }); print(n)' | tail -1)"
if [ "$missing" != 0 ]; then rm "${store:?}/${name:?}"; echo "refused: ${missing} live value(s) are not in the copy; it is not recorded"; exit 11; fi
sum="$(openssl dgst -sha256 -r "${store}/${name}" | cut -d' ' -f1)"
js "live.release_copies.insertOne({object: '${object}', build: '${build}', attempt: ${attempt}, place: '${name}', sha256: '${sum}', at: new Date(), expires: new Date(Date.now() + 90 * 86400000)})" >/dev/null
echo "copied and compared in ${name}"
