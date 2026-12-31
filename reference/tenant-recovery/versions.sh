# shellcheck shell=bash
# shellcheck disable=SC2034 # used by the scripts that source this file
# What this piece adds to the bootstrap (reference/gitops/bootstrap/versions.sh). The two manifests are
# downloaded and compared with these digests before they are applied.
CERT_MANAGER_VERSION="v1.22.0"
CERT_MANAGER_URL="https://github.com/cert-manager/cert-manager/releases/download/${CERT_MANAGER_VERSION}/cert-manager.yaml"
CERT_MANAGER_SHA256="31988d40b809e2a07393c3fbcb954601bc262fb50e2c6bfb394f8acf57a348fd"
BARMAN_PLUGIN_VERSION="v0.16.0"
BARMAN_PLUGIN_URL="https://github.com/cloudnative-pg/plugin-barman-cloud/releases/download/${BARMAN_PLUGIN_VERSION}/manifest.yaml"
BARMAN_PLUGIN_SHA256="aee614683892dd4b44ff9f7afaca55254f1c28de17abbaa0552bf2e1228f7155"
# The plugin's sidecar image. It holds Python and boto3, so the Pod `s3` of the proof uses it too.
BARMAN_SIDECAR_IMAGE="ghcr.io/cloudnative-pg/plugin-barman-cloud-sidecar:${BARMAN_PLUGIN_VERSION}"
# RustFS stands in for Ceph RGW; the same version as reference/operator-access.
RUSTFS_IMAGE="rustfs/rustfs:1.0.6"
