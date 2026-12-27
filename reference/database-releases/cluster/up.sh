#!/usr/bin/env bash
# The image of one stack (DR_STACK), built in the cluster. Everything else is there: the bootstrap's platform.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
step "the image of the ${DR_STACK} stack, built in the cluster"
if [ "$DR_STACK" = dotnet ]; then
  context="${WORK}/image"; dockerfile=Dockerfile.dotnet; bash "${DRC}/image.sh" "$context"
else context="$DR"; dockerfile=cluster/Dockerfile; fi
# A failed build ends with 0 and may say nothing, so the image is looked up afterwards.
mk image build -t "$DR_IMAGE" -f "$dockerfile" "$context" 2>&1 | tail -3
image_there "$DR_IMAGE" || setup_fail "the image was not built"
FINISHED=yes
