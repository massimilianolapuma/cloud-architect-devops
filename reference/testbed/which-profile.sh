# shellcheck shell=bash
# shellcheck disable=SC2034 # variables used by the scripts that source this file
# Which cluster a script works on. Sourced, before the first command that reaches a cluster.
#
#   CAD_PROFILE            cad (the default) or cad-b; it is the minikube profile and the kube context
#   CAD_MIGRATION_PROOF    has to be `yes` for cad-b, which exists for the proof of the provider migration only
#
# Every other name is refused here, so no script can reach the user's own profile `minikube` or a cluster in a
# cloud. Both profiles are on the Podman machine `cad`.
PROFILE="${CAD_PROFILE:-cad}"
case "$PROFILE" in
  cad) ;;
  cad-b)
    if [ "${CAD_MIGRATION_PROOF:-}" != yes ]; then
      echo "refused: the profile cad-b is for the proof of the provider migration, which sets CAD_MIGRATION_PROOF=yes. Nothing was started" >&2
      exit 2
    fi ;;
  *)
    echo "refused: CAD_PROFILE is '${PROFILE}', and this project works on cad and cad-b only. Nothing was started" >&2
    exit 2 ;;
esac
CTX="$PROFILE"
MACHINE="cad"
