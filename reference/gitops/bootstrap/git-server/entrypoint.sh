#!/bin/sh
# Creates the two bare repositories on first start, then serves them.
set -eu
for repo in platform tenants; do
  if [ ! -d "/srv/git/${repo}.git" ]; then
    git init --quiet --bare --initial-branch=main "/srv/git/${repo}.git"
    echo "created ${repo}.git"
  fi
done
exec lighttpd -D -f /etc/lighttpd/lighttpd.conf
