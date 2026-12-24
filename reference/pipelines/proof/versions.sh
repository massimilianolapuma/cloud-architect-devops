# shellcheck shell=bash
# shellcheck disable=SC2034 # used by the scripts that source this file
# Images of the proof, by digest. The tools (Cosign, crane, ORAS, Trivy, Helm, yq) are in ../tools/Containerfile.
TOOLS_IMAGE="localhost/cad/pipelines-tools-base:0.1.0"
REGISTRY_IMAGE="docker.io/library/registry:3.0.0@sha256:6c5666b861f3505b116bb9aa9b25175e71210414bd010d92035ff64018f9457e"
OPENBAO_IMAGE="docker.io/openbao/openbao:2.7.3@sha256:ba4b133eb9586630024e71a617e66f37f29cc3534cdd46a6233e098ceded8dc9"
# The base image of the product's services, and the image of the approved mirror.
BUSYBOX_IMAGE="docker.io/library/busybox:1.38.0@sha256:850f8d5ddea5167d5818f023fbbf809d9dcffc9d3c844e597e26b27b401ab7d5"
KYVERNO_CHART_REPO="https://kyverno.github.io/kyverno/"
KYVERNO_CHART_VERSION="3.10.0"
KYVERNO_VERSION="v1.20.0"
