#!/bin/sh
# Creates the bare repositories on first start, sets the rule of each, then serves them.
set -eu
root="${GIT_ROOT:-/srv/git}"
hooks="${GIT_HOOKS:-/usr/local/share/git-hooks}"
for repo in platform tenants releases releases-prod; do
  if [ ! -d "${root}/${repo}.git" ]; then
    git init --quiet --bare --initial-branch=main "${root}/${repo}.git"
    echo "created ${repo}.git"
  fi
done
# At every start, so that a repository created by an older image gets the hook too. Production has a
# release repository of its own (ADR 0012); the hook reads which environments each one holds.
git -C "${root}/tenants.git" config core.hooksPath "${hooks}/tenants"
for repo in releases releases-prod; do git -C "${root}/${repo}.git" config core.hooksPath "${hooks}/releases"; done
git -C "${root}/releases.git" config cad.environments "dev test preprod"
git -C "${root}/releases-prod.git" config cad.environments "prod"
exec lighttpd -D -f /etc/lighttpd/lighttpd.conf
