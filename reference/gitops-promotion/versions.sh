# shellcheck shell=bash
# shellcheck disable=SC2034 # used by the scripts that source this file
# Argo CD and the Git server image are the bootstrap's (reference/gitops/bootstrap/versions.sh).
GP_REGISTRY_IMAGE="$REGISTRY_IMAGE" # the pin of the bootstrap
# busybox, linux/arm64: the manifest that reference/tenant-releases uses.
GP_BUSYBOX_IMAGE="docker.io/library/busybox:1.38.0@sha256:365a051f12e05767b598e643676f14a450fb678a75ccf2beb0052c95d5c73b83"
# The product's image: PostgreSQL's client tools, ghcr.io/cloudnative-pg/postgresql:17.12-minimal-trixie,
# the image of the bootstrap's databases, so nothing more is pulled.
GP_PRODUCT_DIGEST="sha256:cc034525dd9b064022fdd72fb3653167fcd396e1bcfa0aea5f6185e1ac374b52"
