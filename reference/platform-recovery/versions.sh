# shellcheck shell=bash
# shellcheck disable=SC2034 # used by the scripts that source this file
# Nothing new: cert-manager, the Barman plugin and the store are the versions of reference/tenant-recovery, the
# rest is the bootstrap's.
# shellcheck source=../tenant-recovery/versions.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/../tenant-recovery/versions.sh"
