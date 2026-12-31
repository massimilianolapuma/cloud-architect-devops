#!/bin/sh
# Not run on GitHub. COMMAND is typed by a person: it is split into words and never evaluated.
set -euf
GNUPGHOME="$(mktemp -d)"; export GNUPGHOME
trap 'gpgconf --kill all; rm -rf "$GNUPGHOME"' EXIT
printf '%s\n' "$CUT_KEY" | gpg --batch --quiet --import
CUT_KEY_ID="$(gpg --batch --with-colons --list-secret-keys | awk -F: '/^fpr:/ {print $10; exit}')"; export CUT_KEY_ID
unset CUT_KEY
git config user.name 'release workflow'; git config user.email 'release-workflow@users.noreply.github.com'
# shellcheck disable=SC2086
node ci/release.mjs $COMMAND
