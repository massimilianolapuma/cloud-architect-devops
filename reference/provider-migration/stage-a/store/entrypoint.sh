#!/bin/sh
# Makes the store of the hub named in HUB with the real init.sh and its hook, puts the test's hooks around it, serves it.
set -eu
repo=/srv/git/records.git
sh /opt/store/init.sh "$repo" "${HUB:?name of the hub}"
mv "$repo/hooks/pre-receive" "$repo/hooks/pre-receive.real"
cp /opt/test-hooks/* "$repo/hooks/"
exec lighttpd -D -f /etc/lighttpd/lighttpd.conf
