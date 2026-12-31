#!/bin/sh
# Makes the record store of one hub: a bare Git repository with the hook, and a first commit that says whose
# store it is. So an empty repository, or the store of another hub, is not taken for a store without records.
#   init.sh <folder> <hub>
# A second run on the same store only sets the hook and the settings again.
set -eu
repo="${1:?folder of the repository}"
hub="${2:?name of the hub}"
here="$(cd "$(dirname "$0")" && pwd)"
printf '%s' "$hub" | LC_ALL=C grep -Eqx '[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?' || { echo "init.sh: ${hub} is not the name of a hub" >&2; exit 2; }
GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1; export GIT_CONFIG_GLOBAL GIT_CONFIG_NOSYSTEM
want="$(printf 'tenant-move-store 1\nhub: %s' "$hub")"

[ -d "$repo" ] || git init --quiet --bare --initial-branch=main "$repo"
if ! git -C "$repo" rev-parse --verify --quiet refs/heads/main >/dev/null; then
  blob="$(printf '%s\n' "$want" | git -C "$repo" hash-object -w --stdin)"
  tree="$(printf '100644 blob %s\t_store\n' "$blob" | git -C "$repo" mktree)"
  commit="$(git -C "$repo" -c user.name=record-store -c user.email=record-store@cad.local commit-tree "$tree" -m "store: ${hub}")"
  git -C "$repo" update-ref refs/heads/main "$commit" 0000000000000000000000000000000000000000
fi
[ "$(git -C "$repo" show refs/heads/main:_store)" = "$want" ] || { echo "init.sh: ${repo} is not the store of ${hub}" >&2; exit 1; }
mkdir -p "${repo}/hooks"
cp "${here}/pre-receive" "${repo}/hooks/pre-receive"
chmod 0755 "${repo}/hooks/pre-receive"
git -C "$repo" config core.hooksPath hooks
git -C "$repo" config receive.denyNonFastForwards true
git -C "$repo" config receive.denyDeletes true
