# shellcheck shell=bash
# shellcheck disable=SC2034 # variables used by the scripts that source this file
# Versions of reference/tenant-releases. Argo CD is the bootstrap's
# (reference/gitops/bootstrap/versions.sh: ARGOCD_VERSION, ARGOCD_CHART_VERSION), shared,
# never installed by this piece. The Git server reuses the bootstrap's image
# (GIT_SERVER_IMAGE), with this piece's own configuration and repository.

# The one image of the piece's workloads (tenant Deployments, PreSync Jobs, the webhook
# receiver): busybox 1.38.0, the linux/arm64/v8 manifest of the index
# sha256:a46257e06c82ad85242d0d38077d0a52d9896389ca60a1a59d3463db586e5fa4 (Docker Hub,
# resolved on 2026-12-10).
TR_IMAGE="docker.io/library/busybox:1.38.0@sha256:365a051f12e05767b598e643676f14a450fb678a75ccf2beb0052c95d5c73b83"
